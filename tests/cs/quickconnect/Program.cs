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
// Homestead 1.1.0 (owner, 7 Dec): profile types, and Quick Connect for a household.
//
//   - ProfileType ("Full" or "Restricted") on each profile record: Restricted by default
//     and for a configuration saved before 1.1.0, the main account always Full, set by the
//     main account through /create and /update (empty: unchanged), returned by /list;
//   - POST /plugins/homestead/quickconnect/authorize: the main account or a Full profile
//     approves a code for itself with the household PIN; a Restricted profile is refused
//     with 403 restricted-profile; the PIN's own limits and answers; 400 for a code Jellyfin
//     doesn't know; 10 approvals in 10 minutes;
//   - sign-in guard still refuses Jellyfin's own /QuickConnect/Authorize for profiles, and a Quick
//     Connect sign-in that opens a profile stands only once per approval made here, while it
//     is Full (1.1.19: there's no per-profile device list to check any more).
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

var tempDir = Path.Combine(Path.GetTempPath(), "homestead-quickconnect-" + Guid.NewGuid().ToString("N"));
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

var qcType = asm.GetType("Jellyfin.Plugin.Homestead.Controllers.HouseholdQuickConnectController", true);
var quick = World.Create<MediaBrowser.Controller.QuickConnect.IQuickConnect>(world);

