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
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging.Abstractions;

// ─────────────────────────────────────────────────────────────────────────────
// Homestead 1.1.0: one section per security finding.
//
//   M1  a turned-off main account turns its profiles off (sign-out, filter, Quick Connect)
//   M2  devices: only household members recorded, names cut, 200 per household, /list limit
//   M3  picture addresses carry a secret key; a wrong one is a 404 (library-art removed in 1.1.19)
//   L1  Jellyfin's default authorization policy, with only the public routes anonymous
//   L2  /verify-pin checks who is asking before the device rule
//   L3  a DeviceId header alone never adds a household to a device; merges stay in one household
//   L4  the emergency disable: per IPv6 /64, and a limit for the whole server
//   L5  uploads: exact type and the file's own signature; nosniff on the image routes
//   L6  an imported avatar library takes only ids admin/avatars makes
//
// H1 is in tests/cs/signinguard and tests/cs/profilecreate, M4 in tests/cs/providermigration.
// The scaffolding (Call, World, StubPaths) is tests/cs/quickconnect's.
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

var tempDir = Path.Combine(Path.GetTempPath(), "homestead-securityreview-" + Guid.NewGuid().ToString("N"));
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

string Header(string deviceId, string device = "Apple TV", string client = "Starkfin", string token = "t")
    => $"MediaBrowser Client=\"{client}\", Device=\"{device}\", DeviceId=\"{deviceId}\", Version=\"1.0\", Token=\"{token}\"";

(int status, string message, string refusal, object value, HttpContext http) Call(
    string method, Guid caller, object[] args = null, Dictionary<string, object> body = null, Type type = null,
    string authorization = null, string address = "203.0.113.7", Dictionary<string, string> query = null)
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
        : p.ParameterType.Name.StartsWith("ILogger") ? Activator.CreateInstance(typeof(NullLogger<>).MakeGenericType(target))
        : (object)null).ToArray();
    var c = (ControllerBase)ctor.Invoke(cargs);
    var claims = caller == Guid.Empty ? Array.Empty<Claim>() : new[] { new Claim("Jellyfin-UserId", caller.ToString()), new Claim("Jellyfin-Token", "t") };
    var http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, caller == Guid.Empty ? null : "test")) };
    http.Connection.RemoteIpAddress = System.Net.IPAddress.Parse(address);
    http.Request.Headers["Authorization"] = authorization ?? Header("atv-1");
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

