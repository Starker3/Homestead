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
// Homestead 1.1.10: the server side of the security fixes of 1.1.10
// (report on main 1fabeb06), one section per finding. The web side is tests/js/security1110.js.
//
//   #3   /update and /create are bounded (devices, tags, names, pictures, the request size), and
//        /update makes no row for an account that may not have one
//   #7   pictures are uploads or built-in avatars only; stored http(s) links are dropped
//   #8   device records: no rename or refresh without ownership; whitelists take only the
//        household's devices; /devices shows and claims only those
//   #9   the household PIN reset checks the password without Jellyfin's lockout
//   #11  the emergency code's server-wide limit doesn't count the home network
//   #12  a Full profile's household-PIN tries come from its own allowance
//   #16  administrator refusals are 403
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

var tempDir = Path.Combine(Path.GetTempPath(), "homestead-security1110-" + Guid.NewGuid().ToString("N"));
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
        : p.ParameterType == typeof(MediaBrowser.Model.Cryptography.ICryptoProvider) ? crypto
        : p.ParameterType.Name.StartsWith("ILogger") ? Activator.CreateInstance(typeof(NullLogger<>).MakeGenericType(target))
        : (object)null).ToArray();
    var c = (ControllerBase)ctor.Invoke(cargs);
    var claims = caller == Guid.Empty ? Array.Empty<Claim>() : new[] { new Claim("Jellyfin-UserId", caller.ToString()), new Claim("Jellyfin-Token", "t") };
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


