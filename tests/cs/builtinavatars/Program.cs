using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Devices;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Users;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

// ─────────────────────────────────────────────────────────────────────────────
// Starkfin's built-in avatars (owner, 7 Dec; Homestead 1.1.0).
//
// The nine cartoons the Starkfin apps offer are Homestead's built-in avatars, and a
// profile that picks one through the web UI must end up with the apps' PNG byte for byte:
// the apps decide whether a picture is one they may replace by the SHA-256 of the
// server's original. So this picks each one the way the web UI does (POST /update with
// AvatarLibraryId), fetches the original back through GET /image/{id} (no size, no
// format) and compares its SHA-256 with the apps' file. The hashes are pinned below
// from StarkfinKit/Sources/StarkfinKit/AvatarUploads; if Starkfin redraws one, both
// change together.
// ─────────────────────────────────────────────────────────────────────────────

// The scaffolding (Call, CallRaw, World, StubPaths) is tests/cs/mainonly's.

int pass = 0;
var fails = new List<string>();
void Ok(string name, bool cond, string detail = null)
{
    if (cond) { pass++; Console.WriteLine("  PASS  " + name); }
    else
    {
        fails.Add(name + (detail is null ? "" : "  — " + detail));
        Console.WriteLine("  FAIL  " + name + (detail is null ? "" : "  — " + detail));
    }
}

static string RepoRoot()
{
    var d = AppContext.BaseDirectory;
    while (d != null && !File.Exists(Path.Combine(d, "Jellyfin.Plugin.Homestead.csproj")))
        d = Path.GetDirectoryName(d.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
    return d ?? throw new Exception("could not find the repository root");
}

var tfm = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(
    Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)).Name;
var asm = Assembly.LoadFrom(Path.Combine(RepoRoot(), "bin", "Release", tfm, "Jellyfin.Plugin.Homestead.dll"));

var ctrlType = asm.GetType("Jellyfin.Plugin.Homestead.Controllers.ProfilesController", true);
var baseType = asm.GetType("Jellyfin.Plugin.Homestead.Controllers.ProfilesBaseController", true);
var pluginType = asm.GetType("Jellyfin.Plugin.Homestead.Plugin", true);
var cfgType = asm.GetType("Jellyfin.Plugin.Homestead.Configuration.PluginConfiguration", true);
var mapType = asm.GetType("Jellyfin.Plugin.Homestead.Configuration.ProfileMapping", true);
var hasher = asm.GetType("Jellyfin.Plugin.Homestead.Auth.PinHasher", true);
const BindingFlags Any = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