// 1.1.22: a confirmed import sends back the plan its dry run showed.
(int status, string message, string refusal, object value, HttpContext http) ImportApplyAs(Guid admin, System.Text.Json.JsonElement body)
{
    var dry = Call("ImportConfiguration", admin, args: new object[] { body, true, false, null });
    var hash = dry.value?.GetType().GetProperty("planHash")?.GetValue(dry.value) as string;
    return Call("ImportConfiguration", admin, args: new object[] { body, false, true, hash });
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

// ── M1 ────────────────────────────────────────────────────────────────────────
Console.WriteLine();
Console.WriteLine("── M1: a turned-off main account turns its profiles off ─────────");
{
    var list = (IReadOnlyList<Jellyfin.Plugin.Homestead.Configuration.ProfileMapping>)mappings;
    var isOff = offType.GetMethod("IsOff", Any);
    var load = offType.GetMethod("Load", Any);
    var changed = offType.GetMethod("OnAccountChangedAsync", Any);
    var clear = offType.GetMethod("Clear", Any);
    bool Off(Guid id) => (bool)isOff.Invoke(null, new object[] { id });
    List<Guid> Changed(Guid id) => ((Task<List<Guid>>)changed.Invoke(null, new object[] { users, sessions, devices, list, world.Users[id], NullLogger.Instance })).GetAwaiter().GetResult();

    clear.Invoke(null, null);
    world.Disabled.Add(MAIN);
    load.Invoke(null, new object[] { users, list });
    Ok("at start-up, a main account already turned off is known", Off(MAIN));
    Ok("and another household's main account is not", !Off(OTHER));
    world.Disabled.Clear();
    clear.Invoke(null, null);

    world.Revoked.Clear();
    world.Disabled.Add(MAIN);
    var signedOut = Changed(MAIN);
    Ok("turning the main account off signs out each of its profiles everywhere",
       signedOut.Count == 2 && signedOut.Contains(FULL) && signedOut.Contains(KID)
       && world.Revoked.Contains(FULL) && world.Revoked.Contains(KID), string.Join(",", world.Revoked));
    Ok("never the main account itself (Jellyfin does that) or another household", !world.Revoked.Contains(MAIN) && !world.Revoked.Contains(OTHERKID));
    world.Revoked.Clear();
    Ok("a second update while it stays off signs nobody out again", Changed(MAIN).Count == 0 && world.Revoked.Count == 0);
    world.Disabled.Remove(MAIN);
    Changed(MAIN);
    Ok("turned back on, it is on again", !Off(MAIN));
    world.Disabled.Add(LONER);
    Ok("an account with no profiles changes nothing", Changed(LONER).Count == 0 && !Off(LONER));
    world.Disabled.Remove(LONER);

    // The filter, on every route.
    world.Disabled.Add(MAIN);
    Changed(MAIN);
    var filterType = asm.GetType("Jellyfin.Plugin.Homestead.Auth.DisabledMainAccountFilter", true);
    (bool ran, int status, string refusal) Filter(Guid who)
    {
        var filter = (IAsyncActionFilter)Activator.CreateInstance(filterType, Activator.CreateInstance(typeof(NullLogger<>).MakeGenericType(filterType)));
        var http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("Jellyfin-UserId", who.ToString("N")) }, "test")) };
        var actx = new ActionContext(http, new RouteData(), new ActionDescriptor());
        var exec = new ActionExecutingContext(actx, new List<IFilterMetadata>(), new Dictionary<string, object>(), null);
        var ran = false;
        filter.OnActionExecutionAsync(exec, () => { ran = true; return Task.FromResult(new ActionExecutedContext(actx, new List<IFilterMetadata>(), null)); }).GetAwaiter().GetResult();
        var status = exec.Result is ObjectResult o ? o.StatusCode ?? 200 : 0;
        return (ran, status, http.Response.Headers.TryGetValue("X-Homestead-Refusal", out var h) ? h.ToString() : null);
    }
    var f1 = Filter(FULL);
    Ok("any request with a profile's token is refused: 403 main-account-disabled, the route never runs",
       !f1.ran && f1.status == 403 && f1.refusal == "main-account-disabled", f1.status + " " + f1.refusal);
    Ok("the Restricted profile too", !Filter(KID).ran);
    Ok("the main account's own token is Jellyfin's to refuse (the filter lets it through)", Filter(MAIN).ran);
    Ok("another household is untouched", Filter(OTHERKID).ran && Filter(OTHER).ran);

    ResetLimits();
    var qc = Call("AuthorizeQuickConnect", FULL, type: qcType, body: new() { ["Code"] = "123456", ["HouseholdPin"] = "1111" });
    Ok("quickconnect/authorize from a Full profile: 403 main-account-disabled, nothing approved",
       qc.status == 403 && qc.refusal == "main-account-disabled" && world.Approved.Count == 0, qc.status + " " + qc.refusal);
    var guard = asm.GetType("Jellyfin.Plugin.Homestead.Auth.HouseholdSignInGuard", true);
    var allowances = asm.GetType("Jellyfin.Plugin.Homestead.Auth.QuickConnectAllowances", true);
    allowances.GetMethod("Grant", Any).Invoke(null, new object[] { FULL, DateTime.UtcNow });
    var allowed = (bool)guard.GetMethod("QuickConnectSignInAllowed", Any).Invoke(null, new object[]
    {
        new MediaBrowser.Controller.Authentication.AuthenticationResult { User = new UserDto { Id = FULL }, SessionInfo = new SessionInfoDto { DeviceId = "phone-1" } },
        list,
    });
    Ok("a Quick Connect sign-in for the profile is refused, even with an approval left", !allowed);

    world.Disabled.Remove(MAIN);
    Changed(MAIN);
    Ok("once it is back on, profiles pass the filter again", Filter(FULL).ran);
    allowances.GetMethod("Clear", Any).Invoke(null, null);

    var reg = File.ReadAllText(Path.Combine(root, "Configuration", "PluginServiceRegistrator.cs"));
    Ok("the watcher and the filter are registered",
       reg.Contains("AddHostedService<DisabledMainAccountWatcher>()") && reg.Contains("Filters.Add<DisabledMainAccountFilter>()"));
}

