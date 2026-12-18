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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using System.Text.Json;

// ─────────────────────────────────────────────────────────────────────────────
// Homestead, profile retirement: profile accounts that lose their household row, and
// which rows make an account a profile.
//
// The sign-in guard knows an account is a profile from its mapping row. Orphan clean-up,
// a configuration import and Jellyfin's own plugin-configuration save can each drop a row
// while the Jellyfin account, its tokens and its devices live on. Each must now retire the
// account: record it in RetiredProfileUserIds (the guard keeps refusing it, even if it is
// turned back on by hand), turn it off, and sign out all its sessions and devices.
//
// Rows: "is a profile" is decided over all rows (a duplicate self-row can't hide one), a
// row with an empty main never makes its account a profile (a main must never be locked
// out), and duplicates are removed on import, on a configuration save and at start-up.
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

var tempDir = Path.Combine(Path.GetTempPath(), "homestead-retire-" + Guid.NewGuid().ToString("N"));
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

(int status, string message, object value) CallRaw(string method, Guid caller, object[] args)
{
    var route = ctrlType.GetMethod(method);
    if (route == null) return (-404, "no route " + method, null);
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
        ObjectResult o => (o.StatusCode ?? 200, o.Value as string, o.Value),
        StatusCodeResult s => (s.StatusCode, null, null),
        _ => (-1, inner?.GetType().Name, null),
    };
}

// 1.1.22: a confirmed import sends back the plan its dry run showed.
(int status, string message, object value) ImportApplyAs(Guid admin, JsonElement body)
{
    var dry = CallRaw("ImportConfiguration", admin, new object[] { body, true, false, null });
    var hash = dry.value?.GetType().GetProperty("planHash")?.GetValue(dry.value) as string;
    return CallRaw("ImportConfiguration", admin, new object[] { body, false, true, hash });
}

var guardType = asm.GetType("Jellyfin.Plugin.Homestead.Auth.HouseholdSignInGuard", true);
var retireType = asm.GetType("Jellyfin.Plugin.Homestead.Auth.ProfileRetirement", true);

List<object> Rows() => ((IList)cfgType.GetProperty("Mappings").GetValue(config)).Cast<object>().ToList();
List<Guid> Retired() => ((List<Guid>)cfgType.GetProperty("RetiredProfileUserIds").GetValue(config)).ToList();
object Row(Guid profile, Guid master)
{
    var m = Activator.CreateInstance(mapType);
    mapType.GetProperty("ProfileUserId").SetValue(m, profile);
    mapType.GetProperty("MasterUserId").SetValue(m, master);
    mapType.GetProperty("ProfileName").SetValue(m, "p");
    return m;
}
IList TypedList(IEnumerable<object> rows)
{
    var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(mapType));
    foreach (var r in rows) list.Add(r);
    return list;
}
bool IsProfile(Guid id, IEnumerable<object> rows = null, IEnumerable<Guid> retired = null)
    => (bool)guardType.GetMethod("IsProfileAccount", Any).Invoke(null, new object[]
    {
        TypedList(rows ?? Rows()), new HashSet<Guid>(retired ?? Retired()), id
    });
bool Refuses(string route, Guid caller, Guid target)
{
    var routeType = guardType.GetNestedType("Route", Any);
    return (bool)guardType.GetMethod("Refuses", Any).Invoke(null, new object[]
    {
        Enum.Parse(routeType, route), TypedList(Rows()), new HashSet<Guid>(Retired()), caller, target
    });
}
bool IsSub(IEnumerable<object> rows, Guid id)
    => (bool)baseType.GetMethod("IsSubProfileCaller", Any).Invoke(null, new object[] { TypedList(rows), id });

var ADMIN = Guid.NewGuid(); world.Add(ADMIN, "Admin"); world.Admins.Add(ADMIN);
var MAIN = Guid.NewGuid(); world.Add(MAIN, "Bard");
var KIDS = Guid.NewGuid(); world.Add(KIDS, "Bard_kids");
var TEEN = Guid.NewGuid(); world.Add(TEEN, "Bard_teen");
var MAIN2 = Guid.NewGuid(); world.Add(MAIN2, "Ann");
var KID2 = Guid.NewGuid(); world.Add(KID2, "Ann_kid");
var GHOST = Guid.NewGuid(); // a profile whose own account is already gone
Map(MAIN, MAIN); Map(KIDS, MAIN); Map(TEEN, MAIN); Map(MAIN2, MAIN2); Map(KID2, MAIN2); Map(GHOST, MAIN2);

Console.WriteLine();
Console.WriteLine("── Orphan clean-up retires a profile whose main was deleted ────");
{
    world.Users.Remove(MAIN2); // the administrator deleted Ann in Dashboard > Users
    var preview = CallRaw("CleanupOrphans", ADMIN, new object[] { false });
    Ok("the preview changes nothing", preview.status == 200 && !Retired().Any() && !world.Disabled.Contains(KID2), preview.status + "");
    Ok("Ann_kid is still a profile before the clean-up", IsProfile(KID2));

    world.Revoked.Clear();
    var r = CallRaw("CleanupOrphans", ADMIN, new object[] { true });
    Ok("clean-up: 200", r.status == 200, r.status + " " + r.message);
    Ok("Ann_kid's row is gone", !Rows().Any(m => (Guid)mapType.GetProperty("ProfileUserId").GetValue(m) == KID2));
    Ok("Ann_kid is recorded as retired", Retired().Contains(KID2), string.Join(",", Retired()));
    Ok("the deleted profile account (GHOST) is not recorded", !Retired().Contains(GHOST));
    Ok("Ann_kid's account is turned off", world.Disabled.Contains(KID2));
    Ok("all its sessions and devices are signed out", world.Revoked.Contains(KID2), string.Join(",", world.Revoked));
    Ok("the answer lists it", Prop<IEnumerable<Guid>>(r.value, "retiredProfiles")?.Contains(KID2) == true);
    Ok("nobody else was turned off or signed out",
       world.Disabled.SetEquals(new[] { KID2 }) && world.Revoked.All(id => id == KID2));
    Ok("the guard still treats it as a profile", IsProfile(KID2));
    world.Disabled.Remove(KID2); // an administrator turns it back on by hand
    Ok("turned back on by hand: sign-in by name is still refused", Refuses("SignInByName", Guid.Empty, KID2));
    Ok("…and resetting its own password", Refuses("Password", KID2, KID2));
    Ok("…and an administrator setting its password", Refuses("Password", ADMIN, KID2));
    Ok("…and approving Quick Connect from it", Refuses("QuickConnectAuthorize", KID2, KID2));
    Ok("the main account Bard is untouched", !Refuses("SignInByName", Guid.Empty, MAIN) && !world.Disabled.Contains(MAIN));
}

