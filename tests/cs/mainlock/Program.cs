using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Entities.Security;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Devices;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.Users;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging.Abstractions;

// ─────────────────────────────────────────────────────────────────────────────
// Homestead 1.1.11: the web main-account lock (the owner's option a).
//
// When the main account opens a profile from a web session, the server locks that browser's
// main-account token (a record keyed by the token's hash). A locked token may list profiles,
// switch, check a PIN, lock itself, reset the household PIN with the password, and sign out;
// everything else, Jellyfin's routes and Homestead's, is 403 main-session-locked. The household
// PIN on Who's Watching (verify-pin for the main account) unlocks it for ten minutes of use.
// The Starkfin apps' tokens ("Starkfin …") are never locked.
//
// The scaffolding (Call, World, StubPaths) is tests/cs/securityreview's.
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

var root = RepoRoot();
var tfm = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(
    Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)).Name;
var asm = Assembly.LoadFrom(Path.Combine(root, "bin", "Release", tfm, "Jellyfin.Plugin.Homestead.dll"));

var ctrlType = asm.GetType("Jellyfin.Plugin.Homestead.Controllers.ProfilesController", true);
var baseType = asm.GetType("Jellyfin.Plugin.Homestead.Controllers.ProfilesBaseController", true);
var pluginType = asm.GetType("Jellyfin.Plugin.Homestead.Plugin", true);
var cfgType = asm.GetType("Jellyfin.Plugin.Homestead.Configuration.PluginConfiguration", true);
var mapType = asm.GetType("Jellyfin.Plugin.Homestead.Configuration.ProfileMapping", true);
var hasher = asm.GetType("Jellyfin.Plugin.Homestead.Auth.PinHasher", true);
var keys = asm.GetType("Jellyfin.Plugin.Homestead.Configuration.PictureKeys", true);
var offType = asm.GetType("Jellyfin.Plugin.Homestead.Auth.DisabledMainAccounts", true);
var qcType = asm.GetType("Jellyfin.Plugin.Homestead.Controllers.HouseholdQuickConnectController", true);
var rlType = asm.GetType("Jellyfin.Plugin.Homestead.Controllers.RateLimiter", true);
const BindingFlags Any = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