// ── M2 ────────────────────────────────────────────────────────────────────────
Console.WriteLine();
Console.WriteLine("── M2: devices (1.1.19: no device list is kept) ──────");
{
    Ok("no device list to grow", cfgType.GetProperty("KnownDevices") == null);
    ResetLimits();
    var statuses = Enumerable.Range(0, 121).Select(_ => Call("GetProfiles", MAIN, authorization: Header("alex-phone")).status).ToList();
    Ok("/list: 120 reads a minute per account, then 429", statuses.Take(120).All(s => s == 200) && statuses[120] == 429, string.Join(",", statuses.Distinct()));
    Ok("another account still reads", Call("GetProfiles", OTHER, authorization: Header("robin-phone")).status == 200);
    ResetLimits();
}

// L3 (device ownership and merges): removed with the device list in 1.1.19.

// ── M3 ────────────────────────────────────────────────────────────────────────
Console.WriteLine();
Console.WriteLine("── M3: picture addresses carry a key ───────────────────────────");
{
    var ensureAll = keys.GetMethod("EnsureAll", Any);
    var isValid = keys.GetMethod("IsValid", Any);
    var parse = keys.GetMethod("TryParseImageUrl", Any);

    // A row saved before 1.1.0.
    var legacy = RowOf(FULL);
    Set(legacy, "ProfileImage", "/plugins/homestead/image/" + FULL + "?v=5");
    Set(legacy, "PictureKey", null);
    Ok("a configuration with a row that has no key is migrated", (bool)ensureAll.Invoke(null, new[] { config }));
    var key = (string)Get(legacy, "PictureKey");
    Ok("the row gets a 128-bit key (32 hex characters)", (bool)isValid.Invoke(null, new object[] { key }) && key.Length == 32, key);
    Ok("its stored address now carries the key and keeps its version",
       (string)Get(legacy, "ProfileImage") == "/plugins/homestead/image/" + FULL + "?k=" + key + "&v=5", (string)Get(legacy, "ProfileImage"));
    Ok("a second pass changes nothing", !(bool)ensureAll.Invoke(null, new[] { config }));
    Ok("every row has its own key", mappings.Cast<object>().Select(m => (string)Get(m, "PictureKey")).Distinct().Count() == mappings.Count);
    var external = RowOf(KID);
    Set(external, "ProfileImage", "https://pics.example/sam.png");
    ensureAll.Invoke(null, new[] { config });
    Ok("an external picture link is left exactly as it is", (string)Get(external, "ProfileImage") == "https://pics.example/sam.png");

    // Served only with the key.
    var folder = Path.Combine(tempDir, "plugins", "Homestead");
    Directory.CreateDirectory(folder);
    File.WriteAllBytes(Path.Combine(folder, FULL + ".png"), new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0 });
    var get = Call("GetProfileImage", Guid.Empty, args: new object[] { FULL, null, key });
    Ok("the picture with its key: served", get.status == 200 && get.value is PhysicalFileResult, get.status + " " + get.message);
    Ok("with X-Content-Type-Options: nosniff", get.http?.Response.Headers["X-Content-Type-Options"].ToString() == "nosniff");
    Ok("without a key: 404", Call("GetProfileImage", Guid.Empty, args: new object[] { FULL, null, null }).status == 404);
    Ok("with a wrong key: 404", Call("GetProfileImage", Guid.Empty, args: new object[] { FULL, null, new string('0', 32) }).status == 404);
    Ok("with another profile's key: 404", Call("GetProfileImage", Guid.Empty, args: new object[] { FULL, null, (string)Get(RowOf(MAIN), "PictureKey") }).status == 404);
    Ok("the key in capitals still matches", Call("GetProfileImage", Guid.Empty, args: new object[] { FULL, null, key.ToUpperInvariant() }).status == 200);

    // 1.1.19 (owner, 13 Dec): per-profile library artwork, and its keyed address, are removed.
    Ok("no library artwork route any more", ctrlType.GetMethod("GetLibraryArtImage") == null && ctrlType.GetMethod("SetLibraryArtwork") == null);

    // Saving a picture gives the row's key; an old-style address comes back with it.
    var save = baseType.GetMethod("SaveProfileImage", Any);
    var ctl = ctrlType.GetConstructors().First().Invoke(ctrlType.GetConstructors().First().GetParameters().Select(p =>
        p.ParameterType == typeof(IUserManager) ? users : p.ParameterType == typeof(ISessionManager) ? sessions
        : p.ParameterType == typeof(IDeviceManager) ? devices : p.ParameterType == typeof(ILibraryManager) ? library
        : p.ParameterType == typeof(INetworkManager) ? network
        : p.ParameterType.Name.StartsWith("ILogger") ? Activator.CreateInstance(typeof(NullLogger<>).MakeGenericType(ctrlType)) : (object)null).ToArray());
    string Saved(object result) => (string)result.GetType().GetField("Item1").GetValue(result);
    var png = "data:image/png;base64," + Convert.ToBase64String(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3 });
    var newUrl = Saved(save.Invoke(ctl, new object[] { FULL, png, null, Get(legacy, "ProfileImage") }));
    Ok("a new picture's address carries the row's key", newUrl != null && newUrl.StartsWith("/plugins/homestead/image/" + FULL + "?k=" + key + "&v="), newUrl);
    var echoed = Saved(save.Invoke(ctl, new object[] { FULL, "/plugins/homestead/image/" + FULL + "?v=77", null, null }));
    Ok("an old-style address of its own comes back with the key", echoed == "/plugins/homestead/image/" + FULL + "?k=" + key + "&v=77", echoed);
    var forged = Saved(save.Invoke(ctl, new object[] { FULL, "/plugins/homestead/image/" + FULL + "?k=" + new string('a', 32) + "&v=1", null, null }));
    Ok("a made-up key is replaced by the row's own", forged == "/plugins/homestead/image/" + FULL + "?k=" + key + "&v=1", forged);
    var other = Saved(save.Invoke(ctl, new object[] { FULL, "/plugins/homestead/image/" + KID + "?k=" + key, null, null }));
    Ok("another profile's address is refused", other == null);
    object[] outArgs = { "/plugins/homestead/image/" + FULL + "?k=" + key + "&v=1&size=thumb", null, null, null };
    Ok("an address with anything more in it is not one of ours", !(bool)parse.Invoke(null, outArgs));

    // A profile without a row yet (one being created): the key travels in the address.
    var NEWP = Guid.NewGuid();
    var made = Saved(save.Invoke(ctl, new object[] { NEWP, png, null, null }));
    object[] madeArgs = { made, null, null, null };
    parse.Invoke(null, madeArgs);
    var madeKey = (string)madeArgs[2];
    var newRow = Map(NEWP, MAIN);
    Set(newRow, "ProfileImage", made);
    ensureAll.Invoke(null, new[] { config });
    Ok("a new row adopts the key its first picture was given, so that address keeps working",
       (string)Get(newRow, "PictureKey") == madeKey && (string)Get(newRow, "ProfileImage") == made, made);
    mappings.Remove(newRow);

    var plug = File.ReadAllText(Path.Combine(root, "Configuration", "Plugin.cs"));
    var boot = File.ReadAllText(Path.Combine(root, "Injection", "ProfilesBootstrapTask.cs"));
    Ok("every save, and start-up, gives rows their keys",
       plug.Contains("PictureKeys.EnsureAll(config);") && boot.Contains("GivePictureKeys();"));
}

