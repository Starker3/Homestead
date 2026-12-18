using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Entities.Security;
using MediaBrowser.Common.Net;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller.Devices;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.Users;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging.Abstractions;

// ─────────────────────────────────────────────────────────────────────────────
// Homestead 1.1.1 (owner, 7 Dec).
//
//   1  one picture everywhere: a built-in avatar is the account's Jellyfin picture too, under
//      the apps' rule; /list sends the main account's Jellyfin picture; me/picture takes an id
//   2  RestrictedProfileGuard: a Restricted profile's changes, decided by whose code handles
//      them (Jellyfin's allowlist, a plugin's switch, Homestead's own rules)
//   3  "Change Kids' settings": managed sessions, their binding, expiry and end
//   4  the administrator's list of plugins
//
// The modelled Jellyfin controllers below carry Jellyfin 12.4's full type and action names.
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
var tfm = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)).Name;
var asm = Assembly.LoadFrom(Path.Combine(root, "bin", "Release", tfm, "Jellyfin.Plugin.Homestead.dll"));
const BindingFlags Any = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

var ctrlType = asm.GetType("Jellyfin.Plugin.Homestead.Controllers.ProfilesController", true);
var manageType = asm.GetType("Jellyfin.Plugin.Homestead.Controllers.HouseholdManageController", true);
var pluginType = asm.GetType("Jellyfin.Plugin.Homestead.Plugin", true);
var cfgType = asm.GetType("Jellyfin.Plugin.Homestead.Configuration.PluginConfiguration", true);
var mapType = asm.GetType("Jellyfin.Plugin.Homestead.Configuration.ProfileMapping", true);
var hasher = asm.GetType("Jellyfin.Plugin.Homestead.Auth.PinHasher", true);
var sync = asm.GetType("Jellyfin.Plugin.Homestead.Auth.JellyfinPictureSync", true);
var guardType = asm.GetType("Jellyfin.Plugin.Homestead.Auth.RestrictedProfileGuard", true);
var managed = asm.GetType("Jellyfin.Plugin.Homestead.Auth.ManagedSessions", true);
var rlType = asm.GetType("Jellyfin.Plugin.Homestead.Controllers.RateLimiter", true);

var tempDir = Path.Combine(Path.GetTempPath(), "homestead-restricted-" + Guid.NewGuid().ToString("N"));
var userDir = Path.Combine(tempDir, "users");
Directory.CreateDirectory(userDir);
// The plugins folder holds the harness's own folder, so its modelled plugin counts as installed.
var paths = ServerPaths.Create(tempDir, userDir, Path.GetDirectoryName(Path.GetDirectoryName(typeof(World).Assembly.Location)));
var plugin = Activator.CreateInstance(pluginType, paths, new StubXml());
var config = pluginType.GetProperty("Configuration").GetValue(plugin);
var mappings = (IList)cfgType.GetProperty("Mappings").GetValue(config);

object Map(Guid profile, Guid master, string pin = null, string type = null, string name = "p")
{
    var m = Activator.CreateInstance(mapType);
    mapType.GetProperty("ProfileUserId").SetValue(m, profile);
    mapType.GetProperty("MasterUserId").SetValue(m, master);
    mapType.GetProperty("ProfileName").SetValue(m, name);
    if (pin != null) mapType.GetProperty("PinHash").SetValue(m, hasher.GetMethod("Hash").Invoke(null, new object[] { pin }));
    if (type != null) mapType.GetProperty("ProfileType").SetValue(m, type);
    mappings.Add(m);
    return m;
}
object Get(object o, string p) => o.GetType().GetProperty(p).GetValue(o);
void Set(object o, string p, object v) => o.GetType().GetProperty(p).SetValue(o, v);
object RowOf(Guid id) => mappings.Cast<object>().First(m => (Guid)Get(m, "ProfileUserId") == id);

var world = new World();
var users = World.Create<IUserManager>(world);
var sessions = World.Create<ISessionManager>(world);
var devices = World.Create<IDeviceManager>(world);
var library = World.Create<ILibraryManager>(world);
var network = World.Create<INetworkManager>(world);
var pluginManager = World.Create<IPluginManager>(world);
var displayPrefs = World.Create<MediaBrowser.Controller.IDisplayPreferencesManager>(world);
var requestServices = new OneService(typeof(MediaBrowser.Controller.IDisplayPreferencesManager), displayPrefs);
requestServices.Add(typeof(IPluginManager), pluginManager);

void ResetLimits()
{
    foreach (var f in rlType.GetFields(Any).Where(f => f.FieldType == rlType))
    {
        var attempts = rlType.GetField("_attempts", Any).GetValue(f.GetValue(null));
        attempts.GetType().GetMethod("Clear").Invoke(attempts, null);
    }
    var budget = asm.GetType("Jellyfin.Plugin.Homestead.Controllers.PinBudget", true);
    foreach (var id in world.Users.Keys) budget.GetMethod("End", Any)?.Invoke(null, new object[] { id });
}

(int status, string message, string refusal, object value) Call(Type type, string method, Guid caller, object[] args = null,
    Dictionary<string, object> body = null, string token = "t")
{
    var route = type.GetMethod(method);
    if (route == null) return (-404, "no route " + method, null, null);
    var ctor = type.GetConstructors().First();
    var c = (ControllerBase)ctor.Invoke(ctor.GetParameters().Select(p =>
        p.ParameterType == typeof(IUserManager) ? users
        : p.ParameterType == typeof(ISessionManager) ? sessions
        : p.ParameterType == typeof(IDeviceManager) ? devices
        : p.ParameterType == typeof(ILibraryManager) ? library
        : p.ParameterType == typeof(INetworkManager) ? network
        : p.ParameterType == typeof(IPluginManager) ? pluginManager
        : p.ParameterType.Name.StartsWith("ILogger") ? Activator.CreateInstance(typeof(NullLogger<>).MakeGenericType(type))
        : (object)null).ToArray());
    var claims = caller == Guid.Empty ? new List<Claim>() : new List<Claim> { new Claim("Jellyfin-UserId", caller.ToString()) };
    if (token != null) claims.Add(new Claim("Jellyfin-Token", token));
    var http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")) };
    http.Connection.RemoteIpAddress = System.Net.IPAddress.Parse("203.0.113.7");
    http.Request.Headers["Authorization"] = "MediaBrowser Client=\"Jellyfin Web\", Device=\"Chrome\", DeviceId=\"web-1\", Version=\"12.4.0\", Token=\"" + token + "\"";
    http.RequestServices = requestServices;
    c.ControllerContext = new ControllerContext { HttpContext = http };
    var invokeArgs = args ?? route.GetParameters().Select(p =>
    {
        if (p.ParameterType.IsValueType) return Activator.CreateInstance(p.ParameterType);
        if (p.ParameterType == typeof(string)) return null;
        var req = Activator.CreateInstance(p.ParameterType);
        foreach (var kv in body ?? new Dictionary<string, object>())
            p.ParameterType.GetProperty(kv.Key)?.SetValue(req, kv.Value);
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
        _ => (-1, inner?.GetType().Name, refusal, inner),
    };
}

// The household: a main account with a household PIN, a Full profile and a Restricted one.
// Another household with its own Restricted profile, and an account in no household.
var MAIN = Guid.NewGuid(); world.Add(MAIN, "Alex");
var FULL = Guid.NewGuid(); world.Add(FULL, "Alex_maya");
var KID = Guid.NewGuid(); world.Add(KID, "Alex_sam");
Map(MAIN, MAIN, pin: "1111", name: "Alex");
Map(FULL, MAIN, type: "Full", name: "Maya");
Map(KID, MAIN, type: "Restricted", name: "Sam");
var OTHER = Guid.NewGuid(); world.Add(OTHER, "Robin");
var OTHERKID = Guid.NewGuid(); world.Add(OTHERKID, "Robin_lee");
Map(OTHER, OTHER);
Map(OTHERKID, OTHER, type: "Restricted", name: "Lee");
var ADMIN = Guid.NewGuid(); world.Add(ADMIN, "Admin"); world.Admins.Add(ADMIN);
var LONER = Guid.NewGuid(); world.Add(LONER, "Sam");

byte[] Starter(string slug)
{
    using var s = asm.GetManifestResourceStream("Jellyfin.Plugin.Homestead.StarterAvatars." + slug + ".png");
    using var ms = new MemoryStream(); s.CopyTo(ms); return ms.ToArray();
}
string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();
var fox = Starter("fox"); var bear = Starter("bear");
var photo = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 9, 9, 9 };

// ── 1. One picture everywhere ────────────────────────────────────────────────
Console.WriteLine();
Console.WriteLine("── 1. A built-in avatar is the account's Jellyfin picture too ──");
{
    var apply = sync.GetMethod("ApplyAsync", Any);
    string Run(Guid id, byte[] png)
    {
        var t = (Task)apply.Invoke(null, new object[] { users, userDir, id, png, NullLogger.Instance });
        t.GetAwaiter().GetResult();
        return t.GetType().GetProperty("Result").GetValue(t).ToString();
    }
    byte[] Pic(Guid id) => world.Users[id].ProfileImage == null ? null : File.ReadAllBytes(world.Users[id].ProfileImage.Path);

    var known = (IDictionary)sync.GetProperty("KnownAvatars", Any).GetValue(null);
    var json = File.ReadAllText(Path.Combine(root, "Web", "starter-avatars", "avatars.json"));
    var jsonHashes = System.Text.RegularExpressions.Regex.Matches(json, "\"sha256\": \"([0-9a-f]{64})\"").Select(m => m.Groups[1].Value).ToHashSet();
    Ok("it knows every built-in avatar by the hash in avatars.json (48 and sunrise)",
       known.Count == 49 && jsonHashes.SetEquals(known.Keys.Cast<string>()), known.Count + " / " + jsonHashes.Count);

    Ok("no Jellyfin picture: the avatar is set", Run(KID, fox) == "Set", "");
    Ok("  as the avatar's exact bytes", Pic(KID)?.SequenceEqual(fox) == true);
    Ok("  in Jellyfin's folder for that account, profile.png",
       world.Users[KID].ProfileImage.Path == Path.Combine(userDir, "Alex_sam", "profile.png"), world.Users[KID].ProfileImage?.Path);
    Ok("  saved through UpdateUserAsync", world.Updated.Contains(KID));
    Ok("the same avatar again: nothing to do", Run(KID, fox) == "AlreadyThere");
    Ok("another built-in avatar there: replaced", Run(KID, bear) == "Replaced" && Pic(KID).SequenceEqual(bear));
    Ok("  the old picture was cleared first", world.Cleared.Contains(KID));

    var photoPath = Path.Combine(userDir, "Alex_maya", "profile.jpg");
    Directory.CreateDirectory(Path.GetDirectoryName(photoPath));
    File.WriteAllBytes(photoPath, photo);
    world.Users[FULL].ProfileImage = new Jellyfin.Database.Implementations.Entities.ImageInfo(photoPath);
    Ok("someone's own photo: kept", Run(FULL, fox) == "KeptOwnPhoto" && File.ReadAllBytes(world.Users[FULL].ProfileImage.Path).SequenceEqual(photo));
    Ok("an uploaded picture that isn't a built-in avatar changes nothing", Run(OTHER, photo) == "NotBuiltIn" && world.Users[OTHER].ProfileImage == null);

    var clear = sync.GetMethod("ClearIfBuiltInAsync", Any);
    bool Clear(Guid id) { var t = (Task<bool>)clear.Invoke(null, new object[] { users, id, NullLogger.Instance }); return t.GetAwaiter().GetResult(); }
    Ok("removing the Homestead picture clears a built-in Jellyfin picture", Clear(KID) && world.Users[KID].ProfileImage == null);
    Ok("but never someone's own photo", !Clear(FULL) && world.Users[FULL].ProfileImage != null);

    // Start-up: a row whose stored Homestead picture is a built-in avatar.
    var folder = Path.Combine(tempDir, "plugins", "Homestead");
    Directory.CreateDirectory(folder);
    File.WriteAllBytes(Path.Combine(folder, KID + ".png"), fox);
    Set(RowOf(KID), "ProfileImage", "/plugins/homestead/image/" + KID + "?k=" + new string('a', 32) + "&v=1");
    var stored = asm.GetType("Jellyfin.Plugin.Homestead.Controllers.ProfilesBaseController", true).GetMethod("StoredPictureBytes", Any);
    var syncAll = sync.GetMethod("SyncAllAsync", Any);
    Func<Guid, byte[]> read = id => (byte[])stored.Invoke(null, new object[] { id });
    var t3 = (Task<int>)syncAll.Invoke(null, new object[] { users, userDir, mappings.Cast<Jellyfin.Plugin.Homestead.Configuration.ProfileMapping>().ToList(), read, NullLogger.Instance });
    Ok("at start-up, a profile that chose an avatar before 1.1.1 gets it as its Jellyfin picture", t3.GetAwaiter().GetResult() == 1 && Pic(KID)?.SequenceEqual(fox) == true);
    var boot = File.ReadAllText(Path.Combine(root, "Injection", "ProfilesBootstrapTask.cs"));
    Ok("  the bootstrap runs it", boot.Contains("SyncJellyfinPictures();"));

    // /list: the main account's Jellyfin picture when Homestead has none.
    world.Users[MAIN].ProfileImage = new Jellyfin.Database.Implementations.Entities.ImageInfo(Path.Combine(userDir, "Alex", "profile.png"));
    var list = Call(ctrlType, "GetProfiles", MAIN);
    var rows = ((IEnumerable)list.value).Cast<object>().ToList();
    var mainImage = (string)Get(rows.First(r => (Guid)Get(r, "ProfileUserId") == MAIN), "ProfileImage");
    Ok("/list sends the main account's Jellyfin picture when its row has none",
       mainImage == "/Users/" + MAIN.ToString("N") + "/Images/Primary?tag=tag-" + MAIN.ToString("N"), mainImage);
    var kidImage = (string)Get(rows.First(r => (Guid)Get(r, "ProfileUserId") == KID), "ProfileImage");
    Ok("  a profile keeps its Homestead picture", kidImage != null && kidImage.StartsWith("/plugins/homestead/image/"), kidImage);

    // /update with what /list sent back: unchanged, never a 400.
    ResetLimits();
    var upd = Call(ctrlType, "UpdateProfile", MAIN, body: new()
    {
        ["ProfileId"] = MAIN, ["ProfileName"] = "Alex", ["MasterPin"] = "1111",
        ["ProfileImage"] = mainImage,
    });
    Ok("/update with the Jellyfin picture's address sent back: 200, the row's picture unchanged",
       upd.status == 200 && Get(RowOf(MAIN), "ProfileImage") == null, upd.status + " " + upd.message);

    // me/picture by id.
    world.Users[OTHERKID].ProfileImage = null;
    ResetLimits();
    var me = Call(ctrlType, "SetOwnPicture", OTHERKID, body: new() { ["AvatarLibraryId"] = "starter-owl" });
    Ok("me/picture takes a built-in avatar by id: 200", me.status == 200, me.status + " " + me.message);
    Ok("  stored byte for byte", File.ReadAllBytes(Directory.GetFiles(folder, OTHERKID + ".*")[0]).SequenceEqual(Starter("owl")));
    Ok("  and it is the account's Jellyfin picture too", Pic(OTHERKID)?.SequenceEqual(Starter("owl")) == true);
    var bad = Call(ctrlType, "SetOwnPicture", OTHERKID, body: new() { ["AvatarLibraryId"] = "starter-nonsense" });
    Ok("  an unknown id: 400", bad.status == 400, bad.status + " " + bad.message);
}

