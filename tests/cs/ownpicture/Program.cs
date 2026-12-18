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
// Homestead (owner, 7 Dec): a household member sets and reads its OWN picture,
// GET and POST /plugins/homestead/me/picture, with its own token and no household PIN.
//
// Driven through the real controller routes with a modelled Jellyfin, as tests/cs/mainonly
// is (its scaffolding is copied below). What has to hold:
//   - a profile sets its own picture, and nothing else changes on any row;
//   - there is no way to reach a sibling's or the main account's picture;
//   - a main account sets its own (its row is made when it has none, as /update does);
//   - anyone outside a household, or a retired profile, is refused with 403, never 404
//     (the Starkfin apps read 404 as "older Homestead");
//   - a bad picture gets /update's 400 and changes nothing; no session gets 401;
//   - the writes are rate limited.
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

var tempDir = Path.Combine(Path.GetTempPath(), "homestead-ownpicture-" + Guid.NewGuid().ToString("N"));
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

// The household: a main account with a PIN, a profile with a PIN, a profile without one,
// a main account with profiles but no row of its own, a retired profile, and an account
// in no household at all.
var MAIN = Guid.NewGuid(); world.Add(MAIN, "Alex");
var KIDS = Guid.NewGuid(); world.Add(KIDS, "Alex_kids");
var TEEN = Guid.NewGuid(); world.Add(TEEN, "Alex_teen");
var GONE = Guid.NewGuid(); world.Add(GONE, "Alex_gone");
Map(MAIN, MAIN, pin: "1111");
var kidsRow = Map(KIDS, MAIN, pin: "2222");
var teenRow = Map(TEEN, MAIN);
Map(GONE, MAIN);
((List<Guid>)cfgType.GetProperty("RetiredProfileUserIds").GetValue(config)).Add(GONE);
var ROWLESS = Guid.NewGuid(); world.Add(ROWLESS, "Ruby");
var RUBYKID = Guid.NewGuid(); world.Add(RUBYKID, "Ruby_kid");
Map(RUBYKID, ROWLESS);
var LONER = Guid.NewGuid(); world.Add(LONER, "Sam");
var ADMINLONE = Guid.NewGuid(); world.Add(ADMINLONE, "Root"); world.Admins.Add(ADMINLONE);

object RowOf(Guid id) => mappings.Cast<object>().FirstOrDefault(m => (Guid)mapType.GetProperty("ProfileUserId").GetValue(m) == id);
string ImageOf(Guid id) => RowOf(id) is { } r ? (string)mapType.GetProperty("ProfileImage").GetValue(r) : null;
string Fingerprint(object row) => string.Join("|", mapType.GetProperties()
    .Where(p => p.Name != "ProfileImage" && p.GetIndexParameters().Length == 0)
    .Select(p => p.Name + "=" + System.Text.Json.JsonSerializer.Serialize(p.GetValue(row))));

void ResetLimits()
{
    var rl = asm.GetType("Jellyfin.Plugin.Homestead.Controllers.RateLimiter", true);
    var limiter = rl.GetField("OwnPicture", Any)?.GetValue(null);
    foreach (var id in new[] { MAIN, KIDS, TEEN, GONE, ROWLESS, RUBYKID, LONER, ADMINLONE })
        limiter?.GetType().GetMethod("Reset")?.Invoke(limiter, new object[] { "own-picture_" + id.ToString("N") });
}

