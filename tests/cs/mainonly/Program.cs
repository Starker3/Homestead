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
// Homestead: only the main account can open a profile.
//
// Owner rule: a sub-profile must never get into its main account or a sibling, and only
// the main account itself can open profiles. Upstream's /switch and /verify-pin accepted
// ANY household token, so a child's profile token plus the main PIN (or no PIN, if the
// main account never set one) minted the main account's session (§0.3).
//
// This drives the real controller routes with a modelled Jellyfin (the pinallowance
// pattern): a profile caller is refused with 403 and X-Homestead-Refusal, before any PIN is
// checked; the main caller still switches and verifies. Plus the routes that act on the
// household rather than the caller (devices, Homestead links), and the pure rule
// EvaluateCallerSwitch.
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

var tempDir = Path.Combine(Path.GetTempPath(), "homestead-mainonly-" + Guid.NewGuid().ToString("N"));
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

// The household: a main account with a PIN, a profile with a PIN, a profile without one.
var MAIN = Guid.NewGuid(); world.Add(MAIN, "Bard");
var KIDS = Guid.NewGuid(); world.Add(KIDS, "Bard_kids");
var TEEN = Guid.NewGuid(); world.Add(TEEN, "Bard_teen");
Map(MAIN, MAIN, pin: "1111");
Map(KIDS, MAIN, pin: "2222");
Map(TEEN, MAIN);
// A second household. Households can't be linked, so it is just another household.
var OTHER = Guid.NewGuid(); world.Add(OTHER, "Neighbour");
var OTHERKID = Guid.NewGuid(); world.Add(OTHERKID, "Neighbour_kid");
Map(OTHER, OTHER, pin: "3333");
Map(OTHERKID, OTHER, pin: "4444");

void ResetPinBudgets()
{
    var rl = asm.GetType("Jellyfin.Plugin.Homestead.Controllers.RateLimiter", true);
    foreach (var f in rl.GetFields(Any).Where(f => f.FieldType == rl))
    {
        var limiter = f.GetValue(null);
        foreach (var id in new[] { MAIN, KIDS, TEEN, OTHER, OTHERKID })
            foreach (var key in new[] { id.ToString("N"), "203.0.113.7_" + id, "master-pin:" + id.ToString("N") })
                limiter?.GetType().GetMethod("Reset")?.Invoke(limiter, new object[] { key });
    }
}

Dictionary<string, object> Body(Guid target, string pin) => new() { ["ProfileId"] = target, ["Pin"] = pin };
const string REFUSAL = "main-account-required";

Console.WriteLine();
Console.WriteLine("── A profile's token is refused by /switch ─────────────────────");
foreach (var (label, target, pin) in new[] {
    ("into its main account, with the right main PIN", MAIN, "1111"),
    ("into its main account, with no PIN", MAIN, (string)null),
    ("into a sibling with the sibling's right PIN", KIDS, "2222"),
    ("into a sibling that has no PIN", TEEN, (string)null) })
{
    ResetPinBudgets();
    var caller = target == KIDS ? TEEN : KIDS;
    var r = Call("SwitchProfile", caller, Body(target, pin));
    Ok("switch " + label + ": 403", r.status == 403, r.status + " " + r.message);
    Ok("switch " + label + ": marked " + REFUSAL, r.refusal == REFUSAL, r.refusal);
}
{
    ResetPinBudgets();
    var r = Call("SwitchProfile", KIDS, Body(MAIN, "1111"));
    Ok("the refusal says why, in words", (r.message ?? "").Contains("main account"), r.message);
    Ok("no session token is in the answer", r.value is string);
}

Console.WriteLine();
Console.WriteLine("── A profile may reopen itself, with its own PIN (coordinator M1) ──");
{
    ResetPinBudgets();
    var r = Call("VerifyPin", KIDS, Body(KIDS, "2222"));
    Ok("verify its own right PIN: 200", r.status == 200, r.status + " " + r.message);
    r = Call("VerifyPin", KIDS, Body(KIDS, "0000"));
    Ok("verify its own wrong PIN: 400, not 403", r.status == 400 && r.refusal == null, r.status + " " + r.message);
    ResetPinBudgets();
    r = Call("SwitchProfile", KIDS, Body(KIDS, null));
    Ok("reopen itself without its PIN: refused as a wrong PIN", r.status == 400, r.status + " " + r.message);
    r = Call("SwitchProfile", KIDS, Body(KIDS, "2222"));
    var token = r.value?.GetType().GetProperty("ActiveProfileToken")?.GetValue(r.value) as string;
    Ok("reopen itself with its PIN: 200", r.status == 200, r.status + " " + r.message);
    Ok("and the session is its own, never anyone else's", token == "minted-for-" + KIDS.ToString("N"), token);
    r = Call("SwitchProfile", TEEN, Body(TEEN, null));
    Ok("a profile with no PIN reopens itself: 200", r.status == 200, r.status + " " + r.message);
}

