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
// Homestead, profile-name rule: a generic profile name ("Kids") never clashes across households,
// and Home Assistant can read the profile list with a Jellyfin API key.
//
//  1. Profile names differ only inside one household (trimmed, case-insensitive), and may
//     not equal the main account's own username. 400 "You already have a profile called X."
//  2. The hidden Jellyfin username is "<main>_<name without spaces>"; if anything holds it,
//     "-2", "-3" ... and after a cap a short random suffix. It never causes a refusal.
//  3. GET admin/mappings (only) also accepts a Jellyfin API key (claim Jellyfin-IsApiKey).
//
// Drives the real controller routes with a modelled Jellyfin (the pinlength pattern).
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
var naming = asm.GetType("Jellyfin.Plugin.Homestead.Controllers.ProfileNaming", true);
const BindingFlags Any = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

var tempDir = Path.Combine(Path.GetTempPath(), "homestead-profilenames-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(tempDir);
var plugin = Activator.CreateInstance(pluginType, new StubPaths(tempDir), new StubXml());
var config = pluginType.GetProperty("Configuration").GetValue(plugin);
var mappings = (IList)cfgType.GetProperty("Mappings").GetValue(config);

object Map(Guid profile, Guid master, string name)
{
    var m = Activator.CreateInstance(mapType);
    mapType.GetProperty("ProfileUserId").SetValue(m, profile);
    mapType.GetProperty("MasterUserId").SetValue(m, master);
    mapType.GetProperty("ProfileName").SetValue(m, name);
    mappings.Add(m);
    return m;
}
string RowName(Guid id) => (string)mapType.GetProperty("ProfileName").GetValue(
    mappings.Cast<object>().First(m => (Guid)mapType.GetProperty("ProfileUserId").GetValue(m) == id));

var world = new World();
var users = World.Create<IUserManager>(world);
var sessions = World.Create<ISessionManager>(world);
var devices = World.Create<IDeviceManager>(world);
var library = World.Create<ILibraryManager>(world);
var network = World.Create<INetworkManager>(world);

// claims: the caller's claims. A user token carries Jellyfin-IsApiKey = "False" (Jellyfin's
// CustomAuthenticationHandler always writes it); an API key carries "True" and no real user.
(int status, string message, object value) Call(string method, Claim[] claims, Dictionary<string, object> body = null, string authType = "CustomAuthentication")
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
    var http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, authType)) };
    http.Connection.RemoteIpAddress = System.Net.IPAddress.Parse("203.0.113.7");
    http.Request.Headers["Authorization"] = "MediaBrowser Client=\"Homestead\", Device=\"Apple TV\", DeviceId=\"atv-1\", Version=\"1.0\", Token=\"t\"";
    c.ControllerContext = new ControllerContext { HttpContext = http };

    var invokeArgs = route.GetParameters().Select(p =>
    {
        if (p.ParameterType.IsValueType) return p.HasDefaultValue ? p.DefaultValue : Activator.CreateInstance(p.ParameterType);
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

Claim[] AsUser(Guid id) => new[] { new Claim("Jellyfin-UserId", id.ToString()), new Claim("Jellyfin-IsApiKey", "False") };
Claim[] AsApiKey() => new[]
{
    new Claim("Jellyfin-UserId", Guid.Empty.ToString("N")),
    new Claim(ClaimTypes.Role, "Administrator"),
    new Claim("Jellyfin-IsApiKey", "True"),
};

(int status, string message, object value) Create(Guid master, string name)
    => Call("CreateProfile", AsUser(master), new() { ["ProfileName"] = name });
(int status, string message, object value) Update(Guid master, Guid profile, string name)
    => Call("UpdateProfile", AsUser(master), new() { ["ProfileId"] = profile, ["ProfileName"] = name });
Guid IdOf(string username) => world.Users.Values.First(u => u.Username == username).Id;
string NameOf(Guid id) => world.Users[id].Username;
bool Has(string username) => world.Users.Values.Any(u => u.Username == username);
int RealRenames() => world.Renamed.Count(r => !r.from.StartsWith("homestead_tmp_"));

// ── The helper ───────────────────────────────────────────────────────────────
var choose = naming.GetMethod("ChooseUsername", Any);
string Choose(string master, string name, Func<string, bool> taken, string current = null)
    => (string)choose.Invoke(null, new object[] { master, name, taken, current });
var CAP = (int)naming.GetField("UsernameSuffixCap", Any).GetValue(null);

Console.WriteLine();
Console.WriteLine("── The username helper ─────────────────────────────────────────");
{
    Ok("a free base is taken as is", Choose("bob", "Kids", n => false) == "bob_Kids");
    Ok("spaces are dropped from the name", Choose("bob", "Movie Night", n => false) == "bob_MovieNight");
    Ok("a taken base gets -2", Choose("bob", "Kids", n => n == "bob_Kids") == "bob_Kids-2");
    Ok("the check is case-insensitive", Choose("bob", "Kids", n => string.Equals(n, "BOB_KIDS", StringComparison.OrdinalIgnoreCase)) == "bob_Kids-2");
    Ok("-2 taken as well: -3", Choose("bob", "Kids", n => n == "bob_Kids" || n == "bob_Kids-2") == "bob_Kids-3");
    var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "bob_Kids" };
    for (int i = 2; i <= 9; i++) set.Add("bob_Kids-" + i);
    Ok("-2 to -9 taken: -10", Choose("bob", "Kids", set.Contains) == "bob_Kids-10");
    Ok("the cap is a sane number", CAP >= 10 && CAP <= 1000, CAP.ToString());

    var tried = new List<string>();
    bool Numbered(string n)
    {
        tried.Add(n);
        if (n == "bob_Kids") return true;
        var m = System.Text.RegularExpressions.Regex.Match(n, @"^bob_Kids-(\d+)$");
        return m.Success && int.Parse(m.Groups[1].Value) <= CAP;
    }
    var fallback = Choose("bob", "Kids", Numbered);
    Ok("every number from 2 to the cap is tried before the fallback",
       Enumerable.Range(2, CAP - 1).All(i => tried.Contains("bob_Kids-" + i)));
    Ok("past the cap: a short random suffix",
       System.Text.RegularExpressions.Regex.IsMatch(fallback, @"^bob_Kids-[0-9a-f]{4,12}$") && !Numbered(fallback), fallback);
    Ok("and two fallbacks differ (it is random)", fallback != Choose("bob", "Kids", n => n == "bob_Kids" || System.Text.RegularExpressions.Regex.IsMatch(n, @"^bob_Kids-\d+$") && int.Parse(n.Substring(9)) <= CAP));

    Ok("renaming: the current name matching the new base is kept", Choose("bob", "kids", n => n == "bob_Kids", "bob_Kids") == "bob_Kids");
    Ok("renaming: the current base plus a suffix is kept", Choose("bob", "Kids", n => n == "bob_Kids" || n == "bob_Kids-2", "bob_Kids-2") == "bob_Kids-2");
    Ok("renaming: a suffix match is case-insensitive", Choose("bob", "KIDS", n => true, "bob_kids-3") == "bob_kids-3");
    Ok("renaming: any other current name gets a free one", Choose("bob", "Art", n => false, "bob_Kids") == "bob_Art");
    Ok("renaming: and a taken one gets a suffix", Choose("bob", "Art", n => n == "bob_Art", "bob_Kids") == "bob_Art-2");
    Ok("renaming: bob_Kidsy is not bob_Kids with a suffix", Choose("bob", "Kids", n => false, "bob_Kidsy") == "bob_Kids");
    Ok("renaming: bob_Kids-x is not a numbered suffix", Choose("bob", "Kids", n => false, "bob_Kids-x") == "bob_Kids");
}

Console.WriteLine();
Console.WriteLine("── The household rule (NameTakenInHousehold) ───────────────────");
{
    var m1 = Guid.NewGuid(); var p1 = Guid.NewGuid(); var p2 = Guid.NewGuid(); var other = Guid.NewGuid();
    var list = new List<object>();
    object Row(Guid p, Guid m, string n) { var r = Activator.CreateInstance(mapType); mapType.GetProperty("ProfileUserId").SetValue(r, p); mapType.GetProperty("MasterUserId").SetValue(r, m); mapType.GetProperty("ProfileName").SetValue(r, n); return r; }
    var mainRow = Row(m1, m1, "bob");
    var kids = Row(p1, m1, "Kids");
    var theirs = Row(p2, other, "Art");
    var typed = Activator.CreateInstance(typeof(List<>).MakeGenericType(mapType));
    foreach (var r in new[] { mainRow, kids, theirs }) ((IList)typed).Add(r);
    var taken = naming.GetMethod("NameTakenInHousehold", Any);
    bool T(string name, Guid? except = null) => (bool)taken.Invoke(null, new object[] { typed, m1, "bob", name, except });
    Ok("the same name in the household", T("Kids"));
    Ok("a different case", T("kIdS"));
    Ok("with spaces around it", T("  Kids  "));
    Ok("the main account's own username", T("bob") && T("BOB"));
    Ok("a free name", !T("Art"));
    Ok("another household's name is no clash", !T("Art") && !T("Smith"));
    Ok("the profile being renamed is not a clash with itself", !T("kids", p1) && !T("Kids", p1));
    Ok("but it still clashes with its siblings", T("bob", p1));
}

Console.WriteLine();
Console.WriteLine("── Two households both make \"Kids\" ─────────────────────────────");
var BOB = Guid.NewGuid(); world.Add(BOB, "bob"); Map(BOB, BOB, "bob");
var BOBSMITH = Guid.NewGuid(); world.Add(BOBSMITH, "bob_smith"); Map(BOBSMITH, BOBSMITH, "bob_smith");
var FAMILY = Guid.NewGuid(); world.Add(FAMILY, "family"); Map(FAMILY, FAMILY, "family");
var FAMKIDS = Guid.NewGuid(); world.Add(FAMKIDS, "family_Kids");   // an ordinary user, no mapping
var ADMIN = Guid.NewGuid(); world.Add(ADMIN, "root"); world.Admins.Add(ADMIN);
{
    var r = Create(BOBSMITH, "Kids");
    Ok("household bob_smith makes Kids: 200", r.status == 200, r.status + " " + r.message);
    Ok("its account is bob_smith_Kids", Has("bob_smith_Kids"));
    r = Create(BOB, "Kids");
    Ok("household bob makes Kids too: 200", r.status == 200, r.status + " " + r.message);
    Ok("its account is bob_Kids", Has("bob_Kids"));
    Ok("both show the name Kids", RowName(IdOf("bob_Kids")) == "Kids" && RowName(IdOf("bob_smith_Kids")) == "Kids");
    r = Create(BOB, "smith_Kids");
    Ok("bob's smith_Kids would be bob_smith_Kids: 200, not a refusal", r.status == 200, r.status + " " + r.message);
    Ok("it got bob_smith_Kids-2", Has("bob_smith_Kids-2"));
    Ok("the other household's account is untouched", RowName(IdOf("bob_smith_Kids")) == "Kids");
    Ok("the row keeps the name as typed", RowName(IdOf("bob_smith_Kids-2")) == "smith_Kids");
}

Console.WriteLine();
Console.WriteLine("── An ordinary user x_Kids already exists ──────────────────────");
{
    var r = Create(FAMILY, "Kids");
    Ok("household family makes Kids: 200", r.status == 200, r.status + " " + r.message);
    Ok("its account is family_Kids-2", Has("family_Kids-2"));
    Ok("the ordinary user is untouched", NameOf(FAMKIDS) == "family_Kids");
    Ok("the profile shows Kids", RowName(IdOf("family_Kids-2")) == "Kids");
}

Console.WriteLine();
Console.WriteLine("── Username holders in another case (the real comparison) ──────");
{
    var ANN = Guid.NewGuid(); world.Add(ANN, "ann"); Map(ANN, ANN, "ann");
    world.Add(Guid.NewGuid(), "ANN_KIDS");
    var r = Create(ANN, "Kids");
    Ok("create: an ordinary user ANN_KIDS holds ann_Kids: 200 with a suffix", r.status == 200 && Has("ann_Kids-2"), r.status + " " + r.message);
    world.Add(Guid.NewGuid(), "ANN_ART");
    r = Create(ANN, "Zed");
    var zed = IdOf("ann_Zed");
    r = Update(ANN, zed, "Art");
    Ok("rename: an ordinary user ANN_ART holds ann_Art: 200 with a suffix", r.status == 200 && NameOf(zed) == "ann_Art-2", r.status + " " + r.message + " " + NameOf(zed));
}

Console.WriteLine();
Console.WriteLine("── The same household: names must differ ───────────────────────");
{
    var before = world.Created.Count; var rows = mappings.Count;
    var msg = "You already have a profile called Kids.";
    var r = Create(BOB, "Kids");
    Ok("the same name: 400 with the owner's wording", r.status == 400 && r.message == msg, r.status + " " + r.message);
    r = Create(BOB, "kids");
    Ok("a case-only difference: 400", r.status == 400 && r.message == "You already have a profile called kids.", r.status + " " + r.message);
    r = Create(BOB, "  KIDS  ");
    Ok("padded and upper-case: 400, the message uses the trimmed name", r.status == 400 && r.message == "You already have a profile called KIDS.", r.status + " " + r.message);
    r = Create(BOB, "bob");
    Ok("the main account's own username: 400", r.status == 400 && r.message == "You already have a profile called bob.", r.status + " " + r.message);
    r = Create(BOB, "BOB");
    Ok("and in another case: 400", r.status == 400, r.status + " " + r.message);
    Ok("nothing was created", world.Created.Count == before && mappings.Count == rows);
    r = Create(BOB, "");
    Ok("ValidateProfileName's rules are unchanged: empty is still refused", r.status == 400 && r.message == "Enter a name for the profile.", r.status + " " + r.message);
    r = Create(BOB, "bad/name");
    Ok("and so is an illegal character", r.status == 400 && r.message.StartsWith("A profile name can use"), r.status + " " + r.message);
    Ok("the old username refusal is gone from the source",
       !File.ReadAllText(Path.Combine(RepoRoot(), "Controllers", "ProfilesController.cs")).Contains("A profile with this name already exists."));
}

Console.WriteLine();
Console.WriteLine("── Renaming ────────────────────────────────────────────────────");
{
    var kids = IdOf("bob_Kids");
    var renamesBefore = RealRenames();
    var r = Update(BOB, kids, "kids");
    Ok("Kids to kids (its own name, another case): 200", r.status == 200, r.status + " " + r.message);
    Ok("the shown name is now kids", RowName(kids) == "kids");
    Ok("the account was not renamed", NameOf(kids) == "bob_Kids" && RealRenames() == renamesBefore);
    r = Update(BOB, kids, "Kids");
    Ok("and back to Kids: 200", r.status == 200 && RowName(kids) == "Kids", r.status + " " + r.message);
    r = Update(BOB, kids, "Kids");
    Ok("saving with the same name: 200", r.status == 200, r.status + " " + r.message);

    var sib = IdOf("bob_smith_Kids-2");   // bob's "smith_Kids"
    r = Update(BOB, sib, "KIDS");
    Ok("renaming a sibling to another's name: 400", r.status == 400 && r.message == "You already have a profile called KIDS.", r.status + " " + r.message);
    Ok("and it keeps its name", RowName(sib) == "smith_Kids");
    r = Update(BOB, sib, "bob");
    Ok("renaming to the main account's username: 400", r.status == 400, r.status + " " + r.message);

    r = Update(BOB, sib, "Art");
    Ok("a free name: 200", r.status == 200, r.status + " " + r.message);
    Ok("the account follows: bob_Art", NameOf(sib) == "bob_Art");
    r = Update(BOB, sib, "smith_Kids");
    Ok("into a clash with another household's username: 200, not a refusal", r.status == 200, r.status + " " + r.message);
    Ok("it got a suffix: bob_smith_Kids-2 (free again)", NameOf(sib) == "bob_smith_Kids-2", NameOf(sib));
    var held = NameOf(sib);
    var n2 = RealRenames();
    r = Update(BOB, sib, "Smith_kids");
    Ok("saving it again, in another case: 200, the account stays as it is", r.status == 200 && NameOf(sib) == held && RealRenames() == n2, r.status + " " + r.message + " " + NameOf(sib));
    Ok("the other household's account is untouched", NameOf(IdOf("bob_smith_Kids")) == "bob_smith_Kids");

    // Jellyfin itself refuses a taken name; the helper must have seen it coming.
    world.Add(Guid.NewGuid(), "bob_Music");
    r = Update(BOB, sib, "Music");
    Ok("renaming onto an ordinary user's name: 200 with a suffix", r.status == 200 && NameOf(sib) == "bob_Music-2", r.status + " " + r.message + " " + NameOf(sib));
}

Console.WriteLine();
Console.WriteLine("── saving a profile whose name does not change ─────");
{
    // Data made before profile-name rule: a profile named like its master, and two siblings with one name.
    var LEG = Guid.NewGuid(); world.Add(LEG, "legacy"); Map(LEG, LEG, "legacy");
    var LP = Guid.NewGuid(); world.Add(LP, "legacy_Legacy"); Map(LP, LEG, "Legacy");
    var T1 = Guid.NewGuid(); world.Add(T1, "legacy_Twin"); Map(T1, LEG, "Twin");
    var T2 = Guid.NewGuid(); world.Add(T2, "legacy_Twin-2"); Map(T2, LEG, "twin");
    var r = Update(LEG, LP, "Legacy");
    Ok("a profile named like its master saves unchanged: 200", r.status == 200, r.status + " " + r.message);
    r = Update(LEG, LP, " LEGACY ");
    Ok("and with its own name in another case, padded: 200", r.status == 200, r.status + " " + r.message);
    r = Update(LEG, T1, "Twin");
    Ok("one of two same-name siblings saves unchanged: 200", r.status == 200, r.status + " " + r.message);
    r = Update(LEG, T2, "TWIN");
    Ok("the other one too (case only): 200", r.status == 200, r.status + " " + r.message);
    Ok("their accounts keep their usernames", NameOf(T1) == "legacy_Twin" && NameOf(T2) == "legacy_Twin-2");
    var Z = Guid.NewGuid(); world.Add(Z, "legacy_Zed"); Map(Z, LEG, "Zed");
    r = Update(LEG, Z, "twin");
    Ok("a different profile renamed to that name is still refused: 400", r.status == 400, r.status + " " + r.message);
    r = Update(LEG, Z, "legacy");
    Ok("and to the main account's username: 400", r.status == 400, r.status + " " + r.message);
    r = Update(LEG, LP, "Twin");
    Ok("a legacy profile renamed to a sibling's name is refused too", r.status == 400, r.status + " " + r.message);
}

Console.WriteLine();
Console.WriteLine("── a refused name changes nothing, even with a picture ─");
{
    var kidsId = IdOf("bob_Kids");
    var r = Call("UpdateProfile", AsUser(BOB), new() { ["ProfileId"] = kidsId, ["ProfileName"] = "bob", ["ProfileImage"] = "data:image/png;base64,iVBORw0KGgo=" });
    Ok("duplicate name plus a picture: the name refusal wins, before the picture", r.status == 400 && r.message == "You already have a profile called bob.", r.status + " " + r.message);
    var row = mappings.Cast<object>().First(m => (Guid)mapType.GetProperty("ProfileUserId").GetValue(m) == kidsId);
    Ok("the picture was not stored", string.IsNullOrEmpty((string)mapType.GetProperty("ProfileImage").GetValue(row)));
}

Console.WriteLine();
Console.WriteLine("── a random suffix is kept on rename ───────────────");
{
    Ok("bob_Kids-a3f9c1 (6 hex) is kept", Choose("bob", "Kids", n => true, "bob_Kids-a3f9c1") == "bob_Kids-a3f9c1");
    Ok("a 12-hex suffix is kept", Choose("bob", "Kids", n => true, "bob_Kids-a3f9c10b72de") == "bob_Kids-a3f9c10b72de");
    Ok("a suffix of other letters is not", Choose("bob", "Kids", n => false, "bob_Kids-xyz123") == "bob_Kids");
    Ok("a 5-hex tail is not", Choose("bob", "Kids", n => false, "bob_Kids-a3f9c") == "bob_Kids");
}

Console.WriteLine();
Console.WriteLine("── a rename waits for the household gate ───────────");
{
    var gate = (System.Threading.SemaphoreSlim)ctrlType.GetField("CreateGate", Any).GetValue(null);
    gate.Wait();
    var kidsId = IdOf("bob_Kids");
    var t = Task.Run(() => Update(BOB, kidsId, "Kids"));
    var done = t.Wait(400);
    Ok("while a create/rename holds the gate, /update waits", !done);
    gate.Release();
    Ok("and finishes when it is released: 200", t.Wait(5000) && t.Result.status == 200, t.IsCompleted ? t.Result.status + " " + t.Result.message : "still waiting");
}

Console.WriteLine();
Console.WriteLine("── an API key on any other route is 401 ────────────");
{
    foreach (var route in new[] { "GetProfiles", "GetLibraries", "GetPreferences", "GetAuditLogs", "GetPanicStatus" })
    {
        var rr = Call(route, AsApiKey());
        Ok("API key on " + route + ": 401, not 400 or 500", rr.status == 401, rr.status + " " + rr.message);
    }
    foreach (var route in new[] { "CreateProfile", "UpdateProfile", "DeleteProfile", "SwitchProfile", "VerifyPin" })
    {
        var rr = Call(route, AsApiKey(), new() { ["ProfileName"] = "x", ["ProfileId"] = BOB });
        Ok("API key on " + route + ": 401", rr.status == 401, rr.status + " " + rr.message);
    }
    var before = world.Created.Count;
    Call("CreateProfile", AsApiKey(), new() { ["ProfileName"] = "Viaapikey" });
    Ok("and nothing was created", world.Created.Count == before);
    var anon = Call("GetProfiles", new Claim[0]);
    Ok("anonymous is still 401", anon.status == 401, anon.status + " " + anon.message);
    var emptyGuid = Call("GetProfiles", new[] { new Claim("Jellyfin-UserId", Guid.Empty.ToString()) });
    Ok("an empty user id in either format is 401", emptyGuid.status == 401, emptyGuid.status + " " + emptyGuid.message);
    var viaNameId = Call("GetProfiles", new[] { new Claim(ClaimTypes.NameIdentifier, Guid.Empty.ToString("N")) });
    Ok("also through the NameIdentifier claim", viaNameId.status == 401, viaNameId.status + " " + viaNameId.message);
    var user = Call("GetProfiles", AsUser(BOB));
    Ok("a real user still gets 200", user.status == 200, user.status + " " + user.message);
}

Console.WriteLine();
Console.WriteLine("── the API-key claim must come from Jellyfin's scheme");
{
    var r = Call("GetAdminMappings", AsApiKey(), authType: "test");
    Ok("IsApiKey=True on another authentication scheme: 401", r.status == 401, r.status + " " + r.message);
    r = Call("GetAdminMappings", AsApiKey(), authType: null);
    Ok("IsApiKey=True on an unauthenticated identity: 401", r.status == 401, r.status + " " + r.message);
    r = Call("GetAdminMappings", AsApiKey());
    Ok("on CustomAuthentication (Jellyfin's scheme): 200", r.status == 200, r.status + " " + r.message);
}

Console.WriteLine();
Console.WriteLine("── GET admin/mappings: a Jellyfin API key ──────────────────────");
{
    var r = Call("GetAdminMappings", AsApiKey());
    Ok("an API key: 200", r.status == 200, r.status + " " + r.message);
    object Prop(object o, string n) => o.GetType().GetProperty(n)?.GetValue(o);
    var master = r.value == null ? null : ((IEnumerable)Prop(r.value, "MasterUsers")).Cast<object>().FirstOrDefault(x => (string)Prop(x, "ProfileName") == "bob");
    Ok("a main account has ProfileUserId, ProfileName and RequiresPin",
       master != null && Prop(master, "ProfileUserId") is Guid && Prop(master, "RequiresPin") is bool);
    var sub = r.value == null ? null : ((IEnumerable)Prop(r.value, "SubProfiles")).Cast<object>().FirstOrDefault(x => (Guid)Prop(x, "ProfileUserId") == IdOf("bob_Music-2"));
    Ok("a sub-profile has the five fields Home Assistant reads",
       sub != null && Prop(sub, "ProfileUserId") is Guid && Prop(sub, "MasterUserId") is Guid && Prop(sub, "RequiresPin") is bool
       && (string)Prop(sub, "MasterName") == "bob");
    Ok("and ProfileName is the name people see, not the hidden username", sub != null && (string)Prop(sub, "ProfileName") == "Music");

    r = Call("GetAdminMappings", AsUser(BOB));
    Ok("a non-admin user: refused (1.1.10: 403, not 401)", r.status == 403, r.status + " " + r.message);
    r = Call("GetAdminMappings", AsUser(ADMIN));
    Ok("an administrator user: 200, as before", r.status == 200, r.status + " " + r.message);
    r = Call("GetAdminMappings", new[] { new Claim("Jellyfin-UserId", BOB.ToString()), new Claim("Jellyfin-IsApiKey", "False"), new Claim(ClaimTypes.Role, "User") });
    Ok("IsApiKey=False is not an API key", r.status == 403, r.status + " " + r.message);
    r = Call("GetAdminMappings", new[] { new Claim("Jellyfin-UserId", BOB.ToString()), new Claim("Jellyfin-IsApiKey", "yes") });
    Ok("an unparsable IsApiKey claim is not an API key", r.status == 403, r.status + " " + r.message);
    r = Call("GetAdminMappings", new[] { new Claim("Jellyfin-UserId", BOB.ToString()) });
    Ok("no IsApiKey claim at all: refused", r.status == 403, r.status + " " + r.message);
    r = Call("GetAdminMappings", new[] { new Claim("jellyfin-isapikey", "True") });
    Ok("the claim type is matched as Jellyfin matches it (case-insensitive)", r.status == 200, r.status + " " + r.message);

    foreach (var route in new[] { "GetAuditLogs", "GetPanicStatus", "ResetPinAdmin", "CleanupOrphans" })
    {
        var rr = Call(route, AsApiKey(), new() { ["ProfileId"] = BOB });
        Ok("another admin route still refuses an API key: " + route, rr.status == 401, rr.status + " " + rr.message);
    }
    var src = File.ReadAllText(Path.Combine(RepoRoot(), "Controllers", "ProfilesController.cs"));
    Ok("exactly one route accepts an API key",
       System.Text.RegularExpressions.Regex.Matches(src, @"RequireAdministratorOrApiKey\(").Count == 1);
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
    public HashSet<Guid> Admins = new();
    public List<(string from, string to)> Renamed = new();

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
                if ((Guid)args[0] == Guid.Empty) throw new ArgumentException("Guid can't be empty", "id");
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
                // Jellyfin refuses a name another account holds (case-insensitive).
                if (W.Users.Values.Any(o => o.Id != (Guid)args[0] && string.Equals(o.Username, (string)args[2], StringComparison.OrdinalIgnoreCase)))
                    return Task.FromException(new ArgumentException("A user with the name '" + (string)args[2] + "' already exists."));
                W.Renamed.Add((W.Users[(Guid)args[0]].Username, (string)args[2]));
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