var manageType = asm.GetType("Jellyfin.Plugin.Homestead.Controllers.HouseholdManageController", true);
var pinType = asm.GetType("Jellyfin.Plugin.Homestead.Controllers.HouseholdPinController", true);
List<string> Many(int n, Func<int, string> f) => Enumerable.Range(0, n).Select(f).ToList();
Dictionary<string, object> Edit(Guid profile, string name, Dictionary<string, object> extra = null)
{
    var b = new Dictionary<string, object> { ["ProfileId"] = profile, ["ProfileName"] = name, ["MasterPin"] = "1111", ["AvatarColor"] = "#123456" };
    foreach (var kv in extra ?? new()) b[kv.Key] = kv.Value;
    return b;
}
// ── #3 ────────────────────────────────────────────────────────────────────────
Console.WriteLine();
Console.WriteLine("── #3: /update and /create are bounded ─────────────────────────");
{
    ResetLimits();
    (int status, string message) U(Dictionary<string, object> extra, string name = "Alex_sam")
    { var r = Call("UpdateProfile", MAIN, body: Edit(KID, name, extra)); return (r.status, r.message); }
    var ok0 = U(new() { ["BlockedTags"] = new List<string> { "scary" } });
    Ok("a normal edit still saves", ok0.status == 200, ok0.status + " " + ok0.message);
    // 1.1.19: no allowed devices to bound; an AllowedDeviceIds sent is ignored.
    var r3 = U(new() { ["BlockedTags"] = Many(101, i => "t" + i) });
    Ok("more than 100 blocked tags: 400", r3.status == 400 && (r3.message ?? "").Contains("100"), r3.status + " " + r3.message);
    var r4 = U(new() { ["AllowedTags"] = new List<string> { new string('a', 101) } });
    Ok("a tag over 100 characters: 400", r4.status == 400, r4.status + " " + r4.message);
    var r5 = U(new() { ["MaxParentalRating"] = new string('R', 65) });
    Ok("a rating name over 64 characters: 400", r5.status == 400, r5.status + " " + r5.message);
    var r6 = U(new() { ["ProfileImage"] = "/plugins/homestead/image/" + new string('x', 2100) });
    Ok("a picture address over 2,048 characters: 400", r6.status == 400, r6.status + " " + r6.message);
    var r7 = U(new() { ["EnabledFolders"] = Many(1001, i => Guid.NewGuid().ToString()) });
    Ok("more than 1,000 library ids: 400", r7.status == 400, r7.status + " " + r7.message);
    var r8 = U(new() { ["AllowedMenuItems"] = Many(61, i => "menu:#x" + i) });
    Ok("more than 60 extra menu items: 400", r8.status == 400, r8.status + " " + r8.message);
    var r9 = U(null, name: new string('n', 400));
    Ok("an over-long name: 400", r9.status == 400, r9.status + " " + r9.message);
    var kidRow = RowOf(KID);
    Ok("  and nothing of them was stored", ((List<string>)Get(kidRow, "BlockedTags") ?? new List<string>()).SequenceEqual(new[] { "scary" }));
    ResetLimits();
    var c1 = Call("CreateProfile", MAIN, body: new() { ["ProfileName"] = "Kim", ["MasterPin"] = "1111", ["AllowedTags"] = new List<string> { new string('a', 101) } });
    Ok("/create has the same limits (a 101-character tag: 400)", c1.status == 400, c1.status + " " + c1.message);
    var c2 = Call("CreateProfile", MAIN, body: new() { ["ProfileName"] = "Kim", ["MasterPin"] = "1111", ["BlockedTags"] = Many(101, i => "t" + i) });
    Ok("  (101 tags: 400)", c2.status == 400, c2.status + " " + c2.message);

    // A row only for an account that may have one.
    ResetLimits();
    var before = mappings.Count;
    var a = Call("UpdateProfile", ADMIN, body: new() { ["ProfileId"] = ADMIN, ["ProfileName"] = "Admin" });
    Ok("an administrator outside a household: /update on itself is refused (403) and makes no row", a.status == 403 && mappings.Count == before, a.status + " " + a.message);
    var l = Call("UpdateProfile", LONER, body: new() { ["ProfileId"] = LONER, ["ProfileName"] = "Sam", ["Pin"] = "4321" });
    Ok("  an ordinary account (a household of one) may: its row is made (a household PIN)", l.status == 200 && mappings.Count == before + 1, l.status + " " + l.message);

    // The request size follows the picture budget.
    var budget = baseType.GetMethod("PictureRequestBudget", Any);
    var standard = budget == null ? -1L : (long)budget.Invoke(null, new object[] { 2 * 1024 * 1024 });
    Ok("a picture request may be about twice the base64 of the picture limit, not 16 MB (standard: under 6 MB)",
        standard > 2L * 4 * 2 * 1024 * 1024 / 3 && standard < 6L * 1024 * 1024, standard.ToString());
}

// ── #7 ────────────────────────────────────────────────────────────────────────
Console.WriteLine();
Console.WriteLine("── #7: no http(s) picture links ────────────────────────────────");
{
    ResetLimits();
    var r = Call("UpdateProfile", MAIN, body: Edit(KID, "Alex_sam", new() { ["ProfileImage"] = "https://pics.example/sam.png" }));
    Ok("an http(s) picture link is refused (400)", r.status == 400, r.status + " " + r.message);
    var c = Call("CreateProfile", MAIN, body: new() { ["ProfileName"] = "Kim", ["MasterPin"] = "1111", ["ProfileImage"] = "http://pics.example/kim.png" });
    Ok("  on /create too", c.status == 400, c.status + " " + c.message);
    var drop = baseType.GetMethod("DropRemotePictureLinks", Any);
    var cfg = Activator.CreateInstance(cfgType);
    var rows = (IList)cfgType.GetProperty("Mappings").GetValue(cfg);
    var linked = Activator.CreateInstance(mapType); Set(linked, "ProfileUserId", Guid.NewGuid()); Set(linked, "ProfileImage", "https://pics.example/a.png"); rows.Add(linked);
    var own = Activator.CreateInstance(mapType); Set(own, "ProfileUserId", Guid.NewGuid()); Set(own, "ProfileImage", "/plugins/homestead/image/abc?k=1&v=2"); rows.Add(own);
    var n = drop == null ? -1 : (int)drop.Invoke(null, new object[] { cfg });
    Ok("a stored link is dropped once at start-up (the letter shows); own pictures stay",
        n == 1 && Get(linked, "ProfileImage") == null && (string)Get(own, "ProfileImage") == "/plugins/homestead/image/abc?k=1&v=2", n.ToString());
    Ok("  run at start-up", File.ReadAllText(Path.Combine(root, "Injection", "ProfilesBootstrapTask.cs")).Contains("DropRemotePictureLinks("));
}