string Png(int bytes)
{
    var b = new byte[bytes];
    new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(b, 0);
    return "data:image/png;base64," + Convert.ToBase64String(b);
}
Dictionary<string, object> Pic(string image)
{
    var d = new Dictionary<string, object> { ["ProfileImage"] = image };
    return d;
}
int CallNull(MethodInfo route, Guid caller)
{
    // The body MVC hands the route for an empty request under EmptyBodyBehavior.Allow: null.
    var ctor = ctrlType.GetConstructors().First();
    var c = (ControllerBase)ctor.Invoke(ctor.GetParameters().Select(p =>
        p.ParameterType == typeof(IUserManager) ? users
        : p.ParameterType == typeof(ISessionManager) ? sessions
        : p.ParameterType == typeof(IDeviceManager) ? devices
        : p.ParameterType == typeof(ILibraryManager) ? library
        : p.ParameterType == typeof(INetworkManager) ? network
        : p.ParameterType.Name.StartsWith("ILogger") ? Activator.CreateInstance(typeof(NullLogger<>).MakeGenericType(ctrlType))
        : (object)null).ToArray());
    var claims = caller == Guid.Empty ? Array.Empty<Claim>() : new[] { new Claim("Jellyfin-UserId", caller.ToString()) };
    c.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")) } };
    var task = (Task)route.Invoke(c, new object[] { null });
    task.GetAwaiter().GetResult();
    var inner = task.GetType().GetProperty("Result").GetValue(task);
    inner = inner?.GetType().GetProperty("Result")?.GetValue(inner) ?? inner;
    return inner switch { ObjectResult o => o.StatusCode ?? 200, StatusCodeResult sc => sc.StatusCode, _ => -1 };
}
string UrlOf(object value) => value?.GetType().GetProperty("ProfileImage")?.GetValue(value) as string;
var imageFolder = Path.Combine(tempDir, "plugins", "Homestead");
bool FileFor(Guid id) => Directory.Exists(imageFolder) && Directory.GetFiles(imageFolder, id + ".*").Length > 0;

Console.WriteLine();
Console.WriteLine("── The routes exist ───────────────────────────────────────────");
{
    var post = ctrlType.GetMethod("SetOwnPicture");
    var get = ctrlType.GetMethod("GetOwnPicture");
    Ok("POST me/picture", post?.GetCustomAttributes().Any(a => a.GetType().Name == "HttpPostAttribute"
        && (string)a.GetType().GetProperty("Template").GetValue(a) == "me/picture") == true);
    Ok("GET me/picture", get?.GetCustomAttributes().Any(a => a.GetType().Name == "HttpGetAttribute"
        && (string)a.GetType().GetProperty("Template").GetValue(a) == "me/picture") == true);
    var body = post?.GetParameters().FirstOrDefault()?.ParameterType;
    Ok("the POST body has no profile id: only the caller's own picture can be named",
        body != null && body.GetProperty("ProfileId") == null && body.GetProperty("ProfileUserId") == null
        && body.GetProperty("ProfileImage") != null && body.GetProperty("ProfileImageThumb") != null);
}

Console.WriteLine();
Console.WriteLine("── A profile sets its own picture, with no PIN ────────────────");
{
    ResetLimits();
    // Every row gets its picture key (1.1.0) on the first save; give them now so the
    // comparison below sees only what me/picture changes.
    asm.GetType("Jellyfin.Plugin.Homestead.Configuration.PictureKeys", true).GetMethod("EnsureAll", Any).Invoke(null, new[] { config });
    var before = mappings.Cast<object>().ToDictionary(r => (Guid)mapType.GetProperty("ProfileUserId").GetValue(r), Fingerprint);
    var images = new[] { MAIN, TEEN }.ToDictionary(id => id, ImageOf);
    var r = Call("SetOwnPicture", KIDS, Pic(Png(64)));
    var url = UrlOf(r.value);
    var kidsKey = (string)mapType.GetProperty("PictureKey").GetValue(mappings.Cast<object>().First(m => (Guid)mapType.GetProperty("ProfileUserId").GetValue(m) == KIDS));
    Ok("200 with { ProfileImage }, its address carrying its picture key", r.status == 200 && url != null && url.StartsWith("/plugins/homestead/image/" + KIDS + "?k=" + kidsKey + "&v="), r.status + " " + r.message + " " + url);
    Ok("its row now has that picture", ImageOf(KIDS) == url);
    Ok("and the file is written under its own id", FileFor(KIDS));
    var bodyType = ctrlType.GetMethod("SetOwnPicture").GetParameters()[0].ParameterType;
    Ok("though the profile and the main account both have PINs, none was asked (the body has no PIN field)",
        bodyType.GetProperty("Pin") == null && bodyType.GetProperty("MasterPin") == null);
    var after = mappings.Cast<object>().ToDictionary(row => (Guid)mapType.GetProperty("ProfileUserId").GetValue(row), Fingerprint);
    Ok("no other field on any row changed", before.All(kv => after.TryGetValue(kv.Key, out var a) && a == kv.Value));
    Ok("the main account's and the sibling's pictures are untouched", images.All(kv => ImageOf(kv.Key) == kv.Value));
    Ok("no file for the main account or the sibling", !FileFor(MAIN) && !FileFor(TEEN));

    var g = Call("GetOwnPicture", KIDS);
    Ok("GET me/picture reads it back", g.status == 200 && UrlOf(g.value) == url, g.status + " " + UrlOf(g.value));

    var img = CallRaw("GetProfileImage", KIDS, new object[] { KIDS, null, kidsKey });
    Ok("and /image/{own id} serves its bytes to its own token (a file result)",
        img.status == -1 && img.message != null && img.message.Contains("File"), img.status + " " + img.message);
}