Console.WriteLine();
Console.WriteLine("── …and by /verify-pin, before any PIN is checked ──────────────");
{
    ResetPinBudgets();
    var r = Call("VerifyPin", KIDS, Body(MAIN, "1111"));
    Ok("verify the main PIN from a profile: 403", r.status == 403 && r.refusal == REFUSAL, r.status + " " + r.message);
    r = Call("VerifyPin", KIDS, Body(TEEN, null));
    Ok("verify a sibling from a profile: 403", r.status == 403 && r.refusal == REFUSAL, r.status + " " + r.message);

    // Five wrong guesses from the profile must not touch the main PIN's allowance.
    ResetPinBudgets();
    for (int i = 0; i < 25; i++) Call("VerifyPin", KIDS, Body(MAIN, "9999"));
    var main = Call("VerifyPin", MAIN, Body(MAIN, "1111"));
    Ok("a profile hammering /verify-pin spends none of the main PIN's guesses", main.status == 200, main.status + " " + main.message);
}

Console.WriteLine();
Console.WriteLine("── The main account still opens its profiles ───────────────────");
{
    ResetPinBudgets();
    var r = Call("VerifyPin", MAIN, Body(KIDS, "2222"));
    Ok("main verifies a profile's right PIN: 200", r.status == 200, r.status + " " + r.message);
    r = Call("VerifyPin", MAIN, Body(KIDS, "0000"));
    Ok("main with a wrong PIN: 400, not 403", r.status == 400 && r.refusal == null, r.status + " " + r.message);

    ResetPinBudgets();
    r = Call("SwitchProfile", MAIN, Body(KIDS, "2222"));
    var token = r.value?.GetType().GetProperty("ActiveProfileToken")?.GetValue(r.value) as string;
    Ok("main switches into a PIN profile: 200", r.status == 200, r.status + " " + r.message);
    Ok("and gets the profile's session token", token == "minted-for-" + KIDS.ToString("N"), token);
    r = Call("SwitchProfile", MAIN, Body(TEEN, null));
    Ok("main switches into a PIN-less profile: 200", r.status == 200, r.status + " " + r.message);
    r = Call("SwitchProfile", MAIN, Body(KIDS, null));
    Ok("main without the profile's PIN: refused as a wrong PIN", r.status == 400, r.status + " " + r.message);
}

Console.WriteLine();
Console.WriteLine("── Other households are refused, PIN or not ────────────────────");
{
    ResetPinBudgets();
    // 1.1.6: links are gone, so another household is refused the one way, 401 "Unauthorized profile
    // switch attempt." (the apps then read /list to tell "not yours" from "signed out").
    var r = Call("SwitchProfile", MAIN, Body(OTHER, "3333"));
    Ok("main into another household's main account: 401", r.status == 401, r.status + " " + r.message);
    Ok("  not main-account-required, and never other-household any more", r.refusal != "main-account-required" && r.refusal != "other-household", r.refusal);
    r = Call("SwitchProfile", MAIN, Body(OTHERKID, "4444"));
    Ok("main into another household's profile: 401", r.status == 401, r.status + " " + r.message);
    r = Call("VerifyPin", MAIN, Body(OTHER, "3333"));
    Ok("verify-pin into another household: 401", r.status == 401, r.status + " " + r.message);
    r = Call("SwitchProfile", OTHER, Body(MAIN, "1111"));
    Ok("and the other way round: 401", r.status == 401, r.status + " " + r.message);
}

Console.WriteLine();
Console.WriteLine("── Routes that act on the household are main-account only ──────");
{
    // 1.1.19: GET /devices and the devices/* routes are removed with the allowlist.
    // 1.1.19: the links/* routes are removed; tests/cs/homesteadsignout checks they're gone.
    foreach (var (route, body) in new[] {
        ("CreateProfile", new Dictionary<string, object> { ["ProfileName"] = "x" }),
        ("DeleteProfile", new Dictionary<string, object> { ["ProfileId"] = TEEN }),
        ("UpdateProfile", new Dictionary<string, object> { ["ProfileId"] = TEEN, ["ProfileName"] = "t" }),
        ("UpdatePreferences", new Dictionary<string, object>()) })
    {
        var x = Call(route, KIDS, body);
        Ok(route + " from a profile is refused", x.status == 401 || x.status == 403, x.status + " " + x.message);
    }
    // 1.1.19 (owner, 13 Dec): the library-artwork routes are removed; tests/cs/identity checks they're gone.
}