// ── #8 ────────────────────────────────────────────────────────────────────────
Console.WriteLine();
Console.WriteLine("── #8: device records (1.1.19: removed with the allowlist) ─");
{
    Ok("there is no device list to name, rename or claim any more",
        cfgType.GetProperty("KnownDevices") == null && mapType.GetProperty("AllowedDeviceIds") == null
        && asm.GetType("Jellyfin.Plugin.Homestead.Configuration.KnownDevice") == null);
}

// ── #9 ────────────────────────────────────────────────────────────────────────
Console.WriteLine();
Console.WriteLine("── #9: the household PIN reset and Jellyfin's lockout ──────────");
{
    ResetLimits();
    typeof(User).GetProperty("Password").SetValue(world.Users[MAIN], "$PBKDF2-SHA512$iterations=210000$0011223344556677$AABBCCDDEEFF00112233445566778899");
    world.Authenticated = 0;
    string parsed;
    try { parsed = MediaBrowser.Model.Cryptography.PasswordHash.Parse((string)typeof(User).GetProperty("Password").GetValue(world.Users[MAIN])).Id; }
    catch (Exception ex) { parsed = ex.GetType().Name + ": " + ex.Message; }
    Ok("(the modelled hash is one Jellyfin reads)", parsed == "PBKDF2-SHA512", parsed);
    var wrong = Call("ResetHouseholdPin", FULL, type: pinType, body: new() { ["NewPin"] = "5555", ["Password"] = "wrong" });
    Ok("a wrong password is refused (400)", wrong.status == 400, wrong.status + " " + wrong.message);
    Ok("  without going through Jellyfin's sign-in, so it never counts toward Jellyfin's lockout", world.Authenticated == 0, world.Authenticated.ToString());
    for (var i = 0; i < 4; i++) Call("ResetHouseholdPin", FULL, type: pinType, body: new() { ["NewPin"] = "5555", ["Password"] = "wrong" });
    var sixth = Call("ResetHouseholdPin", FULL, type: pinType, body: new() { ["NewPin"] = "5555", ["Password"] = "right" });
    Ok("  Homestead's own limit still counts (5 in 15 minutes: the sixth is 429)", sixth.status == 429, sixth.status + "");
    ResetLimits();
    var right = Call("ResetHouseholdPin", FULL, type: pinType, body: new() { ["NewPin"] = "5555", ["Password"] = "right" });
    Ok("the right password resets it (204)", right.status == 204, right.status + " " + right.message);
    Ok("  checked with Jellyfin's own hash check, not its sign-in", world.Authenticated == 0 && world.Verified > 0, world.Authenticated + " " + world.Verified);
    Set(RowOf(MAIN), "PinHash", hasher.GetMethod("Hash").Invoke(null, new object[] { "1111" }));
    // An account signed in through another provider (LDAP): its password isn't stored here.
    typeof(User).GetProperty("AuthenticationProviderId").SetValue(world.Users[MAIN], "Jellyfin.Plugin.LDAP_Auth.LdapAuthenticationProviderPlugin");
    ResetLimits();
    world.Authenticated = 0;
    Call("ResetHouseholdPin", FULL, type: pinType, body: new() { ["NewPin"] = "5555", ["Password"] = "wrong" });
    Ok("  an account of another sign-in provider is still checked by Jellyfin (its provider keeps the password)", world.Authenticated == 1, world.Authenticated.ToString());
    typeof(User).GetProperty("AuthenticationProviderId").SetValue(world.Users[MAIN], "Jellyfin.Server.Implementations.Users.DefaultAuthenticationProvider");
    ResetLimits();
}