// ── L1 ────────────────────────────────────────────────────────────────────────
Console.WriteLine();
Console.WriteLine("── L1: Jellyfin's authorization policy on every route ──────────");
{
    Ok("the base controller carries [Authorize] (Jellyfin's default policy)",
       baseType.GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), true).Any());
    Ok("and no longer [AllowAnonymous]",
       !baseType.GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AllowAnonymousAttribute), true).Any());
    var controllers = asm.GetTypes().Where(t => baseType.IsAssignableFrom(t) && !t.IsAbstract).ToList();
    var anonymous = controllers.SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
        .Where(m => m.GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AllowAnonymousAttribute), true).Any())
        .Select(m => m.Name).OrderBy(n => n).ToList();
    var expected = new[] { "GetLibraryAvatar", "GetPanicState", "GetProfileImage", "GetProfilesJs", "GetTranslations", "Panic" }.OrderBy(n => n).ToList();
    var i18n = ctrlType.GetMethods().FirstOrDefault(m => m.GetCustomAttributes(typeof(Microsoft.AspNetCore.Mvc.HttpGetAttribute), false)
        .Cast<Microsoft.AspNetCore.Mvc.HttpGetAttribute>().Any(a => a.Template == "i18n/{locale}"))?.Name;
    expected = expected.Select(n => n == "GetTranslations" ? i18n : n).OrderBy(n => n).ToList();
    Ok("only the six public routes are anonymous: profiles.js, i18n, image, avatars/{id}, panic, panic-state",
       anonymous.SequenceEqual(expected), string.Join(",", anonymous));
    var limited = new[] { "CreateProfile", "UpdateProfile", "SetOwnPicture", "AddLibraryAvatar", "ImportConfiguration" };
    foreach (var name in limited)
    {
        var limit = ctrlType.GetMethod(name).GetCustomAttribute<Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute>();
        var t = typeof(Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute);
        var bytes = limit == null ? 0L
            : (long)(t.GetProperty("Bytes", Any)?.GetValue(limit)
                     ?? t.GetFields(Any).First(f => f.FieldType == typeof(long)).GetValue(limit));
        Ok(name + " has a 16 MB request limit", bytes == 16L * 1024 * 1024, bytes.ToString());
        Ok(name + " answers a body over it with 413", ctrlType.GetMethod(name).GetCustomAttributes().Any(a => a.GetType().Name == "PictureBodyLimitAttribute"));
    }

    // The 413 itself: a body that says it is over 16 MB never reaches the route, and the
    // limit's own exception becomes a 413 instead of Jellyfin's 500.
    var limitType = asm.GetType("Jellyfin.Plugin.Homestead.Controllers.PictureBodyLimitAttribute", true);
    (int status, bool ran) Body(long? length, Exception thrown = null)
    {
        var filter = (IAsyncResourceFilter)Activator.CreateInstance(limitType, true);
        var http = new DefaultHttpContext();
        http.Request.ContentLength = length;
        var actx = new ActionContext(http, new RouteData(), new ActionDescriptor());
        var exec = new ResourceExecutingContext(actx, new List<IFilterMetadata>(), new List<Microsoft.AspNetCore.Mvc.ModelBinding.IValueProviderFactory>());
        var ran = false;
        ResourceExecutedContext done = null;
        filter.OnResourceExecutionAsync(exec, () =>
        {
            ran = true;
            done = new ResourceExecutedContext(actx, new List<IFilterMetadata>()) { Exception = thrown, Result = thrown == null ? new OkResult() : null };
            return Task.FromResult(done);
        }).GetAwaiter().GetResult();
        var result = exec.Result ?? done?.Result;
        return (result is ObjectResult o ? o.StatusCode ?? 200 : result is StatusCodeResult sc ? sc.StatusCode : -1, ran);
    }
    var over = Body(17L * 1024 * 1024);
    Ok("a 17 MB body: 413, and the route never runs", over.status == 413 && !over.ran, over.status + "");
    Ok("a 1 MB body passes", Body(1024 * 1024).status == 200);
    var chunked = Body(null, new Microsoft.AspNetCore.Http.BadHttpRequestException("Request body too large.", 413));
    Ok("a body with no length that the limit stops: 413, not 500", chunked.status == 413, chunked.status + "");
}