Console.WriteLine();
Console.WriteLine("── A configuration import that leaves a profile out retires it ──");
{
    world.Revoked.Clear(); world.Disabled.Clear();
    string Json(params (Guid p, Guid m)[] rows) => "{\"Mappings\":[" + string.Join(",", rows.Select(x =>
        "{\"ProfileUserId\":\"" + x.p + "\",\"MasterUserId\":\"" + x.m + "\",\"ProfileName\":\"p\"}")) + "],\"RetiredProfileUserIds\":[]}";
    var body = JsonDocument.Parse(Json((MAIN, MAIN), (KIDS, MAIN))).RootElement;
    var r = ImportApplyAs(ADMIN, body);
    Ok("import: 200", r.status == 200, r.status + " " + r.message);
    Ok("Bard_teen, left out, is retired", Retired().Contains(TEEN), string.Join(",", Retired()));
    Ok("and turned off and signed out", world.Disabled.Contains(TEEN) && world.Revoked.Contains(TEEN));
    Ok("the answer lists it", Prop<IEnumerable<Guid>>(r.value, "retiredProfiles")?.Contains(TEEN) == true);
    Ok("an import whose list is empty does not shrink the retired list", Retired().Contains(KID2));
    Ok("Bard_kids, still in the file, is untouched", !world.Disabled.Contains(KIDS) && !Retired().Contains(KIDS));

    // A duplicate in the file: a self-row first, then the real row. Before round 2 the
    // first row won, and Bard_kids became a main account no guard knew.
    body = JsonDocument.Parse(Json((MAIN, MAIN), (KIDS, KIDS), (KIDS, MAIN))).RootElement;
    r = ImportApplyAs(ADMIN, body);
    var kidsRows = Rows().Where(m => (Guid)mapType.GetProperty("ProfileUserId").GetValue(m) == KIDS).ToList();
    Ok("an imported duplicate is removed: one row for Bard_kids", kidsRows.Count == 1, kidsRows.Count + "");
    Ok("and the row kept is the one that makes it a profile",
       kidsRows.Count == 1 && (Guid)mapType.GetProperty("MasterUserId").GetValue(kidsRows[0]) == MAIN);
    Ok("Bard_kids is still a profile", IsProfile(KIDS));

    // 1.1.6: an export from before, with Homestead links in it, imports everything else.
    var withLinks = "{\"Mappings\":[{\"ProfileUserId\":\"" + MAIN + "\",\"MasterUserId\":\"" + MAIN + "\",\"ProfileName\":\"p\"},"
        + "{\"ProfileUserId\":\"" + KIDS + "\",\"MasterUserId\":\"" + MAIN + "\",\"ProfileName\":\"p\"}],"
        + "\"HomesteadGroups\":[{\"GroupId\":\"g1\",\"HomesteadCode\":\"ABC123\",\"OwnerUserId\":\"" + MAIN + "\",\"MemberUserIds\":[\"" + Guid.NewGuid() + "\"]}],"
        + "\"CrossHouseholdEntries\":[{\"EnteredBy\":\"" + MAIN + "\",\"ProfileUserId\":\"" + KIDS + "\",\"DeviceId\":\"tv\"}],\"RetiredProfileUserIds\":[]}";
    r = ImportApplyAs(ADMIN, JsonDocument.Parse(withLinks).RootElement);
    var ignored = Prop<IEnumerable<string>>(r.value, "ignored")?.ToList() ?? new List<string>();
    Ok("1.1.6: an import with old Homestead links: 200, the rest imported", r.status == 200 && IsProfile(KIDS), r.status + " " + r.message);
    Ok("  the links are left out and said so (ignored: HomesteadGroups, CrossHouseholdEntries)", ignored.Contains("HomesteadGroups") && ignored.Contains("CrossHouseholdEntries"), string.Join(",", ignored));
    Ok("  and no recorded link sign-in comes in with it (1.1.19: there is nowhere to keep one)", cfgType.GetProperty("CrossHouseholdEntries") == null);
    Ok("  homesteads, deprecated, is 0", r.value != null && (int)r.value.GetType().GetProperty("homesteads").GetValue(r.value) == 0);
}

Console.WriteLine();
Console.WriteLine("── Jellyfin's own plugin-configuration save keeps the profiles ──");
{
    var enforced = new List<Guid>();
    retireType.GetProperty("Enforcer", Any).SetValue(null,
        (Func<IReadOnlyCollection<Guid>, Task>)(ids => { enforced.AddRange(ids); return Task.CompletedTask; }));
    var mainRow = Rows().First(m => (Guid)mapType.GetProperty("ProfileUserId").GetValue(m) == MAIN);
    mapType.GetProperty("PinHash").SetValue(mainRow, hasher.GetMethod("Hash").Invoke(null, new object[] { "1357" }));
    cfgType.GetProperty("PanicCodeHash").SetValue(config, "panic-hash");
    var rowsBefore = Rows().Count; var retiredBefore = Retired().Count;

    // A stale or empty body, as Jellyfin binds "{}": one main row (a duplicate), no Bard_kids,
    // no PINs, null lists.
    var incoming = Activator.CreateInstance(cfgType);
    var rows = (IList)cfgType.GetProperty("Mappings").GetValue(incoming);
    rows.Add(Row(MAIN, MAIN));
    rows.Add(Row(MAIN, MAIN));
    cfgType.GetProperty("UserProfileLimitOverrides").SetValue(incoming, null);
    cfgType.GetProperty("MaxProfilesPerUser").SetValue(incoming, 9);
    pluginType.GetMethod("UpdateConfiguration").Invoke(plugin, new[] { incoming });
    Ok("Bard_kids, left out of the body, keeps its row and isn't retired", IsProfile(KIDS) && !Retired().Contains(KIDS) && Rows().Count == rowsBefore, Rows().Count + "/" + rowsBefore);
    Ok("  nobody is handed to the enforcer, and the retired list is as it was", enforced.Count == 0 && Retired().Count == retiredBefore, string.Join(",", enforced));
    Ok("  the household PIN is kept", !string.IsNullOrEmpty((string)mapType.GetProperty("PinHash").GetValue(Rows().First(m => (Guid)mapType.GetProperty("ProfileUserId").GetValue(m) == MAIN))));
    Ok("  the panic code is kept", (string)cfgType.GetProperty("PanicCodeHash").GetValue(config) == "panic-hash");
    Ok("  a null list keeps the server's (not null)", cfgType.GetProperty("UserProfileLimitOverrides").GetValue(config) != null);
    // 1.1.22: the whole body is ignored, settings included, and that is logged.
    Ok("  an ordinary setting in the body is ignored too", (int)cfgType.GetProperty("MaxProfilesPerUser").GetValue(config) == 5);
    var logged = 0;
    pluginType.GetProperty("IgnoredSaveLogger", Any).SetValue(null, (Action)(() => logged++));
    var empty = Activator.CreateInstance(cfgType);
    cfgType.GetProperty("AllowLanPinBypass").SetValue(config, true);
    pluginType.GetMethod("UpdateConfiguration").Invoke(plugin, new[] { empty });
    Ok("  \"{}\" (the class defaults, empty lists) changes nothing either, and is logged",
        (bool)cfgType.GetProperty("AllowLanPinBypass").GetValue(config) && IsProfile(KIDS) && logged == 1, "logged " + logged);
    cfgType.GetProperty("AllowLanPinBypass").SetValue(config, false);
    pluginType.GetProperty("IgnoredSaveLogger", Any).SetValue(null, null);
    cfgType.GetProperty("MaxProfilesPerUser").SetValue(config, 5);
    cfgType.GetProperty("PanicCodeHash").SetValue(config, null);
    retireType.GetProperty("Enforcer", Any).SetValue(null, null);
}

