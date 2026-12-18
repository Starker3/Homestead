using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Security.Claims;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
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
// Homestead 1.1.22 / what /update does with a profile's age limit and
// libraries, and the partial update.
//
// Today's clients: the web page sends both fields (null for "no limit" and "every library");
// the Apple apps and Starkfin-other leave them out for those two choices. Both must keep
// working. A rating that isn't one, or a library list naming none the main account has, is
// refused rather than read as "no limit" or "no libraries". A request with "partial": true
// leaves alone every field it doesn't carry; /list says the server takes it.
//
// Drives the real UpdateProfile, CreateProfile and GetProfiles routes against a modelled
// Jellyfin that stores each account's policy and has three libraries.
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
var pluginType = asm.GetType("Jellyfin.Plugin.Homestead.Plugin", true);
var cfgType = asm.GetType("Jellyfin.Plugin.Homestead.Configuration.PluginConfiguration", true);
var mapType = asm.GetType("Jellyfin.Plugin.Homestead.Configuration.ProfileMapping", true);
var limitsCfg = asm.GetType("Jellyfin.Plugin.Homestead.Configuration.ProfileLimits", true);
var limitsType = asm.GetType("Jellyfin.Plugin.Homestead.Auth.InheritedLimits", true);
var syncType = asm.GetType("Jellyfin.Plugin.Homestead.Auth.ProfilePolicySync", true);
const BindingFlags Any = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
var apply = syncType.GetMethod("ApplyAsync", Any);

var tempDir = Path.Combine(Path.GetTempPath(), "homestead-updatefields-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(tempDir);
var plugin = Activator.CreateInstance(pluginType, new StubPaths(tempDir), new StubXml());
var config = pluginType.GetProperty("Configuration").GetValue(plugin);
var mappings = (IList)cfgType.GetProperty("Mappings").GetValue(config);

var world = new World();
var users = World.Create<IUserManager>(world);
var sessions = World.Create<ISessionManager>(world);
var devices = World.Create<IDeviceManager>(world);
var library = World.Create<ILibraryManager>(world);
var network = World.Create<INetworkManager>(world);

var ALL = Enum.GetValues<UnratedItem>().OrderBy(x => x).ToArray();

object Map(Guid profile, Guid master, string name)
{
    var m = Activator.CreateInstance(mapType);
    mapType.GetProperty("ProfileUserId").SetValue(m, profile);
    mapType.GetProperty("MasterUserId").SetValue(m, master);
    mapType.GetProperty("ProfileName").SetValue(m, name);
    mappings.Add(m);
    return m;
}
object RowOf(Guid id) => mappings.Cast<object>().First(m => (Guid)mapType.GetProperty("ProfileUserId").GetValue(m) == id);
List<UnratedItem> RecordBlock(Guid id, string which)
{
    var l = mapType.GetProperty(which).GetValue(RowOf(id));
    return l == null ? null : (List<UnratedItem>)limitsCfg.GetProperty("BlockUnratedItems").GetValue(l);
}
object Limits(params UnratedItem[] block)
{
    var o = Activator.CreateInstance(limitsCfg);
    limitsCfg.GetProperty("BlockUnratedItems").SetValue(o, block.ToList());
    return o;
}

(int status, string message, object value) Call(string method, Guid caller, Dictionary<string, object> body)
{
    var route = ctrlType.GetMethod(method);
    if (route == null) return (-404, "no route " + method, null);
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
    var claims = new[] { new Claim("Jellyfin-UserId", caller.ToString()), new Claim("Jellyfin-IsApiKey", "False") };
    var http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "CustomAuthentication")) };
    http.Connection.RemoteIpAddress = System.Net.IPAddress.Parse("203.0.113.7");
    http.Request.Headers["Authorization"] = "MediaBrowser Client=\"Homestead\", Device=\"Apple TV\", DeviceId=\"atv-1\", Version=\"1.0\", Token=\"t\"";
    c.ControllerContext = new ControllerContext { HttpContext = http };

    var invokeArgs = route.GetParameters().Select(p =>
    {
        if (p.ParameterType.IsValueType) return p.HasDefaultValue ? p.DefaultValue : Activator.CreateInstance(p.ParameterType);
        if (p.ParameterType == typeof(string)) return null;
        var req = Activator.CreateInstance(p.ParameterType);
        foreach (var kv in body)
        {
            var prop = p.ParameterType.GetProperty(kv.Key);
            if (prop == null) continue;
            prop.SetValue(req, prop.PropertyType == typeof(string) && kv.Value is Guid g ? g.ToString() : kv.Value);
        }
        return req;
    }).ToArray();

    object result;
    try { result = route.Invoke(c, invokeArgs); }
    catch (TargetInvocationException ex) { return (-500, ex.InnerException?.GetType().Name + ": " + ex.InnerException?.Message, null); }
    if (result is Task task)
    {
        try { task.GetAwaiter().GetResult(); }
        catch (Exception ex) { return (-500, ex.GetType().Name + ": " + ex.Message, null); }
        result = task.GetType().GetProperty("Result")?.GetValue(task);
    }
    var inner = result?.GetType().GetProperty("Result")?.GetValue(result) ?? result;
    return inner switch
    {
        ObjectResult o => (o.StatusCode ?? 200, o.Value as string, o.Value),
        StatusCodeResult s => (s.StatusCode, null, null),
        _ => (-1, inner?.GetType().Name, null),
    };
}