// ── 1b. The synced avatar choice the apps read ───────────────────────────────
Console.WriteLine();
Console.WriteLine("── 1b. The profile's synced avatar choice (DisplayPreferences starkfin-profile) ──");
{
    var keys = asm.GetType("Jellyfin.Plugin.Homestead.Auth.AvatarKeySync", true);
    var itemId = (Guid)keys.GetProperty("ItemId", Any).GetValue(null);
    Ok("kept where the apps keep it: starkfin-profile, as Jellyfin files that id",
       itemId == (Guid)typeof(MediaBrowser.Common.Plugins.BasePlugin).Assembly.GetTypes()
           .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static))
           .First(m => m.Name == "GetMD5" && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == typeof(string))
           .Invoke(null, new object[] { "starkfin-profile" }), itemId.ToString());
    Dictionary<string, string> PrefsOf(Guid id) => world.Prefs.TryGetValue((id, itemId, "starkfin"), out var d) ? d : null;
    long Stamp(Guid id) => long.TryParse(PrefsOf(id)?.GetValueOrDefault("avatarChanged"), out var v) ? v : -1;

    // The main account chooses Kids' picture (/update): Kids' own prefs get the key.
    world.Prefs[(KID, itemId, "starkfin")] = new Dictionary<string, string> { ["avatar"] = "bear", ["avatarChanged"] = "1000", ["theme"] = "dark", ["empty"] = null };
    ResetLimits();
    var before = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    var up = Call(ctrlType, "UpdateProfile", MAIN, body: new()
    {
        ["ProfileId"] = KID, ["ProfileName"] = "Sam", ["MasterPin"] = "1111", ["AvatarLibraryId"] = "starter-owl",
    });
    Ok("/update with a built-in avatar: 200", up.status == 200, up.status + " " + up.message);
    Ok("  the profile's own prefs say avatar = its id", PrefsOf(KID)?.GetValueOrDefault("avatar") == "owl", string.Join(",", PrefsOf(KID) ?? new()));
    Ok("  stamped with the time of the choice, Unix milliseconds", Stamp(KID) >= before && Stamp(KID) <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 1000, Stamp(KID).ToString());
    Ok("  every other key kept, a null one included", PrefsOf(KID)?.GetValueOrDefault("theme") == "dark" && PrefsOf(KID).ContainsKey("empty") && PrefsOf(KID)["empty"] == null);
    Ok("  never the main account's prefs", PrefsOf(MAIN)?.GetValueOrDefault("avatar") == null);

    ResetLimits();
    var letter = Call(ctrlType, "UpdateProfile", MAIN, body: new()
    {
        ["ProfileId"] = KID, ["ProfileName"] = "Sam", ["MasterPin"] = "1111", ["ProfileImage"] = "",
    });
    Ok("Use a letter (the picture removed): avatar = \"\", stamped", letter.status == 200 && PrefsOf(KID)?.GetValueOrDefault("avatar") == "" && Stamp(KID) > 1000,
       letter.status + " " + letter.message + " " + string.Join(",", PrefsOf(KID) ?? new()));

    ResetLimits();
    var mine = Call(ctrlType, "SetOwnPicture", OTHERKID, body: new() { ["AvatarLibraryId"] = "starter-fox" });
    Ok("me/picture (the profile's own choice, or a managed session's): avatar = its id",
       mine.status == 200 && PrefsOf(OTHERKID)?.GetValueOrDefault("avatar") == "fox" && Stamp(OTHERKID) > 1000, mine.status + " " + string.Join(",", PrefsOf(OTHERKID) ?? new()));

    // Start-up seed.
    var seedAll = keys.GetMethod("SeedAll", Any);
    var stored = asm.GetType("Jellyfin.Plugin.Homestead.Controllers.ProfilesBaseController", true).GetMethod("StoredPictureBytes", Any);
    Func<Guid, byte[]> read = id => (byte[])stored.Invoke(null, new object[] { id });
    int Seed() => (int)seedAll.Invoke(null, new object[] { displayPrefs, users, mappings.Cast<Jellyfin.Plugin.Homestead.Configuration.ProfileMapping>().ToList(), read, NullLogger.Instance });

    var folder = Path.Combine(tempDir, "plugins", "Homestead");
    File.WriteAllBytes(Path.Combine(folder, FULL + ".png"), Starter("panda"));
    world.Prefs.Remove((FULL, itemId, "starkfin"));
    world.Prefs[(OTHERKID, itemId, "starkfin")] = new Dictionary<string, string> { ["avatar"] = "", ["avatarChanged"] = "5", ["keep"] = "1" };
    world.Prefs[(KID, itemId, "starkfin")] = new Dictionary<string, string> { ["avatar"] = "bear", ["avatarChanged"] = "7" };
    world.Users[OTHER].ProfileImage = null;
    var n = Seed();
    Ok("at start-up, a profile with a built-in avatar and no key is seeded with its id", PrefsOf(FULL)?.GetValueOrDefault("avatar") == "panda", string.Join(",", PrefsOf(FULL) ?? new()));
    Ok("  stamped \"0\", so a device's real choice always wins", PrefsOf(FULL)?.GetValueOrDefault("avatarChanged") == "0");
    Ok("  an existing key is never overwritten, empty included",
       PrefsOf(OTHERKID)["avatar"] == "" && PrefsOf(OTHERKID)["avatarChanged"] == "5" && PrefsOf(OTHERKID)["keep"] == "1"
       && PrefsOf(KID)["avatar"] == "bear" && PrefsOf(KID)["avatarChanged"] == "7");
    var writes = world.PrefWrites;
    Ok("  and run again, nothing more is written", Seed() == 0 && world.PrefWrites == writes, n + " then " + world.PrefWrites + " vs " + writes);

    var sunriseOwner = Guid.NewGuid(); world.Add(sunriseOwner, "Alex_old");
    Map(sunriseOwner, MAIN, name: "Old");
    File.WriteAllBytes(Path.Combine(folder, sunriseOwner + ".png"), Starter("sunrise"));
    Seed();
    Ok("  a retired avatar (sunrise) is never written anywhere new", PrefsOf(sunriseOwner) == null);
    mappings.Remove(RowOf(sunriseOwner));
    File.Delete(Path.Combine(folder, sunriseOwner + ".png"));

    var boot = File.ReadAllText(Path.Combine(root, "Injection", "ProfilesBootstrapTask.cs"));
    Ok("  the bootstrap runs it", boot.Contains("AvatarKeySync.SeedAll("));
}

// ── 1c. The first-use avatar step ────────────────────────────────────────────
Console.WriteLine();
Console.WriteLine("── 1c. The first-use avatar step (me/first-avatar, me/avatar-suggestion) ──");
{
    var keys = asm.GetType("Jellyfin.Plugin.Homestead.Auth.AvatarKeySync", true);
    var itemId = (Guid)keys.GetProperty("ItemId", Any).GetValue(null);
    Dictionary<string, string> PrefsOf(Guid id) => world.Prefs.TryGetValue((id, itemId, "starkfin"), out var d) ? d : null;
    var folder = Path.Combine(tempDir, "plugins", "Homestead");
    void NoPicture(Guid id)
    {
        foreach (var f in Directory.GetFiles(folder, id + "*")) File.Delete(f);
        world.Users[id].ProfileImage = null;
    }
    (bool ask, string reason, string avatar, string suggested) First(Guid who, bool keep = false)
    {
        var r = Call(ctrlType, "FirstAvatar", who, body: keep ? new Dictionary<string, object> { ["KeepLetter"] = true } : null);
        if (r.status != 200) return (false, "status " + r.status + " " + r.message, null, null);
        var v = r.value;
        return ((bool)Get(v, "Ask"), (string)Get(v, "Reason"), (string)Get(v, "AvatarId"), (string)Get(v, "Suggested"));
    }

    // 1. A synced choice, empty included: nothing to do.
    world.Prefs[(KID, itemId, "starkfin")] = new Dictionary<string, string> { ["avatar"] = "", ["avatarChanged"] = "9" };
    var a = First(KID);
    Ok("a synced choice, empty included: not asked", !a.ask && a.reason == "chosen" && PrefsOf(KID)["avatarChanged"] == "9", a.reason);

    // 2. Its picture is a built-in avatar: adopted, seeded "0".
    world.Prefs.Remove((FULL, itemId, "starkfin"));
    NoPicture(FULL);
    File.WriteAllBytes(Path.Combine(folder, FULL + ".png"), Starter("frog"));
    var b = First(FULL);
    Ok("its picture is a built-in avatar: adopted, not asked", !b.ask && b.reason == "adopted" && b.avatar == "starter-frog", b.reason + " " + b.avatar);
    Ok("  and seeded, stamped \"0\"", PrefsOf(FULL)?.GetValueOrDefault("avatar") == "frog" && PrefsOf(FULL)?.GetValueOrDefault("avatarChanged") == "0");

    // 3. Its own photo on the server: "" written, not asked.
    world.Prefs.Remove((FULL, itemId, "starkfin"));
    NoPicture(FULL);
    var photoPath = Path.Combine(userDir, "Alex_maya", "own.jpg");
    Directory.CreateDirectory(Path.GetDirectoryName(photoPath));
    File.WriteAllBytes(photoPath, photo);
    world.Users[FULL].ProfileImage = new Jellyfin.Database.Implementations.Entities.ImageInfo(photoPath);
    var c = First(FULL);
    Ok("its own photo on the server: avatar = \"\" (use my picture), not asked", !c.ask && c.reason == "photo" && PrefsOf(FULL)?.GetValueOrDefault("avatar") == ""
       && long.Parse(PrefsOf(FULL)["avatarChanged"]) > 1000, c.reason + " " + string.Join(",", PrefsOf(FULL) ?? new()));

    // 4. Nothing: ask, with a suggestion no one else in the household uses.
    world.Prefs.Remove((FULL, itemId, "starkfin"));
    NoPicture(FULL);
    var d = First(FULL);
    Ok("nothing says what its picture is: asked", d.ask && d.reason == "ask" && PrefsOf(FULL) == null, d.reason);
    Ok("  with a built-in avatar to preselect", d.suggested != null && d.suggested.StartsWith("starter-") && d.suggested != "starter-sunrise", d.suggested);

    // The suggestion avoids what the household uses: give every offered avatar but one to
    // the household's prefs, and the one left is the one suggested, every time.
    var offered = ((IEnumerable)asm.GetType("Jellyfin.Plugin.Homestead.Configuration.StarterAvatars", true).GetProperty("Offered").GetValue(null))
        .Cast<object>().Select(o => (string)o.GetType().GetField("Item1").GetValue(o)).ToList();
    var spare = offered.Last();
    var filler = new List<Guid>();
    foreach (var slug in offered.Take(offered.Count - 1))
    {
        var id = Guid.NewGuid(); world.Add(id, "Alex_" + slug); Map(id, MAIN, name: slug);
        world.Prefs[(id, itemId, "starkfin")] = new Dictionary<string, string> { ["avatar"] = slug, ["avatarChanged"] = "1" };
        filler.Add(id);
    }
    var picks = Enumerable.Range(0, 5).Select(_ => (string)Get(Call(ctrlType, "GetAvatarSuggestion", FULL).value, "AvatarId")).Distinct().ToList();
    Ok("  one no one else in the household uses (Add profile gets the same)", picks.Count == 1 && picks[0] == "starter-" + spare, string.Join(",", picks));
    var otherHouse = (string)Get(Call(ctrlType, "GetAvatarSuggestion", OTHERKID).value, "AvatarId");
    Ok("  another household's choices don't count", otherHouse != null && otherHouse.StartsWith("starter-"), otherHouse);
    foreach (var id in filler) { mappings.Remove(RowOf(id)); world.Prefs.Remove((id, itemId, "starkfin")); }

    // Keep my letter (and Back).
    var e = First(FULL, keep: true);
    Ok("Keep my letter: avatar = \"\", stamped, never asked again", e.reason == "kept" && PrefsOf(FULL)?.GetValueOrDefault("avatar") == "" && First(FULL).reason == "chosen", e.reason);

    // 1.1.2.4: an account in no household that isn't an administrator is a
    // household of one and gets the step; an administrator outside a household doesn't.
    var outsider = Guid.NewGuid(); world.Add(outsider, "Nobody");
    var r = Call(ctrlType, "FirstAvatar", outsider);
    Ok("an ordinary account outside a household (a household of one): asked, not refused", r.status == 200, r.status + "");
    var adminOutsider = Guid.NewGuid(); world.Add(adminOutsider, "Root"); world.Admins.Add(adminOutsider);
    r = Call(ctrlType, "FirstAvatar", adminOutsider);
    Ok("an administrator outside a household: refused", r.status == 403, r.status + "");
}