Console.WriteLine();
Console.WriteLine("── import dry run, confirmation, backup, bringing a profile back ──");
{
    world.Revoked.Clear(); world.Disabled.Clear();
    var NEW = Guid.NewGuid(); world.Add(NEW, "Bard_new");
    // Onto the list in use (an import replaces the list Map() adds to).
    ((IList)cfgType.GetProperty("Mappings").GetValue(config)).Add(Row(NEW, MAIN));
    string Json(params (Guid p, Guid m, string name)[] rows) => "{\"Mappings\":[" + string.Join(",", rows.Select(x =>
        "{\"ProfileUserId\":\"" + x.p.ToString("N") + "\",\"MasterUserId\":\"" + x.m.ToString("N") + "\",\"ProfileName\":\"" + x.name + "\"}")) + "]}";
    // A confirmed import sends back the dry run's plan, unless the test gives one.
    (int status, string message, object value) Import(string json, bool dryRun = false, bool confirm = false, string plan = null)
    {
        var body = JsonDocument.Parse(json).RootElement;
        if (confirm && plan == null)
        {
            var preview = CallRaw("ImportConfiguration", ADMIN, new object[] { body, true, false, null });
            plan = preview.value?.GetType().GetProperty("planHash")?.GetValue(preview.value) as string;
        }
        return CallRaw("ImportConfiguration", ADMIN, new object[] { body, dryRun, confirm, plan });
    }
    List<Guid> Ids(object value, string list)
        => ((value?.GetType().GetProperty(list)?.GetValue(value) as IEnumerable)?.Cast<object>() ?? Enumerable.Empty<object>())
            .Select(o => (Guid)o.GetType().GetProperty("id").GetValue(o)).ToList();
    bool HasRow(Guid id) => Rows().Any(m => (Guid)mapType.GetProperty("ProfileUserId").GetValue(m) == id);

    var cfgPath = (string)pluginType.GetProperty("ConfigurationFilePath").GetValue(plugin);
    File.WriteAllText(cfgPath, "<PluginConfiguration>before</PluginConfiguration>");
    var backups = Path.Combine(Path.GetDirectoryName(cfgPath), "homestead-backups");
    int Backups() => Directory.Exists(backups) ? Directory.GetFiles(backups).Length : 0;

    var lastWeek = Json((MAIN, MAIN, "p"), (KIDS, MAIN, "p"));
    var dry = Import(lastWeek, dryRun: true);
    Ok("a dry run: 200, naming Bard_new as a profile it would retire", dry.status == 200 && Ids(dry.value, "retire").Contains(NEW), dry.status + " " + dry.message);
    Ok("  and it changes nothing (row kept, not retired, not turned off, no backup)", HasRow(NEW) && !Retired().Contains(NEW) && !world.Disabled.Contains(NEW) && Backups() == 0);

    var unconfirmed = Import(lastWeek);
    Ok("the same import unconfirmed: 409, with the same list, and nothing changes",
        unconfirmed.status == 409 && Ids(unconfirmed.value, "retire").Contains(NEW) && HasRow(NEW) && !Retired().Contains(NEW) && !world.Disabled.Contains(NEW) && Backups() == 0,
        unconfirmed.status + " " + unconfirmed.message);

    var renamed = Json((MAIN, MAIN, "p"), (KIDS, MAIN, "Renamed"), (NEW, MAIN, "p"));
    var change = Import(renamed, dryRun: true);
    Ok("a dry run names a row it would change (Bard_kids' name)", change.status == 200 && Ids(change.value, "change").Contains(KIDS) && !Ids(change.value, "retire").Any(), change.status + "");
    Ok("  and a change also needs confirming (409)", Import(renamed).status == 409);

    var same = Json((MAIN, MAIN, "p"), (KIDS, MAIN, "p"), (NEW, MAIN, "p"));
    Import(same, confirm: true);   // (the rows as this file has them: no picture keys)
    var plain = Import(same);
    Ok("an import that retires and changes nothing needs no confirmation (200)", plain.status == 200, plain.status + " " + plain.message);

    // a confirmation must carry the plan that was shown.
    var noPlan = CallRaw("ImportConfiguration", ADMIN, new object[] { JsonDocument.Parse(lastWeek).RootElement, false, true, null });
    Ok("confirmed without the dry run's plan: 409, nothing changes", noPlan.status == 409 && HasRow(NEW) && !Retired().Contains(NEW), noPlan.status + "");
    var shown = Import(lastWeek, dryRun: true);
    var shownHash = shown.value?.GetType().GetProperty("planHash")?.GetValue(shown.value) as string;
    // Between the preview and the click, another profile is added: the file would retire it too.
    var LATE = Guid.NewGuid(); world.Add(LATE, "Bard_late");
    var lateRow = Row(LATE, MAIN);
    ((IList)cfgType.GetProperty("Mappings").GetValue(config)).Add(lateRow);
    var drifted = Import(lastWeek, confirm: true, plan: shownHash);
    Ok("the preview and the apply drift apart (a profile added in between): 409 with the plan as it is now, nothing changes",
        drifted.status == 409 && Ids(drifted.value, "retire").Contains(LATE) && HasRow(LATE) && !Retired().Contains(LATE) && !Retired().Contains(NEW)
        && (bool)drifted.value.GetType().GetProperty("stale").GetValue(drifted.value),
        drifted.status + "");
    ((IList)cfgType.GetProperty("Mappings").GetValue(config)).Remove(lateRow);

    var applied = Import(lastWeek, confirm: true);
    Ok("confirmed: 200, Bard_new retired, turned off and signed out", applied.status == 200 && Retired().Contains(NEW) && world.Disabled.Contains(NEW) && world.Revoked.Contains(NEW), applied.status + " " + applied.message);
    var newest = Directory.Exists(backups) ? Directory.GetFiles(backups).OrderBy(f => f).LastOrDefault() : null;
    Ok("  a dated copy of the configuration was written first, and the answer names it",
        newest != null && File.ReadAllText(newest) == "<PluginConfiguration>before</PluginConfiguration>"
        && (applied.value?.GetType().GetProperty("backup")?.GetValue(applied.value) as string) == Path.GetFileName(newest),
        newest ?? "no backup");

    var back = Import(same, dryRun: true);
    Ok("a dry run of a file with Bard_new's row names it as brought back", back.status == 200 && Ids(back.value, "bringBack").Contains(NEW), back.status + "");
    Ok("  bringing back needs confirming (409)", Import(same).status == 409);
    // An export taken while it was retired lists it as retired too: the row wins.
    var sameWithList = same.TrimEnd('}') + ",\"RetiredProfileUserIds\":[\"" + NEW.ToString("N") + "\"]}";
    var restored = Import(sameWithList, confirm: true);
    Ok("confirmed: Bard_new is off the retired list, turned back on, and a profile again",
        restored.status == 200 && !Retired().Contains(NEW) && !world.Disabled.Contains(NEW) && IsProfile(NEW) && HasRow(NEW),
        restored.status + " " + restored.message + " retired " + Retired().Contains(NEW) + " off " + world.Disabled.Contains(NEW));
    Ok("  the file's own retired list can't put it back on", !Retired().Contains(NEW));

    // pruning keeps the newest 10 and any younger than 7 days, and touches only the
    // plugin's own copies. A copy identical to the newest isn't made again.
    Directory.Delete(backups, true); Directory.CreateDirectory(backups);
    for (var i = 1; i <= 12; i++) File.WriteAllText(Path.Combine(backups, "Jellyfin.Plugin.Homestead.202611" + i.ToString("00") + "T000000000Z.before-import.xml"), "old " + i);
    File.WriteAllText(Path.Combine(backups, "Jellyfin.Plugin.Homestead.20261101T000000000Z.mine.txt"), "an administrator's own file");
    File.WriteAllText(Path.Combine(backups, "notes.xml"), "notes");
    var gen = 0;
    void Changed() => File.WriteAllText(cfgPath, "<PluginConfiguration>" + (++gen) + "</PluginConfiguration>");
    int Copies() => Directory.GetFiles(backups, "Jellyfin.Plugin.Homestead.*.xml").Length;
    Changed(); Import(lastWeek, confirm: true);
    Ok("old copies are pruned to the newest 10", Copies() == 10, Copies().ToString());
    Ok("  files that aren't the plugin's copies are left alone", File.Exists(Path.Combine(backups, "notes.xml")) && File.Exists(Path.Combine(backups, "Jellyfin.Plugin.Homestead.20261101T000000000Z.mine.txt")));
    for (var i = 1; i <= 12; i++)
        File.WriteAllText(Path.Combine(backups, "Jellyfin.Plugin.Homestead." + DateTime.UtcNow.AddHours(-i).ToString("yyyyMMdd'T'HHmmssfff'Z'") + ".before-import.xml"), "young " + i);
    Changed(); Import(same, confirm: true);
    Ok("  copies younger than 7 days are all kept, beyond 10 (14 young, the old ones gone)", Copies() == 14
        && !Directory.GetFiles(backups, "Jellyfin.Plugin.Homestead.202611*.xml").Any(), Copies().ToString());
    var beforeSame = Copies();
    Import(same, confirm: true); Import(lastWeek, confirm: true);
    Ok("  a copy identical to the newest isn't made again", Copies() == beforeSame, beforeSame + " -> " + Copies());

    // No copy, no import.
    Import(same, confirm: true);
    Changed();
    Directory.Delete(backups, true);
    File.WriteAllText(backups, "a file where the folder should be");
    var noCopy = Import(lastWeek, confirm: true);
    Ok("if the copy can't be written: 500, and nothing changes", noCopy.status == 500 && HasRow(NEW) && !Retired().Contains(NEW), noCopy.status + " " + noCopy.message);
    File.Delete(backups);

    // A save that fails puts the configuration back as it was, and retires nobody.
    Import(same, confirm: true);
    Changed();
    StubXml.Fail = true;
    var failed = Import(lastWeek, confirm: true);
    StubXml.Fail = false;
    Ok("if the save fails: 500, the rows are as they were, and nobody is retired or turned off",
        failed.status == 500 && HasRow(NEW) && !Retired().Contains(NEW) && !world.Disabled.Contains(NEW), failed.status + " " + failed.message);

    // Accounts stuck before 1.1.22: a row present, but still on the retired list.
    retireType.GetMethod("Record", Any).Invoke(null, new object[] { config, new List<Guid> { NEW } });
    world.Disabled.Add(NEW);
    var stranger = CallRaw("UnretireProfile", MAIN, new object[] { NEW });
    Ok("bringing a retired profile back is for administrators (403)", stranger.status == 403, stranger.status + " " + stranger.message);
    var noRow = CallRaw("UnretireProfile", ADMIN, new object[] { TEEN });
    Ok("  one with no row is refused (409): it would be an account of its own", noRow.status == 409 && Retired().Contains(TEEN), noRow.status + " " + noRow.message);
    var unstuck = CallRaw("UnretireProfile", ADMIN, new object[] { NEW });
    Ok("  one whose row is back: 204, off the list and turned back on", unstuck.status == 204 && !Retired().Contains(NEW) && !world.Disabled.Contains(NEW), unstuck.status + " " + unstuck.message);
    var notRetired = CallRaw("UnretireProfile", ADMIN, new object[] { KIDS });
    Ok("  one that isn't retired: 404", notRetired.status == 404, notRetired.status + "");
    File.Delete(cfgPath);
}