// Three libraries; a main account that has them all; one profile.
var L1 = Guid.NewGuid(); var L2 = Guid.NewGuid(); var L3 = Guid.NewGuid();
world.Libraries.AddRange(new[] { L1, L2, L3 });
var MAIN = Guid.NewGuid();
world.Add(MAIN, "house", World.NewPolicy(p => p.EnableAllFolders = true));
Map(MAIN, MAIN, "house");
var created = Call("CreateProfile", MAIN, new() { ["ProfileName"] = "kid", ["MaxParentalRating"] = "13" });
var KID = (Guid)mapType.GetProperty("ProfileUserId").GetValue(mappings.Cast<object>().Last());
Ok("(a profile, made with /create)", created.status == 200 && KID != MAIN, created.status + " " + created.message);

int? Rating() => world.Policies[KID].MaxParentalRating;
string Libs()
{
    var p = world.Policies[KID];
    var row = RowOf(KID);
    var ids = ((List<Guid>)mapType.GetProperty("EnabledFolders").GetValue(row) ?? new List<Guid>()).Select(id => id == L1 ? "L1" : id == L2 ? "L2" : id == L3 ? "L3" : "?").OrderBy(x => x);
    return ((bool)mapType.GetProperty("AllLibraries").GetValue(row) ? "all" : "only") + ":" + string.Join(",", ids)
        + "|policy " + (p.EnableAllFolders ? "all" : string.Join(",", (p.EnabledFolders ?? Array.Empty<Guid>()).Select(id => id == L1 ? "L1" : id == L2 ? "L2" : id == L3 ? "L3" : "?").OrderBy(x => x)));
}
object Get(string name) => mapType.GetProperty(name).GetValue(RowOf(KID));
string Rest() => Get("ProfileName") + "|" + Get("AvatarColor") + "|" + string.Join(",", (List<string>)Get("BlockedTags") ?? new List<string>())
    + "|" + Get("LockoutMinutes") + "|" + Get("BypassPinOnLocalNetwork");
string State() => Rating() + "|" + Libs() + "|" + Rest();

// The full form, as the web page sends it.
(int status, string message, object value) Full(string rating, List<string> folders, Dictionary<string, object> more = null)
{
    var body = new Dictionary<string, object>
    {
        ["ProfileId"] = KID, ["ProfileName"] = "kid", ["AvatarColor"] = "#AA0000", ["BlockedTags"] = new List<string> { "gore" },
        ["LockoutMinutes"] = (int?)15, ["BypassPinOnLocalNetwork"] = (bool?)true,
        ["MaxParentalRating"] = rating, ["EnabledFolders"] = folders,
    };
    foreach (var kv in more ?? new()) body[kv.Key] = kv.Value;
    return Call("UpdateProfile", MAIN, body);
}
(int status, string message, object value) Partial(Dictionary<string, object> fields)
{
    // 1.1.22: a route of its own, so a server without it answers 404.
    var body = new Dictionary<string, object> { ["ProfileId"] = KID };
    foreach (var kv in fields) body[kv.Key] = kv.Value;
    return Call("UpdateProfilePartial", MAIN, body);
}
void Baseline()
{
    var r = Full("13", new List<string> { L1.ToString("N"), L2.ToString("N") });
    if (r.status != 200) Console.WriteLine("    baseline: " + r.status + " " + r.message);
}