// ── 1b. Extra menu items, kept for the household (1.1.3) ───────────
Console.WriteLine();
Console.WriteLine("── 1b. Extra menu items, kept for the household (1.1.3) ──────");
{
    ResetLimits();
    var seenType = asm.GetType("Jellyfin.Plugin.Homestead.Models.MenuItemSeen", true);
    var listType = typeof(List<>).MakeGenericType(seenType);
    object Items(params (string key, string name, string plugin, string where)[] items)
    {
        var l = (IList)Activator.CreateInstance(listType);
        foreach (var (k, n, pl, w) in items)
        {
            var o = Activator.CreateInstance(seenType);
            seenType.GetProperty("Key").SetValue(o, k); seenType.GetProperty("Name").SetValue(o, n);
            seenType.GetProperty("Plugin").SetValue(o, pl); seenType.GetProperty("Where").SetValue(o, w);
            l.Add(o);
        }
        return l;
    }
    (int status, string refusal) Report(Guid who, object items) { var r = Call(manageType, "ReportHouseholdMenuItems", who, body: new() { ["Items"] = items }); return (r.status, r.refusal); }
    List<string> Keys(Guid who) { var r = Call(manageType, "GetHouseholdMenuItems", who); return r.status != 200 ? null : ((IEnumerable)r.value).Cast<object>().Select(o => (string)Get(o, "Key") + "=" + (string)Get(o, "Name")).ToList(); }

    Ok("nothing learnt yet: an empty list", Keys(MAIN)?.Count == 0);
    var r1 = Report(MAIN, Items(("drawer:.je-nav-bookmarks-item", "Bookmarks", "Jellyfin Enhanced", "drawer"), ("dropdown:#jellyfinEnhancedUserMenuLink", "Jellyfin Enhanced", "Jellyfin Enhanced", "dropdown")));
    Ok("the main account's browser reports what it sees: 204", r1.status == 204, r1.status + "");
    var r2 = Report(FULL, Items(("menu:#customTabsLink", "Custom Tabs", "Custom Tabs", "menu")));
    Ok("  a Full profile's too", r2.status == 204);
    var fromFull = Keys(FULL);
    Ok("the union is listed for the household, on any device (main or Full)", Keys(MAIN)?.Count == 3 && fromFull?.Count == 3
        && fromFull.Contains("menu:#customTabsLink=Custom Tabs") && fromFull.Contains("drawer:.je-nav-bookmarks-item=Bookmarks"), string.Join(",", fromFull ?? new List<string>()));
    Report(MAIN, Items(("drawer:.je-nav-bookmarks-item", "Saved", "Jellyfin Enhanced", "drawer")));
    Ok("  a changed name is updated, nothing removed", Keys(MAIN).Contains("drawer:.je-nav-bookmarks-item=Saved") && Keys(MAIN).Count == 3);
    Report(MAIN, Items(("dropdown:#jpf-dropdown-switch", "Switch Profile", "", "dropdown"), ("menu:.profiles-x", "X", "", "menu"),
        ("other:#thing", "Thing", "", "menu"), ("drawer:#nameless", "", "", "drawer"), ("drawer:#" + new string('a', 300), "Long", "", "drawer")));
    Ok("  Homestead's own elements, keys the web doesn't make, nameless and overlong ones: dropped", Keys(MAIN).Count == 3, string.Join(",", Keys(MAIN)));
    Report(MAIN, Items(("header:#/", "8d124dca463f", "", "header"), ("drawer:#/", "Home", "", "drawer")));
    Ok("  1.1.7: Jellyfin's own home link (header:#/, drawer:#/), which 1.1.5 learnt: dropped", Keys(MAIN).Count == 3 && !Keys(MAIN).Any(k => k.StartsWith("header:#/") || k.StartsWith("drawer:#/")), string.Join(",", Keys(MAIN)));
    {
        // One a 1.1.5 server already stored is not listed.
        var itemT = asm.GetType("Jellyfin.Plugin.Homestead.Configuration.LearntMenuItem", true);
        var stored = Activator.CreateInstance(itemT);
        itemT.GetProperty("MasterUserId").SetValue(stored, MAIN); itemT.GetProperty("Key").SetValue(stored, "header:#/");
        itemT.GetProperty("Name").SetValue(stored, "8d124dca463f"); itemT.GetProperty("Where").SetValue(stored, "header");
        var learnt = (IList)cfgType.GetProperty("LearntMenuItems").GetValue(config);
        learnt.Add(stored);
        Ok("  and one a 1.1.5 server already stored isn't listed", !Keys(MAIN).Any(k => k.StartsWith("header:#/")), string.Join(",", Keys(MAIN)));
        learnt.Remove(stored);
        // And a profile saved with it allowed (1.1.5 offered it) keeps only the rest.
        var kidRow = RowOf(KID);
        var before = Get(kidRow, "AllowedMenuItems") as List<string>;
        ResetLimits();
        var saved = Call(ctrlType, "UpdateProfile", MAIN, body: new()
        {
            ["ProfileId"] = KID, ["ProfileName"] = "Sam", ["MasterPin"] = "1111",
            ["AllowedMenuItems"] = new List<string> { "header:#/", "tab:2" },
        });
        var allowedNow = Get(RowOf(KID), "AllowedMenuItems") as List<string>;
        Ok("  a profile's allowed items never keep header:#/ (/update drops it)", saved.status == 200 && allowedNow != null && allowedNow.SequenceEqual(new[] { "tab:2" }),
            saved.status + " " + saved.message + " " + string.Join(",", allowedNow ?? new List<string>()));
        kidRow.GetType().GetProperty("AllowedMenuItems").SetValue(RowOf(KID), before);
        ResetLimits();
    }
    Ok("another household's list is its own", Keys(OTHER)?.Count == 0);
    var kidR = Report(KID, Items(("drawer:#kidthing", "Kid", "", "drawer")));
    Ok("a Restricted profile may neither report nor read: 403 manage-not-allowed", kidR.status == 403 && kidR.refusal == "manage-not-allowed"
        && Call(manageType, "GetHouseholdMenuItems", KID).status == 403 && !Keys(MAIN).Any(k => k.StartsWith("drawer:#kidthing")));
    Ok("  nor an administrator outside a household", Call(manageType, "GetHouseholdMenuItems", ADMIN).status == 403 && Report(ADMIN, Items(("drawer:#a", "A", "", "drawer"))).status == 403);
    // 1.1.5 a plugin's home tab and header item are learnt too.
    Report(LONER, Items(("tab:2", "Review Tab", "", "tab"), ("header:#somePluginLink", "Plugin Page", "", "header")));
    Ok("1.1.5: a plugin's home tab (tab:2) and header item are kept for the household", Keys(LONER)?.Contains("tab:2=Review Tab") == true && Keys(LONER).Contains("header:#somePluginLink=Plugin Page"),
        string.Join(",", Keys(LONER) ?? new List<string>()));
    // 1.1.5 an ordinary account in no household is a household of one, as for me/picture.
    var lonerReport = Report(LONER, Items(("drawer:#lonething", "Lone", "", "drawer")));
    Ok("an ordinary account in no household (a household of one) reports: 204, kept as its own", lonerReport.status == 204
        && Keys(LONER)?.Contains("drawer:#lonething=Lone") == true && !Keys(MAIN).Any(k => k.StartsWith("drawer:#lonething")), lonerReport.status + "");
    // 1.1.7 browsing never makes a household row.
    Ok("1.1.7: a household of one's reports keep only the list: no Homestead row (ProfileMapping) for it",
        !mappings.Cast<object>().Any(m => (Guid)Get(m, "ProfileUserId") == LONER || (Guid)Get(m, "MasterUserId") == LONER));
    {
        // 1.1.7: LastSeen, the 30-day list, the 90-day prune, and Forget.
        var learnt = (IList)cfgType.GetProperty("LearntMenuItems").GetValue(config);
        var itemT = asm.GetType("Jellyfin.Plugin.Homestead.Configuration.LearntMenuItem", true);
        object Stored(Guid main, string key) => learnt.Cast<object>().FirstOrDefault(i => (Guid)Get(i, "MasterUserId") == main && (string)Get(i, "Key") == key);
        DateTime Seen(Guid main, string key) => (DateTime)Get(Stored(main, key), "LastSeen");
        ResetLimits();
        Ok("a report stamps LastSeen (UTC, now)", Math.Abs((DateTime.UtcNow - Seen(MAIN, "menu:#customTabsLink")).TotalMinutes) < 5,
            Seen(MAIN, "menu:#customTabsLink").ToString("o"));
        var listed = (IEnumerable)Call(manageType, "GetHouseholdMenuItems", MAIN).value;
        Ok("  and the list says it (LastSeen)", listed.Cast<object>().All(o => (DateTime)Get(o, "LastSeen") > DateTime.UtcNow.AddDays(-1)));
        var tenMin = DateTime.UtcNow.AddMinutes(-10);
        Set(Stored(MAIN, "menu:#customTabsLink"), "LastSeen", tenMin);
        Report(FULL, Items(("menu:#customTabsLink", "Custom Tabs", "Custom Tabs", "menu")));
        Ok("  seen again within 12 hours: LastSeen is left (no save per page load)", Seen(MAIN, "menu:#customTabsLink") == tenMin);
        Set(Stored(MAIN, "menu:#customTabsLink"), "LastSeen", DateTime.UtcNow.AddDays(-31));
        Ok("an item not seen for 31 days isn't listed", !Keys(MAIN).Any(k => k.StartsWith("menu:#customTabsLink")), string.Join(",", Keys(MAIN)));
        Report(FULL, Items(("menu:#customTabsLink", "Custom Tabs", "Custom Tabs", "menu")));
        Ok("  seen again: LastSeen is refreshed and it's listed again", Keys(MAIN).Contains("menu:#customTabsLink=Custom Tabs")
            && Seen(MAIN, "menu:#customTabsLink") > DateTime.UtcNow.AddMinutes(-5));
        // The prune: 91 days goes; 89 days stays; 1.1.9: one with no LastSeen (stored before 1.1.7) is stamped and stays.
        void Add(Guid main, string key, DateTime seen)
        {
            var it = Activator.CreateInstance(itemT);
            itemT.GetProperty("MasterUserId").SetValue(it, main); itemT.GetProperty("Key").SetValue(it, key);
            itemT.GetProperty("Name").SetValue(it, key); itemT.GetProperty("Where").SetValue(it, "drawer");
            if (seen != default) itemT.GetProperty("LastSeen").SetValue(it, seen);
            learnt.Add(it);
        }
        Add(MAIN, "drawer:#old91", DateTime.UtcNow.AddDays(-91));
        Add(MAIN, "drawer:#old89", DateTime.UtcNow.AddDays(-89));
        Add(OTHER, "drawer:#before117", default);
        Report(LONER, Items(("drawer:#lonething", "Lone", "", "drawer")));
        Ok("any report removes every household's items not seen for 90 days",
            Stored(MAIN, "drawer:#old91") == null && Stored(MAIN, "drawer:#old89") != null);
        Ok("  1.1.9: one with no LastSeen (before 1.1.7) is kept, stamped now (1.1.8 removed them)",
            Stored(OTHER, "drawer:#before117") != null && Math.Abs((DateTime.UtcNow - Seen(OTHER, "drawer:#before117")).TotalMinutes) < 5);
        learnt.Remove(Stored(OTHER, "drawer:#before117"));
        Ok("  one seen 30 to 90 days ago is kept but not listed", !Keys(MAIN).Any(k => k.StartsWith("drawer:#old89")));
        Add(MAIN, "drawer:#old100", DateTime.UtcNow.AddDays(-100));
        var prune = manageType.GetMethod("PruneLearntMenuItems", Any);
        var gone = (int)prune.Invoke(null, new object[] { config, DateTime.UtcNow });
        Ok("  the same prune runs once at start-up (LearntMenuItemPrune, registered)", gone == 1 && Stored(MAIN, "drawer:#old100") == null
            && asm.GetType("Jellyfin.Plugin.Homestead.Auth.LearntMenuItemPrune", true).GetInterfaces().Any(i => i.Name == "IHostedService")
            && File.ReadAllText(Path.Combine(root, "Configuration", "PluginServiceRegistrator.cs")).Contains("AddHostedService<LearntMenuItemPrune>()"));
        learnt.Remove(Stored(MAIN, "drawer:#old89"));

        // 1.1.9 (1.1.8 live, 8 Dec): a configuration saved by 1.1.4, read as Jellyfin reads it.
        {
            Guid M4 = Guid.NewGuid(), K4 = Guid.NewGuid();
            var xml = "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<PluginConfiguration xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\">"
                + "<Mappings>"
                + $"<ProfileMapping><ProfileUserId>{M4}</ProfileUserId><MasterUserId>{M4}</MasterUserId><ProfileName>Main</ProfileName></ProfileMapping>"
                + $"<ProfileMapping><ProfileUserId>{K4}</ProfileUserId><MasterUserId>{M4}</MasterUserId><ProfileName>Kid</ProfileName><ProfileType>Restricted</ProfileType>"
                + "<AllowedMenuItems><string>drawer:.je-nav-bookmarks-item</string></AllowedMenuItems></ProfileMapping>"
                + "</Mappings><LearntMenuItems>"
                + $"<LearntMenuItem><MasterUserId>{M4}</MasterUserId><Key>drawer:.je-nav-bookmarks-item</Key><Name>Bookmarks</Name><Plugin>Jellyfin Enhanced</Plugin><Where>drawer</Where></LearntMenuItem>"
                + $"<LearntMenuItem><MasterUserId>{M4}</MasterUserId><Key>dropdown:#jellyfinEnhancedUserMenuLink</Key><Name>Jellyfin Enhanced</Name><Plugin>Jellyfin Enhanced</Plugin><Where>dropdown</Where></LearntMenuItem>"
                + "</LearntMenuItems></PluginConfiguration>";
            var ser = new System.Xml.Serialization.XmlSerializer(cfgType);
            object old;
            using (var rd = System.Xml.XmlReader.Create(new StringReader(xml))) old = ser.Deserialize(rd);
            var oldItems = ((IList)cfgType.GetProperty("LearntMenuItems").GetValue(old)).Cast<object>().ToList();
            Ok("1.1.9: a 1.1.4 configuration loads with its 2 learnt items, no LastSeen (the default)", oldItems.Count == 2 && oldItems.All(i => (DateTime)Get(i, "LastSeen") == default));
            var at = DateTime.UtcNow;
            var stamp = manageType.GetMethod("StampUnseenLearntMenuItems", Any);
            var stampedN = (int)stamp.Invoke(null, new object[] { old, at });
            var goneN = (int)prune.Invoke(null, new object[] { old, at });
            var kept = ((IList)cfgType.GetProperty("LearntMenuItems").GetValue(old)).Cast<object>().ToList();
            Ok("  the start-up pass stamps both with the load time and prunes neither", stampedN == 2 && goneN == 0 && kept.Count == 2 && kept.All(i => (DateTime)Get(i, "LastSeen") == at),
                stampedN + " stamped, " + goneN + " gone");
            var kidOld = ((IEnumerable)cfgType.GetProperty("Mappings").GetValue(old)).Cast<object>().First(m => (Guid)Get(m, "ProfileUserId") == K4);
            Ok("  the kid's allowed entry pointing at one stays", (Get(kidOld, "AllowedMenuItems") as List<string>)?.SequenceEqual(new[] { "drawer:.je-nav-bookmarks-item" }) == true);
            var sw = new StringWriter();
            ser.Serialize(sw, old);
            object again;
            using (var rd = System.Xml.XmlReader.Create(new StringReader(sw.ToString()))) again = ser.Deserialize(rd);
            var againItems = ((IList)cfgType.GetProperty("LearntMenuItems").GetValue(again)).Cast<object>().ToList();
            Ok("  saved and read again: the stamp is kept (so it ages from the upgrade, pruned only 90 days on)", againItems.Count == 2
                && againItems.All(i => Math.Abs(((DateTime)Get(i, "LastSeen") - at).TotalSeconds) < 1));
            Ok("  a second start-up changes nothing", (int)stamp.Invoke(null, new object[] { again, at.AddDays(1) }) == 0 && (int)prune.Invoke(null, new object[] { again, at.AddDays(1) }) == 0);
            Ok("  and 91 days on, unseen, they go (the allowed entry still stays)", (int)prune.Invoke(null, new object[] { again, at.AddDays(91) }) == 2
                && (Get(((IEnumerable)cfgType.GetProperty("Mappings").GetValue(again)).Cast<object>().First(m => (Guid)Get(m, "ProfileUserId") == K4), "AllowedMenuItems") as List<string>)?.Count == 1);

            // The hosted service itself, on the plugin's configuration.
            Add(MAIN, "drawer:#from114", default);
            var svcT = asm.GetType("Jellyfin.Plugin.Homestead.Auth.LearntMenuItemPrune", true);
            var loggerT = typeof(Microsoft.Extensions.Logging.Abstractions.NullLogger<>).MakeGenericType(svcT);
            var svc = Activator.CreateInstance(svcT, loggerT.GetField("Instance").GetValue(null));
            ((Task)svcT.GetMethod("StartAsync").Invoke(svc, new object[] { System.Threading.CancellationToken.None })).Wait();
            Ok("  LearntMenuItemPrune at start-up keeps and stamps one with no LastSeen", Stored(MAIN, "drawer:#from114") != null
                && Math.Abs((DateTime.UtcNow - Seen(MAIN, "drawer:#from114")).TotalMinutes) < 5);
            // Not stamped yet (a pass hasn't run): listed, not hidden.
            Set(Stored(MAIN, "drawer:#from114"), "LastSeen", default(DateTime));
            Ok("  and one not stamped yet is listed", Keys(MAIN).Contains("drawer:#from114=drawer:#from114"));
            learnt.Remove(Stored(MAIN, "drawer:#from114"));
        }

        // Forget.
        ResetLimits();
        Report(OTHER, Items(("menu:#customTabsLink", "Custom Tabs", "Custom Tabs", "menu")));
        var kidRow = RowOf(KID);
        var allowedBefore = Get(kidRow, "AllowedMenuItems") as List<string>;
        Set(kidRow, "AllowedMenuItems", new List<string> { "menu:#customTabsLink" });
        (int status, string refusal) Forget(Guid who, string key) { var r = Call(manageType, "ForgetHouseholdMenuItem", who, body: new() { ["Key"] = key }); return (r.status, r.refusal); }
        var kidF = Forget(KID, "menu:#customTabsLink");
        Ok("Forget: a Restricted profile may not (403 manage-not-allowed)", kidF.status == 403 && kidF.refusal == "manage-not-allowed" && Keys(MAIN).Contains("menu:#customTabsLink=Custom Tabs"));
        Ok("  nor an administrator outside a household (403)", Forget(ADMIN, "menu:#customTabsLink").status == 403);
        Ok("  an empty key: 400", Forget(MAIN, "  ").status == 400);
        var f1 = Forget(FULL, "menu:#customTabsLink");
        Ok("  a Full profile (or the main account) forgets one: 204, not listed", f1.status == 204 && !Keys(MAIN).Any(k => k.StartsWith("menu:#customTabsLink")), f1.status + "");
        Ok("  another household's item with the same key stays", Keys(OTHER).Contains("menu:#customTabsLink=Custom Tabs"));
        Ok("  a profile that has it allowed keeps it allowed", (Get(RowOf(KID), "AllowedMenuItems") as List<string>)?.SequenceEqual(new[] { "menu:#customTabsLink" }) == true);
        Ok("  one not on the list: 204 (already forgotten)", Forget(MAIN, "menu:#customTabsLink").status == 204 && Forget(MAIN, "drawer:#never").status == 204);
        Report(MAIN, Items(("menu:#customTabsLink", "Custom Tabs", "Custom Tabs", "menu")));
        Ok("  a browser that still sees it reports it again", Keys(MAIN).Contains("menu:#customTabsLink=Custom Tabs"));
        Ok("  and the household of one forgets its own", Forget(LONER, "drawer:#lonething").status == 204 && !Keys(LONER).Any(k => k.StartsWith("drawer:#lonething"))
            && !mappings.Cast<object>().Any(m => (Guid)Get(m, "ProfileUserId") == LONER));
        Set(RowOf(KID), "AllowedMenuItems", allowedBefore);
        learnt.Remove(Stored(OTHER, "menu:#customTabsLink"));
        ResetLimits();
    }
    var many = Enumerable.Range(0, 70).Select(i => ("drawer:#item" + i, "Item " + i, "P", "drawer")).ToArray();
    Report(OTHER, Items(many.Take(40).ToArray())); Report(OTHER, Items(many.Skip(40).ToArray()));
    var otherKeys = Keys(OTHER);
    Ok("  at most 60 per household, the newest kept", otherKeys.Count == 60 && otherKeys.Contains("drawer:#item69=Item 69") && !otherKeys.Contains("drawer:#item0=Item 0"), otherKeys.Count + "");
    ResetLimits();
    var codes = Enumerable.Range(0, 31).Select(_ => Report(FULL, Items(("drawer:#x", "X", "", "drawer"))).status).ToList();
    Ok("  reports are limited: 429 after 30 in 10 minutes", codes.Take(30).All(c => c == 204) && codes[30] == 429, string.Join(",", codes.Distinct()));
    ResetLimits();

    // 1.1.5: switcherLocation is deprecated: always "menu". 1.1.19: nothing about it is
    // stored any more, and /preferences still sends the two fixed fields older scripts read.
    var prefsGet = Call(ctrlType, "GetPreferences", MAIN);
    Ok("/preferences answers switcherLocation \"menu\"", prefsGet.status == 200 && (string)Get(prefsGet.value, "SwitcherLocation") == "menu");
    Ok("  and a switcherMode that follows the startup prompt", new[] { "gate", "native" }.Contains((string)Get(prefsGet.value, "SwitcherMode")));
    var prefsPost = Call(ctrlType, "UpdatePreferences", MAIN, body: new() { ["AskOnStartup"] = (bool?)false });
    Ok("  a POST of the prompt is kept and answered with the same two fields", prefsPost.status == 200
        && (bool)Get(prefsPost.value, "AskOnStartup") == false && (string)Get(prefsPost.value, "SwitcherLocation") == "menu"
        && (string)Get(prefsPost.value, "SwitcherMode") == "native", prefsPost.status + " " + prefsPost.message);
    Call(ctrlType, "UpdatePreferences", MAIN, body: new() { ["AskOnStartup"] = (bool?)true });
}