Console.WriteLine();
Console.WriteLine("── 1.1.22 (owner): saved copies, restoring one, and the retired list ──");
{
    world.Revoked.Clear(); world.Disabled.Clear();
    var cfgPath = (string)pluginType.GetProperty("ConfigurationFilePath").GetValue(plugin);
    var backups = Path.Combine(Path.GetDirectoryName(cfgPath), "homestead-backups");
    if (Directory.Exists(backups)) Directory.Delete(backups, true);
    Directory.CreateDirectory(backups);
    File.WriteAllText(cfgPath, "<PluginConfiguration>now</PluginConfiguration>");
    IList LiveRows() => (IList)cfgType.GetProperty("Mappings").GetValue(config);
    bool HasRow(Guid id) => Rows().Any(m => (Guid)mapType.GetProperty("ProfileUserId").GetValue(m) == id);

    // A real copy (the XML Jellyfin writes): today's rows plus Bard_two.
    var TWO = Guid.NewGuid(); world.Add(TWO, "Bard_two");
    var twoRow = Row(TWO, MAIN);
    LiveRows().Add(twoRow);
    var snap = Activator.CreateInstance(cfgType);
    var snapRows = (IList)cfgType.GetProperty("Mappings").GetValue(snap);
    foreach (var r in Rows()) snapRows.Add(r);
    var good = "Jellyfin.Plugin.Homestead.20261201T101500000Z.before-import.xml";
    using (var f = File.Create(Path.Combine(backups, good))) new System.Xml.Serialization.XmlSerializer(cfgType).Serialize(f, snap);
    var broken = "Jellyfin.Plugin.Homestead.20261130T090000000Z.before-import.xml";
    File.WriteAllText(Path.Combine(backups, broken), "not xml at all");
    File.WriteAllText(Path.Combine(backups, "notes.txt"), "someone's notes");
    File.WriteAllText(Path.Combine(backups, "Jellyfin.Plugin.Homestead.xml"), "<x/>");
    // A copy-shaped name outside the folder (next to the configuration file).
    var outside = "Jellyfin.Plugin.Homestead.20261202T000000000Z.before-import.xml";
    File.WriteAllText(Path.Combine(Path.GetDirectoryName(cfgPath), outside), "<x/>");
    var profilesWithCopy = Rows().Count(m => (Guid)mapType.GetProperty("ProfileUserId").GetValue(m) != (Guid)mapType.GetProperty("MasterUserId").GetValue(m));

    // Bard_two has since left the household (retired, turned off); its row isn't in use.
    LiveRows().Remove(twoRow);
    retireType.GetMethod("Record", Any).Invoke(null, new object[] { config, new List<Guid> { TWO } });
    world.Disabled.Add(TWO);

    T P<T>(object o, string name) => (T)o.GetType().GetProperty(name).GetValue(o);
    var listed = CallRaw("ListBackups", ADMIN, new object[0]);
    var copies = (listed.value as IEnumerable)?.Cast<object>().ToList() ?? new List<object>();
    Ok("the saved copies: the plugin's two, newest first, nothing else in the folder",
        listed.status == 200 && copies.Select(c => P<string>(c, "name")).SequenceEqual(new[] { good, broken }), listed.status + " " + string.Join(",", copies.Select(c => P<string>(c, "name"))));
    var first = copies.FirstOrDefault();
    Ok("  each with its time, size and counts (households, profiles)",
        first != null && P<DateTime>(first, "savedUtc") == new DateTime(2026, 12, 1, 10, 15, 0, DateTimeKind.Utc) && P<long>(first, "size") > 0
        && P<int?>(first, "profiles") == profilesWithCopy && P<int?>(first, "households") >= 1 && P<bool>(first, "readable"),
        first == null ? "none" : P<DateTime>(first, "savedUtc").ToString("o") + " " + P<long>(first, "size") + " " + P<int?>(first, "profiles") + "/" + profilesWithCopy);
    Ok("  one that won't read says so (no counts)", copies.Count == 2 && !P<bool>(copies[1], "readable") && P<int?>(copies[1], "profiles") == null);
    Ok("  only for administrators (403)", CallRaw("ListBackups", MAIN, new object[0]).status == 403);

    // A link in the folder with a copy's name, pointing outside it.
    File.CreateSymbolicLink(Path.Combine(backups, "Jellyfin.Plugin.Homestead.20261203T000000000Z.before-import.xml"), Path.Combine(Path.GetDirectoryName(cfgPath), outside));
    var relisted = ((CallRaw("ListBackups", ADMIN, new object[0]).value as IEnumerable)?.Cast<object>() ?? Enumerable.Empty<object>()).Select(c => P<string>(c, "name")).ToList();
    Ok("  a link with a copy's name isn't listed", !relisted.Contains("Jellyfin.Plugin.Homestead.20261203T000000000Z.before-import.xml"), string.Join(",", relisted));
    foreach (var bad in new[] { "../Jellyfin.Plugin.Homestead.xml", "..\\Jellyfin.Plugin.Homestead.xml", "/etc/passwd", Path.Combine(backups, good),
        "Jellyfin.Plugin.Homestead.20261216T000000000Z.before-import.xml", outside, "notes.txt", "Jellyfin.Plugin.Homestead.xml",
        good + "/../" + good, "../homestead-backups/" + good, "%2e%2e%2f" + good, good.ToUpperInvariant(), good + "\n", "", null,
        "Jellyfin.Plugin.Homestead.20261203T000000000Z.before-import.xml" /* a link in the folder, below */ })
    {
        var r = CallRaw("RestoreBackup", ADMIN, new object[] { bad, true, false, null });
        Ok("restore of \"" + (bad ?? "(null)") + "\": 404, nothing read", r.status == 404 && r.message == "There's no saved copy by that name.", r.status + " " + r.message);
    }
    Ok("  restore is only for administrators (403)", CallRaw("RestoreBackup", MAIN, new object[] { good, true, false, null }).status == 403);
    var unreadable = CallRaw("RestoreBackup", ADMIN, new object[] { broken, true, false, null });
    Ok("a copy that won't read: 400, nothing changes", unreadable.status == 400 && !HasRow(TWO), unreadable.status + " " + unreadable.message);

    List<Guid> Ids(object value, string list)
        => ((value?.GetType().GetProperty(list)?.GetValue(value) as IEnumerable)?.Cast<object>() ?? Enumerable.Empty<object>())
            .Select(o => (Guid)o.GetType().GetProperty("id").GetValue(o)).ToList();
    var dry = CallRaw("RestoreBackup", ADMIN, new object[] { good, true, false, null });
    Ok("restore, dry run: the import's own preview (Bard_two would be brought back), and nothing changes",
        dry.status == 200 && Ids(dry.value, "bringBack").Contains(TWO) && !HasRow(TWO) && Retired().Contains(TWO), dry.status + " " + dry.message);
    var unconfirmed = CallRaw("RestoreBackup", ADMIN, new object[] { good, false, false, null });
    Ok("  unconfirmed: 409, as the import", unconfirmed.status == 409 && !HasRow(TWO), unconfirmed.status + "");
    var before = Directory.GetFiles(backups).Length;
    var dryHash = dry.value?.GetType().GetProperty("planHash")?.GetValue(dry.value) as string;
    var restored = CallRaw("RestoreBackup", ADMIN, new object[] { good, false, true, dryHash });
    Ok("  confirmed: 200, Bard_two's row back, off the retired list and turned on",
        restored.status == 200 && HasRow(TWO) && !Retired().Contains(TWO) && !world.Disabled.Contains(TWO), restored.status + " " + restored.message);
    Ok("  and a fresh copy was saved first", Directory.GetFiles(backups).Length == before + 1, before + " -> " + Directory.GetFiles(backups).Length);

    // The retired list for "Bring back": TEEN has no row (from the import above); STUCK has one.
    var STUCK = Guid.NewGuid(); world.Add(STUCK, "Bard_stuck");
    LiveRows().Add(Row(STUCK, MAIN));
    retireType.GetMethod("Record", Any).Invoke(null, new object[] { config, new List<Guid> { STUCK } });
    world.Disabled.Add(STUCK);
    retireType.GetMethod("Record", Any).Invoke(null, new object[] { config, new List<Guid> { GHOST } });
    var retiredList = CallRaw("ListRetired", ADMIN, new object[0]);
    var entries = (retiredList.value as IEnumerable)?.Cast<object>().ToList() ?? new List<object>();
    object Entry(Guid id) => entries.FirstOrDefault(e => P<Guid>(e, "id") == id);
    Ok("the retired list: a stuck one with its row, its household and that it's turned off",
        retiredList.status == 200 && Entry(STUCK) is object s1 && P<bool>(s1, "hasRow") && P<string>(s1, "household") == "Bard" && P<bool>(s1, "turnedOff"),
        retiredList.status + " " + entries.Count);
    Ok("  one with no row, marked so", Entry(TEEN) is object t1 && !P<bool>(t1, "hasRow"));
    Ok("  an account that no longer exists isn't listed", Entry(GHOST) == null);
    Ok("  only for administrators (403)", CallRaw("ListRetired", MAIN, new object[0]).status == 403);
    File.Delete(cfgPath);
    File.Delete(Path.Combine(Path.GetDirectoryName(cfgPath), outside));
}