Console.WriteLine();
Console.WriteLine("── Today's clients keep working ────────────────────────────────");
{
    Baseline();
    Ok("a full form: age limit 13 and two libraries", Rating() == 13 && Libs() == "only:L1,L2|policy L1,L2", State());
    var web = Full(null, null);
    Ok("the web page's \"no limit\" and \"every library\" (both null): no limit, every library", web.status == 200 && Rating() == null && Libs().StartsWith("all:"), web.status + " " + State());
    Baseline();
    // The Apple apps and Starkfin-other leave both out for those choices: the same thing here,
    // where the request model can't tell null from left out.
    var apps = Call("UpdateProfile", MAIN, new() { ["ProfileId"] = KID, ["ProfileName"] = "kid", ["AvatarColor"] = "#AA0000" });
    Ok("the apps' body (both left out, no \"partial\"): no limit, every library, as before", apps.status == 200 && Rating() == null && Libs().StartsWith("all:"), apps.status + " " + State());
}

Console.WriteLine();
Console.WriteLine("── A rating that isn't one, and a library list naming none ──────");
{
    foreach (var bad in new[] { "abc", "13.5", "-1", " 1 3", "100000" })
    {
        Baseline(); var before = State();
        var r = Full(bad, new List<string> { L1.ToString("N"), L2.ToString("N") });
        Ok("rating \"" + bad + "\": 400 \"That isn't an age limit.\", and nothing changes", r.status == 400 && r.message == "That isn't an age limit." && State() == before, r.status + " " + r.message + " " + State());
    }
    Baseline();
    var banned = Full("1001", new List<string> { L1.ToString("N") });
    Ok("rating \"1001\" (Jellyfin 12.4's highest score) is an age limit", banned.status == 200 && Rating() == 1001, banned.status + " " + banned.message);
    foreach (var none in new[] { "none", "None", "" })
    {
        Baseline();
        var r = Full(none, new List<string> { L1.ToString("N") });
        Ok("rating \"" + none + "\": no limit", r.status == 200 && Rating() == null && Libs() == "only:L1|policy L1", r.status + " " + State());
    }
    Baseline(); var kept = State();
    var empty = Full("13", new List<string>());
    Ok("enabledFolders []: 400 \"Choose at least one library.\", and nothing changes", empty.status == 400 && empty.message == "Choose at least one library." && State() == kept, empty.status + " " + empty.message + " " + State());
    var invisible = Full("13", new List<string> { Guid.NewGuid().ToString("N") });
    Ok("enabledFolders naming only libraries the main account can't see: 400, and nothing changes", invisible.status == 400 && State() == kept, invisible.status + " " + invisible.message);
    var junk = Full("13", new List<string> { "not-an-id" });
    Ok("enabledFolders of junk: 400, and nothing changes", junk.status == 400 && State() == kept, junk.status + " " + junk.message);
    var created2 = Call("CreateProfile", MAIN, new() { ["ProfileName"] = "kid2", ["MaxParentalRating"] = "abc" });
    Ok("/create with rating \"abc\": 400 too", created2.status == 400 && created2.message == "That isn't an age limit.", created2.status + " " + created2.message);
}

Console.WriteLine();
Console.WriteLine("── allLibraries ────────────────────────────────────────────────");
{
    Baseline();
    var all = Full("13", null, new() { ["AllLibraries"] = (bool?)true });
    Ok("allLibraries: true: every library", all.status == 200 && Libs().StartsWith("all:") && Rating() == 13, all.status + " " + State());
    Baseline(); var kept = State();
    var both = Full("13", new List<string> { L1.ToString("N") }, new() { ["AllLibraries"] = (bool?)true });
    Ok("allLibraries: true with a list as well: 400, and nothing changes", both.status == 400 && State() == kept, both.status + " " + both.message);
}