// ── 1.1.22: household-PIN counts ─────────────────────────────────────────────────────────
Console.WriteLine();
Console.WriteLine("── a profile can't refill its own household-PIN allowance ──");
{
    ResetLimits();
    Set(RowOf(MAIN), "PinHash", hasher.GetMethod("Hash").Invoke(null, new object[] { "1111" }));
    Set(RowOf(FULL), "PinHash", "");
    (int status, string message) Guess(string pin) { var r = Call("AuthorizeQuickConnect", FULL, type: qcType, body: new() { ["Code"] = "000000", ["HouseholdPin"] = pin }); return (r.status, r.message); }
    var five = Enumerable.Range(0, 5).Select(_ => Guess("0000").status).ToList();
    var sixth = Guess("0000");
    Ok("(a Full profile's household-PIN guesses: five wrong, then 429)", five.All(x => x == 400) && sixth.status == 429, string.Join(",", five) + " then " + sixth.status);
    var self = Call("VerifyPin", FULL, body: new() { ["ProfileId"] = FULL });
    Ok("(it opens itself: verify-pin on its own id, no PIN, 200)", self.status == 200, self.status + " " + self.message);
    var after = Guess("0000");
    Ok("opening itself doesn't refill its household-PIN allowance (still 429)", after.status == 429, after.status + " " + after.message);
    Call("SwitchProfile", FULL, body: new() { ["ProfileId"] = FULL });
    Ok("  nor does a switch to itself", Guess("0000").status == 429);

    // Its own PIN is a different allowance: guesses at one don't spend or refill the other.
    ResetLimits();
    Set(RowOf(FULL), "PinHash", hasher.GetMethod("Hash").Invoke(null, new object[] { "4444" }));
    var ownWrong = Enumerable.Range(0, 5).Select(_ => Call("VerifyPin", FULL, body: new() { ["ProfileId"] = FULL, ["Pin"] = "0000" }).status).ToList();
    Ok("its own PIN's guesses don't spend the household PIN's allowance", ownWrong.All(x => x == 400) && Guess("0000").status == 400, string.Join(",", ownWrong));
    ResetLimits();
    for (var i = 0; i < 5; i++) Guess("0000");
    var ownRight = Call("VerifyPin", FULL, body: new() { ["ProfileId"] = FULL, ["Pin"] = "4444" });
    Ok("its own right PIN doesn't refill the household PIN's allowance either", ownRight.status == 200 && Guess("0000").status == 429, ownRight.status.ToString());
    Set(RowOf(FULL), "PinHash", "");

    // A right household PIN, or a household-PIN reset, does start it again.
    ResetLimits();
    for (var i = 0; i < 4; i++) Guess("0000");
    Guess("1111");
    var again = Enumerable.Range(0, 5).Select(_ => Guess("0000").status).ToList();
    Ok("a right household PIN starts the profile's household count again (five more, then 429)", again.All(x => x == 400) && Guess("0000").status == 429, string.Join(",", again));
    ResetLimits();
    for (var i = 0; i < 6; i++) Guess("0000");
    var reset = Call("ResetHouseholdPin", FULL, type: pinType, body: new() { ["NewPin"] = "1111", ["Password"] = "right" });
    Ok("a household-PIN reset starts it again", reset.status == 204 && Guess("0000").status == 400, reset.status + " " + reset.message);

    // The main account's session, with the home-network PIN skip on for it: a skipped PIN
    // isn't a checked one, so it refills nothing.
    ResetLimits();
    cfgType.GetProperty("AllowLanPinBypass").SetValue(config, true);
    Set(RowOf(MAIN), "BypassPinOnLocalNetwork", true);
    world.Local.Add("192.168.1.20");
    (int status, string message) HouseholdGuess(string pin) { var r = Call("VerifyPin", MAIN, body: new() { ["ProfileId"] = MAIN, ["Pin"] = pin, ["Household"] = (bool?)true }, address: "192.168.1.20"); return (r.status, r.message); }
    var hh = Enumerable.Range(0, 5).Select(_ => HouseholdGuess("0000").status).ToList();
    var skipped = Call("VerifyPin", MAIN, body: new() { ["ProfileId"] = MAIN }, address: "192.168.1.20");
    var hhAfter = HouseholdGuess("0000");
    Ok("the main account's skipped PIN (home network) doesn't refill the household PIN's allowance",
        hh.All(x => x == 400) && skipped.status == 200 && hhAfter.status == 429, string.Join(",", hh) + " skip " + skipped.status + " then " + hhAfter.status);
    var switched = Call("SwitchProfile", MAIN, body: new() { ["ProfileId"] = MAIN }, address: "192.168.1.20");
    Ok("  nor does a switch with the PIN skipped", HouseholdGuess("0000").status == 429, switched.status.ToString());
    world.Local.Clear();
    Set(RowOf(MAIN), "BypassPinOnLocalNetwork", false);
    cfgType.GetProperty("AllowLanPinBypass").SetValue(config, false);
    ResetLimits();
}