(int status, string message, string refusal, object value) Call(string method, Guid caller, Dictionary<string, object> body = null, Type type = null)
{
    var target = type ?? ctrlType;
    var route = target.GetMethod(method);
    if (route == null) return (-404, "no route " + method, null, null);

    var ctor = target.GetConstructors().First();
    var args = ctor.GetParameters().Select(p =>
        p.ParameterType == typeof(IUserManager) ? users
        : p.ParameterType == typeof(ISessionManager) ? sessions
        : p.ParameterType == typeof(IDeviceManager) ? devices
        : p.ParameterType == typeof(ILibraryManager) ? library
        : p.ParameterType == typeof(INetworkManager) ? network
        : p.ParameterType == typeof(MediaBrowser.Controller.QuickConnect.IQuickConnect) ? quick
        : p.ParameterType.Name.StartsWith("ILogger") ? Activator.CreateInstance(typeof(NullLogger<>).MakeGenericType(target))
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

// The household: a main account with a PIN, a Full profile, a profile saved before 1.1.0
// (no type: Full, ruling 7 Dec 1.1.1), another Full profile; another household with no
// household PIN; an account in no household.
var MAIN = Guid.NewGuid(); world.Add(MAIN, "Alex");
var FULL = Guid.NewGuid(); world.Add(FULL, "Alex_maya");
var OLD = Guid.NewGuid(); world.Add(OLD, "Alex_sam");
var TV = Guid.NewGuid(); world.Add(TV, "Alex_leo");
Map(MAIN, MAIN, pin: "1111");
var fullRow = Map(FULL, MAIN);
mapType.GetProperty("ProfileType").SetValue(fullRow, "Full");
var oldRow = Map(OLD, MAIN);
var tvRow = Map(TV, MAIN);
mapType.GetProperty("ProfileType").SetValue(tvRow, "Full");
var NOPIN = Guid.NewGuid(); world.Add(NOPIN, "Ruby");
var NOPINKID = Guid.NewGuid(); world.Add(NOPINKID, "Ruby_kid");
Map(NOPIN, NOPIN);
var nopinKidRow = Map(NOPINKID, NOPIN);
mapType.GetProperty("ProfileType").SetValue(nopinKidRow, "Full");
var LONER = Guid.NewGuid(); world.Add(LONER, "Sam");
var ADMINLONE = Guid.NewGuid(); world.Add(ADMINLONE, "Root"); world.Admins.Add(ADMINLONE);

var typesType = asm.GetType("Jellyfin.Plugin.Homestead.Configuration.ProfileTypes", true);
string TypeOf(object row) => (string)typesType.GetMethod("Of").Invoke(null, new[] { row });
object RowOf(Guid id) => mappings.Cast<object>().FirstOrDefault(m => (Guid)mapType.GetProperty("ProfileUserId").GetValue(m) == id);
var allowances = asm.GetType("Jellyfin.Plugin.Homestead.Auth.QuickConnectAllowances", true);

void ResetLimits()
{
    var rl = asm.GetType("Jellyfin.Plugin.Homestead.Controllers.RateLimiter", true);
    foreach (var f in rl.GetFields(Any).Where(f => f.FieldType == rl))
    {
        var limiter = f.GetValue(null);
        foreach (var id in new[] { MAIN, FULL, OLD, TV, NOPIN, NOPINKID, LONER, ADMINLONE })
            foreach (var key in new[] { id.ToString("N"), "quickconnect_" + id.ToString("N"), "203.0.113.7_" + id, "master-pin:" + id.ToString("N") })
                limiter?.GetType().GetMethod("Reset")?.Invoke(limiter, new object[] { key });
    }
    var budget = asm.GetType("Jellyfin.Plugin.Homestead.Controllers.PinBudget", true);
    foreach (var id in new[] { MAIN, NOPIN }) budget.GetMethod("End", Any)?.Invoke(null, new object[] { id });
    // 1.1.22: a profile's household-PIN guesses have a count of their own (main + profile).
    foreach (var id in new[] { MAIN, NOPIN, OLD, LONER }) budget.GetMethod("EndHousehold", Any)?.Invoke(null, new object[] { id });
    allowances.GetMethod("Clear", Any).Invoke(null, null);
    world.Approved.Clear();
}
Dictionary<string, object> Qc(string code, string pin) => new() { ["Code"] = code, ["HouseholdPin"] = pin };
(int status, string message, string refusal, object value) Approve(Guid caller, Dictionary<string, object> body) => Call("AuthorizeQuickConnect", caller, body, qcType);

Console.WriteLine();
Console.WriteLine("── Profile types ───────────────────────────────────────────────");
{
    Ok("a profile saved before 1.1.0 (no type) is Full: only an explicit Restricted restricts", TypeOf(oldRow) == "Full");
    Ok("a Full profile is Full", TypeOf(fullRow) == "Full");
    Ok("the main account is always Full, whatever its row says", TypeOf(RowOf(MAIN)) == "Full");
    var xs = new System.Xml.Serialization.XmlSerializer(cfgType);
    var old = "<?xml version=\"1.0\"?><PluginConfiguration xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\"><Mappings><ProfileMapping>"
        + "<ProfileUserId>" + Guid.NewGuid() + "</ProfileUserId><MasterUserId>" + Guid.NewGuid() + "</MasterUserId><ProfileName>Kid</ProfileName>"
        + "</ProfileMapping></Mappings></PluginConfiguration>";
    object loaded;
    using (var r = System.Xml.XmlReader.Create(new StringReader(old))) loaded = xs.Deserialize(r);
    var loadedRow = ((IList)cfgType.GetProperty("Mappings").GetValue(loaded))[0];
    Ok("an old configuration file loads its profiles as Full, and nothing is written into them", TypeOf(loadedRow) == "Full"
        && mapType.GetProperty("ProfileType").GetValue(loadedRow) == null);
    var odd = Activator.CreateInstance(mapType);
    mapType.GetProperty("ProfileUserId").SetValue(odd, Guid.NewGuid());
    mapType.GetProperty("MasterUserId").SetValue(odd, MAIN);
    mapType.GetProperty("ProfileType").SetValue(odd, "Guest");
    Ok("an unknown stored type is Full too", TypeOf(odd) == "Full");

    ResetLimits();
    var list = Call("GetProfiles", MAIN);
    var rows = ((IEnumerable)list.value ?? Array.Empty<object>()).Cast<object>().ToList();
    string ListedType(Guid id) => rows.Where(o => (Guid)o.GetType().GetProperty("ProfileUserId").GetValue(o) == id)
        .Select(o => o.GetType().GetProperty("ProfileType")?.GetValue(o) as string).FirstOrDefault();
    Ok("/list says each one's type, Full for none", ListedType(MAIN) == "Full" && ListedType(FULL) == "Full" && ListedType(OLD) == "Full",
        ListedType(MAIN) + "," + ListedType(FULL) + "," + ListedType(OLD));

    var bad = Call("UpdateProfile", MAIN, new Dictionary<string, object> { ["ProfileId"] = OLD, ["ProfileName"] = "Sam", ["ProfileType"] = "Admin", ["MasterPin"] = "1111" });
    Ok("/update refuses a type that isn't Full or Restricted (400)", bad.status == 400 && bad.message == "A profile type must be Full or Restricted.", bad.status + " " + bad.message);
    ResetLimits();
    var made = Call("UpdateProfile", MAIN, new Dictionary<string, object> { ["ProfileId"] = OLD, ["ProfileName"] = "Sam", ["ProfileType"] = "restricted", ["MasterPin"] = "1111" });
    Ok("/update makes a profile Restricted (any case)", made.status == 200 && TypeOf(oldRow) == "Restricted", made.status + " " + made.message);
    ResetLimits();
    var kept = Call("UpdateProfile", MAIN, new Dictionary<string, object> { ["ProfileId"] = OLD, ["ProfileName"] = "Sam", ["ProfileType"] = "", ["MasterPin"] = "1111" });
    Ok("an empty type leaves it unchanged", kept.status == 200 && TypeOf(oldRow) == "Restricted");
    ResetLimits();
    var full = Call("UpdateProfile", MAIN, new Dictionary<string, object> { ["ProfileId"] = OLD, ["ProfileName"] = "Sam", ["ProfileType"] = "FULL", ["MasterPin"] = "1111" });
    Ok("and Full again", full.status == 200 && TypeOf(oldRow) == "Full");
    ResetLimits();
    var back = Call("UpdateProfile", MAIN, new Dictionary<string, object> { ["ProfileId"] = OLD, ["ProfileName"] = "Sam", ["ProfileType"] = "Restricted", ["MasterPin"] = "1111" });
    Ok("and Restricted again", back.status == 200 && TypeOf(oldRow) == "Restricted");
    ResetLimits();
    var nopin = Call("UpdateProfile", MAIN, new Dictionary<string, object> { ["ProfileId"] = OLD, ["ProfileName"] = "Sam", ["ProfileType"] = "Full", ["MasterPin"] = "0000" });
    Ok("behind the household PIN: a wrong one changes nothing", nopin.status == 400 && TypeOf(oldRow) == "Restricted", nopin.status + " " + nopin.message);
    ResetLimits();
    var mainType = Call("UpdateProfile", MAIN, new Dictionary<string, object> { ["ProfileId"] = MAIN, ["ProfileName"] = "Alex", ["ProfileType"] = "Restricted", ["MasterPin"] = "1111" });
    Ok("the main account can't be made Restricted", TypeOf(RowOf(MAIN)) == "Full", mainType.status + " " + mainType.message);
    var byProfile = Call("UpdateProfile", FULL, new Dictionary<string, object> { ["ProfileId"] = OLD, ["ProfileName"] = "Sam", ["ProfileType"] = "Full" });
    Ok("a profile can't change a type (only the main account manages profiles)", byProfile.status == 401 || byProfile.status == 403);

    var createType = ctrlType.GetMethod("CreateProfile").GetParameters()[0].ParameterType;
    Ok("/create takes a type too", createType.GetProperty("ProfileType") != null);
}

Console.WriteLine();
Console.WriteLine("── Quick Connect: who may approve ──────────────────────────────");
{
    ResetLimits();
    var r = Approve(FULL, Qc("123456", "1111"));
    Ok("a Full profile with the household PIN: 204", r.status == 204, r.status + " " + r.message);
    Ok("the code is approved for the profile's own account", world.Approved.Count == 1 && world.Approved[0].User == FULL && world.Approved[0].Code == "123456");

    ResetLimits();
    r = Approve(MAIN, Qc("234567", "1111"));
    Ok("the main account with the household PIN: 204, for itself", r.status == 204 && world.Approved.Count == 1 && world.Approved[0].User == MAIN, r.status + " " + r.message);

    ResetLimits();
    r = Approve(OLD, Qc("123456", "1111"));
    Ok("a Restricted profile: 403 restricted-profile", r.status == 403 && r.refusal == "restricted-profile", r.status + " " + r.refusal + " " + r.message);
    Ok("and nothing approved", world.Approved.Count == 0);

    // 1.1.5 an ordinary account in no household is the main account of a
    // household of one: asked to set a household PIN first (409), then it works with that PIN.
    r = Approve(LONER, Qc("123456", "1111"));
    Ok("an ordinary account in no household, no PIN yet: 409 (the web asks it to set one)", r.status == 409 && world.Approved.Count == 0, r.status + " " + r.refusal + " " + r.message);
    var setPin = Call("UpdateProfile", LONER, new Dictionary<string, object> { ["ProfileId"] = LONER, ["ProfileName"] = "Sam", ["Pin"] = "4321" });
    Ok("  it sets its household PIN with /update (its own row is made)", setPin.status == 200 && RowOf(LONER) != null, setPin.status + " " + setPin.message);
    ResetLimits();
    r = Approve(LONER, Qc("123456", "4321"));
    Ok("  then Quick Connect with that PIN: 204, for itself", r.status == 204 && world.Approved.Count == 1 && world.Approved[0].User == LONER, r.status + " " + r.message + " " + r.refusal);
    ResetLimits();
    r = Approve(ADMINLONE, Qc("123456", "1111"));
    Ok("an administrator outside a household: 403 not-in-household", r.status == 403 && r.refusal == "not-in-household", r.status + " " + r.refusal);

    r = Approve(Guid.Empty, Qc("123456", "1111"));
    Ok("no session: 401", r.status == 401);
    var empty = qcType.GetMethod("AuthorizeQuickConnect").GetParameters()[0].GetCustomAttributes(typeof(FromBodyAttribute), false).Cast<FromBodyAttribute>().FirstOrDefault();
    Ok("an empty body reaches the route (so no session is 401 there too)", empty?.EmptyBodyBehavior == Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow);
}

Console.WriteLine();
Console.WriteLine("── Quick Connect: the PIN and the code ─────────────────────────");
{
    ResetLimits();
    var r = Approve(FULL, Qc("123456", "0000"));
    Ok("a wrong household PIN: the usual 400, nothing approved", r.status == 400 && r.message == "That isn't the household PIN." && world.Approved.Count == 0, r.status + " " + r.message);
    var statuses = Enumerable.Range(0, 5).Select(_ => Approve(FULL, Qc("123456", "0000")).status).ToList();
    Ok("the household PIN's own limit applies (429 after the allowance)", statuses.Last() == 429, string.Join(",", statuses));
    ResetLimits();
    r = Approve(NOPINKID, Qc("123456", "1234"));
    Ok("a household with no PIN: 409, nothing approved", r.status == 409 && world.Approved.Count == 0, r.status + " " + r.message);
    ResetLimits();
    r = Approve(FULL, Qc("999999", "1111"));
    Ok("a code Jellyfin doesn't know or has expired: 400", r.status == 400 && r.message == "That code isn't valid or has expired.", r.status + " " + r.message);
    Ok("and no sign-in is allowed for it", !(bool)allowances.GetMethod("TryUse", Any).Invoke(null, new object[] { FULL, DateTime.UtcNow }));
    r = Approve(FULL, Qc("  ", "1111"));
    Ok("no code: 400", r.status == 400 && r.message == "No code was sent.", r.status + " " + r.message);
    ResetLimits();
    var many = Enumerable.Range(0, 11).Select(i => Approve(FULL, Qc("1000" + i.ToString("00"), "1111")).status).ToList();
    Ok("10 approvals in 10 minutes, then 429", many.Take(10).All(s => s == 204) && many[10] == 429, string.Join(",", many));
    ResetLimits();
}

Console.WriteLine();
Console.WriteLine("── Quick Connect: the new device's sign-in ───────────────");
{
    var guard = asm.GetType("Jellyfin.Plugin.Homestead.Auth.HouseholdSignInGuard", true);
    var allowed = guard.GetMethod("QuickConnectSignInAllowed", Any);
    var list = (IReadOnlyList<Jellyfin.Plugin.Homestead.Configuration.ProfileMapping>)mappings;
    bool SignIn(Guid user, string device)
    {
        var session = new SessionInfoDto { DeviceId = device };
        var result = new MediaBrowser.Controller.Authentication.AuthenticationResult { User = new UserDto { Id = user }, SessionInfo = session };
        return (bool)allowed.Invoke(null, new object[] { result, list });
    }
    ResetLimits();
    Ok("with no approval through Homestead, a profile's Quick Connect sign-in is refused", !SignIn(FULL, "phone-1"));
    Approve(FULL, Qc("123456", "1111"));
    Ok("after one, it stands", SignIn(FULL, "phone-1"));
    Ok("once", !SignIn(FULL, "phone-1"));
    ResetLimits();
    Approve(TV, Qc("123456", "1111"));
    Ok("on any device (1.1.19: no per-profile device list)", SignIn(TV, "phone-1"));
    ResetLimits();
    Approve(FULL, Qc("123456", "1111"));
    mapType.GetProperty("ProfileType").SetValue(fullRow, "Restricted");
    Ok("not once the profile has been made Restricted", !SignIn(FULL, "phone-1"));
    mapType.GetProperty("ProfileType").SetValue(fullRow, "Full");
    var refuses = guard.GetMethod("Refuses", Any);
    var routeType = guard.GetNestedType("Route", Any);
    var qcRoute = Enum.Parse(routeType, "QuickConnectAuthorize");
    Ok("Jellyfin's own /QuickConnect/Authorize stays refused for a Full profile",
        (bool)refuses.Invoke(null, new object[] { qcRoute, list, new HashSet<Guid>(), FULL, FULL }));
    ResetLimits();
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
    public HashSet<Guid> Admins = new();
    public Dictionary<Guid, User> Users = new();
    public bool PasswordFails;
    public List<string> Created = new();
    public List<Guid> Deleted = new();
    public List<(Guid User, string Code)> Approved = new();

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
                    Policy = new UserPolicy { AuthenticationProviderId = user.AuthenticationProviderId, PasswordResetProviderId = "x", IsAdministrator = W.Admins.Contains(user.Id) },
                    Configuration = new UserConfiguration(),
                };
        }

        if (m.Name == "AuthorizeRequest")
        {
            var code = (string)args[1];
            if (code == "999999") return Task.FromException<bool>(new MediaBrowser.Common.Extensions.ResourceNotFoundException("Unable to find request"));
            W.Approved.Add(((Guid)args[0], code));
            return Task.FromResult(true);
        }
        if (m.Name == "get_IsEnabled") return true;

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