var tempDir = Path.Combine(Path.GetTempPath(), "homestead-builtinavatars-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(tempDir);
var plugin = Activator.CreateInstance(pluginType, new StubPaths(tempDir), new StubXml());
var config = pluginType.GetProperty("Configuration").GetValue(plugin);
var mappings = (IList)cfgType.GetProperty("Mappings").GetValue(config);

object Map(Guid profile, Guid master, string pin = null)
{
    var m = Activator.CreateInstance(mapType);
    mapType.GetProperty("ProfileUserId").SetValue(m, profile);
    mapType.GetProperty("MasterUserId").SetValue(m, master);
    mapType.GetProperty("ProfileName").SetValue(m, "p");
    if (pin != null) mapType.GetProperty("PinHash").SetValue(m, hasher.GetMethod("Hash").Invoke(null, new object[] { pin }));
    mappings.Add(m);
    return m;
}

var world = new World();
var users = World.Create<IUserManager>(world);
var sessions = World.Create<ISessionManager>(world);
var devices = World.Create<IDeviceManager>(world);
var library = World.Create<ILibraryManager>(world);
var network = World.Create<INetworkManager>(world);

(int status, string message, string refusal, object value) Call(string method, Guid caller, Dictionary<string, object> body = null)
{
    var route = ctrlType.GetMethod(method);
    if (route == null) return (-404, "no route " + method, null, null);

    var ctor = ctrlType.GetConstructors().First();
    var args = ctor.GetParameters().Select(p =>
        p.ParameterType == typeof(IUserManager) ? users
        : p.ParameterType == typeof(ISessionManager) ? sessions
        : p.ParameterType == typeof(IDeviceManager) ? devices
        : p.ParameterType == typeof(ILibraryManager) ? library
        : p.ParameterType == typeof(INetworkManager) ? network
        : p.ParameterType.Name.StartsWith("ILogger") ? Activator.CreateInstance(typeof(NullLogger<>).MakeGenericType(ctrlType))
        : (object)null).ToArray();
    var c = (ControllerBase)ctor.Invoke(args);
    var http = new DefaultHttpContext
    {
        User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("Jellyfin-UserId", caller.ToString()) }, "test")),
    };
    http.Connection.RemoteIpAddress = System.Net.IPAddress.Parse("203.0.113.7");
    http.Request.Headers["Authorization"] = "MediaBrowser Client=\"Homestead\", Device=\"Apple TV\", DeviceId=\"atv-1\", Version=\"1.0\", Token=\"t\"";
    c.ControllerContext = new ControllerContext { HttpContext = http };

    var invokeArgs = route.GetParameters().Select(p =>
    {
        if (p.ParameterType.IsValueType) return Activator.CreateInstance(p.ParameterType);
        if (p.ParameterType == typeof(string)) return null;
        var req = Activator.CreateInstance(p.ParameterType);
        foreach (var kv in body ?? new Dictionary<string, object>())
        {
            var prop = p.ParameterType.GetProperty(kv.Key);
            if (prop == null) continue;
            prop.SetValue(req, prop.PropertyType == typeof(string) && kv.Value is Guid g ? g.ToString() : kv.Value);
        }
        return req;
    }).ToArray();

    object result;
    try { result = route.Invoke(c, invokeArgs); }
    catch (TargetInvocationException ex) { return (-500, ex.InnerException?.GetType().Name + ": " + ex.InnerException?.Message, null, null); }

    if (result is Task task)
    {
        try { task.GetAwaiter().GetResult(); }
        catch (Exception ex) { return (-500, ex.GetType().Name + ": " + ex.Message, null, null); }
        result = task.GetType().GetProperty("Result")?.GetValue(task);
    }
    var inner = result?.GetType().GetProperty("Result")?.GetValue(result) ?? result;
    string refusal = http.Response.Headers.TryGetValue("X-Homestead-Refusal", out var h) ? h.ToString() : null;
    return inner switch
    {
        ObjectResult o => (o.StatusCode ?? 200, o.Value as string, refusal, o.Value),
        JsonResult j => (j.StatusCode ?? 200, System.Text.Json.JsonSerializer.Serialize(j.Value, (System.Text.Json.JsonSerializerOptions)j.SerializerSettings), refusal, j.Value),
        StatusCodeResult s => (s.StatusCode, null, refusal, null),
        _ => (-1, inner?.GetType().Name, refusal, null),
    };
}

(int status, string message) CallRaw(string method, Guid caller, object[] args)
{
    var route = ctrlType.GetMethod(method);
    if (route == null) return (-404, "no route " + method);
    var ctor = ctrlType.GetConstructors().First();
    var c = (ControllerBase)ctor.Invoke(ctor.GetParameters().Select(p =>
        p.ParameterType == typeof(IUserManager) ? users
        : p.ParameterType == typeof(ISessionManager) ? sessions
        : p.ParameterType == typeof(IDeviceManager) ? devices
        : p.ParameterType == typeof(ILibraryManager) ? library
        : p.ParameterType == typeof(INetworkManager) ? network
        : p.ParameterType.Name.StartsWith("ILogger") ? Activator.CreateInstance(typeof(NullLogger<>).MakeGenericType(ctrlType))
        : (object)null).ToArray());
    var http = new DefaultHttpContext
    {
        User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("Jellyfin-UserId", caller.ToString()) }, "test")),
    };
    c.ControllerContext = new ControllerContext { HttpContext = http };
    var result = route.Invoke(c, args);
    var inner = result?.GetType().GetProperty("Result")?.GetValue(result) ?? result;
    return inner switch
    {
        ObjectResult o => (o.StatusCode ?? 200, o.Value as string),
        StatusCodeResult s => (s.StatusCode, null),
        _ => (-1, inner?.GetType().Name),
    };
}