// ── L2 ────────────────────────────────────────────────────────────────────────
Console.WriteLine();
Console.WriteLine("── L2: /verify-pin checks who is asking first ──────────────────");
{
    ResetLimits();
    var r = Call("VerifyPin", MAIN, body: new() { ["ProfileId"] = OTHERKID, ["Pin"] = "3333" }, authorization: Header("alex-phone"));
    Ok("another household's profile: refused for who is asking",
       r.status != 400 && (r.status == 401 || r.status == 403) && (r.message ?? "").IndexOf("device", StringComparison.OrdinalIgnoreCase) < 0,
       r.status + " " + r.message);
    r = Call("VerifyPin", OTHER, body: new() { ["ProfileId"] = OTHERKID, ["Pin"] = "3333" }, authorization: Header("alex-phone"));
    // 1.1.19: no device allowlist, so its own household's PIN is simply checked.
    Ok("its own household gets the PIN checked, on any device", r.status == 200, r.status + " " + r.message);
    ResetLimits();
}

// ── L4 ────────────────────────────────────────────────────────────────────────
Console.WriteLine();
Console.WriteLine("── L4: the emergency disable code's limits ─────────────────────");
{
    var key = baseType.GetMethod("AddressKey", Any);
    string K(string a) => (string)key.Invoke(null, new object[] { System.Net.IPAddress.Parse(a) });
    Ok("an IPv6 address is keyed by its /64", K("2001:db8:1:2::1") == K("2001:db8:1:2:ffff:ffff:ffff:ffff"), K("2001:db8:1:2::1"));
    Ok("another /64 is another key", K("2001:db8:1:3::1") != K("2001:db8:1:2::1"));
    Ok("an IPv4 address is itself", K("198.51.100.4") == "198.51.100.4");
    Ok("an IPv4-mapped IPv6 address is its IPv4 form", K("::ffff:198.51.100.4") == "198.51.100.4");

    ResetLimits();
    var r = Enumerable.Range(1, 6).Select(i => Call("Panic", Guid.Empty, body: new() { ["Code"] = "nope" }, address: "2001:db8:9:9::" + i.ToString("x")).status).ToList();
    Ok("five attempts per /64, whichever address in it", r.Take(5).All(s => s == 400) && r[5] == 429, string.Join(",", r));
    ResetLimits();
    var all = Enumerable.Range(1, 21).Select(i => Call("Panic", Guid.Empty, body: new() { ["Code"] = "nope" }, address: "198.51.100." + i).status).ToList();
    Ok("and twenty an hour across the whole server", all.Take(20).All(s => s == 400) && all[20] == 429, string.Join(",", all));
    ResetLimits();
}

