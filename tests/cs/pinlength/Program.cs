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
// Homestead: every new PIN is exactly four digits (owner decision, 15 Nov).
//
// A profile's PIN and the main account's PIN, set through /create or /update, must be
// exactly four ASCII digits; upstream allowed four to eight. The refusal keeps today's
// shape (400 with a text) and says "A PIN must be 4 digits.". Checking a PIN that is
// already stored (/switch, /verify-pin, the masterPin field) accepts whatever is stored,
// so an older PIN of another length keeps working until it is changed. The emergency
// (panic) code is an administrator's code, not a PIN, and is not affected.
//
// Drives the real controller routes with a modelled Jellyfin (the mainonly pattern).
// ─────────────────────────────────────────────────────────────────────────────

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

var tempDir = Path.Combine(Path.GetTempPath(), "homestead-pinlength-" + Guid.NewGuid().ToString("N"));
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

// The household: the main account's PIN is an older eight-digit one, one profile has an
// older six-digit PIN, one a four-digit PIN.
var MAIN = Guid.NewGuid(); world.Add(MAIN, "Bard");
var OLD = Guid.NewGuid(); world.Add(OLD, "Bard_old");
var KIDS = Guid.NewGuid(); world.Add(KIDS, "Bard_kids");
Map(MAIN, MAIN, pin: "12345678");
Map(OLD, MAIN, pin: "246810");
Map(KIDS, MAIN, pin: "2222");
// 1.1.19: the household PIN is always asked to add a profile; there's no switch.

void ResetPinBudgets()
{
    var rl = asm.GetType("Jellyfin.Plugin.Homestead.Controllers.RateLimiter", true);
    foreach (var f in rl.GetFields(Any).Where(f => f.FieldType == rl))
    {
        var limiter = f.GetValue(null);
        foreach (var id in world.Users.Keys)
            foreach (var key in new[] { id.ToString("N"), "203.0.113.7_" + id, "master-pin:" + id.ToString("N") })
                limiter?.GetType().GetMethod("Reset")?.Invoke(limiter, new object[] { key });
    }
}

object Row(Guid id) => mappings.Cast<object>().First(m => (Guid)mapType.GetProperty("ProfileUserId").GetValue(m) == id);
bool PinIs(Guid id, string pin)
{
    var hash = (string)mapType.GetProperty("PinHash").GetValue(Row(id));
    return hasher.GetMethod("Verify", Any, new[] { typeof(string), typeof(string) })
        .Invoke(null, new object[] { pin, hash }).ToString() == "Match";
}

const string MESSAGE = "A PIN must be 4 digits.";
var masterPin = "12345678";

Console.WriteLine();
Console.WriteLine("── The rule (IsValidPin) ───────────────────────────────────────");
{
    var valid = baseType.GetMethod("IsValidPin", Any);
    bool V(string p) => (bool)valid.Invoke(null, new object[] { p });
    Ok("four ASCII digits", V("0123") && V("0000") && V("9999"));
    Ok("three digits: no", !V("123"));
    Ok("five digits: no (allowed before)", !V("12345"));
    Ok("six digits: no (allowed before)", !V("123456"));
    Ok("eight digits: no (allowed before)", !V("12345678"));
    Ok("nine digits: no", !V("123456789"));
    Ok("a letter: no", !V("12a4"));
    Ok("a space: no", !V(" 123") && !V("1234 "));
    Ok("another script's digits: no", !V("١٢٣٤"));
    Ok("the message is the owner's wording",
       (string)baseType.GetField("PinLengthMessage", Any).GetValue(null) == MESSAGE);
}

Console.WriteLine();
Console.WriteLine("── Older PINs that are already stored still open ───────────────");
{
    ResetPinBudgets();
    var r = Call("SwitchProfile", MAIN, new() { ["ProfileId"] = OLD, ["Pin"] = "246810" });
    Ok("/switch into a profile with a six-digit PIN: 200", r.status == 200, r.status + " " + r.message);
    r = Call("VerifyPin", MAIN, new() { ["ProfileId"] = OLD, ["Pin"] = "246810" });
    Ok("/verify-pin with the six-digit PIN: 200", r.status == 200, r.status + " " + r.message);
    r = Call("VerifyPin", MAIN, new() { ["ProfileId"] = MAIN, ["Pin"] = "12345678" });
    Ok("/verify-pin of the main account's eight-digit PIN: 200", r.status == 200, r.status + " " + r.message);
    r = Call("SwitchProfile", MAIN, new() { ["ProfileId"] = MAIN, ["Pin"] = "12345678" });
    Ok("/switch back into the main account with it: 200", r.status == 200, r.status + " " + r.message);
    r = Call("SwitchProfile", MAIN, new() { ["ProfileId"] = KIDS, ["Pin"] = "2222" });
    Ok("/switch into a four-digit profile: 200", r.status == 200, r.status + " " + r.message);
    r = Call("SwitchProfile", MAIN, new() { ["ProfileId"] = OLD, ["Pin"] = "2468" });
    Ok("the first four digits of an older PIN are not the PIN", r.status == 400, r.status + " " + r.message);
}