// The household: a main account with a PIN and one profile.
var MAIN = Guid.NewGuid(); world.Add(MAIN, "Alex");
var TEEN = Guid.NewGuid(); world.Add(TEEN, "Alex_teen");
Map(MAIN, MAIN, pin: "1111");
Map(TEEN, MAIN);

// The shared set (Design/avatars/avatars.json in the Starkfin repo, copied with the PNGs
// into Web/starter-avatars): groups, order, names and each PNG's SHA-256. Sunrise is
// retired: served and copyable, not offered.
var spec = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "Web", "starter-avatars", "avatars.json"))).RootElement;
var offered = spec.GetProperty("groups").EnumerateArray()
    .SelectMany(g => g.GetProperty("avatars").EnumerateArray().Select(a => (Slug: a.GetProperty("id").GetString(), Name: a.GetProperty("name").GetString(), Group: g.GetProperty("title").GetString(), Sha: a.GetProperty("sha256").GetString())))
    .ToList();
var retiredSpec = spec.GetProperty("retired").EnumerateArray()
    .Select(a => (Slug: a.GetProperty("id").GetString(), Name: "Sunrise", Group: "", Sha: a.GetProperty("sha256").GetString())).ToList();
var pinned = offered.Concat(retiredSpec).Select(p => (p.Slug, p.Name, p.Sha)).ToArray();
Ok("avatars.json lists 48 in five groups", offered.Count == 48
    && offered.Select(o => o.Group).Distinct().SequenceEqual(new[] { "Animals", "Fantasy", "Space", "Nature", "Food" }));
string Sha(byte[] b) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(b)).ToLowerInvariant();

Console.WriteLine();
Console.WriteLine("── The set: the apps' nine, in the apps' order ────────────────");
{
    var starterType = asm.GetType("Jellyfin.Plugin.Homestead.Configuration.StarterAvatars", true);
    var all = ((IEnumerable)starterType.GetField("All").GetValue(null)).Cast<object>()
        .Select(e => ((string)e.GetType().GetField("Item1").GetValue(e), (string)e.GetType().GetField("Item2").GetValue(e))).ToList();
    Ok("the plugin's catalogue is avatars.json's 48 in order, then the retired sunrise (" + all.Count + ")",
        all.Select(a => a.Item1).SequenceEqual(pinned.Select(p => p.Slug)));
    var groups = ((IEnumerable)starterType.GetField("All").GetValue(null)).Cast<object>()
        .Select(e => (string)e.GetType().GetField("Item3").GetValue(e)).ToList();
    Ok("each in its group", groups.Take(48).SequenceEqual(offered.Select(o => o.Group)));
    Ok("named for the picker's labels", all.Select(a => a.Item2).SequenceEqual(pinned.Select(p => p.Name)));
    Ok("served as PNG", (string)starterType.GetField("ContentType").GetValue(null) == "image/png"
        && (string)starterType.GetField("Extension").GetValue(null) == ".png");
    var folder = Path.Combine(RepoRoot(), "Web", "starter-avatars");
    var files = Directory.GetFiles(folder).Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal).ToList();
    Ok("Web/starter-avatars holds those PNGs and avatars.json, and nothing else (" + files.Count + " files)",
        files.SequenceEqual(pinned.Select(p => p.Slug + ".png").Concat(new[] { "avatars.json" }).OrderBy(n => n, StringComparer.Ordinal), StringComparer.Ordinal));
    foreach (var p in pinned)
    {
        var path = Path.Combine(folder, p.Slug + ".png");
        Ok(p.Slug + ".png in the repository is the apps' file", File.Exists(path) && Sha(File.ReadAllBytes(path)) == p.Sha);
        using var res = asm.GetManifestResourceStream("Jellyfin.Plugin.Homestead.StarterAvatars." + p.Slug + ".png");
        using var ms = new MemoryStream();
        res?.CopyTo(ms);
        Ok("  and so is the copy inside the plugin", res != null && Sha(ms.ToArray()) == p.Sha);
    }
    Ok("ARTWORK.md says whose they are", File.Exists(Path.Combine(RepoRoot(), "ARTWORK.md"))
        && File.ReadAllText(Path.Combine(RepoRoot(), "ARTWORK.md")).Contains("Copyright (c) 2026 Starker3. All rights reserved."));
}