// ── 1c. A user deleted in Jellyfin (1.1.5) ─────────────────────
Console.WriteLine();
Console.WriteLine("── 1c. A user deleted in Jellyfin takes its Homestead rows ─────");
{
    var cleanup = asm.GetType("Jellyfin.Plugin.Homestead.Auth.UserDeletedCleanup", true);
    var apply = cleanup.GetMethod("Apply", Any);
    var rowType = asm.GetType("Jellyfin.Plugin.Homestead.Configuration.ProfileMapping", true);
    var itemType = asm.GetType("Jellyfin.Plugin.Homestead.Configuration.LearntMenuItem", true);
    Guid M2 = Guid.NewGuid(), K2 = Guid.NewGuid(), SOLO = Guid.NewGuid(), O2 = Guid.NewGuid();
    object Fresh()
    {
        var c = Activator.CreateInstance(cfgType);
        var rows = (IList)cfgType.GetProperty("Mappings").GetValue(c);
        foreach (var (p, m) in new[] { (M2, M2), (K2, M2), (SOLO, SOLO), (O2, O2) })
        {
            var r = Activator.CreateInstance(rowType);
            rowType.GetProperty("ProfileUserId").SetValue(r, p); rowType.GetProperty("MasterUserId").SetValue(r, m);
            rows.Add(r);
        }
        var items = (IList)cfgType.GetProperty("LearntMenuItems").GetValue(c);
        var it = Activator.CreateInstance(itemType); itemType.GetProperty("MasterUserId").SetValue(it, M2); itemType.GetProperty("Key").SetValue(it, "tab:2"); items.Add(it);
        return c;
    }
    List<Guid> Ids(object c) => ((IEnumerable)cfgType.GetProperty("Mappings").GetValue(c)).Cast<object>().Select(r => (Guid)rowType.GetProperty("ProfileUserId").GetValue(r)).ToList();
    List<Guid> Retired(object res) => (List<Guid>)res.GetType().GetProperty("Retired").GetValue(res);
    bool Changed(object res) => (bool)res.GetType().GetProperty("Changed").GetValue(res);

    var c1 = Fresh();
    var r1 = apply.Invoke(null, new object[] { c1, SOLO, (Func<Guid, bool>)(id => id != SOLO) });
    Ok("an account with no profiles: its own row goes, nothing else", Changed(r1) && !Ids(c1).Contains(SOLO) && Ids(c1).Count == 3 && Retired(r1).Count == 0);
    var c2 = Fresh();
    var r2 = apply.Invoke(null, new object[] { c2, K2, (Func<Guid, bool>)(id => id != K2) });
    Ok("a profile: its row goes, its main account keeps its own", !Ids(c2).Contains(K2) && Ids(c2).Contains(M2) && Retired(r2).Count == 0);
    var c3 = Fresh();
    var r3 = apply.Invoke(null, new object[] { c3, M2, (Func<Guid, bool>)(id => id != M2) });
    Ok("a main account with a profile: both rows go, and the profile account is retired (the orphan rule)",
       !Ids(c3).Contains(M2) && !Ids(c3).Contains(K2) && Retired(r3).SequenceEqual(new[] { K2 })
       && ((List<Guid>)cfgType.GetProperty("RetiredProfileUserIds").GetValue(c3)).Contains(K2));
    Ok("  and its household's learnt menu items go", ((IList)cfgType.GetProperty("LearntMenuItems").GetValue(c3)).Count == 0);
    var c4 = Fresh();
    var r4 = apply.Invoke(null, new object[] { c4, Guid.NewGuid(), (Func<Guid, bool>)(id => true) });
    Ok("an account Homestead never knew: nothing changes", !Changed(r4) && Ids(c4).Count == 4);
    var consumer = asm.GetType("Jellyfin.Plugin.Homestead.Auth.UserDeletedCleanupConsumer", true);
    Ok("it runs on Jellyfin's user-deleted event (IEventConsumer<UserDeletedEventArgs>), registered",
       consumer.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericArguments()[0].Name == "UserDeletedEventArgs")
       && File.ReadAllText(Path.Combine(root, "Configuration", "PluginServiceRegistrator.cs")).Contains("UserDeletedCleanupConsumer>()"));
}