// ── 1.1.22 review: household-PIN counts through manage/start, another profile's right PIN, L8 ──
Console.WriteLine();
Console.WriteLine("── 1.1.22 review: other doors, other profiles, the household's day ──");
{
    ResetLimits();
    var FULL2 = Guid.NewGuid(); world.Add(FULL2, "Alex_jo");
    var full2Row = Map(FULL2, MAIN, type: "Full");
    Set(RowOf(FULL), "PinHash", "");
    int Manage(Guid caller, string pin) => Call("StartManagedSession", caller, type: manageType, body: new() { ["ProfileId"] = KID, ["HouseholdPin"] = pin }).status;
    // A quarter hour goes by: every count but the daily ones starts again.
    void QuarterHour()
    {
        foreach (var f in rlType.GetFields(Any).Where(f => f.FieldType == rlType && f.Name != "AccountPinDaily"))
        {
            var limiter = f.GetValue(null);
            var attempts = rlType.GetField("_attempts", Any).GetValue(limiter);
            attempts.GetType().GetMethod("Clear").Invoke(attempts, null);
        }
    }

    var five = Enumerable.Range(0, 5).Select(_ => Manage(FULL, "0000")).ToList();
    var self = Call("VerifyPin", FULL, body: new() { ["ProfileId"] = FULL });
    var sixth = Manage(FULL, "0000");
    Ok("Household-PIN counts through manage/start too: five wrong, opening itself, the sixth is still 429",
        five.All(x => x == 400) && self.status == 200 && sixth == 429, string.Join(",", five) + " self " + self.status + " then " + sixth);

    var right = Manage(FULL2, "1111");
    Ok("another profile's right household PIN doesn't start this one's count again", right != 400 && right != 429 && Manage(FULL, "0000") == 429, "right " + right);

    // the household's profiles together get 20 a day.
    ResetLimits();
    var spent = 0;
    for (var round = 0; round < 2; round++)
    {
        foreach (var who in new[] { FULL, FULL2 })
            for (var i = 0; i < 5; i++) if (Manage(who, "0000") == 400) spent++;
        QuarterHour();
    }
    var twentyFirst = Manage(FULL2, "0000");
    Ok("L8: 20 wrong household PINs across two Full profiles (10 each), then the household's day is spent (429)",
        spent == 20 && twentyFirst == 429, spent + " then " + twentyFirst);
    var mainRight = Call("VerifyPin", MAIN, body: new() { ["ProfileId"] = MAIN, ["Pin"] = "1111", ["Household"] = (bool?)true });
    QuarterHour();
    Ok("  a right household PIN (the main account's) starts it again", mainRight.status == 200 && Manage(FULL2, "0000") == 400, mainRight.status + " " + mainRight.message);
    ResetLimits();
    for (var i = 0; i < 5; i++) { Manage(FULL, "0000"); Manage(FULL2, "0000"); }
    QuarterHour();
    for (var i = 0; i < 5; i++) { Manage(FULL, "0000"); Manage(FULL2, "0000"); }
    var reset = Call("ResetHouseholdPin", FULL, type: pinType, body: new() { ["NewPin"] = "1111", ["Password"] = "right" });
    QuarterHour();
    Ok("  and so does a household-PIN reset", reset.status == 204 && Manage(FULL2, "0000") == 400, reset.status + " " + reset.message);

    mappings.Remove(full2Row);
    ResetLimits();
}