Console.WriteLine();
Console.WriteLine("── Picked through /update, fetched back through /image ────────");
foreach (var p in pinned)
{
    var r = Call("UpdateProfile", MAIN, new Dictionary<string, object>
    {
        ["ProfileId"] = TEEN, ["ProfileName"] = "Teen", ["AvatarColor"] = "#1F77B4",
        ["AvatarLibraryId"] = "starter-" + p.Slug, ["MasterPin"] = "1111"
    });
    Ok("/update with AvatarLibraryId starter-" + p.Slug + ": 200", r.status == 200, r.status + " " + r.message);

    var route = ctrlType.GetMethod("GetProfileImage");
    var ctor = ctrlType.GetConstructors().First();
    var c = (ControllerBase)ctor.Invoke(ctor.GetParameters().Select(x =>
        x.ParameterType == typeof(IUserManager) ? users
        : x.ParameterType == typeof(ISessionManager) ? sessions
        : x.ParameterType == typeof(IDeviceManager) ? devices
        : x.ParameterType == typeof(ILibraryManager) ? library
        : x.ParameterType == typeof(INetworkManager) ? network
        : x.ParameterType.Name.StartsWith("ILogger") ? Activator.CreateInstance(typeof(NullLogger<>).MakeGenericType(ctrlType))
        : (object)null).ToArray());
    c.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
    // 1.1.0: served with the profile's picture key, which its address carries.
    var teenRow = mappings.Cast<object>().First(m => (Guid)mapType.GetProperty("ProfileUserId").GetValue(m) == TEEN);
    var file = route.Invoke(c, new object[] { TEEN, null, mapType.GetProperty("PictureKey").GetValue(teenRow) }) as PhysicalFileResult;
    Ok("  GET /image/{id} with no size answers the file", file != null);
    if (file == null) continue;
    Ok("  as image/png", file.ContentType == "image/png", file.ContentType);
    Ok("  whose SHA-256 is the apps' " + p.Slug + ".png", Sha(File.ReadAllBytes(file.FileName)) == p.Sha);
}

if (fails.Count > 0)
{
    foreach (var f in fails) Console.WriteLine("   - " + f);
    Console.WriteLine(pass + " passed, " + fails.Count + " failed");
    return 1;
}
Console.WriteLine(pass + " passed, 0 failed");
return 0;

// ── A modelled Jellyfin ──────────────────────────────────────────────────────

public class World
{
    public Dictionary<Guid, User> Users = new();
    public bool PasswordFails;
    public List<string> Created = new();
    public List<Guid> Deleted = new();

    public void Add(Guid id, string name)
    {
        var u = (User)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(User));
        typeof(User).GetProperty("Username").SetValue(u, name);
        typeof(User).GetProperty("Id").SetValue(u, id);
        typeof(User).GetProperty("AuthenticationProviderId").SetValue(u, "Jellyfin.Server.Implementations.Users.DefaultAuthenticationProvider");
        Users[id] = u;
    }

    public static T Create<T>(World w) where T : class
    {
        var p = DispatchProxy.Create<T, WorldProxy>();
        ((WorldProxy)(object)p).W = w;
        return p;
    }
}

public class WorldProxy : DispatchProxy
{
    public World W;