// ── L5 ────────────────────────────────────────────────────────────────────────
Console.WriteLine();
Console.WriteLine("── L5: uploads ─────────────────────────────────────────────────");
{
    var read = baseType.GetMethod("ReadImageDataUrl", Any);
    string Err(string header, byte[] bytes) => (string)read.Invoke(null, new object[] { header + "," + Convert.ToBase64String(bytes), 1024 * 1024 })
        .GetType().GetField("Item3").GetValue(read.Invoke(null, new object[] { header + "," + Convert.ToBase64String(bytes), 1024 * 1024 }));
    var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0 };
    var jpg = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0 };
    var gif = System.Text.Encoding.ASCII.GetBytes("GIF89a....");
    var webp = System.Text.Encoding.ASCII.GetBytes("RIFF\0\0\0\0WEBPVP8 ");
    Ok("a PNG that is a PNG", Err("data:image/png;base64", png) == null);
    Ok("a JPEG, a GIF and a WebP that are what they say", Err("data:image/jpeg;base64", jpg) == null && Err("data:image/gif;base64", gif) == null && Err("data:image/webp;base64", webp) == null);
    Ok("the type in capitals is the same type", Err("DATA:IMAGE/PNG;BASE64", png) == null);
    Ok("a JPEG sent as a PNG: refused", Err("data:image/png;base64", jpg) != null);
    Ok("bytes that are no image at all: refused", Err("data:image/png;base64", System.Text.Encoding.ASCII.GetBytes("<svg onload=alert(1)>")) != null);
    Ok("a header with more in it: refused", Err("data:image/png;charset=utf-8;base64", png) != null && Err("data:image/pngx;base64", png) != null);
    Ok("a type only containing a known one: refused", Err("data:image/svg+xml;image/png;base64", png) != null);
    Ok("SVG: refused", Err("data:image/svg+xml;base64", png) != null);
}

// ── L6 ────────────────────────────────────────────────────────────────────────
Console.WriteLine();
Console.WriteLine("── L6: an imported avatar library ──────────────────────────────");
{
    var item = asm.GetType("Jellyfin.Plugin.Homestead.Configuration.AvatarLibraryItem", true);
    var valid = item.GetMethod("IsValidId");
    bool V(string id) => (bool)valid.Invoke(null, new object[] { id });
    Ok("the id admin/avatars makes is valid", V("0123456789ab") && V("ABCDEF012345"));
    Ok("anything else is not", !V("../../etc/x") && !V("0123456789a") && !V("0123456789abc") && !V("starter-fox") && !V(null) && !V("0123456789a/"));

    var body = System.Text.Json.JsonDocument.Parse(@"{""AvatarLibrary"":[
        {""Id"":""0123456789ab"",""DisplayName"":""Good""},
        {""Id"":""../../../config/system"",""DisplayName"":""Bad""},
        {""Id"":""zz"",""DisplayName"":""Short""}]}").RootElement;
    var r = ImportApplyAs(ADMIN, body);
    var lib = (IList)cfgType.GetProperty("AvatarLibrary").GetValue(config);
    Ok("the import keeps only the valid id", r.status == 200 && lib.Count == 1 && (string)Get(lib[0], "Id") == "0123456789ab", r.status + " " + lib.Count);
    Ok("and says how many it left out", r.value != null && (int)Get(r.value, "droppedAvatars") == 2);
}