// ── 2. The guard ─────────────────────────────────────────────────────────────
Console.WriteLine();
Console.WriteLine("── 2. A Restricted profile uses only what's allowed ────────────");
var otherPlugins = Path.Combine(tempDir, "plugins-elsewhere");
Directory.CreateDirectory(otherPlugins);
var harnessDir = Path.GetDirectoryName(typeof(World).Assembly.Location);
var PLUGIN_ID = Guid.NewGuid();
world.Plugins.Add(new LocalPlugin(harnessDir, true, new PluginManifest { Id = PLUGIN_ID, Name = "Enhanced Example", Version = "1.0.0.0" }));
world.Plugins.Add(new LocalPlugin(Path.Combine(tempDir, "plugins", "Homestead_1.1.1.0"), true, new PluginManifest { Id = (Guid)pluginType.GetProperty("Id").GetValue(plugin), Name = "Homestead", Version = "1.1.1.0" }));
// One of Jellyfin's own built-in plugins (TMDb and the like): not under the plugins folder.
world.Plugins.Add(new LocalPlugin(otherPlugins, true, new PluginManifest { Id = Guid.NewGuid(), Name = "Built-in Example", Version = "12.4.0.0" }));
{
    var classify = guardType.GetMethod("Classify", Any);
    string C(Assembly a, string p) => classify.Invoke(null, new object[] { a, p }).ToString();
    Ok("Homestead's own code is Homestead", C(asm, harnessDir) == "Homestead");
    Ok("code loaded from under the plugins folder is a plugin", C(typeof(World).Assembly, harnessDir) == "Plugin");
    Ok("code loaded from anywhere else is Jellyfin", C(typeof(World).Assembly, otherPlugins) == "Jellyfin");
    Ok("code loaded from nowhere on disk is a plugin (fails closed)", C(null, otherPlugins) == "Plugin");
}

object NewGuard(string pluginsPath)
{
    var p2 = ServerPaths.Create(tempDir, userDir, pluginsPath);
    return Activator.CreateInstance(guardType, users, Activator.CreateInstance(typeof(NullLogger<>).MakeGenericType(guardType)), p2, pluginManager, sessions, devices);
}

(bool ran, int status, string refusal, string body) Through(string pluginsPath, Type controller, string action, string method, Guid caller,
    Dictionary<string, object> args = null, string token = "t", string path = null)
{
    var guard = (IAsyncActionFilter)NewGuard(pluginsPath);
    var claims = new List<Claim> { new Claim("Jellyfin-UserId", caller.ToString("N")) };
    if (token != null) claims.Add(new Claim("Jellyfin-Token", token));
    var http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")) };
    http.Request.Method = method;
    http.Request.Path = path ?? "/" + controller.Name + "/" + action;
    var ad = new ControllerActionDescriptor { ControllerTypeInfo = controller.GetTypeInfo(), ActionName = action, ControllerName = controller.Name };
    var actx = new ActionContext(http, new RouteData(), ad);
    var exec = new ActionExecutingContext(actx, new List<IFilterMetadata>(), args ?? new Dictionary<string, object>(), null);
    var ran = false;
    guard.OnActionExecutionAsync(exec, () => { ran = true; return Task.FromResult(new ActionExecutedContext(actx, new List<IFilterMetadata>(), null)); }).GetAwaiter().GetResult();
    var status = exec.Result is ObjectResult o ? o.StatusCode ?? 200 : 0;
    // As Jellyfin writes it: its JSON options are PascalCase, so the names must be fixed.
    var body = exec.Result is ObjectResult ob && ob.Value != null
        ? System.Text.Json.JsonSerializer.Serialize(ob.Value, ob.Value.GetType(), new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = null })
        : null;
    return (ran, status, http.Response.Headers.TryGetValue("X-Homestead-Refusal", out var h) ? h.ToString() : null, body);
}
bool Passes(Type c, string a, string m, Guid who, Dictionary<string, object> args = null, string token = "t", string pluginsPath = null)
    => Through(pluginsPath ?? otherPlugins, c, a, m, who, args, token).ran;