// ── 1.1.21: the household PIN ─────────────────────────────────────────────────────────
Console.WriteLine();
Console.WriteLine("── a household keeps its PIN ──────────────────────────");
{
    ResetLimits();
    string PinOf(Guid id) => (string)Get(RowOf(id), "PinHash");
    var mainPin = PinOf(MAIN);
    var cleared = Call("UpdateProfile", MAIN, body: Edit(MAIN, "Alex", new() { ["Pin"] = "" }));
    Ok("the main account can't clear the household PIN with /update (400, the apps' wording)",
        cleared.status == 400 && cleared.message == "A household needs a PIN to approve changes to profiles." && PinOf(MAIN) == mainPin, cleared.status + " " + cleared.message);
    var changed = Call("UpdateProfile", MAIN, body: Edit(MAIN, "Alex", new() { ["Pin"] = "1111" }));
    Ok("  it can still change it (a new 4-digit PIN)", changed.status == 200 && !string.IsNullOrEmpty(PinOf(MAIN)), changed.status + " " + changed.message);
    var kept = Call("UpdateProfile", MAIN, body: Edit(MAIN, "Alex"));
    Ok("  and a save that leaves the PIN alone keeps it", kept.status == 200 && !string.IsNullOrEmpty(PinOf(MAIN)), kept.status + " " + kept.message);
    Set(RowOf(FULL), "PinHash", hasher.GetMethod("Hash").Invoke(null, new object[] { "4444" }));
    var sub = Call("UpdateProfile", MAIN, body: Edit(FULL, "Maya", new() { ["Pin"] = "" }));
    Ok("a profile's own PIN can still be cleared (profile PINs are optional)", sub.status == 200 && string.IsNullOrEmpty(PinOf(FULL)), sub.status + " " + sub.message);

    var adminMain = Call("ResetPinAdmin", ADMIN, body: new() { ["ProfileId"] = MAIN });
    Ok("an administrator can't clear a main account's PIN (admin/reset-pin: 400, saying how it is reset)",
        adminMain.status == 400 && adminMain.message == "A household needs a PIN to approve changes to profiles. The main account changes it with \"Forgot the PIN?\"."
        && !string.IsNullOrEmpty(PinOf(MAIN)), adminMain.status + " " + adminMain.message);
    Set(RowOf(KID), "PinHash", hasher.GetMethod("Hash").Invoke(null, new object[] { "5555" }));
    var adminKid = Call("ResetPinAdmin", ADMIN, body: new() { ["ProfileId"] = KID });
    Ok("  a profile's PIN still can", adminKid.status == 200 && string.IsNullOrEmpty(PinOf(KID)), adminKid.status + " " + adminKid.message);
    var otherMain = Call("ResetPinAdmin", ADMIN, body: new() { ["ProfileId"] = OTHER });
    Ok("  nor another household's main account", otherMain.status == 400, otherMain.status + " " + otherMain.message);
    // a main account with no PIN today (from before 1.1.21) that sends pin ""
    // on every save, as older clients do, changes nothing and must not be refused.
    var LEGACY = Guid.NewGuid(); world.Add(LEGACY, "Lee");
    Map(LEGACY, LEGACY);
    var legacy = Call("UpdateProfile", LEGACY, body: new() { ["ProfileId"] = LEGACY, ["ProfileName"] = "Lee", ["Pin"] = "", ["AvatarColor"] = "#123456" });
    Ok("a main account with no PIN today: pin \"\" is accepted (nothing to remove)", legacy.status == 200 && string.IsNullOrEmpty(PinOf(LEGACY)), legacy.status + " " + legacy.message);
    Set(RowOf(MAIN), "PinHash", hasher.GetMethod("Hash").Invoke(null, new object[] { "1111" }));
    ResetLimits();
}