Console.WriteLine();
Console.WriteLine("── an import keeps every household's PIN ──");
{
    var mainHash = (string)Get(RowOf(MAIN), "PinHash");
    var otherNew = (string)hasher.GetMethod("Hash").Invoke(null, new object[] { "9999" });
    string Row(Guid p, Guid m, string hash) => "{\"ProfileUserId\":\"" + p + "\",\"MasterUserId\":\"" + m + "\",\"ProfileName\":\"p\",\"PinHash\":\"" + hash + "\"}";
    var body = System.Text.Json.JsonDocument.Parse("{\"Mappings\":[" + string.Join(",",
        Row(MAIN, MAIN, ""), Row(FULL, MAIN, ""), Row(KID, MAIN, ""), Row(OTHER, OTHER, otherNew), Row(OTHERKID, OTHER, "")) + "]}").RootElement;
    var r = ImportApplyAs(ADMIN, body);
    var after = ((IList)cfgType.GetProperty("Mappings").GetValue(config)).Cast<object>().ToList();
    string HashOf(Guid id) => (string)Get(after.First(m => (Guid)Get(m, "ProfileUserId") == id), "PinHash");
    Ok("an imported main row with no PIN keeps the household's PIN", r.status == 200 && HashOf(MAIN) == mainHash && !string.IsNullOrEmpty(mainHash), r.status + " " + r.message);
    Ok("  an imported main row with a PIN brings it", HashOf(OTHER) == otherNew);
    Ok("  a profile's own empty PIN is imported as it is (profile PINs are optional)", string.IsNullOrEmpty(HashOf(FULL)) && string.IsNullOrEmpty(HashOf(OTHERKID)));
}