Console.WriteLine();
Console.WriteLine("── /create: a new profile's PIN ────────────────────────────────");
{
    int n = 0;
    foreach (var bad in new[] { "123", "12345", "123456", "12345678", "12a4", "١٢٣٤" })
    {
        var before = mappings.Count;
        var r = Call("CreateProfile", MAIN, new() { ["ProfileName"] = "new" + (n++), ["Pin"] = bad, ["MasterPin"] = masterPin });
        Ok("PIN \"" + bad + "\": 400 \"" + MESSAGE + "\"", r.status == 400 && r.message == MESSAGE, r.status + " " + r.message);
        Ok("PIN \"" + bad + "\": nothing created", mappings.Count == before && !world.Created.Any());
    }
    var ok4 = Call("CreateProfile", MAIN, new() { ["ProfileName"] = "four", ["Pin"] = "4321", ["MasterPin"] = masterPin });
    Ok("PIN \"4321\": 200", ok4.status == 200, ok4.status + " " + ok4.message);
    var four = world.Users.Values.First(u => u.Username == "Bard_four").Id;
    Ok("and it is stored", PinIs(four, "4321"));
    var none = Call("CreateProfile", MAIN, new() { ["ProfileName"] = "nopin", ["MasterPin"] = masterPin });
    Ok("no PIN at all: 200, as before", none.status == 200, none.status + " " + none.message);
    var wrongMaster = Call("CreateProfile", MAIN, new() { ["ProfileName"] = "x", ["Pin"] = "1234", ["MasterPin"] = "1234" });
    Ok("the main account's PIN is checked against what is stored (eight digits), not the new rule",
       wrongMaster.status != 200, wrongMaster.status + " " + wrongMaster.message);
}

Console.WriteLine();
Console.WriteLine("── /update: a profile's PIN ────────────────────────────────────");
{
    ResetPinBudgets();
    foreach (var bad in new[] { "123", "123456", "12345678", "12a4" })
    {
        var r = Call("UpdateProfile", MAIN, new() { ["ProfileId"] = KIDS, ["ProfileName"] = "kids", ["Pin"] = bad, ["MasterPin"] = masterPin });
        Ok("PIN \"" + bad + "\": 400 \"" + MESSAGE + "\"", r.status == 400 && r.message == MESSAGE, r.status + " " + r.message);
    }
    Ok("the profile's PIN is unchanged", PinIs(KIDS, "2222"));
    var r2 = Call("UpdateProfile", MAIN, new() { ["ProfileId"] = KIDS, ["ProfileName"] = "kids", ["Pin"] = "9753", ["MasterPin"] = masterPin });
    Ok("PIN \"9753\": 200", r2.status == 200, r2.status + " " + r2.message);
    Ok("and it is stored", PinIs(KIDS, "9753"));
    r2 = Call("UpdateProfile", MAIN, new() { ["ProfileId"] = OLD, ["ProfileName"] = "old", ["MasterPin"] = masterPin });
    Ok("saving a profile without touching its six-digit PIN: 200", r2.status == 200, r2.status + " " + r2.message);
    Ok("and the six-digit PIN is kept", PinIs(OLD, "246810"));
    r2 = Call("UpdateProfile", MAIN, new() { ["ProfileId"] = OLD, ["ProfileName"] = "old", ["Pin"] = "", ["MasterPin"] = masterPin });
    Ok("clearing a PIN (\"\") still works", r2.status == 200 && (string)mapType.GetProperty("PinHash").GetValue(Row(OLD)) == "", r2.status + " " + r2.message);
}

Console.WriteLine();
Console.WriteLine("── /update: the main account's own PIN ─────────────────────────");
{
    ResetPinBudgets();
    var r = Call("UpdateProfile", MAIN, new() { ["ProfileId"] = MAIN, ["ProfileName"] = "Bard", ["Pin"] = "87654321", ["MasterPin"] = masterPin });
    Ok("a new eight-digit main PIN: 400 \"" + MESSAGE + "\"", r.status == 400 && r.message == MESSAGE, r.status + " " + r.message);
    Ok("the old main PIN still stands", PinIs(MAIN, "12345678"));
    r = Call("UpdateProfile", MAIN, new() { ["ProfileId"] = MAIN, ["ProfileName"] = "Bard", ["Pin"] = "5678", ["MasterPin"] = masterPin });
    Ok("a new four-digit main PIN: 200", r.status == 200, r.status + " " + r.message);
    Ok("and it is stored", PinIs(MAIN, "5678"));
}

Console.WriteLine();
Console.WriteLine("── The emergency code is not a PIN ─────────────────────────────");
{
    var src = File.ReadAllText(Path.Combine(RepoRoot(), "Controllers", "ProfilesController.cs"));
    var at = src.IndexOf("public ActionResult SetPanicCode(", StringComparison.Ordinal);
    var panic = at < 0 ? "" : src.Substring(at, Math.Min(2500, src.Length - at));
    Ok("SetPanicCode keeps its own rule (not IsValidPin)", at >= 0 && !panic.Contains("IsValidPin") && panic.Contains("MinPanicCodeLength"));
    Ok("IsValidPin is used by /create and /update only",
       System.Text.RegularExpressions.Regex.Matches(src, @"IsValidPin\(").Count == 2);
}

Console.WriteLine();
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