// ── 1.1.20: household PIN reset ─────────────────────────────────────────────────────────
Console.WriteLine();
Console.WriteLine("── a household PIN reset starts the PIN's counters again ─");
{
    ResetLimits();
    var pinLimiter = rlType.GetField("Pin", Any).GetValue(null);
    bool Limited(string key) => (bool)rlType.GetMethod("IsRateLimited").Invoke(pinLimiter, new object[] { key });
    void Fill(string key) { for (var i = 0; i < 5; i++) rlType.GetMethod("RecordFailure").Invoke(pinLimiter, new object[] { key }); }
    var budget = asm.GetType("Jellyfin.Plugin.Homestead.Controllers.PinBudget", true);
    bool BudgetOpen(Guid id) { var open = (bool)budget.GetMethod("TryBegin", Any).Invoke(null, new object[] { id }); if (open) budget.GetMethod("End", Any).Invoke(null, new object[] { id }); return open; }
    void Exhaust(Guid id) { for (var i = 0; i < 30; i++) budget.GetMethod("TryBegin", Any).Invoke(null, new object[] { id }); }
    Fill("10.0.0.5_" + MAIN); Fill("2001:db8::/64_" + MAIN); Fill("10.0.0.5_" + LONER); Fill("10.0.0.5_" + FULL);
    // 1.1.22: a profile's household-PIN guesses are counted on main + profile.
    var fullHousehold = (string)budget.GetMethod("HouseholdKey", Any).Invoke(null, new object[] { MAIN, FULL });
    bool KeyOpen(string k) { var open = (bool)budget.GetMethod("TryBeginKey", Any).Invoke(null, new object[] { k }); if (open) budget.GetMethod("EndKey", Any).Invoke(null, new object[] { k }); return open; }
    for (var i = 0; i < 30; i++) budget.GetMethod("TryBeginKey", Any).Invoke(null, new object[] { fullHousehold });
    Exhaust(MAIN); Exhaust(FULL);
    Ok("(set up: the main account's PIN is limited from two addresses, and both allowances are spent)",
        Limited("10.0.0.5_" + MAIN) && Limited("2001:db8::/64_" + MAIN) && !BudgetOpen(MAIN) && !BudgetOpen(FULL) && !KeyOpen(fullHousehold));
    var reset = Call("ResetHouseholdPin", FULL, type: pinType, body: new() { ["NewPin"] = "6666", ["Password"] = "right" });
    Ok("a Full profile resets the household PIN (204)", reset.status == 204, reset.status + " " + reset.message);
    Ok("the main account's PIN limit is cleared, from every address", !Limited("10.0.0.5_" + MAIN) && !Limited("2001:db8::/64_" + MAIN));
    Ok("the main account's allowance starts again", BudgetOpen(MAIN));
    Ok("the Full profile's household-PIN count (main + profile) starts again", KeyOpen(fullHousehold));
    Ok("  its own PIN's allowance is its own PIN's business: a household reset leaves it", !BudgetOpen(FULL));
    Ok("another account's PIN limit is left alone", Limited("10.0.0.5_" + LONER));
    Ok("the Full profile's own PIN limit is left alone (a different PIN)", Limited("10.0.0.5_" + FULL));
    Set(RowOf(MAIN), "PinHash", hasher.GetMethod("Hash").Invoke(null, new object[] { "1111" }));
    ResetLimits();
}