    protected override object Invoke(MethodInfo m, object[] args)
    {
        switch (m.Name)
        {
            case "GetUserById":
                return W.Users.TryGetValue((Guid)args[0], out var u) ? u : null;
            case "GetUsers":
                return W.Users.Values.ToList();
            case "CreateUserAsync":
            {
                var nu = new User((string)args[0], "Jellyfin.Server.Implementations.Users.DefaultAuthenticationProvider", "x");
                W.Users[nu.Id] = nu;
                W.Created.Add(nu.Username);
                return Task.FromResult(nu);
            }
            case "ChangePassword":
                if (W.PasswordFails) return Task.FromException(new InvalidOperationException("password store failed"));
                W.Users[(Guid)args[0]].Password = "$PBKDF2$hash";
                return Task.CompletedTask;
            case "RenameUser":
                W.Users[(Guid)args[0]].Username = (string)args[2];
                return Task.CompletedTask;
            case "DeleteUserAsync":
                W.Deleted.Add((Guid)args[0]);
                W.Users.Remove((Guid)args[0]);
                return Task.CompletedTask;
            case "GetUserDto":
                var user = (User)args[0];
                return new UserDto
                {
                    Id = user.Id,
                    Name = user.Username,
                    Policy = new UserPolicy { AuthenticationProviderId = user.AuthenticationProviderId, PasswordResetProviderId = "x" },
                    Configuration = new UserConfiguration(),
                };
        }

        if (m.Name == "AuthenticateDirect")
        {
            var req = (MediaBrowser.Controller.Session.AuthenticationRequest)args[0];
            return Task.FromResult(new MediaBrowser.Controller.Authentication.AuthenticationResult
            {
                AccessToken = "minted-for-" + req.UserId.ToString("N"),
            });
        }

        var t = m.ReturnType;
        if (t == typeof(void)) return null;
        if (t == typeof(string)) return null;
        if (t.IsArray) return Array.CreateInstance(t.GetElementType(), 0);
        if (t.IsGenericType && (t.GetGenericTypeDefinition() == typeof(IEnumerable<>)
            || t.GetGenericTypeDefinition() == typeof(IReadOnlyList<>) || t.GetGenericTypeDefinition() == typeof(IReadOnlyCollection<>)
            || t.GetGenericTypeDefinition() == typeof(IList<>) || t.GetGenericTypeDefinition() == typeof(List<>)))
            return Activator.CreateInstance(typeof(List<>).MakeGenericType(t.GetGenericArguments()[0]));
        if (t == typeof(Task)) return Task.CompletedTask;
        if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(Task<>))
        {
            var inner = t.GetGenericArguments()[0];
            var value = inner.IsValueType ? Activator.CreateInstance(inner) : null;
            return typeof(Task).GetMethod("FromResult").MakeGenericMethod(inner).Invoke(null, new[] { value });
        }
        return t.IsValueType ? Activator.CreateInstance(t) : null;
    }
}

sealed class StubPaths : MediaBrowser.Common.Configuration.IApplicationPaths
{
    private readonly string _root;
    public StubPaths(string root) { _root = root; }
    public string ProgramDataPath => _root;
    public string WebPath => _root;
    public string ProgramSystemPath => _root;
    public string DataPath => _root;
    public string ImageCachePath => _root;
    public string PluginsPath => _root;
    public string PluginConfigurationsPath => _root;
    public string LogDirectoryPath => _root;
    public string ConfigurationDirectoryPath => _root;
    public string SystemConfigurationFilePath => Path.Combine(_root, "system.xml");
    public string CachePath { get => _root; set { } }
    public string TempDirectory => _root;
    public string VirtualDataPath => _root;
    public string TrickplayPath => _root;
    public string BackupPath => _root;
    public void MakeSanityCheckOrThrow() { }
    public void CreateAndCheckMarker(string path, string markerName, bool recursive = false) { }
}

sealed class StubXml : MediaBrowser.Model.Serialization.IXmlSerializer
{
    public void SerializeToStream(object obj, Stream stream) { }
    public void SerializeToFile(object obj, string file) { }
    public object DeserializeFromFile(Type type, string file)
        => throw new FileNotFoundException("stub serializer", file);
    public object DeserializeFromStream(Type type, Stream stream)
        => throw new NotSupportedException();
    public object DeserializeFromBytes(Type type, byte[] buffer)
        => throw new NotSupportedException();
}