Console.WriteLine();
Console.WriteLine("── 1.1.22: what an import may bring and what it says ──");
{
    world.Revoked.Clear(); world.Disabled.Clear();
    var cfgPath = (string)pluginType.GetProperty("ConfigurationFilePath").GetValue(plugin);
    var backups = Path.Combine(Path.GetDirectoryName(cfgPath), "homestead-backups");
    var importJson = (System.Text.Json.JsonSerializerOptions)baseType.GetField("ImportJson", Any).GetValue(null);
    IList LiveRows() => (IList)cfgType.GetProperty("Mappings").GetValue(config);
    object RowOf(Guid id) => Rows().First(m => (Guid)mapType.GetProperty("ProfileUserId").GetValue(m) == id);
    bool HasRow(Guid id) => Rows().Any(m => (Guid)mapType.GetProperty("ProfileUserId").GetValue(m) == id);
    // The live rows as a file, plus or minus some, with one row's fields changed.
    string FileOf(IEnumerable<object> rows, Action<System.Text.Json.Nodes.JsonObject> more = null)
    {
        var file = new System.Text.Json.Nodes.JsonObject
        {
            ["Mappings"] = System.Text.Json.Nodes.JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(TypedList(rows), importJson)),
        };
        more?.Invoke(file);
        return file.ToJsonString();
    }
    object Clone(object row) => System.Text.Json.JsonSerializer.Deserialize(System.Text.Json.JsonSerializer.Serialize(row, mapType, importJson), mapType, importJson);
    (int status, string message, object value) Dry(string json) => CallRaw("ImportConfiguration", ADMIN, new object[] { JsonDocument.Parse(json).RootElement, true, false, null });
    (int status, string message, object value) Apply(string json) => ImportApplyAs(ADMIN, JsonDocument.Parse(json).RootElement);
    T P<T>(object o, string name) => (T)o.GetType().GetProperty(name).GetValue(o);
    string Snapshot() => string.Join("|", Rows().Select(m => mapType.GetProperty("ProfileUserId").GetValue(m) + ":" + mapType.GetProperty("MasterUserId").GetValue(m) + ":" + mapType.GetProperty("ProfileName").GetValue(m))) + "#" + string.Join(",", Retired());

    // an administrator, or another household's main, made a profile by an "add" row.
    var before = Snapshot();
    var adminRow = Row(ADMIN, MAIN);
    var r = Dry(FileOf(Rows().Append(adminRow)));
    Ok("M1: a row making an administrator a profile: 400 naming it, nothing changes",
        r.status == 400 && r.message != null && r.message.Contains("Admin is an administrator account") && Snapshot() == before, r.status + " " + r.message);
    var OTHER = Guid.NewGuid(); world.Add(OTHER, "Cleo");
    r = Dry(FileOf(Rows().Append(Row(OTHER, OTHER)).Select(x => (Guid)mapType.GetProperty("ProfileUserId").GetValue(x) == MAIN ? Row(MAIN, OTHER) : x)));
    Ok("  a row making a main account with profiles another household's profile: 400", r.status == 400 && r.message.Contains("Bard is the main account of other profiles"), r.status + " " + r.message);
    var kidsOnly = Rows().Where(x => (Guid)mapType.GetProperty("ProfileUserId").GetValue(x) != KIDS && (Guid)mapType.GetProperty("MasterUserId").GetValue(x) != MAIN).Append(Row(OTHER, OTHER)).Append(Row(MAIN, OTHER)).ToList();
    r = Dry(FileOf(kidsOnly));
    Ok("  even when the file leaves its profiles out (main of profiles on this server): 400", r.status == 400 && r.message.Contains("main account of other profiles"), r.status + " " + r.message);

    object Tweaked(Guid id, Action<object> change) { var c = Clone(RowOf(id)); change(c); return c; }
    IEnumerable<object> With(object replacement) => Rows().Select(x => (Guid)mapType.GetProperty("ProfileUserId").GetValue(x) == (Guid)mapType.GetProperty("ProfileUserId").GetValue(replacement) ? replacement : x);
    r = Dry(FileOf(With(Tweaked(KIDS, c => mapType.GetProperty("ProfileName").SetValue(c, "<img src=x>")))));
    Ok("  a profile name the forms refuse: 400", r.status == 400 && r.message.Contains("Bard_kids"), r.status + " " + r.message);
    var legacy = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("1234"))).ToLowerInvariant();
    r = Dry(FileOf(With(Tweaked(KIDS, c => mapType.GetProperty("PinHash").SetValue(c, legacy)))));
    Ok("  a legacy (unsalted SHA-256) PIN hash: 400", r.status == 400 && r.message.Contains("old or unknown form"), r.status + " " + r.message);
    // One the server already holds for that account (never re-entered since PBKDF2) is the server's own: kept.
    var kidsLive = RowOf(KIDS);
    var heldBefore = (string)mapType.GetProperty("PinHash").GetValue(kidsLive);
    mapType.GetProperty("PinHash").SetValue(kidsLive, legacy);
    r = Dry(FileOf(Rows()));
    Ok("  but a legacy hash this server already holds for that account isn't refused (a restore of its own state)", r.status == 200, r.status + " " + r.message);
    mapType.GetProperty("PinHash").SetValue(kidsLive, heldBefore);
    var huge = "pbkdf2.sha256$2000000000$" + Convert.ToBase64String(new byte[16]) + "$" + Convert.ToBase64String(new byte[32]);
    r = Dry(FileOf(With(Tweaked(KIDS, c => mapType.GetProperty("PinHash").SetValue(c, huge)))));
    Ok("  a PBKDF2 hash naming two billion iterations: 400", r.status == 400 && r.message.Contains("old or unknown form"), r.status + " " + r.message);
    var sw = System.Diagnostics.Stopwatch.StartNew();
    var verdict = hasher.GetMethod("Verify").Invoke(null, new object[] { "1234", huge }).ToString();
    Ok("  and PinHasher.Verify refuses one already stored, at once (MalformedHash)", verdict == "MalformedHash" && sw.ElapsedMilliseconds < 1000, verdict + " in " + sw.ElapsedMilliseconds + " ms");
    var tidied = Tweaked(KIDS, c =>
    {
        mapType.GetProperty("AvatarColor").SetValue(c, "red; background:url(x)");
        mapType.GetProperty("LockoutMinutes").SetValue(c, 99999);
        mapType.GetProperty("ProfileImage").SetValue(c, "https://example.invalid/x.png");
    });
    r = Apply(FileOf(With(tidied)));
    var kidsNow = RowOf(KIDS);
    Ok("  a row is tidied as /update would: colour, lockout, no http(s) picture",
        r.status == 200 && System.Text.RegularExpressions.Regex.IsMatch((string)mapType.GetProperty("AvatarColor").GetValue(kidsNow), "^#[0-9A-Fa-f]{6}$")
        && (int)mapType.GetProperty("LockoutMinutes").GetValue(kidsNow) == 24 * 60
        && string.IsNullOrEmpty((string)mapType.GetProperty("ProfileImage").GetValue(kidsNow)),
        r.status + " " + r.message + " colour " + mapType.GetProperty("AvatarColor").GetValue(kidsNow) + " lockout " + mapType.GetProperty("LockoutMinutes").GetValue(kidsNow) + " image " + mapType.GetProperty("ProfileImage").GetValue(kidsNow));

    // an add needs confirming, names the account, and must be a profile account (hidden).
    var PLAIN = Guid.NewGuid(); world.Add(PLAIN, "Dana"); world.Visible.Add(PLAIN);
    r = Dry(FileOf(Rows().Append(Row(PLAIN, MAIN))));
    Ok("N1: adding a row for an ordinary account (shown on the sign-in screen): 400 naming it", r.status == 400 && r.message.Contains("Dana isn't a profile account"), r.status + " " + r.message);
    var HIDDEN = Guid.NewGuid(); world.Add(HIDDEN, "Bard_hidden");
    var addFile = FileOf(Rows().Append(Row(HIDDEN, MAIN)));
    r = Dry(addFile);
    var addEntry = (r.value?.GetType().GetProperty("add")?.GetValue(r.value) as IEnumerable)?.Cast<object>().FirstOrDefault();
    Ok("  a profile account's row: in the plan with its Jellyfin account, and it needs confirming",
        r.status == 200 && addEntry != null && P<string>(addEntry, "account") == "Bard_hidden" && P<bool>(r.value, "needsConfirm"), r.status + "");
    var addUnconfirmed = CallRaw("ImportConfiguration", ADMIN, new object[] { JsonDocument.Parse(addFile).RootElement, false, false, null });
    Ok("  unconfirmed: 409, not added", addUnconfirmed.status == 409 && !HasRow(HIDDEN), addUnconfirmed.status + "");

    // nothing new is taken from the file's retired list.
    r = Dry(FileOf(Rows(), f => f["RetiredProfileUserIds"] = new System.Text.Json.Nodes.JsonArray(PLAIN.ToString("N"))));
    Ok("N2: an ordinary account in the file's retired list isn't retired, nor in the plan", r.status == 200 && !IdsIn(r.value, "retire").Contains(PLAIN), r.status + "");
    r = Apply(FileOf(Rows(), f => f["RetiredProfileUserIds"] = new System.Text.Json.Nodes.JsonArray(PLAIN.ToString("N"))));
    Ok("  and the import leaves it off the retired list", r.status == 200 && !Retired().Contains(PLAIN), r.status + " " + r.message);

    // what the server already holds for that account never refuses the file.
    var heldName = (string)mapType.GetProperty("ProfileName").GetValue(RowOf(KIDS));
    mapType.GetProperty("ProfileName").SetValue(RowOf(KIDS), "<b>old name</b>");
    mapType.GetProperty("BlockedTags").SetValue(RowOf(KIDS), Enumerable.Range(0, 150).Select(i => "t" + i).ToList());
    r = Dry(FileOf(Rows()));
    Ok("L1: a name and tags the forms would refuse, the same as the server holds for that account: not refused", r.status == 200, r.status + " " + r.message);
    r = Dry(FileOf(With(Tweaked(KIDS, c => mapType.GetProperty("ProfileName").SetValue(c, "<i>new</i>")))));
    Ok("  a different bad name still is", r.status == 400, r.status + " " + r.message);
    mapType.GetProperty("ProfileName").SetValue(RowOf(KIDS), heldName);
    mapType.GetProperty("BlockedTags").SetValue(RowOf(KIDS), null);

    // an iteration floor (every release stored 150,000).
    var weak = "pbkdf2.sha256$1$" + Convert.ToBase64String(new byte[16]) + "$" + Convert.ToBase64String(new byte[32]);
    r = Dry(FileOf(With(Tweaked(KIDS, c => mapType.GetProperty("PinHash").SetValue(c, weak)))));
    Ok("L2: a PBKDF2 hash naming 1 iteration: 400", r.status == 400 && r.message.Contains("old or unknown form"), r.status + " " + r.message);
    Ok("  the floor is 100,000 and today's 150,000 is above it", (int)hasher.GetField("MinIterations").GetValue(null) == 100_000
        && (bool)hasher.GetMethod("IsCurrentFormat").Invoke(null, new object[] { hasher.GetMethod("Hash").Invoke(null, new object[] { "1234" }) }));
    Ok("  and the message doesn't tell a restore to export again", !r.message.Contains("Export"), r.message);

    // never bring back an administrator.
    retireType.GetMethod("Record", Any).Invoke(null, new object[] { config, new List<Guid> { ADMIN } });
    LiveRows().Add(Row(ADMIN, MAIN));
    var adminBack = CallRaw("UnretireProfile", ADMIN, new object[] { ADMIN });
    Ok("M1: Bring back an administrator: 400, it stays retired", adminBack.status == 400 && Retired().Contains(ADMIN), adminBack.status + " " + adminBack.message);
    LiveRows().Remove(Rows().First(m => (Guid)mapType.GetProperty("ProfileUserId").GetValue(m) == ADMIN));
    ((List<Guid>)cfgType.GetProperty("RetiredProfileUserIds").GetValue(config)).Remove(ADMIN);
    r = Dry(FileOf(Rows(), f => f["RetiredProfileUserIds"] = new System.Text.Json.Nodes.JsonArray(MAIN.ToString("N"), ADMIN.ToString("N"))));
    Ok("  a file's retired list can't retire a main account with a row or an administrator", r.status == 200 && !IdsIn(r.value, "retire").Contains(MAIN) && !IdsIn(r.value, "retire").Contains(ADMIN), r.status + "");

    // settings the file would change are in the plan, and need confirming.
    var withSettings = FileOf(Rows(), f => { f["PanicCodeHash"] = "an-old-code"; f["RestrictedMayRequest"] = true; f["MaxProfilesPerUser"] = 3; });
    r = Dry(withSettings);
    var settings = (r.value?.GetType().GetProperty("settings")?.GetValue(r.value) as IEnumerable<string>)?.ToList() ?? new List<string>();
    Ok("L2: the settings a file would change are in the plan (emergency code, Restricted may request, profiles per account)",
        r.status == 200 && settings.Contains("the emergency disable code") && settings.Contains("Restricted profiles may request") && settings.Contains("profiles per account"), string.Join(",", settings));
    var unconfirmedSettings = CallRaw("ImportConfiguration", ADMIN, new object[] { JsonDocument.Parse(withSettings).RootElement, false, false, null });
    Ok("  and are applied only when confirmed (409)", unconfirmedSettings.status == 409 && cfgType.GetProperty("PanicCodeHash").GetValue(config) == null, unconfirmedSettings.status + "");

    // every field of a row is compared (a new field fails this until ImportChanges handles it).
    var changes = ctrlType.GetMethod("ImportChanges", Any);
    var missed = new List<string>();
    foreach (var prop in mapType.GetProperties().Where(p => p.CanWrite && p.Name != "ProfileUserId"))
    {
        var a = Row(KIDS, MAIN); var b = Row(KIDS, MAIN);
        var t = prop.PropertyType; var now = prop.GetValue(a);
        object other = prop.Name == "ProfileType" ? "Restricted"
            : t == typeof(bool) ? !(bool)now
            : t == typeof(bool?) ? (object)(now == null ? true : !(bool)now)
            : t == typeof(int) ? (int)now + 7
            : t == typeof(int?) ? 7
            : t == typeof(string) ? (string)now + "x-diff"
            : t == typeof(Guid) ? Guid.NewGuid()
            : t == typeof(List<Guid>) ? new List<Guid> { Guid.NewGuid() }
            : t == typeof(List<string>) ? new List<string> { "zz-diff" }
            : now == null ? Activator.CreateInstance(t) : null;
        if (other == null) { missed.Add(prop.Name + " (no test value)"); continue; }
        prop.SetValue(b, other);
        var fields = (List<string>)changes.Invoke(null, new[] { a, b });
        if (fields.Count == 0) missed.Add(prop.Name);
    }
    Ok("L2: ImportChanges notices a change to every field of a row", missed.Count == 0, string.Join(", ", missed));

    // Staging, 16 Dec: a Restore preview of a copy taken a moment before showed "what was last applied"
    // for a profile nothing had changed. A row through a saved copy (Jellyfin's XML) and back as the
    // restore sends it (JSON) must compare as unchanged.
    {
        var limitsType = asm.GetType("Jellyfin.Plugin.Homestead.Configuration.ProfileLimits", true);
        var audioType = asm.GetType("Jellyfin.Plugin.Homestead.Configuration.GivenAudioSettings", true);
        var original = Row(KIDS, MAIN);
        var limits = Activator.CreateInstance(limitsType);
        limitsType.GetProperty("BlockUnratedItems").SetValue(limits, new List<Jellyfin.Data.Enums.UnratedItem> { Jellyfin.Data.Enums.UnratedItem.Movie, Jellyfin.Data.Enums.UnratedItem.Series });
        mapType.GetProperty("LastAppliedLimits").SetValue(original, limits);
        mapType.GetProperty("OwnLimits").SetValue(original, limits);
        mapType.GetProperty("LastGivenAudio").SetValue(original, Activator.CreateInstance(audioType));
        var holder = Activator.CreateInstance(cfgType);
        ((IList)cfgType.GetProperty("Mappings").GetValue(holder)).Add(original);
        var xml = new System.Xml.Serialization.XmlSerializer(cfgType);
        var buffer = new MemoryStream(); xml.Serialize(buffer, holder); buffer.Position = 0;
        var back = xml.Deserialize(buffer);
        var json = System.Text.Json.JsonSerializer.Serialize(back, cfgType, importJson);
        var again = System.Text.Json.JsonSerializer.Deserialize(json, cfgType, importJson);
        var restoredRow = ((IList)cfgType.GetProperty("Mappings").GetValue(again))[0];
        var diff = (List<string>)changes.Invoke(null, new[] { original, restoredRow });
        var detail = string.Join(" | ", new[] { "LastAppliedLimits", "LastAppliedFolders", "LastGivenAudio", "OwnLimits", "AskOnStartup", "PictureKey", "TransparentAvatar" }.Select(n =>
            n + ": " + System.Text.Json.JsonSerializer.Serialize(mapType.GetProperty(n).GetValue(original)) + " / " + System.Text.Json.JsonSerializer.Serialize(mapType.GetProperty(n).GetValue(restoredRow))));
        Ok("  a row through a saved copy (XML) and the restore (JSON) compares unchanged", diff.Count == 0, string.Join(",", diff) + " :: " + detail);
    }

    // an account already off when it was retired stays off when brought back.
    var QUIET = Guid.NewGuid(); world.Add(QUIET, "Bard_quiet");
    var quietRow = Row(QUIET, MAIN); LiveRows().Add(quietRow);
    world.Disabled.Add(QUIET);
    var withoutQuiet = FileOf(Rows().Where(x => !ReferenceEquals(x, quietRow)));
    var withQuiet = FileOf(Rows());
    r = Apply(withoutQuiet);
    Ok("L5: (Bard_quiet, off already, is retired)", r.status == 200 && Retired().Contains(QUIET), r.status + " " + r.message);
    var plan = Dry(withQuiet);
    var entry = (plan.value?.GetType().GetProperty("bringBack")?.GetValue(plan.value) as IEnumerable)?.Cast<object>().FirstOrDefault(e => P<Guid>(e, "id") == QUIET);
    Ok("  the dry run says it stays off", entry != null && P<bool>(entry, "staysOff"), plan.status + "");
    r = Apply(withQuiet);
    Ok("  brought back: off the retired list, but still turned off", r.status == 200 && !Retired().Contains(QUIET) && world.Disabled.Contains(QUIET), r.status + " " + r.message);
    var route = Guid.NewGuid(); world.Add(route, "Bard_route");
    LiveRows().Add(Row(route, MAIN)); world.Disabled.Add(route);
    retireType.GetMethod("EnforceAsync", Any).Invoke(null, new object[] { users, sessions, new[] { route }, NullLogger.Instance });
    retireType.GetMethod("Record", Any).Invoke(null, new object[] { config, new List<Guid> { route } });
    var routeBack = CallRaw("UnretireProfile", ADMIN, new object[] { route });
    Ok("  and through the Bring back route", routeBack.status == 204 && !Retired().Contains(route) && world.Disabled.Contains(route), routeBack.status + "");

    // restoring the oldest of 10 copies keeps that copy, even when the save then fails.
    if (Directory.Exists(backups)) Directory.Delete(backups, true);
    Directory.CreateDirectory(backups);
    var snap = Activator.CreateInstance(cfgType);
    var snapRows = (IList)cfgType.GetProperty("Mappings").GetValue(snap);
    foreach (var x in Rows()) snapRows.Add(x);
    var oldest = "Jellyfin.Plugin.Homestead.20261101T000000000Z.before-import.xml";
    using (var f = File.Create(Path.Combine(backups, oldest))) new System.Xml.Serialization.XmlSerializer(cfgType).Serialize(f, snap);
    for (var i = 2; i <= 10; i++) File.WriteAllText(Path.Combine(backups, "Jellyfin.Plugin.Homestead.202611" + i.ToString("00") + "T000000000Z.before-import.xml"), "old " + i);
    File.WriteAllText(cfgPath, "<PluginConfiguration>before the restore</PluginConfiguration>");
    LiveRows().Remove(RowOf(QUIET));   // so the copy has something to bring back (Bard_quiet's row)
    retireType.GetMethod("Record", Any).Invoke(null, new object[] { config, new List<Guid> { QUIET } });
    var shown = CallRaw("RestoreBackup", ADMIN, new object[] { oldest, true, false, null });
    var hash = shown.value?.GetType().GetProperty("planHash")?.GetValue(shown.value) as string;
    StubXml.Fail = true;
    var failed = CallRaw("RestoreBackup", ADMIN, new object[] { oldest, false, true, hash });
    StubXml.Fail = false;
    Ok("L3: restoring the oldest of 10 copies when the save fails: 500, nothing changes, and that copy is still there",
        failed.status == 500 && !HasRow(QUIET) && Retired().Contains(QUIET) && File.Exists(Path.Combine(backups, oldest)),
        failed.status + " " + failed.message + " row " + HasRow(QUIET) + " retired " + Retired().Contains(QUIET) + " copy " + File.Exists(Path.Combine(backups, oldest)) + " plan " + (hash ?? "null") + " " + shown.status + " " + shown.message);
    var ok = CallRaw("RestoreBackup", ADMIN, new object[] { oldest, false, true, hash });
    Ok("  and when it succeeds, the copy restored is kept", ok.status == 200 && HasRow(QUIET) && File.Exists(Path.Combine(backups, oldest)), ok.status + " " + ok.message);
    File.Delete(cfgPath);
}