{
    var P = typeof(Jellyfin.Api.Controllers.PlaystateController);
    var D = typeof(Jellyfin.Api.Controllers.DisplayPreferencesController);
    var U = typeof(Jellyfin.Api.Controllers.UserController);
    var L = typeof(Jellyfin.Api.Controllers.UserLibraryController);
    var M = typeof(Jellyfin.Api.Controllers.MediaInfoController);
    var S = typeof(Jellyfin.Api.Controllers.SessionController);
    var Q = typeof(Jellyfin.Api.Controllers.QuickConnectController);
    var PL = typeof(Jellyfin.Api.Controllers.PlaylistsController);
    var IM = typeof(Jellyfin.Api.Controllers.ImageController);
    var I = typeof(Jellyfin.Api.Controllers.ItemsController);
    var H = typeof(Jellyfin.Api.Controllers.HlsSegmentController);

    Ok("a Restricted profile reads anything (GET passes)", Passes(D, "GetDisplayPreferences", "GET", KID) && Passes(PL, "GetPlaylistItems", "GET", KID));
    foreach (var (c, a, m) in new[] {
        (P, "ReportPlaybackStart", "POST"), (P, "ReportPlaybackProgress", "POST"), (P, "ReportPlaybackStopped", "POST"),
        (P, "MarkPlayedItem", "POST"), (P, "MarkUnplayedItem", "DELETE"), (P, "PingPlaybackSession", "POST"),
        (M, "GetPostedPlaybackInfo", "POST"), (H, "StopEncodingProcess", "DELETE"),
        (L, "MarkFavoriteItem", "POST"), (L, "UnmarkFavoriteItem", "DELETE"), (I, "UpdateItemUserData", "POST"),
        (S, "PostCapabilities", "POST"), (S, "ReportSessionEnded", "POST"), (U, "AuthenticateUserByName", "POST") })
    {
        Ok("it may " + a, Passes(c, a, m, KID));
    }

    var r = Through(otherPlugins, D, "UpdateDisplayPreferences", "POST", KID, new() { ["displayPreferencesId"] = "usersettings" });
    Ok("display settings: refused, 403 restricted-profile", !r.ran && r.status == 403 && r.refusal == "restricted-profile", r.status + " " + r.refusal);
    Ok("the refusal says why, readable by an app: {\"error\":\"restricted-profile\",\"message\":...}",
        r.body == "{\"error\":\"restricted-profile\",\"message\":\"Ask the main account to change this.\"}", r.body);
    Ok("  Home sections too (another display preferences id)", !Passes(D, "UpdateDisplayPreferences", "POST", KID, new() { ["displayPreferencesId"] = "home" }));
    Ok("  but its avatar (starkfin-profile) passes", Passes(D, "UpdateDisplayPreferences", "POST", KID, new() { ["displayPreferencesId"] = "starkfin-profile" }));
    Ok("  and the Starkfin app's subtitle-mode marker (starkfin)", Passes(D, "UpdateDisplayPreferences", "POST", KID, new() { ["displayPreferencesId"] = "starkfin" }));

    world.Configs[KID] = new UserConfiguration { SubtitleMode = Jellyfin.Database.Implementations.Enums.SubtitlePlaybackMode.Default, AudioLanguagePreference = "eng", HidePlayedInLatest = true, OrderedViews = new[] { Guid.Empty } };
    UserConfiguration Copy() => System.Text.Json.JsonSerializer.Deserialize<UserConfiguration>(System.Text.Json.JsonSerializer.Serialize(world.Configs[KID]));
    var subs = Copy(); subs.SubtitleMode = Jellyfin.Database.Implementations.Enums.SubtitlePlaybackMode.Always; subs.SubtitleLanguagePreference = "fre"; subs.AudioLanguagePreference = "spa"; subs.PlayDefaultAudioTrack = false;
    Ok("its subtitle and audio settings: pass", Passes(U, "UpdateUserConfiguration", "POST", KID, new() { ["userConfig"] = subs }));
    // Ruling 7 Dec: a whole-object save isn't refused for its other fields (the Swift app sends
    // the whole object, often stale or with its SDK's defaults); only the allowed fields are taken.
    var home = Copy(); home.HidePlayedInLatest = false; home.SubtitleLanguagePreference = "ger";
    var homeArgs = new Dictionary<string, object> { ["userConfig"] = home };
    Ok("a save that also changes another user setting passes", Passes(U, "UpdateUserConfiguration", "POST", KID, homeArgs));
    var saved = (UserConfiguration)homeArgs["userConfig"];
    Ok("  but only its subtitle, audio and auto-play fields are saved; the rest is the server's",
       saved.SubtitleLanguagePreference == "ger" && saved.HidePlayedInLatest == true && saved.OrderedViews.SequenceEqual(new[] { Guid.Empty }),
       saved.SubtitleLanguagePreference + " " + saved.HidePlayedInLatest);
    var stale = new UserConfiguration { SubtitleMode = Jellyfin.Database.Implementations.Enums.SubtitlePlaybackMode.Smart, AudioLanguagePreference = "jpn", OrderedViews = new[] { Guid.NewGuid() }, HidePlayedInLatest = false };
    var staleArgs = new Dictionary<string, object> { ["userConfig"] = stale };
    Ok("  a stale object full of defaults: the same, its library order untouched", Passes(U, "UpdateUserConfiguration", "POST", KID, staleArgs)
       && ((UserConfiguration)staleArgs["userConfig"]).OrderedViews.SequenceEqual(new[] { Guid.Empty })
       && ((UserConfiguration)staleArgs["userConfig"]).AudioLanguagePreference == "jpn"
       && ((UserConfiguration)staleArgs["userConfig"]).SubtitleMode == Jellyfin.Database.Implementations.Enums.SubtitlePlaybackMode.Smart);
    var auto = Copy(); auto.EnableNextEpisodeAutoPlay = !world.Configs[KID].EnableNextEpisodeAutoPlay;
    var autoArgs = new Dictionary<string, object> { ["userConfig"] = auto };
    Ok("playing the next episode (EnableNextEpisodeAutoPlay) is a playback preference it may change", Passes(U, "UpdateUserConfiguration", "POST", KID, autoArgs)
       && ((UserConfiguration)autoArgs["userConfig"]).EnableNextEpisodeAutoPlay == auto.EnableNextEpisodeAutoPlay);
    Ok("  another account's settings: refused", !Passes(U, "UpdateUserConfiguration", "POST", KID, new() { ["userConfig"] = subs, ["userId"] = FULL }));
    Ok("  no body: refused", !Passes(U, "UpdateUserConfiguration", "POST", KID, new() { ["userConfig"] = null }));

    // Ruling 7 Dec: the remote control of its own sessions (an iPhone as the remote for a TV
    // signed in as the same profile).
    world.Sessions.Clear();
    var own = new SessionInfo(sessions, NullLogger.Instance) { Id = "kid-tv", UserId = KID };
    var theirs = new SessionInfo(sessions, NullLogger.Instance) { Id = "main-tv", UserId = MAIN };
    world.Sessions.Add(own); world.Sessions.Add(theirs);
    foreach (var a in new[] { "Play", "SendPlaystateCommand", "SendFullGeneralCommand", "SendGeneralCommand", "SendMessageCommand", "DisplayContent", "SendSystemCommand" })
    {
        Ok("remote control of its own session: " + a, Passes(S, a, "POST", KID, new() { ["sessionId"] = "kid-tv" }));
        Ok("  of anyone else's: refused", !Passes(S, a, "POST", KID, new() { ["sessionId"] = "main-tv" }));
    }
    Ok("  of a session that doesn't exist: refused", !Passes(S, "Play", "POST", KID, new() { ["sessionId"] = "nowhere" }));
    // Owner, 7 Dec: "own sessions only" is for a Restricted caller only. The household's main
    // account controls TVs signed in as its profiles, as before; the guard never acts on it.
    foreach (var a in new[] { "Play", "SendPlaystateCommand", "SendFullGeneralCommand", "SendGeneralCommand" })
    {
        Ok("the main account's " + a + " to a household profile's session: allowed", Passes(S, a, "POST", MAIN, new() { ["sessionId"] = "kid-tv" }));
    }
    Ok("  a Full profile's too", Passes(S, "Play", "POST", FULL, new() { ["sessionId"] = "kid-tv" }));
    Ok("  and the household remote (Homestead's own routes) is untouched by the guard",
       Passes(asm.GetType("Jellyfin.Plugin.Homestead.Controllers.HouseholdRemoteController", true), "OpenHeldPlay", "POST", MAIN));

    foreach (var (c, a, m) in new[] {
        (U, "UpdateUserPassword", "POST"), (Q, "AuthorizeQuickConnect", "POST"), (PL, "CreatePlaylist", "POST"),
        (PL, "AddItemToPlaylist", "POST"), (IM, "PostUserImage", "POST"), (U, "UpdateUser", "POST"),
        (typeof(Jellyfin.Api.Controllers.SyncPlayController), "SyncPlayJoinGroup", "POST"), (S, "SendGeneralCommand", "POST") })
    {
        Ok("it may not " + a, !Passes(c, a, m, KID));
    }

    Ok("a Full profile is unaffected", Passes(D, "UpdateDisplayPreferences", "POST", FULL, new() { ["displayPreferencesId"] = "usersettings" })
       && Passes(PL, "CreatePlaylist", "POST", FULL));
    Ok("so is the main account", Passes(D, "UpdateDisplayPreferences", "POST", MAIN, new() { ["displayPreferencesId"] = "usersettings" }));
    Ok("and an account in no household", Passes(PL, "CreatePlaylist", "POST", LONER));
    Ok("Homestead's own routes keep their own rules (a TV holding a play)",
       Passes(ctrlType, "SetOwnPicture", "POST", KID) && Passes(asm.GetType("Jellyfin.Plugin.Homestead.Controllers.HouseholdRemoteController", true), "OpenHeldPlay", "POST", KID));

    // Plugins: the modelled controller below is in the harness's own assembly, which counts as a
    // plugin when the plugins folder is the harness's folder.
    var E = typeof(Elsewhere.SeerrProxyController);
    var pr = Through(harnessDir, E, "RequestMedia", "POST", KID);
    Ok("a plugin's change: refused, 403 restricted-profile", !pr.ran && pr.status == 403 && pr.refusal == "restricted-profile", pr.status + "");
    Ok("  a plugin's read passes", Passes(E, "Search", "GET", KID, pluginsPath: harnessDir));
    Ok("  a Full profile's change passes", Passes(E, "RequestMedia", "POST", FULL, pluginsPath: harnessDir));
    ((List<Guid>)cfgType.GetProperty("RestrictedWritablePlugins").GetValue(config)).Add(PLUGIN_ID);
    Ok("  once the administrator allows that plugin, it passes", Passes(E, "RequestMedia", "POST", KID, pluginsPath: harnessDir));
    ((List<Guid>)cfgType.GetProperty("RestrictedWritablePlugins").GetValue(config)).Clear();
    Ok("  a plugin with no switch at all (installed later): refused", !Passes(E, "RequestMedia", "POST", OTHERKID, pluginsPath: harnessDir));

    // 1.1.2: "Restricted profiles can request through Seerr".
    bool Seerr(string path, string method = "POST") => Through(harnessDir, E, "RequestMedia", method, KID, path: path).ran;
    Ok("Seerr request, setting off (the default): refused as before", !Seerr("/JellyfinEnhanced/jellyseerr/request")
       && (bool)cfgType.GetProperty("RestrictedMayRequest").GetValue(config) == false);
    cfgType.GetProperty("RestrictedMayRequest").SetValue(config, true);
    Ok("  setting on: the request passes", Seerr("/JellyfinEnhanced/jellyseerr/request") && Seerr("/jellyfinenhanced/jellyseerr/request/"));
    Ok("  but only that route: Jellyfin Enhanced's other changes stay refused",
       !Seerr("/JellyfinEnhanced/user-settings/" + KID.ToString("N") + "/settings.json") && !Seerr("/JellyfinEnhanced/jellyseerr/request/cancel")
       && !Seerr("/JellyfinEnhanced/jellyseerr/watchlist") && !Seerr("/JellyfinEnhanced/jellyseerr/request", "DELETE"));
    Ok("  and Jellyfin's own writes are unchanged", !Passes(PL, "CreatePlaylist", "POST", KID));
    // What the apps are told: every /list row and /preferences, only with Jellyfin Enhanced.
    bool Told(Guid who) => (bool)Get(Call(ctrlType, "GetPreferences", who).value, "RestrictedMayRequest");
    bool[] Rows(Guid who) => ((IEnumerable)Call(ctrlType, "GetProfiles", who).value).Cast<object>().Select(r => (bool)Get(r, "RestrictedMayRequest")).ToArray();
    ResetLimits();
    Ok("  told to the apps: false without Jellyfin Enhanced installed, even when on", !Told(MAIN) && Rows(MAIN).All(v => !v), string.Join(",", Rows(MAIN)));
    var je = new LocalPlugin(harnessDir, true, new PluginManifest { Id = Guid.NewGuid(), Name = "Jellyfin Enhanced", Version = "12.19.0.0" });
    world.Plugins.Add(je);
    ResetLimits();
    Ok("  with it: true on /preferences and on every /list row", Told(MAIN) && Told(KID) && Rows(MAIN).Length > 1 && Rows(MAIN).All(v => v), string.Join(",", Rows(MAIN)));
    cfgType.GetProperty("RestrictedMayRequest").SetValue(config, false);
    ResetLimits();
    Ok("  off: false everywhere", !Told(MAIN) && Rows(MAIN).All(v => !v));
    world.Plugins.Remove(je);
    Ok("  off again: refused", !Seerr("/JellyfinEnhanced/jellyseerr/request"));

    // 1.1.3: Jellyfin Enhanced's tag-data, a read made as a POST, on the profile's own id.
    bool Je(string path, string method = "POST", Guid? who = null) => Through(harnessDir, E, "RequestMedia", method, who ?? KID, path: path).ran;
    Ok("Jellyfin Enhanced's tag-data passes for a Restricted profile, its own id, no write switch",
       Je("/JellyfinEnhanced/tag-data/" + KID.ToString("N")) && Je("/jellyfinenhanced/tag-data/" + KID.ToString("D") + "/"));
    Ok("  not on another account's id", !Je("/JellyfinEnhanced/tag-data/" + MAIN.ToString("N")) && !Je("/JellyfinEnhanced/tag-data/") && !Je("/JellyfinEnhanced/tag-data/" + KID.ToString("N") + "/x"));
    Ok("  Jellyfin Enhanced's other changes stay refused",
       !Je("/JellyfinEnhanced/user-settings/" + KID.ToString("N") + "/settings.json") && !Je("/JellyfinEnhanced/jellyseerr/request")
       && !Je("/JellyfinEnhanced/admin/configuration") && !Je("/JellyfinEnhanced/tag-cache/" + KID.ToString("N") + "/rebuild")
       && !Je("/JellyfinEnhanced/tag-data/" + KID.ToString("N"), "DELETE"));
    Ok("  and a plugin's ordinary write still refused", !Passes(E, "RequestMedia", "POST", KID, pluginsPath: harnessDir));

    var missing = (IReadOnlyList<string>)guardType.GetMethod("MissingCoreWrites", Any).Invoke(null, new object[] { typeof(World).Assembly });
    Ok("every allowed Jellyfin route is named as Jellyfin 12.4 names it (the modelled controllers)", missing.Count == 0, string.Join(", ", missing));
    var reg = File.ReadAllText(Path.Combine(root, "Configuration", "PluginServiceRegistrator.cs"));
    Ok("the guard and the sweeper are registered", reg.Contains("Filters.Add<RestrictedProfileGuard>()") && reg.Contains("AddHostedService<ManagedSessionSweeper>()"));
}

// ── 1d. Only an explicit Restricted restricts ────────────────────────────────
Console.WriteLine();
Console.WriteLine("── 1d. A profile with no type is Full (ruling 7 Dec) ──");
{
    var UNTYPED = Guid.NewGuid(); world.Add(UNTYPED, "Alex_ted");
    Map(UNTYPED, MAIN, name: "Ted");
    Ok("the guard leaves a profile with no type alone", Passes(typeof(Jellyfin.Api.Controllers.DisplayPreferencesController), "UpdateDisplayPreferences", "POST", UNTYPED, new() { ["displayPreferencesId"] = "usersettings" }));
    ResetLimits();
    var kid = Call(manageType, "StartManagedSession", MAIN, body: new() { ["ProfileId"] = UNTYPED, ["HouseholdPin"] = "1111" });
    Ok("  and Change its settings is refused for it (it isn't Restricted): 403 manage-not-allowed", kid.status == 403 && kid.refusal == "manage-not-allowed", kid.status + " " + kid.message);
    var list = ((IEnumerable)Call(ctrlType, "GetProfiles", MAIN).value).Cast<object>();
    Ok("  /list calls it Full", (string)Get(list.First(r => (Guid)Get(r, "ProfileUserId") == UNTYPED), "ProfileType") == "Full");
    mappings.Remove(RowOf(UNTYPED));
}