Console.WriteLine();
Console.WriteLine("── 1.1.21: export then import changes nothing (the staging wipe, 14 Dec) ──");
{
    // Jellyfin's API writes JSON with its own options (JsonDefaults): ids without dashes ("N"),
    // enums as names. An export is that JSON, so the import must read it back with the same.
    // Settings outside the profile rows, set to non-defaults so a round trip that drops them shows.
    cfgType.GetProperty("MaxProfilesPerUser").SetValue(config, 7);
    cfgType.GetProperty("AllowLanPinBypass").SetValue(config, true);
    cfgType.GetProperty("SafeLibraryArtSkippedTitles").SetValue(config, new List<Guid> { Guid.Parse("11111111-2222-3333-4444-555555555555") });
    var ovType = asm.GetType("Jellyfin.Plugin.Homestead.Configuration.UserProfileLimitOverride", true);
    var ov = Activator.CreateInstance(ovType);
    ovType.GetProperty("UserId").SetValue(ov, OTHER); ovType.GetProperty("MaxProfiles").SetValue(ov, 3);
    var ovList = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(ovType)); ovList.Add(ov);
    cfgType.GetProperty("UserProfileLimitOverrides").SetValue(config, ovList);
    string Settings() => cfgType.GetProperty("MaxProfilesPerUser").GetValue(config) + "|" + cfgType.GetProperty("AllowLanPinBypass").GetValue(config)
        + "|" + string.Join(",", (List<Guid>)cfgType.GetProperty("SafeLibraryArtSkippedTitles").GetValue(config))
        + "|" + string.Join(",", ((IList)cfgType.GetProperty("UserProfileLimitOverrides").GetValue(config)).Cast<object>().Select(o => Get(o, "UserId") + ":" + Get(o, "MaxProfiles")));
    var settingsBefore = Settings();
    var exported = Call("ExportConfiguration", ADMIN, args: new object[0]);
    var asJellyfinWritesIt = System.Text.Json.JsonSerializer.Serialize(exported.value, Jellyfin.Extensions.Json.JsonDefaults.PascalCaseOptions);
    Ok("(the export, as Jellyfin's API sends it, writes ids without dashes)", exported.status == 200 && asJellyfinWritesIt.Contains(MAIN.ToString("N")), exported.status.ToString());
    List<object> Rows() => ((IList)cfgType.GetProperty("Mappings").GetValue(config)).Cast<object>().ToList();
    string Snapshot() => string.Join("|", Rows().Select(m => Get(m, "ProfileUserId") + ":" + Get(m, "MasterUserId") + ":" + Get(m, "PinHash") + ":" + Get(m, "ProfileType")));
    IList Retired() => (IList)cfgType.GetProperty("RetiredProfileUserIds").GetValue(config);
    var before = Snapshot(); var rowsBefore = Rows().Count; var retiredBefore = Retired().Count;
    foreach (var shape in new[] { asJellyfinWritesIt, System.Text.Json.JsonSerializer.Serialize(exported.value, Jellyfin.Extensions.Json.JsonDefaults.CamelCaseOptions) })
    {
        // Unconfirmed: an import that changes nothing needs no confirmation (1.1.22).
        var round = Call("ImportConfiguration", ADMIN, args: new object[] { System.Text.Json.JsonDocument.Parse(shape).RootElement, false, false, null });
        Ok("importing the export back: 200, and every profile row is as it was", round.status == 200 && Snapshot() == before && Rows().Count == rowsBefore, round.status + " " + round.message + " rows " + Rows().Count + "/" + rowsBefore);
        Ok("  and nobody is retired", Retired().Count == retiredBefore, Retired().Count + "/" + retiredBefore);
        Ok("  and the other settings come back as they were (limits, overrides, the never-used list)", Settings() == settingsBefore, Settings() + " vs " + settingsBefore);
    }

    // A file that can't be read is refused, and nothing changes (it was read as an empty
    // configuration, so every profile was dropped and retired).
    // One bad field in an otherwise good export: the whole file is refused.
    var oneBad = asJellyfinWritesIt.Replace("\"MaxProfilesPerUser\":7", "\"MaxProfilesPerUser\":\"seven\"");
    var broken = System.Text.Json.JsonDocument.Parse(oneBad).RootElement;
    var refused = ImportApplyAs(ADMIN, broken);
    Ok("(the bad field is in the file)", oneBad != asJellyfinWritesIt);
    Ok("a file Homestead can't read (one bad field): 400 \"Homestead couldn't read that file. Nothing was changed.\", and nothing changes",
        refused.status == 400 && refused.message == "Homestead couldn't read that file. Nothing was changed." && Snapshot() == before && Retired().Count == retiredBefore && Settings() == settingsBefore,
        refused.status + " " + refused.message);

    // Rows for accounts this server doesn't have: every existing profile would go. Refused.
    var strangers = System.Text.Json.JsonDocument.Parse("{\"Mappings\":[{\"ProfileUserId\":\"" + Guid.NewGuid().ToString("N") + "\",\"MasterUserId\":\"" + Guid.NewGuid().ToString("N") + "\",\"ProfileName\":\"x\"}]}").RootElement;
    var dropAll = ImportApplyAs(ADMIN, strangers);
    Ok("a file whose rows would all be dropped while profiles exist: 400, and nothing changes", dropAll.status == 400 && Snapshot() == before && Retired().Count == retiredBefore, dropAll.status + " " + dropAll.message);

    // Review medium: a file with no rows at all, or "Mappings": null, would remove every profile too.
    foreach (var (label, json) in new[] { ("\"Mappings\": []", "{\"Mappings\":[]}"), ("\"Mappings\": null", "{\"Mappings\":null}") })
    {
        var empty = ImportApplyAs(ADMIN, System.Text.Json.JsonDocument.Parse(json).RootElement);
        Ok("a file with " + label + " while profiles exist: 400, the same refusal, and nothing changes",
            empty.status == 400 && empty.message == dropAll.message && Snapshot() == before && Retired().Count == retiredBefore, empty.status + " " + empty.message);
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
    public HashSet<Guid> Admins = new();
    public HashSet<Guid> Disabled = new();
    public List<Guid> Revoked = new();
    public List<(Guid User, string Code)> Approved = new();
    public string TokenDevice;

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
                if (!string.IsNullOrEmpty(q.AccessToken) && W.TokenDevice != null)
                    rows.Add(new Device(Guid.NewGuid(), "app", "1", "dev", W.TokenDevice));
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
        if (m.Name == "IsInLocalNetwork") return false;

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