List<Guid> IdsIn(object value, string list)
    => ((value?.GetType().GetProperty(list)?.GetValue(value) as IEnumerable)?.Cast<object>() ?? Enumerable.Empty<object>())
        .Select(o => (Guid)o.GetType().GetProperty("id").GetValue(o)).ToList();

Console.WriteLine();
Console.WriteLine("── Which rows make a profile ──────────────────────────────");
{
    var self = Row(KIDS, KIDS);
    var sub = Row(KIDS, MAIN);
    Ok("a profile row first: a profile", IsSub(new[] { sub, self }, KIDS));
    Ok("a self-row first, then the profile row: still a profile (any row decides)", IsSub(new[] { self, sub }, KIDS));
    Ok("the guard agrees", IsProfile(KIDS, new[] { self, sub }, Array.Empty<Guid>()));
    var dedupe = retireType.GetMethod("Deduplicate", Any);
    var list = TypedList(new[] { self, sub });
    var removed = (IList)dedupe.Invoke(null, new object[] { list });
    Ok("Deduplicate keeps the profile row whatever the order",
       list.Count == 1 && ReferenceEquals(list[0], sub) && removed.Count == 1 && ReferenceEquals(removed[0], self));

    var MAINE = Guid.NewGuid(); world.Add(MAINE, "Old");
    var empty = Row(MAINE, Guid.Empty);
    Ok("a main row with an empty main id is not a profile", !IsSub(new[] { empty }, MAINE));
    Ok("so the guard never locks that main out of signing in", !IsProfile(MAINE, new[] { empty }, Array.Empty<Guid>()));
    Ok("and main-account rule doesn't refuse it opening its own profiles",
       !(bool)baseType.GetMethod("IsRefusedProfileCaller", Any).Invoke(null, new object[] { empty, MAINE, Guid.NewGuid() }));
    Ok("an account with no row is not a profile", !IsProfile(Guid.NewGuid(), Array.Empty<object>(), Array.Empty<Guid>()));
}