// ── 1e. An administrator outside a household (1.1.1.1) ───────────────────────
Console.WriteLine();
Console.WriteLine("── 1e. An administrator can't add profiles unless it already is a household main ──");
{
    ResetLimits();
    var made = Call(ctrlType, "CreateProfile", ADMIN, body: new() { ["ProfileName"] = "Kid", ["ProfileType"] = "Restricted" });
    Ok("/create by an administrator outside a household: 403 administrator-not-household", made.status == 403 && made.refusal == "administrator-not-household", made.status + " " + made.refusal + " " + made.message);
    Ok("  with a clear message", made.message != null && made.message == "Administrator accounts can't have profiles. Sign in with the account that will be the household's main account.", made.message);
    Ok("  and no account was made", !world.Users.Values.Any(u => u.Username.EndsWith("_Kid", StringComparison.OrdinalIgnoreCase)));
    var prefs = Call(ctrlType, "GetPreferences", ADMIN);
    Ok("its preferences: no Who's Watching, and the web is told why",
       prefs.status == 200 && (bool)Get(prefs.value, "AskOnStartup") == false && (bool)Get(prefs.value, "AdministratorOutsideHousehold") == true);

    // An administrator that already is a household's main keeps managing it.
    var HOUSEADMIN = Guid.NewGuid(); world.Add(HOUSEADMIN, "Jordan"); world.Admins.Add(HOUSEADMIN);
    var HOUSEKID = Guid.NewGuid(); world.Add(HOUSEKID, "Jordan_kid");
    Map(HOUSEADMIN, HOUSEADMIN, name: "Jordan");
    Map(HOUSEKID, HOUSEADMIN, name: "Kid", type: "Restricted");
    ResetLimits();
    var hm = Call(ctrlType, "CreateProfile", HOUSEADMIN, body: new() { ["ProfileName"] = "Two" });
    Ok("an administrator that already is a household main isn't refused this way", hm.refusal != "administrator-not-household", hm.status + " " + hm.refusal);
    var hp = Call(ctrlType, "GetPreferences", HOUSEADMIN);
    Ok("  and keeps its Who's Watching setting", (bool)Get(hp.value, "AdministratorOutsideHousehold") == false);
    var mp = Call(ctrlType, "GetPreferences", MAIN);
    Ok("an ordinary main account is unaffected", (bool)Get(mp.value, "AdministratorOutsideHousehold") == false);
    foreach (var id in new[] { HOUSEADMIN, HOUSEKID }) { var r = mappings.Cast<object>().FirstOrDefault(m => (Guid)Get(m, "ProfileUserId") == id); if (r != null) mappings.Remove(r); }
    foreach (var r in mappings.Cast<object>().Where(m => (Guid)Get(m, "MasterUserId") == HOUSEADMIN).ToList()) mappings.Remove(r);
}

// ── 3. Change Kids' settings ─────────────────────────────────────────────────
Console.WriteLine();
Console.WriteLine("── 3. Change Kids' settings: managed sessions ──────────────────");
{
    managed.GetMethod("Clear", Any).Invoke(null, null);
    ResetLimits();
    var start = Call(manageType, "StartManagedSession", MAIN, body: new() { ["ProfileId"] = KID, ["HouseholdPin"] = "1111" });
    Ok("the main account, with the household PIN: 200", start.status == 200, start.status + " " + start.message);
    var token = start.value == null ? null : (string)Get(start.value, "AccessToken");
    Ok("  a session as the profile, on a device of its own", token != null && world.Minted.Last().UserId == KID
       && world.Minted.Last().DeviceId.StartsWith("homestead-manage-"), world.Minted.LastOrDefault()?.DeviceId);
    Ok("  never on the browser's own device (its normal session stays)", world.Minted.Last().DeviceId != "web-1");

    var P = typeof(Jellyfin.Api.Controllers.DisplayPreferencesController);
    var E = typeof(Elsewhere.SeerrProxyController);
    Ok("with the managed token, it may change its display settings", Passes(P, "UpdateDisplayPreferences", "POST", KID, new() { ["displayPreferencesId"] = "usersettings" }, token));
    Ok("  and a plugin's user settings", Passes(E, "SaveUserSettings", "POST", KID, token: token, pluginsPath: harnessDir));
    Ok("  its ordinary token still may not", !Passes(P, "UpdateDisplayPreferences", "POST", KID, new() { ["displayPreferencesId"] = "usersettings" }, "kids-own"));
    // Owner, 7 Dec: a managed session never gains remote control of other sessions.
    var SC = typeof(Jellyfin.Api.Controllers.SessionController);
    Ok("a managed session may not control anyone else's session", !Passes(SC, "SendPlaystateCommand", "POST", KID, new() { ["sessionId"] = "main-tv" }, token)
       && !Passes(SC, "Play", "POST", KID, new() { ["sessionId"] = "main-tv" }, token));
    Ok("  only the profile's own, as the profile could", Passes(SC, "SendPlaystateCommand", "POST", KID, new() { ["sessionId"] = "kid-tv" }, token));

    var state = Call(manageType, "GetManagedState", KID, token: token);
    Ok("manage/state says it is managed, and whose", state.status == 200 && (bool)Get(state.value, "Managed") && (string)Get(state.value, "ProfileName") == "Sam");
    var notState = Call(manageType, "GetManagedState", KID, token: "kids-own");
    Ok("  and the profile's ordinary session is not", notState.status == 200 && !(bool)Get(notState.value, "Managed"));

    world.LoggedOut.Clear();
    var end = Call(manageType, "EndManagedSession", KID, token: token);
    Ok("Done: 204, and the token is signed out in Jellyfin", end.status == 204 && world.LoggedOut.Contains(token), end.status + " " + string.Join(",", world.LoggedOut));
    Ok("  afterwards the token is just the profile: refused", !Passes(P, "UpdateDisplayPreferences", "POST", KID, new() { ["displayPreferencesId"] = "usersettings" }, token));
    ResetLimits();
    var again = Call(manageType, "StartManagedSession", MAIN, body: new() { ["ProfileId"] = KID, ["HouseholdPin"] = "1111" });
    var token2 = (string)Get(again.value, "AccessToken");
    Ok("a managed token presented by another account is not managed for it", !Passes(P, "UpdateDisplayPreferences", "POST", OTHERKID, new() { ["displayPreferencesId"] = "usersettings" }, token2));
    Ok("ending a session that isn't managed: 404, nothing signed out", Call(manageType, "EndManagedSession", KID, token: "kids-own").status == 404 && !world.LoggedOut.Contains("kids-own"));

    ResetLimits();
    var full = Call(manageType, "StartManagedSession", FULL, body: new() { ["ProfileId"] = KID, ["HouseholdPin"] = "1111" });
    Ok("a Full profile, with the household PIN: 200", full.status == 200, full.status + " " + full.message);
    ResetLimits();
    var wrong = Call(manageType, "StartManagedSession", MAIN, body: new() { ["ProfileId"] = KID, ["HouseholdPin"] = "0000" });
    Ok("a wrong household PIN: refused, nothing opened", wrong.status == 400 && wrong.value is string, wrong.status + " " + wrong.message);
    ResetLimits();
    var kid = Call(manageType, "StartManagedSession", KID, body: new() { ["ProfileId"] = KID, ["HouseholdPin"] = "1111" });
    Ok("a Restricted profile can't open one: 403", kid.status == 403 && kid.refusal == "manage-not-allowed", kid.status + " " + kid.refusal);
    var fullTarget = Call(manageType, "StartManagedSession", MAIN, body: new() { ["ProfileId"] = FULL, ["HouseholdPin"] = "1111" });
    Ok("a Full profile's settings aren't changed this way: 403", fullTarget.status == 403, fullTarget.status + "");
    var otherHouse = Call(manageType, "StartManagedSession", MAIN, body: new() { ["ProfileId"] = OTHERKID, ["HouseholdPin"] = "1111" });
    Ok("another household's profile: 404", otherHouse.status == 404, otherHouse.status + "");
    var loner = Call(manageType, "StartManagedSession", LONER, body: new() { ["ProfileId"] = KID });
    Ok("an account in no household: 403", loner.status == 403, loner.status + "");
    ResetLimits();
    var nopin = Call(manageType, "StartManagedSession", OTHER, body: new() { ["ProfileId"] = OTHERKID });
    Ok("a household with no household PIN: opened without one (as Manage Profiles is)", nopin.status == 200, nopin.status + " " + nopin.message);

    // Expiry and binding.
    var use = managed.GetMethod("Use", Any);
    var entryType = managed.GetNestedType("Entry", Any);
    object Entry(Guid profile, Guid main, DateTime started, DateTime used)
    {
        var e = Activator.CreateInstance(entryType);
        Set(e, "ProfileId", profile); Set(e, "MainId", main); Set(e, "DeviceId", "homestead-manage-x"); Set(e, "Started", started); Set(e, "LastUsed", used);
        return e;
    }
    var add = managed.GetMethod("Add", Any);
    var now = DateTime.UtcNow;
    add.Invoke(null, new object[] { "idle", Entry(KID, MAIN, now.AddMinutes(-20), now.AddMinutes(-16)) });
    object[] a1 = { "idle", KID, now, null };
    Ok("15 minutes unused: no longer managed, and handed back to be signed out", use.Invoke(null, a1) == null && a1[3] != null);
    add.Invoke(null, new object[] { "old", Entry(KID, MAIN, now.AddMinutes(-61), now.AddMinutes(-1)) });
    object[] a2 = { "old", KID, now, null };
    Ok("60 minutes after it opened, used or not: ended", use.Invoke(null, a2) == null && a2[3] != null);
    add.Invoke(null, new object[] { "live", Entry(KID, MAIN, now.AddMinutes(-5), now.AddMinutes(-14)) });
    object[] a3 = { "live", KID, now, null };
    Ok("14 minutes unused: still managed, and now used", use.Invoke(null, a3) != null && a3[3] == null);

    var sweep = managed.GetMethod("Sweep", Any);
    var list = mappings.Cast<Jellyfin.Plugin.Homestead.Configuration.ProfileMapping>().ToList();
    Set(RowOf(KID), "ProfileType", "Full");
    var gone = (IList)sweep.Invoke(null, new object[] { DateTime.UtcNow, mappings.Cast<Jellyfin.Plugin.Homestead.Configuration.ProfileMapping>().ToList() });
    Ok("a profile made Full: its managed sessions end", gone.Count >= 1);
    Set(RowOf(KID), "ProfileType", "Restricted");

    world.LoggedOut.Clear();
    world.LeftoverDevices.Add(("homestead-manage-before-restart", "leftover-token"));
    world.LeftoverDevices.Add(("web-1", "browser-token"));
    var left = (List<string>)managed.GetMethod("LeftoverDevices", Any).Invoke(null, new object[] { devices });
    var t4 = (Task<int>)managed.GetMethod("SignOutAsync", Any).Invoke(null, new object[] { sessions, devices, left, NullLogger.Instance });
    Ok("at start-up, a managed session left from before the restart is signed out",
       t4.GetAwaiter().GetResult() >= 1 && world.LoggedOut.Contains("leftover-token") && !world.LoggedOut.Contains("browser-token"));
}

// ── 5. Forgot the household PIN (1.1.2) ────────────────────────────
Console.WriteLine();
Console.WriteLine("── 5. Forgot the household PIN: reset with the main account's password ──");
{
    var pinType = asm.GetType("Jellyfin.Plugin.Homestead.Controllers.HouseholdPinController", true);
    world.Passwords[MAIN] = "main-secret";
    world.Passwords[OTHER] = "other-secret";
    bool PinIs(Guid main, string pin) => hasher.GetMethod("Verify").Invoke(null, new object[] { pin, Get(RowOf(main), "PinHash") }).ToString() == "Match";
    void ClearLimit() { var rl = rlType.GetField("HouseholdPinReset", Any).GetValue(null); rl.GetType().GetMethod("Reset").Invoke(rl, new object[] { "household-pin-reset_" + MAIN.ToString("N") }); }
    (int status, string message, string refusal, object value) Reset(Guid who, string pw, string pin, string token = "t")
        => Call(pinType, "ResetHouseholdPin", who, body: new() { ["Password"] = pw, ["NewPin"] = pin }, token: token);

    var state = Call(pinType, "GetHouseholdPinReset", MAIN);
    Ok("GET: the main account may, and is told whose password", state.status == 200 && (bool)Get(state.value, "Available") && (string)Get(state.value, "MainAccountName") == "Alex");
    Ok("  a Restricted profile may not", !(bool)Get(Call(pinType, "GetHouseholdPinReset", KID).value, "Available"));

    ClearLimit();
    var ok1 = Reset(MAIN, "main-secret", "2468");
    Ok("the main account's password and a new PIN: 204", ok1.status == 204 || ok1.status == 200, ok1.status + " " + ok1.message);
    Ok("  the household PIN is the new one", PinIs(MAIN, "2468") && !PinIs(MAIN, "1111"));
    Ok("  checked by Jellyfin's own authentication", world.AuthCalls >= 1);

    ClearLimit();
    var wrong = Reset(MAIN, "guess", "1357");
    Ok("a wrong password: 400, nothing changed", wrong.status == 400 && wrong.message == "That isn't the main account's password." && PinIs(MAIN, "2468"), wrong.status + " " + wrong.message);
    var other = Reset(MAIN, "other-secret", "1357");
    Ok("  another household's main password doesn't open this one", other.status == 400 && PinIs(MAIN, "2468"));
    for (var i = 0; i < 5; i++) Reset(MAIN, "guess", "1357");
    var limited = Reset(MAIN, "main-secret", "1357");
    Ok("  every attempt counts: after 5 in 15 minutes, 429, even with the right password", limited.status == 429 && PinIs(MAIN, "2468"), limited.status + "");

    ClearLimit();
    var full = Reset(FULL, "main-secret", "1111");
    Ok("a Full profile, with the main account's password: 204", (full.status == 204 || full.status == 200) && PinIs(MAIN, "1111"), full.status + " " + full.message);
    ClearLimit();
    var kid = Reset(KID, "main-secret", "9999");
    Ok("a Restricted profile: 403 pin-reset-not-allowed, even with the password", kid.status == 403 && kid.refusal == "pin-reset-not-allowed" && PinIs(MAIN, "1111"), kid.status + " " + kid.refusal);
    var loner = Reset(LONER, "main-secret", "9999");
    Ok("an account in no household: 403", loner.status == 403);
    ClearLimit();
    var bad = Reset(MAIN, "main-secret", "12a4");
    Ok("a PIN that isn't 4 digits: 400", bad.status == 400 && PinIs(MAIN, "1111"));

    managed.GetMethod("Clear", Any).Invoke(null, null);
    ResetLimits();
    var start = Call(manageType, "StartManagedSession", MAIN, body: new() { ["ProfileId"] = KID, ["HouseholdPin"] = "1111" });
    var mtoken = (string)Get(start.value, "AccessToken");
    ClearLimit();
    var viaManaged = Reset(KID, "main-secret", "9999", mtoken);
    Ok("a managed session: 403", viaManaged.status == 403 && viaManaged.refusal == "pin-reset-not-allowed" && PinIs(MAIN, "1111"), viaManaged.status + " " + viaManaged.refusal);
    managed.GetMethod("Clear", Any).Invoke(null, null);
}