// ── #11 ───────────────────────────────────────────────────────────────────────
Console.WriteLine();
Console.WriteLine("── #11: the emergency code from the home network ───────────────");
{
    ResetLimits();
    cfgType.GetProperty("PanicCodeHash").SetValue(config, hasher.GetMethod("Hash").Invoke(null, new object[] { "8642" }));
    var wan = Enumerable.Range(1, 21).Select(i => Call("Panic", Guid.Empty, body: new() { ["Code"] = "0000" }, address: "198.51.100." + i).status).ToList();
    Ok("twenty wrong codes an hour from outside exhaust the server-wide limit", wan[20] == 429, string.Join(",", wan.Distinct()));
    world.Local.Add("192.168.1.20");
    var lan = Call("Panic", Guid.Empty, body: new() { ["Code"] = "8642" }, address: "192.168.1.20");
    Ok("the right code from the home network still works", lan.status == 200, lan.status + " " + lan.message);
    pluginType.GetField("_panicDisabled", Any).SetValue(null, false);
    ResetLimits();
    var lanWrong = Enumerable.Range(1, 6).Select(i => Call("Panic", Guid.Empty, body: new() { ["Code"] = "0000" }, address: "192.168.1.20").status).ToList();
    Ok("  the home network still has its own per-address limit (five, then 429)", lanWrong.Take(5).All(s => s == 400) && lanWrong[5] == 429, string.Join(",", lanWrong));
    cfgType.GetProperty("PanicCodeHash").SetValue(config, null);
    world.Local.Clear();
    ResetLimits();
}

// ── #12 ───────────────────────────────────────────────────────────────────────
Console.WriteLine();
Console.WriteLine("── #12: a Full profile's household-PIN tries are its own ───────");
{
    ResetLimits();
    var pinBudget = asm.GetType("Jellyfin.Plugin.Homestead.Controllers.PinBudget", true);
    foreach (var id in new[] { MAIN, FULL }) pinBudget.GetMethod("End", Any).Invoke(null, new object[] { id });
    var tries = Enumerable.Range(0, 6).Select(_ =>
        Call("StartManagedSession", FULL, type: manageType, body: new() { ["ProfileId"] = KID, ["HouseholdPin"] = "0000" }).status).ToList();
    Ok("a Full profile's wrong household PINs run out its own allowance (five, then 429)", tries.Take(5).All(s => s == 400) && tries[5] == 429, string.Join(",", tries));
    var mainEdit = Call("UpdateProfile", MAIN, body: Edit(KID, "Alex_sam"));
    Ok("  and the main account's own PIN still works (its allowance is untouched)", mainEdit.status == 200, mainEdit.status + " " + mainEdit.message);
    foreach (var id in new[] { MAIN, FULL }) pinBudget.GetMethod("End", Any).Invoke(null, new object[] { id });
    ResetLimits();
}

// ── #16 ───────────────────────────────────────────────────────────────────────
Console.WriteLine();
Console.WriteLine("── #16: administrator refusals are 403 ─────────────────────────");
{
    ResetLimits();
    var r = Call("GetRestrictedPlugins", MAIN, type: manageType);
    Ok("a signed-in account that isn't an administrator: 403, not 401", r.status == 403, r.status + " " + r.message);
    var none = Call("GetRestrictedPlugins", Guid.Empty, type: manageType);
    Ok("  not signed in at all is still 401", none.status == 401, none.status + "");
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
        if (m.Name == "IsInLocalNetwork") return args[0] != null && W.Local.Contains(args[0].ToString());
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