Console.WriteLine();
Console.WriteLine("── At start-up: duplicates removed, the enforcer set ───────────");
{
    var rowsNow = (IList)cfgType.GetProperty("Mappings").GetValue(config);
    rowsNow.Add(Row(KIDS, KIDS));
    rowsNow.Add(Row(KIDS, MAIN));
    var services = new ServiceCollection();
    services.AddOptions();
    services.AddSingleton<ISessionManager>(sessions);
    var provider = services.BuildServiceProvider();
    var bootType = asm.GetType("Jellyfin.Plugin.Homestead.ProfilesBootstrapTask", true);
    var ctor = bootType.GetConstructors().First();
    var boot = ctor.Invoke(ctor.GetParameters().Select(p =>
        p.ParameterType == typeof(IUserManager) ? users
        : p.ParameterType == typeof(IServiceProvider) ? provider
        : p.ParameterType == typeof(MediaBrowser.Common.Configuration.IApplicationPaths) ? new StubPaths(tempDir)
        : p.ParameterType.Name.StartsWith("ILogger") ? Activator.CreateInstance(typeof(NullLogger<>).MakeGenericType(bootType))
        : (object)null).ToArray());
    bootType.GetMethod("StartHouseholdGuard", Any).Invoke(boot, null);
    var kidsRows = Rows().Where(m => (Guid)mapType.GetProperty("ProfileUserId").GetValue(m) == KIDS).ToList();
    Ok("a duplicated row is removed at start-up", kidsRows.Count == 1, kidsRows.Count + "");
    Ok("keeping the profile row", kidsRows.Count == 1 && (Guid)mapType.GetProperty("MasterUserId").GetValue(kidsRows[0]) == MAIN);
    Ok("the enforcer for configuration saves is set", retireType.GetProperty("Enforcer", Any).GetValue(null) != null);
    world.Revoked.Clear(); world.Disabled.Clear();
    var enforcer = (Func<IReadOnlyCollection<Guid>, Task>)retireType.GetProperty("Enforcer", Any).GetValue(null);
    enforcer(new[] { TEEN }).GetAwaiter().GetResult();
    Ok("and it turns the account off and signs it out", world.Disabled.Contains(TEEN) && world.Revoked.Contains(TEEN));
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

static T Prop<T>(object o, string name) where T : class
    => o?.GetType().GetProperty(name)?.GetValue(o) as T;

// ── A modelled Jellyfin ──────────────────────────────────────────────────────

public class World
{
    public Dictionary<Guid, User> Users = new();
    public HashSet<Guid> Admins = new();
    public HashSet<Guid> Disabled = new();
    // Accounts that show on the sign-in screen (not hidden): ordinary accounts, never Homestead's profiles.
    public HashSet<Guid> Visible = new();
    public List<Guid> Revoked = new();
    public List<string> Created = new();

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
                        IsAdministrator = W.Admins.Contains(user.Id),
                        IsDisabled = W.Disabled.Contains(user.Id),
                        IsHidden = !W.Visible.Contains(user.Id),
                        AuthenticationProviderId = user.AuthenticationProviderId,
                        PasswordResetProviderId = "x",
                    },
                    Configuration = new UserConfiguration(),
                };
            case "UpdatePolicyAsync":
                if (((UserPolicy)args[1]).IsDisabled) W.Disabled.Add((Guid)args[0]); else W.Disabled.Remove((Guid)args[0]);
                return Task.CompletedTask;
            case "RevokeUserTokens":
                W.Revoked.Add((Guid)args[0]);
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
    public static bool Fail;
    public void SerializeToStream(object obj, Stream stream) { }
    public void SerializeToFile(object obj, string file) { if (Fail) throw new IOException("stub: the disk is full"); }
    public object DeserializeFromFile(Type type, string file)
        => throw new FileNotFoundException("stub serializer", file);
    public object DeserializeFromStream(Type type, Stream stream)
        => throw new NotSupportedException();
    public object DeserializeFromBytes(Type type, byte[] buffer)
        => throw new NotSupportedException();
}