Console.WriteLine();
Console.WriteLine("── A profile can't reach a sibling or the main account ────────");
{
    ResetLimits();
    var mainBefore = ImageOf(MAIN);
    var teenBefore = ImageOf(TEEN);
    // A ProfileId in the body is not a field of the request, so it can't be honoured.
    var body = Pic(Png(80));
    body["ProfileId"] = TEEN;
    body["ProfileUserId"] = MAIN;
    var r = Call("SetOwnPicture", KIDS, body);
    Ok("a body naming the sibling or the main changes the caller's own picture only",
        r.status == 200 && ImageOf(TEEN) == teenBefore && ImageOf(MAIN) == mainBefore && ImageOf(KIDS) == UrlOf(r.value));
    Ok("the sibling still has no picture file", !FileFor(TEEN) && !FileFor(MAIN));
}

Console.WriteLine();
Console.WriteLine("── A main account sets its own ────────────────────────────────");
{
    ResetLimits();
    var kidsBefore = ImageOf(KIDS);
    var r = Call("SetOwnPicture", MAIN, Pic(Png(64)));
    Ok("200, and its own row has the picture", r.status == 200 && ImageOf(MAIN) == UrlOf(r.value) && FileFor(MAIN), r.status + " " + r.message);
    Ok("its profiles' pictures are untouched", ImageOf(KIDS) == kidsBefore && ImageOf(TEEN) == null);

    var none = Call("GetOwnPicture", ROWLESS);
    Ok("a main with profiles but no row of its own reads null", none.status == 200 && UrlOf(none.value) == null, none.status + " " + none.message);
    // Serialised as Jellyfin writes its answers: nulls left out unless the property says otherwise.
    var jellyfinLike = new System.Text.Json.JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };
    var written = System.Text.Json.JsonSerializer.Serialize(none.value, jellyfinLike);
    Ok("written as an explicit null under Jellyfin's options, as the apps read it", written == "{\"ProfileImage\":null}", written);
    var made = Call("SetOwnPicture", ROWLESS, Pic(Png(64)));
    var row = RowOf(ROWLESS);
    Ok("and setting one makes its row, as /update does", made.status == 200 && row != null
        && (Guid)mapType.GetProperty("MasterUserId").GetValue(row) == ROWLESS
        && (string)mapType.GetProperty("ProfileName").GetValue(row) == "Ruby"
        && (string)mapType.GetProperty("ProfileImage").GetValue(row) == UrlOf(made.value), made.status + " " + made.message);
}

Console.WriteLine();
Console.WriteLine("── An ordinary account in no household (a household of one) ───");
{
    // 1.1.2.4 (web review, 8 Dec): any account that isn't an administrator may start a
    // household, as in the apps; its own picture is its own, with no household row needed.
    ResetLimits();
    Ok("before: no row for it", RowOf(LONER) == null);
    var g0 = Call("GetOwnPicture", LONER);
    Ok("GET 200 with no picture", g0.status == 200 && UrlOf(g0.value) == null, g0.status + " " + g0.message);
    var r = Call("SetOwnPicture", LONER, Pic(Png(64)));
    Ok("POST sets it", r.status == 200 && UrlOf(r.value) != null && FileFor(LONER), r.status + " " + r.message + " " + r.refusal);
    Ok("  on a row of its own, as a main account's (it names itself)", RowOf(LONER) is { } row
        && (Guid)mapType.GetProperty("MasterUserId").GetValue(row) == LONER && ImageOf(LONER) == UrlOf(r.value));
    var g = Call("GetOwnPicture", LONER);
    Ok("GET reads it back", g.status == 200 && UrlOf(g.value) == UrlOf(r.value));
    var sug = Call("GetAvatarSuggestion", LONER);
    Ok("the first-use step and Add profile's suggestion answer it (not 403)", sug.status == 200 && Call("FirstAvatar", LONER, null).status == 200, sug.status + " " + sug.message);
}