Console.WriteLine();
Console.WriteLine("── /list for a profile token (decision: read-only, own household) ──");
{
    var r = Call("GetProfiles", KIDS);
    Ok("a profile can still read its household's list", r.status == 200, r.status + " " + r.message);
    var ids = ((IEnumerable)r.value ?? Array.Empty<object>()).Cast<object>()
        .Select(o => (Guid)o.GetType().GetProperty("ProfileUserId").GetValue(o)).ToList();
    Ok("it lists the household", ids.Contains(MAIN) && ids.Contains(KIDS) && ids.Contains(TEEN), string.Join(",", ids));
    Ok("and never the linked household", !ids.Contains(OTHER) && !ids.Contains(OTHERKID), string.Join(",", ids));
    var open = ((IEnumerable)r.value).Cast<object>()
        .Where(o => (bool)o.GetType().GetProperty("CanOpen").GetValue(o))
        .Select(o => (Guid)o.GetType().GetProperty("ProfileUserId").GetValue(o)).ToList();
    Ok("only its own tile is openable", open.Count == 1 && open[0] == KIDS, string.Join(",", open));
    var mainOpen = ((IEnumerable)Call("GetProfiles", MAIN).value).Cast<object>()
        .All(o => (bool)o.GetType().GetProperty("CanOpen").GetValue(o));
    Ok("for the main account every tile is openable", mainOpen);
    var m = Call("GetProfiles", MAIN);
    var mids = ((IEnumerable)m.value ?? Array.Empty<object>()).Cast<object>()
        .Select(o => (Guid)o.GetType().GetProperty("ProfileUserId").GetValue(o)).ToList();
    Ok("the main account's list has no linked household either", !mids.Contains(OTHER) && !mids.Contains(OTHERKID));
}

Console.WriteLine();
Console.WriteLine("── CreateProfile end to end: a password failure leaves nothing ──");
{
    var before = mappings.Count;
    var usersBefore = world.Users.Count;
    world.PasswordFails = true;
    world.Created.Clear(); world.Deleted.Clear();
    var r = Call("CreateProfile", MAIN, new Dictionary<string, object> { ["ProfileName"] = "newkid", ["MasterPin"] = "1111", ["AvatarColor"] = "#00A4DC" });
    world.PasswordFails = false;
    Ok("the route answers 500 with a message", r.status == 500 && !string.IsNullOrEmpty(r.message), r.status + " " + r.message);
    Ok("an account was created (under a temporary name) and then deleted",
       world.Created.Count == 1 && world.Created[0].StartsWith("homestead_tmp_") && world.Deleted.Count == 1, string.Join(",", world.Created));
    Ok("no account is left behind", world.Users.Count == usersBefore);
    Ok("no mapping was written", mappings.Count == before);

    world.Created.Clear(); world.Deleted.Clear();
    r = Call("CreateProfile", MAIN, new Dictionary<string, object> { ["ProfileName"] = "newkid", ["MasterPin"] = "1111", ["AvatarColor"] = "#00A4DC" });
    Ok("with the password working, the same request succeeds", r.status == 200, r.status + " " + r.message);
    Ok("and the account carries its real name and a password",
       world.Users.Values.Any(u => u.Username == "Bard_newkid" && !string.IsNullOrEmpty(u.Password)));
    Ok("and one mapping was written", mappings.Count == before + 1);
}

Console.WriteLine();
Console.WriteLine("── The rule itself (EvaluateCallerSwitch) ──────────────────────");
{
    var eval = baseType.GetMethod("EvaluateCallerSwitch", Any);
    var isSub = baseType.GetMethod("IsSubProfileCaller", Any);
    Ok("EvaluateCallerSwitch exists", eval != null);
    Ok("IsSubProfileCaller exists", isSub != null);
    if (eval != null && isSub != null)
    {
        var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(mapType));
        foreach (var x in mappings) list.Add(x);
        // 1.1.6: no link input; another household is Unauthorized (401), not Forbidden.
        string Forbidden(Guid caller, Guid target)
        {
            var rules = eval.Invoke(null, new object[] { list, caller, target });
            return (string)rules.GetType().GetProperty("Forbidden").GetValue(rules);
        }
        bool Unauthorized(Guid caller, Guid target)
        {
            var rules = eval.Invoke(null, new object[] { list, caller, target });
            return (bool)rules.GetType().GetProperty("Unauthorized").GetValue(rules);
        }
        Ok("profile → main: forbidden", Forbidden(KIDS, MAIN) != null);
        Ok("profile → sibling: forbidden", Forbidden(KIDS, TEEN) != null);
        Ok("profile → itself: allowed (its own PIN still applies)", Forbidden(KIDS, KIDS) == null);
        Ok("main → profile: allowed", Forbidden(MAIN, KIDS) == null);
        Ok("main → itself: allowed", Forbidden(MAIN, MAIN) == null);
        Ok("main → another household (one an old link named included): refused (401)", Unauthorized(MAIN, OTHER) && Unauthorized(MAIN, OTHERKID));
        Ok("an account with no row is a main account", !(bool)isSub.Invoke(null, new object[] { list, Guid.NewGuid() }));
        Ok("a main account's own row is a main account", !(bool)isSub.Invoke(null, new object[] { list, MAIN }));
        Ok("a profile row is a sub-profile", (bool)isSub.Invoke(null, new object[] { list, KIDS }));
    }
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