Console.WriteLine();
Console.WriteLine("── partial: true leaves alone what it doesn't carry ────────────");
{
    Baseline(); var before = State();
    var nameOnly = Partial(new() { ["ProfileName"] = "kiddo" });
    Ok("only profileName: the name changes, and rating, libraries, tags, colour, lockout and bypass don't",
        nameOnly.status == 200 && (string)Get("ProfileName") == "kiddo" && State() == before.Replace("|kid|", "|kiddo|"), nameOnly.status + " " + nameOnly.message + "\n      " + before + "\n      " + State());
    Baseline(); before = State();
    var nothing = Partial(new());
    Ok("nothing at all (no name either): 200, and nothing changes", nothing.status == 200 && State() == before, nothing.status + " " + nothing.message + " " + State());
    Baseline();
    var noLimit = Partial(new() { ["MaxParentalRating"] = "none" });
    Ok("only \"none\": no limit, and the libraries stay", noLimit.status == 200 && Rating() == null && Libs() == "only:L1,L2|policy L1,L2", noLimit.status + " " + State());
    Baseline();
    var to7 = Partial(new() { ["MaxParentalRating"] = "7" });
    Ok("only a rating: that rating, and the libraries stay", to7.status == 200 && Rating() == 7 && Libs() == "only:L1,L2|policy L1,L2", to7.status + " " + State());
    Baseline();
    var onlyL3 = Partial(new() { ["EnabledFolders"] = new List<string> { L3.ToString("N") } });
    Ok("only a library list: those libraries, and the age limit stays", onlyL3.status == 200 && Libs() == "only:L3|policy L3" && Rating() == 13, onlyL3.status + " " + State());
    Baseline();
    var allLibs = Partial(new() { ["AllLibraries"] = (bool?)true });
    Ok("only allLibraries: every library, and the age limit stays", allLibs.status == 200 && Libs().StartsWith("all:") && Rating() == 13, allLibs.status + " " + State());
    Baseline(); before = State();
    var badPartial = Partial(new() { ["MaxParentalRating"] = "abc" });
    Ok("a partial rating that isn't one: 400, and nothing changes", badPartial.status == 400 && State() == before, badPartial.status + " " + badPartial.message);
}

Console.WriteLine();
Console.WriteLine("── A null name ─────────────────────────────────────────────────");
{
    var main = Call("UpdateProfile", MAIN, new() { ["ProfileId"] = MAIN, ["ProfileName"] = null, ["AvatarColor"] = "#00AA00" });
    Ok("\"profileName\": null for the main account: 400, not a 500", main.status == 400 && main.message == "Enter a name for the profile.", main.status + " " + main.message);
    var kid = Call("UpdateProfile", MAIN, new() { ["ProfileId"] = KID, ["ProfileName"] = null });
    Ok("  and for a profile: 400", kid.status == 400, kid.status + " " + kid.message);
    Baseline(); var before = State();
    var partialNull = Partial(new() { ["ProfileName"] = null });
    Ok("  with partial, a null name is left as it is (200, nothing changes)", partialNull.status == 200 && State() == before, partialNull.status + " " + partialNull.message);
    var mainPartial = Call("UpdateProfilePartial", MAIN, new() { ["ProfileId"] = MAIN, ["AvatarColor"] = "#00AA00" });
    Ok("  and for the main account too (its colour changes)", mainPartial.status == 200 && (string)mapType.GetProperty("AvatarColor").GetValue(RowOf(MAIN)) == "#00AA00", mainPartial.status + " " + mainPartial.message);
}

Console.WriteLine();
Console.WriteLine("── 1.1.22: update-partial is a route of its own; allLibraries: false ──");
{
    Ok("POST update-partial is its own route", ctrlType.GetMethod("UpdateProfilePartial")?.GetCustomAttributes(true)
        .Any(a => a.GetType().Name == "HttpPostAttribute" && (string)a.GetType().GetProperty("Template").GetValue(a) == "update-partial") == true);
    Ok("  /update has no partial field any more (a body with one is a full update)",
        asm.GetType("Jellyfin.Plugin.Homestead.Models.UpdateProfileRequest", true).GetProperty("Partial") == null);
    Baseline(); var before = State();
    var allFalse = Full("13", null, new() { ["AllLibraries"] = (bool?)false });
    Ok("allLibraries: false with no list on /update: 400, nothing changes", allFalse.status == 400 && allFalse.message == "allLibraries: false needs an enabledFolders list." && State() == before, allFalse.status + " " + allFalse.message);
    var allFalsePartial = Partial(new() { ["AllLibraries"] = (bool?)false });
    Ok("  and on update-partial", allFalsePartial.status == 400 && State() == before, allFalsePartial.status + " " + allFalsePartial.message);
    var withList = Full("13", new List<string> { L3.ToString("N") }, new() { ["AllLibraries"] = (bool?)false });
    Ok("  with a list it is that list", withList.status == 200 && Libs() == "only:L3|policy L3", withList.status + " " + State());
}