var tempDir = Path.Combine(Path.GetTempPath(), "homestead-mainlock-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(tempDir);
var plugin = Activator.CreateInstance(pluginType, new StubPaths(tempDir), new StubXml());
var config = pluginType.GetProperty("Configuration").GetValue(plugin);
var mappings = (IList)cfgType.GetProperty("Mappings").GetValue(config);

object Map(Guid profile, Guid master, string pin = null, string type = null)
{
    var m = Activator.CreateInstance(mapType);
    mapType.GetProperty("ProfileUserId").SetValue(m, profile);
    mapType.GetProperty("MasterUserId").SetValue(m, master);
    mapType.GetProperty("ProfileName").SetValue(m, "p");
    if (pin != null) mapType.GetProperty("PinHash").SetValue(m, hasher.GetMethod("Hash").Invoke(null, new object[] { pin }));
    if (type != null) mapType.GetProperty("ProfileType").SetValue(m, type);
    mappings.Add(m);
    return m;
}
object RowOf(Guid id) => mappings.Cast<object>().First(m => (Guid)mapType.GetProperty("ProfileUserId").GetValue(m) == id);
object Get(object o, string p) => o.GetType().GetProperty(p).GetValue(o);
void Set(object o, string p, object v) => o.GetType().GetProperty(p).SetValue(o, v);

var world = new World();
var users = World.Create<IUserManager>(world);
var sessions = World.Create<ISessionManager>(world);
var devices = World.Create<IDeviceManager>(world);
var library = World.Create<ILibraryManager>(world);
var network = World.Create<INetworkManager>(world);
var quick = World.Create<MediaBrowser.Controller.QuickConnect.IQuickConnect>(world);
var crypto = new StubCrypto(world);

string Header(string deviceId, string device = "Apple TV", string client = "Starkfin", string token = "t")
    => $"MediaBrowser Client=\"{client}\", Device=\"{device}\", DeviceId=\"{deviceId}\", Version=\"1.0\", Token=\"{token}\"";

(int status, string message, string refusal, object value, HttpContext http) Call(
    string method, Guid caller, object[] args = null, Dictionary<string, object> body = null, Type type = null,
    string authorization = null, string address = "203.0.113.7", Dictionary<string, string> query = null, string token = "t")
{
    var target = type ?? ctrlType;
    var route = target.GetMethod(method);
    if (route == null) return (-404, "no route " + method, null, null, null);

    var ctor = target.GetConstructors().First();
    var cargs = ctor.GetParameters().Select(p =>
        p.ParameterType == typeof(IUserManager) ? users
        : p.ParameterType == typeof(ISessionManager) ? sessions
        : p.ParameterType == typeof(IDeviceManager) ? devices
        : p.ParameterType == typeof(ILibraryManager) ? library
        : p.ParameterType == typeof(INetworkManager) ? network
        : p.ParameterType == typeof(MediaBrowser.Controller.QuickConnect.IQuickConnect) ? quick
        : p.ParameterType == typeof(MediaBrowser.Model.Cryptography.ICryptoProvider) ? crypto
        : p.ParameterType.Name.StartsWith("ILogger") ? Activator.CreateInstance(typeof(NullLogger<>).MakeGenericType(target))
        : (object)null).ToArray();
    var c = (ControllerBase)ctor.Invoke(cargs);
    var claims = caller == Guid.Empty ? Array.Empty<Claim>() : new[] { new Claim("Jellyfin-UserId", caller.ToString()), new Claim("Jellyfin-Token", token) };
    var http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, caller == Guid.Empty ? null : "test")) };
    http.Connection.RemoteIpAddress = System.Net.IPAddress.Parse(address);
    http.Request.Headers["Authorization"] = authorization ?? Header("atv-1");
    http.RequestServices = new Services(crypto);
    c.ControllerContext = new ControllerContext { HttpContext = http };

    var invokeArgs = args ?? route.GetParameters().Select(p =>
    {
        if (p.ParameterType.IsValueType) return Activator.CreateInstance(p.ParameterType);
        if (p.ParameterType == typeof(string)) return query != null && query.TryGetValue(p.Name, out var q) ? q : null;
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
    catch (TargetInvocationException ex) { return (-500, ex.InnerException?.GetType().Name + ": " + ex.InnerException?.Message, null, null, http); }

    if (result is Task task)
    {
        try { task.GetAwaiter().GetResult(); }
        catch (Exception ex) { return (-500, ex.GetType().Name + ": " + ex.Message, null, null, http); }
        result = task.GetType().GetProperty("Result")?.GetValue(task);
    }
    var inner = result?.GetType().GetProperty("Result")?.GetValue(result) ?? result;
    string refusal = http.Response.Headers.TryGetValue("X-Homestead-Refusal", out var h) ? h.ToString() : null;
    return inner switch
    {
        PhysicalFileResult f => (200, f.FileName, refusal, f, http),
        FileStreamResult fs => (200, fs.ContentType, refusal, fs, http),
        ObjectResult o => (o.StatusCode ?? 200, o.Value as string, refusal, o.Value, http),
        StatusCodeResult s => (s.StatusCode, null, refusal, null, http),
        _ => (-1, inner?.GetType().Name, refusal, inner, http),
    };
}

void ResetLimits()
{
    foreach (var f in rlType.GetFields(Any).Where(f => f.FieldType == rlType))
    {
        var limiter = f.GetValue(null);
        var attempts = rlType.GetField("_attempts", Any).GetValue(limiter);
        attempts.GetType().GetMethod("Clear").Invoke(attempts, null);
    }
}

// The household: a main account with a PIN, a Full profile and a Restricted one. Another
// household with a profile restricted to its own TV. An administrator and an account in no
// household.
var MAIN = Guid.NewGuid(); world.Add(MAIN, "Alex");
var FULL = Guid.NewGuid(); world.Add(FULL, "Alex_maya");
var KID = Guid.NewGuid(); world.Add(KID, "Alex_sam");
Map(MAIN, MAIN, pin: "1111");
Map(FULL, MAIN, type: "Full");
Map(KID, MAIN, type: "Restricted");
var OTHER = Guid.NewGuid(); world.Add(OTHER, "Robin");
var OTHERKID = Guid.NewGuid(); world.Add(OTHERKID, "Robin_lee");
Map(OTHER, OTHER, pin: "2222");
Map(OTHERKID, OTHER, pin: "3333");
var ADMIN = Guid.NewGuid(); world.Add(ADMIN, "Admin"); world.Admins.Add(ADMIN);
var LONER = Guid.NewGuid(); world.Add(LONER, "Sam");


var locksType = asm.GetType("Jellyfin.Plugin.Homestead.Auth.MainSessionLocks", false);
var filterType = asm.GetType("Jellyfin.Plugin.Homestead.Auth.MainSessionLockFilter", false);
var pinType = asm.GetType("Jellyfin.Plugin.Homestead.Controllers.HouseholdPinController", true);
var manageType = asm.GetType("Jellyfin.Plugin.Homestead.Controllers.HouseholdManageController", true);
var pinBudget = asm.GetType("Jellyfin.Plugin.Homestead.Controllers.PinBudget", true);
bool Locked(string token, DateTime? at = null)
    => locksType != null && (bool)locksType.GetMethod("IsLocked", Any).Invoke(null, new object[] { token, at ?? DateTime.UtcNow });
void ClearLocks()
{
    locksType?.GetMethod("Clear", Any)?.Invoke(null, null);
    ((IList)cfgType.GetProperty("LockedMainSessions")?.GetValue(config))?.Clear();
}
IList Records() => (IList)cfgType.GetProperty("LockedMainSessions")?.GetValue(config) ?? new List<object>();

// One request through the lock filter, as Jellyfin's MVC pipeline makes it.
(bool ran, int status, string refusal) Through(Type controller, string action, Guid caller, string token, bool anonymous = false)
{
    if (filterType == null) return (true, 0, null);
    var filter = (IAsyncActionFilter)Activator.CreateInstance(filterType, Activator.CreateInstance(typeof(NullLogger<>).MakeGenericType(filterType)));
    var claims = new List<Claim> { new Claim("Jellyfin-UserId", caller.ToString("N")) };
    if (token != null) claims.Add(new Claim("Jellyfin-Token", token));
    var http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")) };
    http.Request.Method = "POST";
    var ad = new ControllerActionDescriptor { ControllerTypeInfo = controller.GetTypeInfo(), ActionName = action, ControllerName = controller.Name, EndpointMetadata = anonymous ? new List<object> { new Microsoft.AspNetCore.Authorization.AllowAnonymousAttribute() } : new List<object>() };
    var actx = new ActionContext(http, new RouteData(), ad);
    var exec = new ActionExecutingContext(actx, new List<IFilterMetadata>(), new Dictionary<string, object>(), null);
    var ran = false;
    filter.OnActionExecutionAsync(exec, () => { ran = true; return Task.FromResult(new ActionExecutedContext(actx, new List<IFilterMetadata>(), null) { Result = new OkResult() }); }).GetAwaiter().GetResult();
    var status = exec.Result is ObjectResult o ? o.StatusCode ?? 200 : exec.Result is StatusCodeResult s ? s.StatusCode : 0;
    return (ran, status, http.Response.Headers.TryGetValue("X-Homestead-Refusal", out var h) ? h.ToString() : null);
}
var JellyfinItems = typeof(Jellyfin.Api.Controllers.ItemsController);
var JellyfinSessions = typeof(Jellyfin.Api.Controllers.SessionController);
void FreshPins() { foreach (var id in new[] { MAIN, FULL, KID }) pinBudget.GetMethod("End", Any).Invoke(null, new object[] { id }); ResetLimits(); }

// ── Locking ───────────────────────────────────────────────────────────────────
Console.WriteLine();
Console.WriteLine("── Opening a profile from the web locks the main account's token ─");
{
    ClearLocks(); FreshPins();
    Ok("there is a lock (MainSessionLocks, MainSessionLockFilter)", locksType != null && filterType != null);
    world.TokenApp = "Jellyfin Web"; world.TokenDevice = "web-1";
    var r = Call("SwitchProfile", MAIN, body: new() { ["ProfileId"] = KID }, authorization: Header("web-1", client: "Jellyfin Web", token: "main-web"), token: "main-web");
    Ok("the main account opens a profile from Jellyfin Web: 200", r.status == 200, r.status + " " + r.message);
    Ok("  and its token is locked", Locked("main-web"));
    Ok("  kept on the server by the token's hash, never the token", Records().Count == 1
        && !System.Text.Json.JsonSerializer.Serialize(Records()[0], Records()[0].GetType()).Contains("main-web"));

    var items = Through(JellyfinItems, "GetItems", MAIN, "main-web");
    Ok("a locked token is refused on Jellyfin's own routes (403 main-session-locked)", !items.ran && items.status == 403 && items.refusal == "main-session-locked", items.status + " " + items.refusal);
    var upd = Through(ctrlType, "UpdateProfile", MAIN, "main-web");
    Ok("  and on Homestead's (Manage Profiles' save)", !upd.ran && upd.status == 403);
    Ok("  and on the household routes", !Through(manageType, "StartManagedSession", MAIN, "main-web").ran && !Through(manageType, "GetHouseholdMenuItems", MAIN, "main-web").ran);
    Ok("it still lists profiles, switches and checks a PIN", Through(ctrlType, "GetProfiles", MAIN, "main-web").ran
        && Through(ctrlType, "SwitchProfile", MAIN, "main-web").ran && Through(ctrlType, "VerifyPin", MAIN, "main-web").ran);
    Ok("  can be locked again, reset the household PIN with the password, and sign out",
        Through(ctrlType, "LockMainSession", MAIN, "main-web").ran && Through(pinType, "ResetHouseholdPin", MAIN, "main-web").ran
        && Through(pinType, "GetHouseholdPinReset", MAIN, "main-web").ran);
    Ok("an anonymous route is never in the way", Through(ctrlType, "GetProfilesJs", MAIN, "main-web", anonymous: true).ran);
    Ok("another token of the same account isn't locked (a phone)", Through(JellyfinItems, "GetItems", MAIN, "main-phone").ran);
    Ok("nor the profile's own token", Through(JellyfinItems, "GetItems", KID, "kid-token").ran);
}

// ── Unlocking ─────────────────────────────────────────────────────────────────
Console.WriteLine();
Console.WriteLine("── The household PIN on Who's Watching unlocks it ──────────────");
{
    FreshPins();
    var wrong = Call("VerifyPin", MAIN, body: new() { ["ProfileId"] = MAIN, ["Pin"] = "0000" }, authorization: Header("web-1", client: "Jellyfin Web", token: "main-web"), token: "main-web");
    Ok("a wrong household PIN: 400, and it stays locked", wrong.status == 400 && Locked("main-web"), wrong.status + "");
    var more = Enumerable.Range(0, 5).Select(_ => Call("VerifyPin", MAIN, body: new() { ["ProfileId"] = MAIN, ["Pin"] = "0000" }, authorization: Header("web-1", client: "Jellyfin Web", token: "main-web"), token: "main-web").status).ToList();
    Ok("  with the PIN limits applied (429 after five)", more.Contains(429) && Locked("main-web"), string.Join(",", more));
    FreshPins();
    var kidPin = Call("VerifyPin", MAIN, body: new() { ["ProfileId"] = FULL, ["Pin"] = "2468" }, authorization: Header("web-1", client: "Jellyfin Web", token: "main-web"), token: "main-web");
    Ok("a profile's own PIN doesn't unlock it", Locked("main-web"), kidPin.status + "");
    var right = Call("VerifyPin", MAIN, body: new() { ["ProfileId"] = MAIN, ["Pin"] = "1111" }, authorization: Header("web-1", client: "Jellyfin Web", token: "main-web"), token: "main-web");
    Ok("the right household PIN: 200, and it's unlocked", right.status == 200 && !Locked("main-web"), right.status + " " + right.message);
    Ok("  so Manage Profiles' save goes through", Through(ctrlType, "UpdateProfile", MAIN, "main-web").ran);
    Ok("  for ten minutes of use: an hour later, unused, it's locked again", Locked("main-web", DateTime.UtcNow.AddMinutes(11)));
    var relock = Call("LockMainSession", MAIN, body: null, authorization: Header("web-1", client: "Jellyfin Web", token: "main-web"), token: "main-web");
    Ok("going back to a profile session locks it again (POST lock: 204)", relock.status == 204 && Locked("main-web"), relock.status + "");
}

// ── Starkfin apps ─────────────────────────────────────────────────────────────
Console.WriteLine();
Console.WriteLine("── The Starkfin apps are never locked ──────────────────────────");
{
    ClearLocks(); FreshPins();
    // 1.1.14: the app each token was made for, recorded when it was made (sign-in).
    foreach (var (tok, app) in new[] { ("main-tv", "Starkfin tvOS"), ("main-tizen", "Starkfin Tizen"), ("main-ios", "Starkfin iOS"), ("main-android", "Jellyfin Android") })
        locksType?.GetMethod("RecordClient", Any)?.Invoke(null, new object[] { config, tok, app, DateTime.UtcNow });
    world.TokenApp = "Starkfin tvOS"; world.TokenDevice = "atv-1";
    var r = Call("SwitchProfile", MAIN, body: new() { ["ProfileId"] = KID }, authorization: Header("atv-1", client: "Starkfin tvOS", token: "main-tv"), token: "main-tv");
    Ok("the main account opens a profile from Starkfin tvOS: not locked", r.status == 200 && !Locked("main-tv") && Records().Count == 0, r.status + "");
    world.TokenApp = null; world.TokenDevice = null;
    var p = Call("SwitchProfile", MAIN, body: new() { ["ProfileId"] = KID }, authorization: Header("tizen-1", client: "Starkfin Tizen", token: "main-tizen"), token: "main-tizen");
    Ok("  nor litefin's (Starkfin Tizen)", p.status == 200 && !Locked("main-tizen"));
    var lk = Call("LockMainSession", MAIN, body: null, authorization: Header("atv-1", client: "Starkfin iOS", token: "main-ios"), token: "main-ios");
    Ok("  and POST lock from a Starkfin app does nothing", !Locked("main-ios"), lk.status + "");
    var j = Call("SwitchProfile", MAIN, body: new() { ["ProfileId"] = KID }, authorization: Header("android-1", client: "Jellyfin Android", token: "main-android"), token: "main-android");
    Ok("Jellyfin's Android app (jellyfin-web inside) is web: locked", j.status == 200 && Locked("main-android"));
}

// ── Clean-up ──────────────────────────────────────────────────────────────────
Console.WriteLine();
Console.WriteLine("── The record goes when the session does ───────────────────────");
{
    ClearLocks(); FreshPins();
    world.TokenApp = "Jellyfin Web"; world.TokenDevice = "web-1";
    Call("SwitchProfile", MAIN, body: new() { ["ProfileId"] = KID }, authorization: Header("web-1", client: "Jellyfin Web", token: "main-web"), token: "main-web");
    var signOut = Through(JellyfinSessions, "ReportSessionEnded", MAIN, "main-web");
    Ok("signing out with the locked token goes through, and its record goes", signOut.ran && !Locked("main-web") && Records().Count == 0);

    Call("SwitchProfile", MAIN, body: new() { ["ProfileId"] = KID }, authorization: Header("web-1", client: "Jellyfin Web", token: "main-web"), token: "main-web");
    var back = Call("SwitchProfile", MAIN, body: new() { ["ProfileId"] = MAIN, ["Pin"] = "1111" }, authorization: Header("web-1", client: "Jellyfin Web", token: "main-web"), token: "main-web");
    Ok("back to the main account with its PIN: a new session, and the old token's record goes (its session there is ended)", back.status == 200 && Records().Count == 0, back.status + " " + back.message);

    Call("SwitchProfile", MAIN, body: new() { ["ProfileId"] = KID }, authorization: Header("web-1", client: "Jellyfin Web", token: "main-web"), token: "main-web");
    world.Live.Clear();
    var sweep = locksType?.GetMethod("Sweep", Any);
    var gone = sweep == null ? -1 : (int)sweep.Invoke(null, new object[] { config, devices });
    Ok("the sweeper drops a record whose token Jellyfin no longer has", gone == 1 && Records().Count == 0, gone.ToString());
    Call("SwitchProfile", MAIN, body: new() { ["ProfileId"] = KID }, authorization: Header("web-1", client: "Jellyfin Web", token: "main-web"), token: "main-web");
    world.Live.Add((MAIN, "web-1"));
    gone = sweep == null ? -1 : (int)sweep.Invoke(null, new object[] { config, devices });
    Ok("  and keeps one whose token is still there", gone == 0 && Records().Count == 1);

    // Change Kids' settings from a profile session: Done goes back to the main account's session (no PIN).
    world.Live.Clear(); ClearLocks(); FreshPins();
    Call("SwitchProfile", MAIN, body: new() { ["ProfileId"] = KID }, authorization: Header("web-1", client: "Jellyfin Web", token: "main-web"), token: "main-web");
    Call("VerifyPin", MAIN, body: new() { ["ProfileId"] = MAIN, ["Pin"] = "1111" }, authorization: Header("web-1", client: "Jellyfin Web", token: "main-web"), token: "main-web");
    var started = Call("StartManagedSession", MAIN, type: manageType, body: new() { ["ProfileId"] = KID, ["HouseholdPin"] = "1111" }, authorization: Header("web-1", client: "Jellyfin Web", token: "main-web"), token: "main-web");
    var managedToken = started.value == null ? null : (string)(started.value.GetType().GetProperty("AccessToken")?.GetValue(started.value));
    Ok("Change Kids' settings opens from an unlocked main session", started.status == 200 && managedToken != null, started.status + " " + started.message);
    var ended = Call("EndManagedSession", KID, type: manageType, authorization: Header("web-1", client: "Jellyfin Web", token: managedToken), token: managedToken);
    Ok("  and Done unlocks the session that opened it without a PIN, as the owner decided", ended.status == 204 && !Locked("main-web"), ended.status + "");
    Ok("  1.1.15: for the same 10 minutes a PIN gives, keeping the lock: the server locks it again by itself", Records().Count == 1 && Locked("main-web", DateTime.UtcNow.AddMinutes(11)),
        Records().Count + " " + Locked("main-web", DateTime.UtcNow.AddMinutes(11)));
    Call("SwitchProfile", MAIN, body: new() { ["ProfileId"] = KID }, authorization: Header("web-1", client: "Jellyfin Web", token: "main-web"), token: "main-web");

    // A restart: the memory is gone, the record isn't.
    locksType?.GetMethod("Clear", Any)?.Invoke(null, null);
    locksType?.GetMethod("Load", Any)?.Invoke(null, new object[] { config });
    Ok("after a restart the token is still locked (the record is in the configuration)", Locked("main-web"));
    Ok("  and the sweeper is registered", File.ReadAllText(Path.Combine(root, "Configuration", "PluginServiceRegistrator.cs")).Contains("MainSessionLockSweeper")
        && File.ReadAllText(Path.Combine(root, "Configuration", "PluginServiceRegistrator.cs")).Contains("Filters.Add<MainSessionLockFilter>()"));
    ClearLocks(); world.TokenApp = null; world.TokenDevice = null; FreshPins();
}

// ── 1.1.14: the code review of 1.1.13 ────────────────────────────────────────
Console.WriteLine();
Console.WriteLine("── 1.1.14: the app is the one the token was made for ───────────");
string Recorded(string token) => locksType?.GetMethod("RecordedClient", Any)?.Invoke(null, new object[] { token }) as string;
IList Clients() => (IList)cfgType.GetProperty("MainSessionClients")?.GetValue(config) ?? new List<object>();
{
    ClearLocks(); FreshPins(); Clients().Clear();
    world.TokenApp = null; world.TokenDevice = null;
    // Made in Jellyfin Web (sign-in), then a request claiming to be a Starkfin app.
    var record = locksType?.GetMethod("RecordClient", Any);
    record?.Invoke(null, new object[] { config, "web-made", "Jellyfin Web", DateTime.UtcNow });
    world.Tokens["web-made"] = ("web-9", "Starkfin tvOS");   // Jellyfin's device row, rewritten by a spoofed header
    var spoof = Call("SwitchProfile", MAIN, body: new() { ["ProfileId"] = KID }, authorization: Header("web-9", client: "Starkfin tvOS", token: "web-made"), token: "web-made");
    Ok("a token made in Jellyfin Web stays web: a later request (and the device row) saying Starkfin is ignored, it's locked",
        spoof.status == 200 && Locked("web-made"), spoof.status + " " + Recorded("web-made"));
    record?.Invoke(null, new object[] { config, "web-made", "Starkfin tvOS", DateTime.UtcNow });
    Ok("  and the record is written once: it can't be rewritten later", Recorded("web-made") == "Jellyfin Web");
    record?.Invoke(null, new object[] { config, "tv-made", "Starkfin tvOS", DateTime.UtcNow });
    world.Tokens["tv-made"] = ("atv-9", "Jellyfin Web");
    var tv = Call("SwitchProfile", MAIN, body: new() { ["ProfileId"] = KID }, authorization: Header("atv-9", client: "Jellyfin Web", token: "tv-made"), token: "tv-made");
    Ok("a token made in a Starkfin app is never locked, whatever later requests say", tv.status == 200 && !Locked("tv-made"));
    world.Tokens["unknown-made"] = ("x-9", "Starkfin tvOS");
    var unk = Call("SwitchProfile", MAIN, body: new() { ["ProfileId"] = KID }, authorization: Header("x-9", client: "Starkfin tvOS", token: "unknown-made"), token: "unknown-made");
    Ok("a token with no record of its app counts as web (locked)", unk.status == 200 && Locked("unknown-made"));
    var lk = Call("LockMainSession", MAIN, body: null, authorization: Header("atv-9", client: "Jellyfin Web", token: "tv-made"), token: "tv-made");
    Ok("  POST lock reads the record too (a Starkfin-made token: nothing)", !Locked("tv-made"));

    // Where tokens are made: a sign-in, and /switch to the main account.
    var guardType = asm.GetType("Jellyfin.Plugin.Homestead.Auth.HouseholdSignInGuard", true);
    var guard = (IAsyncActionFilter)guardType.GetConstructors().First().Invoke(guardType.GetConstructors().First().GetParameters().Select(pp =>
        pp.ParameterType == typeof(IUserManager) ? users : pp.ParameterType == typeof(ISessionManager) ? sessions
        : pp.ParameterType.Name.StartsWith("ILogger") ? Activator.CreateInstance(typeof(NullLogger<>).MakeGenericType(guardType))
        : pp.ParameterType == typeof(MediaBrowser.Common.Configuration.IApplicationPaths) ? new StubPaths(tempDir) : null).ToArray());
    var http = new DefaultHttpContext();
    http.Request.Headers["Authorization"] = "MediaBrowser Client=\"Jellyfin Web\", Device=\"Chrome\", DeviceId=\"web-10\", Version=\"12.4\"";
    var ad = new ControllerActionDescriptor { ControllerTypeInfo = typeof(Jellyfin.Api.Controllers.UserController).GetTypeInfo(), ActionName = "AuthenticateUserByName", ControllerName = "UserController" };
    var actx = new ActionContext(http, new RouteData(), ad);
    var exec = new ActionExecutingContext(actx, new List<IFilterMetadata>(), new Dictionary<string, object>(), null);
    var auth = new MediaBrowser.Controller.Authentication.AuthenticationResult
    {
        AccessToken = "signed-in-web",
        User = new UserDto { Id = MAIN, Name = "Alex" },
        SessionInfo = new MediaBrowser.Model.Dto.SessionInfoDto { Client = "Jellyfin Web" },
    };
    guard.OnActionExecutionAsync(exec, () => Task.FromResult(new ActionExecutedContext(actx, new List<IFilterMetadata>(), null) { Result = new ObjectResult(auth) })).GetAwaiter().GetResult();
    Ok("a sign-in records the app the token was made for (Jellyfin Web)", Recorded("signed-in-web") == "Jellyfin Web", Recorded("signed-in-web"));
    Ok("  kept by the token's hash, never the token", Clients().Count > 0 && !System.Text.Json.JsonSerializer.Serialize(Clients()[0], Clients()[0].GetType()).Contains("signed-in-web"));
    var made = Call("SwitchProfile", MAIN, body: new() { ["ProfileId"] = MAIN, ["Pin"] = "1111" }, authorization: Header("web-11", client: "Jellyfin Web", token: "web-made"), token: "web-made");
    var newToken = made.value == null ? null : (string)made.value.GetType().GetProperty("ActiveProfileToken")?.GetValue(made.value);
    Ok("/switch to the main account records the new token's app too", made.status == 200 && newToken != null && Recorded(newToken) == "Jellyfin Web", made.status + " " + newToken);

    // Tokens made before 1.1.14: recorded once at start-up from Jellyfin's device rows.
    Clients().Clear();
    world.Tokens.Clear();
    world.Tokens["old-tv"] = ("atv-old", "Starkfin tvOS");
    world.Tokens["old-web"] = ("web-old", "Jellyfin Web");
    var seed = locksType?.GetMethod("SeedClients", Any);
    var seeded = seed == null ? -1 : (int)seed.Invoke(null, new object[] { config, devices });
    Ok("at start-up, every existing token's app is recorded once (tokens from before 1.1.14)", seeded == 2 && Recorded("old-tv") == "Starkfin tvOS" && Recorded("old-web") == "Jellyfin Web", seeded.ToString());
    world.Tokens["old-tv"] = ("atv-old", "Jellyfin Web");
    seeded = seed == null ? -1 : (int)seed.Invoke(null, new object[] { config, devices });
    Ok("  and never again for those (a device row rewritten later changes nothing)", seeded == 0 && Recorded("old-tv") == "Starkfin tvOS");
    world.Tokens.Remove("old-web");
    var swept = locksType?.GetMethod("SweepClients", Any);
    var gone = swept == null ? -1 : (int)swept.Invoke(null, new object[] { config, devices });
    Ok("  a record whose token Jellyfin no longer has goes", gone == 1 && Recorded("old-web") == null, gone.ToString());
}

Console.WriteLine();
Console.WriteLine("── 1.1.14: the unlocked window, and what it never allows ───────");
{
    ClearLocks(); FreshPins(); world.Tokens.Clear();
    world.TokenApp = "Jellyfin Web"; world.TokenDevice = "web-1";
    Call("SwitchProfile", MAIN, body: new() { ["ProfileId"] = KID }, authorization: Header("web-1", client: "Jellyfin Web", token: "main-web"), token: "main-web");
    locksType?.GetMethod("Unlock", Any)?.Invoke(null, new object[] { "main-web", DateTime.UtcNow.AddMinutes(-9) });
    var used = Through(JellyfinItems, "GetItems", MAIN, "main-web");
    Ok("unlocked 9 minutes ago: still unlocked", used.ran);
    Ok("  but the window is 10 minutes from the PIN, not from the last use: a minute later it's locked", Locked("main-web", DateTime.UtcNow.AddMinutes(2)));
    locksType?.GetMethod("Unlock", Any)?.Invoke(null, new object[] { "main-web", DateTime.UtcNow });
    var qc = Through(typeof(Jellyfin.Api.Controllers.QuickConnectController), "AuthorizeQuickConnect", MAIN, "main-web");
    var key = Through(typeof(Jellyfin.Api.Controllers.ApiKeyController), "CreateKey", MAIN, "main-web");
    var hqc = Through(asm.GetType("Jellyfin.Plugin.Homestead.Controllers.HouseholdQuickConnectController", true), "AuthorizeQuickConnect", MAIN, "main-web");
    Ok("while unlocked, routes that make new sessions stay refused (Quick Connect, API keys, Homestead's Quick Connect)",
        !qc.ran && !key.ran && !hqc.ran && qc.refusal == "main-session-locked", qc.status + " " + key.status + " " + hqc.status);
    Ok("  everything else is allowed while unlocked", Through(JellyfinItems, "GetItems", MAIN, "main-web").ran && Through(ctrlType, "UpdateProfile", MAIN, "main-web").ran);
    Ok("  and a token with no lock record may use them (the main account in use)", Through(typeof(Jellyfin.Api.Controllers.QuickConnectController), "AuthorizeQuickConnect", MAIN, "free-token").ran);
}

Console.WriteLine();
Console.WriteLine("── 1.1.14: the lock records are the server's ───────────────────");
{
    ClearLocks(); FreshPins();
    Call("SwitchProfile", MAIN, body: new() { ["ProfileId"] = KID }, authorization: Header("web-1", client: "Jellyfin Web", token: "main-web"), token: "main-web");
    locksType?.GetMethod("RecordClient", Any)?.Invoke(null, new object[] { config, "kept-client", "Jellyfin Web", DateTime.UtcNow });
    var incoming = Activator.CreateInstance(cfgType);
    var inRows = (IList)cfgType.GetProperty("Mappings").GetValue(incoming);
    foreach (var m in mappings) inRows.Add(m);
    pluginType.GetMethod("UpdateConfiguration").Invoke(plugin, new object[] { incoming });
    Ok("a save from the settings page (its copy has no lock records) keeps the live records", Records().Count == 1 && Locked("main-web") && Recorded("kept-client") == "Jellyfin Web",
        Records().Count + " " + Recorded("kept-client"));
    config = pluginType.GetProperty("Configuration").GetValue(plugin);
}

Console.WriteLine();
Console.WriteLine("── 1.1.14: back to the main account cleans up only its own device ─");
{
    ClearLocks(); FreshPins(); world.Tokens.Clear(); world.TokenApp = null; world.TokenDevice = null;
    locksType?.GetMethod("RecordClient", Any)?.Invoke(null, new object[] { config, "tok-a", "Jellyfin Web", DateTime.UtcNow });
    locksType?.GetMethod("RecordClient", Any)?.Invoke(null, new object[] { config, "tok-b", "Jellyfin Web", DateTime.UtcNow });
    world.Tokens["tok-a"] = ("dev-a", "Jellyfin Web");
    world.Tokens["tok-b"] = ("dev-b", "Jellyfin Web");
    Call("SwitchProfile", MAIN, body: new() { ["ProfileId"] = KID }, authorization: Header("dev-a", client: "Jellyfin Web", token: "tok-a"), token: "tok-a");
    Call("SwitchProfile", MAIN, body: new() { ["ProfileId"] = KID }, authorization: Header("dev-b", client: "Jellyfin Web", token: "tok-b"), token: "tok-b");
    var back = Call("SwitchProfile", MAIN, body: new() { ["ProfileId"] = MAIN, ["Pin"] = "1111" }, authorization: Header("dev-b", client: "Jellyfin Web", token: "tok-a"), token: "tok-a");
    Ok("a switch back to the main account naming another device in its header leaves that device's lock alone", back.status == 200 && !Locked("tok-a") && Locked("tok-b"), back.status + " " + Locked("tok-b"));
    ClearLocks(); world.Tokens.Clear(); FreshPins();
}

// ── 1.1.16: an exact list of the Starkfin apps ───────────────────────────────
Console.WriteLine();
Console.WriteLine("── 1.1.16: only the Starkfin apps by name are never locked ─────");
{
    ClearLocks(); FreshPins(); world.Tokens.Clear(); world.TokenApp = null; world.TokenDevice = null; Clients().Clear();
    var rec = locksType?.GetMethod("RecordClient", Any);
    bool LocksFor(string app, int n)
    {
        var tok = "c116-" + n;
        rec?.Invoke(null, new object[] { config, tok, app, DateTime.UtcNow });
        Call("SwitchProfile", MAIN, body: new() { ["ProfileId"] = KID }, authorization: Header("d116-" + n, client: app, token: tok), token: tok);
        return Locked(tok);
    }
    var apps = new[] { "Starkfin tvOS", "Starkfin iOS", "Starkfin iPadOS", "Starkfin Tizen", "Starkfin webOS", "Starkfin Android TV", "Starkfin Android", "starkfin TVOS" };
    var n0 = 0;
    var notLocked = apps.Where(a => !LocksFor(a, n0++)).ToList();
    Ok("each Starkfin app is never locked (exact names, any case)", notLocked.Count == apps.Length, string.Join(", ", apps.Except(notLocked)));
    var web = new[] { "Starkfin Web", "Starkfin Desktop", "Starkfin Spoof", "Jellyfin Web", "Starkfin", "Starkfin tvOS ", "Starkfin tvOS2" };
    var locked = web.Where(a => LocksFor(a, n0++)).ToList();
    Ok("  anything else is web and locked: Starkfin Web, Starkfin Desktop, Starkfin Spoof, Jellyfin Web, and near misses",
        locked.Count == web.Length, string.Join(", ", web.Except(locked)));
    // Records seeded at start-up from device rows hold the app name as Jellyfin had it.
    ClearLocks(); Clients().Clear();
    world.Tokens["seed-tv"] = ("seed-atv", "Starkfin tvOS");
    world.Tokens["seed-web"] = ("seed-litefin", "Starkfin Web");
    locksType?.GetMethod("SeedClients", Any)?.Invoke(null, new object[] { config, devices });
    Call("SwitchProfile", MAIN, body: new() { ["ProfileId"] = KID }, authorization: Header("seed-atv", client: "Starkfin tvOS", token: "seed-tv"), token: "seed-tv");
    Call("SwitchProfile", MAIN, body: new() { ["ProfileId"] = KID }, authorization: Header("seed-litefin", client: "Starkfin Web", token: "seed-web"), token: "seed-web");
    Ok("seeded records go through the same list: a seeded Starkfin tvOS isn't locked, a seeded Starkfin Web is", !Locked("seed-tv") && Locked("seed-web"));
    ClearLocks(); world.Tokens.Clear(); Clients().Clear(); FreshPins();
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
    public HashSet<Guid> Admins = new();
    public HashSet<Guid> Disabled = new();
    public List<Guid> Revoked = new();
    public List<(Guid User, string Code)> Approved = new();
    public string TokenDevice;
    public int Authenticated;
    public string TokenApp;
    public HashSet<(Guid, string)> Live = new();
    public int Minted;
    public Dictionary<string, (string Device, string App)> Tokens = new();
    public int Verified;
    public HashSet<string> Local = new();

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
            case "GetUserDto":
                var user = (User)args[0];
                return new UserDto
                {
                    Id = user.Id,
                    Name = user.Username,
                    Policy = new UserPolicy
                    {
                        AuthenticationProviderId = user.AuthenticationProviderId,
                        PasswordResetProviderId = "x",
                        IsAdministrator = W.Admins.Contains(user.Id),
                        IsDisabled = W.Disabled.Contains(user.Id),
                    },
                    Configuration = new UserConfiguration(),
                };
            case "RevokeUserTokens":
                W.Revoked.Add((Guid)args[0]);
                return Task.CompletedTask;
            case "GetDevices":
            {
                var q = (Jellyfin.Data.Queries.DeviceQuery)args[0];
                var rows = new List<Device>();
                if (!string.IsNullOrEmpty(q.AccessToken) && W.Tokens.TryGetValue(q.AccessToken, out var td))
                    rows.Add(new Device(Guid.NewGuid(), td.App, "1", "dev", td.Device) { AccessToken = q.AccessToken });
                else if (!string.IsNullOrEmpty(q.AccessToken) && W.TokenDevice != null)
                    rows.Add(new Device(Guid.NewGuid(), W.TokenApp ?? "app", "1", "dev", W.TokenDevice));
                if (string.IsNullOrEmpty(q.AccessToken) && q.UserId == null && string.IsNullOrEmpty(q.DeviceId))
                    foreach (var kv in W.Tokens) rows.Add(new Device(Guid.NewGuid(), kv.Value.App, "1", "dev", kv.Value.Device) { AccessToken = kv.Key });
                if (string.IsNullOrEmpty(q.AccessToken) && q.UserId is Guid qu && !string.IsNullOrEmpty(q.DeviceId) && W.Live.Contains((qu, q.DeviceId)))
                    rows.Add(new Device(qu, W.TokenApp ?? "app", "1", "dev", q.DeviceId));
                return new QueryResult<Device>(rows);
            }
            case "GetVirtualFolders":
                return new List<MediaBrowser.Model.Entities.VirtualFolderInfo>();
        }

        if (m.Name == "AuthorizeRequest")
        {
            W.Approved.Add(((Guid)args[0], (string)args[1]));
            return Task.FromResult(true);
        }
        if (m.Name == "IsInLocalNetwork") return args[0] != null && W.Local.Contains(args[0].ToString());
        if (m.Name == "AuthenticateDirect")
        {
            W.Minted++;
            var req = (MediaBrowser.Controller.Session.AuthenticationRequest)args[0];
            return Task.FromResult(new MediaBrowser.Controller.Authentication.AuthenticationResult { AccessToken = "minted-" + W.Minted + "-" + req.DeviceId });
        }
        if (m.Name == "AuthenticateUser")
        {
            W.Authenticated++;
            return Task.FromResult<User>(null);
        }
        if (m.Name == "Verify")
        {
            W.Verified++;
            return (string)args[1] == "right";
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

// Jellyfin's ICryptoProvider takes the password as a span, which a DispatchProxy can't carry.
sealed class StubCrypto : MediaBrowser.Model.Cryptography.ICryptoProvider
{
    private readonly World _w;
    public StubCrypto(World w) { _w = w; }
    public string DefaultHashMethod => "PBKDF2-SHA512";
    public MediaBrowser.Model.Cryptography.PasswordHash CreatePasswordHash(ReadOnlySpan<char> password) => throw new NotSupportedException();
    public bool Verify(MediaBrowser.Model.Cryptography.PasswordHash hash, ReadOnlySpan<char> password) { _w.Verified++; return password.SequenceEqual("right"); }
    public byte[] GenerateSalt() => new byte[16];
    public byte[] GenerateSalt(int length) => new byte[length];
}

sealed class Services : IServiceProvider
{
    private readonly object _crypto;
    public Services(object crypto) { _crypto = crypto; }
    public object GetService(Type t) => t == typeof(MediaBrowser.Model.Cryptography.ICryptoProvider) ? _crypto : null;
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

namespace Jellyfin.Api.Controllers
{
    public class ItemsController { public void GetItems() { } }
    public class SessionController { public void ReportSessionEnded() { } }
    public class QuickConnectController { public void AuthorizeQuickConnect() { } }
    public class ApiKeyController { public void CreateKey() { } }
    public class UserController { public void AuthenticateUserByName() { } }
}