Console.WriteLine();
Console.WriteLine("── Refusals: 403, never 404 ───────────────────────────────────");
{
    ResetLimits();
    var count = mappings.Count;
    // 1.1.2.4: an administrator outside a household is refused (the owner's rule).
    var r = Call("SetOwnPicture", ADMINLONE, Pic(Png(64)));
    Ok("an administrator outside a household: POST 403, X-Homestead-Refusal: not-in-household",
        r.status == 403 && r.message != null && r.refusal == "not-in-household", r.status + " " + r.message + " " + r.refusal);
    Ok("and no row or file is made for it", mappings.Count == count && !FileFor(ADMINLONE));
    var g = Call("GetOwnPicture", ADMINLONE);
    Ok("GET 403 too, with the same refusal", g.status == 403 && g.refusal == "not-in-household", g.status + " " + g.message + " " + g.refusal);
    Ok("  and no avatar suggestion or first-use step for it", Call("GetAvatarSuggestion", ADMINLONE).status == 403 && Call("FirstAvatar", ADMINLONE, null).status == 403);
    r = Call("SetOwnPicture", GONE, Pic(Png(64)));
    Ok("a retired profile: POST 403 not-in-household", r.status == 403 && r.refusal == "not-in-household" && ImageOf(GONE) == null && !FileFor(GONE), r.status + " " + r.message);
    Ok("GET 403", Call("GetOwnPicture", GONE).status == 403);
}

Console.WriteLine();
Console.WriteLine("── Bad pictures and no session ────────────────────────────────");
{
    ResetLimits();
    var before = ImageOf(TEEN);
    var r = Call("SetOwnPicture", TEEN, Pic("data:image/png;base64,@@@not base64@@@"));
    Ok("an unreadable picture: 400, with the text /update gives", r.status == 400 && r.message == "That image could not be read.", r.status + " " + r.message);
    Ok("and nothing changed", ImageOf(TEEN) == before && !FileFor(TEEN));
    r = Call("SetOwnPicture", TEEN, Pic("data:image/png;base64," + Convert.ToBase64String(new byte[9 * 1024 * 1024])));
    Ok("a picture over the size limit: 400", r.status == 400 && r.message != null && ImageOf(TEEN) == before, r.status + " " + r.message);
    r = Call("SetOwnPicture", TEEN, Pic("https://example.com/me.png"));
    Ok("a picture on another server: 400 (only a data: picture is taken here)", r.status == 400 && ImageOf(TEEN) == before, r.status + " " + r.message);
    r = Call("SetOwnPicture", TEEN, Pic(""));
    Ok("no picture: 400", r.status == 400 && ImageOf(TEEN) == before, r.status + " " + r.message);

    r = Call("SetOwnPicture", Guid.Empty, Pic(Png(64)));
    Ok("no session: POST 401", r.status == 401, r.status + " " + r.message);
    var nobody = ctrlType.GetMethod("SetOwnPicture");
    Ok("no session and no body: still 401 (the empty body reaches the route)", CallNull(nobody, Guid.Empty) == 401);
    Ok("a session and no body: the route's own 400", CallNull(nobody, TEEN) == 400);
    Ok("no session: GET 401", Call("GetOwnPicture", Guid.Empty).status == 401);
}

Console.WriteLine();
Console.WriteLine("── Rate limit ──────────────────────────────────────────────────");
{
    ResetLimits();
    var statuses = Enumerable.Range(0, 21).Select(_ => Call("SetOwnPicture", TEEN, Pic(Png(64))).status).ToList();
    Ok("20 writes in ten minutes go through", statuses.Take(20).All(s => s == 200), string.Join(",", statuses));
    Ok("the 21st is 429", statuses[20] == 429, statuses[20].ToString());
    Ok("another account is not held up by it", Call("SetOwnPicture", KIDS, Pic(Png(64))).status == 200);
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
    public Dictionary<Guid, User> Users = new();
    public HashSet<Guid> Admins = new();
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
                    Policy = new UserPolicy { AuthenticationProviderId = user.AuthenticationProviderId, PasswordResetProviderId = "x", IsAdministrator = W.Admins.Contains(user.Id) },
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