// ── 4. The administrator's list of plugins ──────────────────────────────────
Console.WriteLine();
Console.WriteLine("── 4. Allow Restricted profiles to make changes ─────────────────");
{
    var g = Call(manageType, "GetRestrictedPlugins", ADMIN);
    var items = ((IEnumerable)g.value).Cast<object>().ToList();
    Ok("every installed plugin but Homestead and Jellyfin's built-in ones is listed, switched off", g.status == 200 && items.Count == 1
       && (string)Get(items[0], "Name") == "Enhanced Example" && !(bool)Get(items[0], "Allowed"), g.status + " " + items.Count);
    var s = Call(manageType, "SetRestrictedPlugin", ADMIN, body: new() { ["PluginId"] = PLUGIN_ID, ["Allowed"] = true });
    var after = ((IEnumerable)Call(manageType, "GetRestrictedPlugins", ADMIN).value).Cast<object>().ToList();
    Ok("switching one on is saved", s.status == 204 && (bool)Get(after[0], "Allowed"));
    Call(manageType, "SetRestrictedPlugin", ADMIN, body: new() { ["PluginId"] = PLUGIN_ID, ["Allowed"] = false });
    Ok("and off again", !((List<Guid>)cfgType.GetProperty("RestrictedWritablePlugins").GetValue(config)).Contains(PLUGIN_ID));
    Ok("only an administrator sees or changes it (1.1.10: 403)", Call(manageType, "GetRestrictedPlugins", MAIN).status == 403
       && Call(manageType, "SetRestrictedPlugin", MAIN, body: new() { ["PluginId"] = PLUGIN_ID, ["Allowed"] = true }).status == 403);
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
    public Dictionary<Guid, UserConfiguration> Configs = new();
    public List<SessionInfo> Sessions = new();
    public Dictionary<Guid, string> Passwords = new();
    public int AuthCalls;
    public HashSet<Guid> Admins = new();
    public List<Guid> Updated = new();
    public List<Guid> Cleared = new();
    public List<string> LoggedOut = new();
    public List<AuthenticationRequest> Minted = new();
    public List<(string DeviceId, string Token)> LeftoverDevices = new();
    public List<LocalPlugin> Plugins = new();
    // DisplayPreferences CustomPrefs, by (user, item, client), as Jellyfin stores them: one row per key.
    public Dictionary<(Guid, Guid, string), Dictionary<string, string>> Prefs = new();
    public int PrefWrites;

    public void Add(Guid id, string name)
    {
        var u = new User(name, "Jellyfin.Server.Implementations.Users.DefaultAuthenticationProvider", "x");
        typeof(User).GetProperty("Id").SetValue(u, id);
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
            {
                var user = (User)args[0];
                return new UserDto
                {
                    Id = user.Id,
                    Name = user.Username,
                    PrimaryImageTag = user.ProfileImage == null ? null : "tag-" + user.Id.ToString("N"),
                    Policy = new UserPolicy { AuthenticationProviderId = user.AuthenticationProviderId, PasswordResetProviderId = "x", IsAdministrator = W.Admins.Contains(user.Id) },
                    Configuration = W.Configs.TryGetValue(user.Id, out var c) ? c : new UserConfiguration(),
                };
            }
            case "UpdateUserAsync":
                W.Updated.Add(((User)args[0]).Id);
                return Task.CompletedTask;
            case "ClearProfileImageAsync":
                W.Cleared.Add(((User)args[0]).Id);
                ((User)args[0]).ProfileImage = null;
                return Task.CompletedTask;
            case "AuthenticateDirect":
            {
                var req = (AuthenticationRequest)args[0];
                W.Minted.Add(req);
                return Task.FromResult(new MediaBrowser.Controller.Authentication.AuthenticationResult { AccessToken = "managed-" + W.Minted.Count + "-" + req.DeviceId });
            }
            case "Logout" when args.Length == 1 && args[0] is string token:
                W.LoggedOut.Add(token);
                return Task.CompletedTask;
            case "GetDevices":
            {
                var q = (Jellyfin.Data.Queries.DeviceQuery)args[0];
                var rows = new List<Device>();
                foreach (var mint in W.Minted.Select((r, i) => (r, i)))
                {
                    if (q.DeviceId == null || q.DeviceId == mint.r.DeviceId)
                    {
                        var d = new Device(mint.r.UserId, "app", "1", "dev", mint.r.DeviceId);
                        typeof(Device).GetProperty("AccessToken").SetValue(d, "managed-" + (mint.i + 1) + "-" + mint.r.DeviceId);
                        rows.Add(d);
                    }
                }
                foreach (var (id, tok) in W.LeftoverDevices)
                {
                    if (q.DeviceId != null && q.DeviceId != id) continue;
                    var d = new Device(Guid.Empty, "app", "1", "dev", id);
                    typeof(Device).GetProperty("AccessToken").SetValue(d, tok);
                    rows.Add(d);
                }
                return new QueryResult<Device>(rows);
            }
            case "ListCustomItemDisplayPreferences":
                return W.Prefs.TryGetValue(((Guid)args[0], (Guid)args[1], (string)args[2]), out var cp)
                    ? new Dictionary<string, string>(cp) : new Dictionary<string, string>();
            case "SetCustomItemDisplayPreferences":
                W.PrefWrites++;
                W.Prefs[((Guid)args[0], (Guid)args[1], (string)args[2])] = new Dictionary<string, string>((Dictionary<string, string>)args[3]);
                return null;
            case "AuthenticateUser":
            {
                // Jellyfin's own check: the user by name, the password; a wrong one throws.
                W.AuthCalls++;
                var name = (string)args[0];
                var pw = (string)args[1];
                var user = W.Users.Values.FirstOrDefault(x => string.Equals(x.Username, name, StringComparison.OrdinalIgnoreCase));
                if (user == null || !W.Passwords.TryGetValue(user.Id, out var real) || real != pw)
                    return Task.FromException<User>(new System.Security.Authentication.AuthenticationException("Invalid username or password entered."));
                return Task.FromResult(user);
            }
            case "get_Sessions":
                return (IEnumerable<SessionInfo>)W.Sessions;
            case "get_Plugins":
                return (IReadOnlyList<LocalPlugin>)W.Plugins;
            case "GetVirtualFolders":
                return new List<MediaBrowser.Model.Entities.VirtualFolderInfo>();
            case "IsInLocalNetwork":
                return false;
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

/// <summary>A request's services: Jellyfin's display preferences, nothing else.</summary>
public class OneService : IServiceProvider
{
    private readonly Dictionary<Type, object> _services = new();
    public OneService(Type type, object value) { _services[type] = value; }
    public void Add(Type type, object value) => _services[type] = value;
    public object GetService(Type serviceType) => _services.TryGetValue(serviceType, out var v) ? v : null;
}

/// <summary>IServerApplicationPaths for the plugin: every folder is the temp folder, but the user and plugin folders.</summary>
public class ServerPaths : DispatchProxy
{
    public string Root, Users, Plugins;

    public static MediaBrowser.Controller.IServerApplicationPaths Create(string root, string users, string plugins = null)
    {
        var p = Create<MediaBrowser.Controller.IServerApplicationPaths, ServerPaths>();
        var self = (ServerPaths)(object)p;
        self.Root = root; self.Users = users; self.Plugins = plugins ?? Path.Combine(root, "plugins");
        return p;
    }

    protected override object Invoke(MethodInfo m, object[] args)
    {
        if (m.Name == "get_UserConfigurationDirectoryPath") return Users;
        if (m.Name == "get_PluginsPath") return Plugins;
        if (m.Name == "get_SystemConfigurationFilePath") return Path.Combine(Root, "system.xml");
        if (m.ReturnType == typeof(string)) return Root;
        return null;
    }
}

sealed class StubXml : MediaBrowser.Model.Serialization.IXmlSerializer
{
    public void SerializeToStream(object obj, Stream stream) { }
    public void SerializeToFile(object obj, string file) { }
    public object DeserializeFromFile(Type type, string file) => throw new FileNotFoundException("stub serializer", file);
    public object DeserializeFromStream(Type type, Stream stream) => throw new NotSupportedException();
    public object DeserializeFromBytes(Type type, byte[] buffer) => throw new NotSupportedException();
}

// Jellyfin 12.4's controllers and actions, by their full names (Jellyfin.Api/Controllers).
namespace Jellyfin.Api.Controllers
{
    public class PlaystateController
    {
        public void ReportPlaybackStart() { } public void ReportPlaybackProgress() { } public void ReportPlaybackStopped() { }
        public void MarkPlayedItem() { } public void MarkUnplayedItem() { } public void PingPlaybackSession() { }
    }
    public class MediaInfoController { public void GetPostedPlaybackInfo() { } public void OpenLiveStream() { } public void CloseLiveStream() { } }
    public class HlsSegmentController { public void StopEncodingProcess() { } }
    public class UserLibraryController
    {
        public void MarkFavoriteItem() { } public void MarkFavoriteItemLegacy() { } public void UnmarkFavoriteItem() { } public void UnmarkFavoriteItemLegacy() { }
        public void DeleteUserItemRating() { } public void DeleteUserItemRatingLegacy() { } public void UpdateUserItemRating() { } public void UpdateUserItemRatingLegacy() { }
    }
    public class ItemsController { public void UpdateItemUserData() { } public void UpdateItemUserDataLegacy() { } }
    public class SessionController
    {
        public void PostCapabilities() { } public void PostFullCapabilities() { } public void ReportViewing() { } public void ReportSessionEnded() { }
        public void SendGeneralCommand() { } public void DisplayContent() { } public void Play() { } public void SendPlaystateCommand() { }
        public void SendSystemCommand() { } public void SendFullGeneralCommand() { } public void SendMessageCommand() { }
    }
    public class SystemController { public void PingSystem() { } }
    public class ClientLogController { public void LogFile() { } }
    public class UserController
    {
        public void AuthenticateUser() { } public void AuthenticateUserByName() { } public void AuthenticateWithQuickConnect() { }
        public void ForgotPassword() { } public void ForgotPasswordPin() { } public void UpdateUserConfiguration() { } public void UpdateUserConfigurationLegacy() { }
        public void UpdateUserPassword() { } public void UpdateUser() { }
    }
    public class QuickConnectController { public void InitiateQuickConnect() { } public void AuthorizeQuickConnect() { } }
    public class DisplayPreferencesController { public void UpdateDisplayPreferences() { } public void GetDisplayPreferences() { } }
    public class PlaylistsController { public void CreatePlaylist() { } public void AddItemToPlaylist() { } public void GetPlaylistItems() { } }
    public class ImageController { public void PostUserImage() { } }
    public class SyncPlayController { public void SyncPlayJoinGroup() { } }
}

namespace Elsewhere
{
    // A plugin's controller, such as a Seerr proxy.
    public class SeerrProxyController { public void RequestMedia() { } public void Search() { } public void SaveUserSettings() { } }
}