Console.WriteLine();
Console.WriteLine("── The server says it takes partial updates ────────────────────");
{
    var list = Call("GetProfiles", MAIN, new());
    var rows = (list.value as IEnumerable)?.Cast<object>().ToList() ?? new List<object>();
    Ok("every /list row has supportsPartialUpdate: true", rows.Count >= 2 && rows.All(r => r.GetType().GetProperty("SupportsPartialUpdate")?.GetValue(r) is true), list.status + " rows " + rows.Count);
    var prefs = Call("GetPreferences", MAIN, new());
    Ok("and so does /preferences", prefs.value?.GetType().GetProperty("SupportsPartialUpdate")?.GetValue(prefs.value) is true, prefs.status + "");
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
    // Each account's policy as Jellyfin holds it. GetUserDto hands out a copy; a change only
    // lands through UpdatePolicyAsync.
    public Dictionary<Guid, UserPolicy> Policies = new();
    public List<Guid> Writes = new();
    public List<Guid> Libraries = new();

    public static UserPolicy NewPolicy(Action<UserPolicy> set = null)
    {
        var u = new UserPolicy
        {
            AuthenticationProviderId = "Jellyfin.Server.Implementations.Users.DefaultAuthenticationProvider",
            PasswordResetProviderId = "x",
            BlockedTags = Array.Empty<string>(),
            AllowedTags = Array.Empty<string>(),
        };
        set?.Invoke(u);
        return u;
    }

    public void Add(Guid id, string name, UserPolicy policy)
    {
        var u = (User)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(User));
        typeof(User).GetProperty("Username").SetValue(u, name);
        typeof(User).GetProperty("Id").SetValue(u, id);
        typeof(User).GetProperty("AuthenticationProviderId").SetValue(u, "Jellyfin.Server.Implementations.Users.DefaultAuthenticationProvider");
        Users[id] = u;
        Policies[id] = policy;
    }

    public static UserPolicy Copy(UserPolicy p)
        => (UserPolicy)typeof(object).GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(p, null);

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
                if ((Guid)args[0] == Guid.Empty) throw new ArgumentException("Guid can't be empty", "id");
                return W.Users.TryGetValue((Guid)args[0], out var u) ? u : null;
            case "GetUsers":
                return W.Users.Values.ToList();
            case "CreateUserAsync":
            {
                var nu = new User((string)args[0], "Jellyfin.Server.Implementations.Users.DefaultAuthenticationProvider", "x");
                W.Users[nu.Id] = nu;
                W.Policies[nu.Id] = World.NewPolicy();   // Jellyfin's new-user defaults: no unrated block
                return Task.FromResult(nu);
            }
            case "ChangePassword":
                W.Users[(Guid)args[0]].Password = "$PBKDF2$hash";
                return Task.CompletedTask;
            case "RenameUser":
                W.Users[(Guid)args[0]].Username = (string)args[2];
                return Task.CompletedTask;
            case "DeleteUserAsync":
                W.Users.Remove((Guid)args[0]);
                return Task.CompletedTask;
            case "GetUserDto":
                var user = (User)args[0];
                return new UserDto
                {
                    Id = user.Id,
                    Name = user.Username,
                    Policy = World.Copy(W.Policies[user.Id]),
                    Configuration = new UserConfiguration(),
                };
            case "GetVirtualFolders":
                return W.Libraries.Select((id, i) => new MediaBrowser.Model.Entities.VirtualFolderInfo { ItemId = id.ToString("N"), Name = "Library " + i }).ToList();
            case "UpdatePolicyAsync":
                var id = (Guid)args[0];
                W.Policies[id] = World.Copy((UserPolicy)args[1]);
                W.Writes.Add(id);
                return Task.CompletedTask;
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
