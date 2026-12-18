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
// Homestead, unrated-items block: a profile with an age limit below R18 blocks unrated items of every type.
//
// Owner, live server, 16 Nov: a profile limited to "Up to Exempt / G" (score 0) still showed
// unrated films and series, because Homestead only ever gave a profile its master's
// BlockUnratedItems. An account limited in Dashboard -> Users blocks them.
//
// The rule: a profile whose MaxParentalRating after clamping is below 18 blocks every
// UnratedItem type, on top of its master's. At 18 or more, or with no limit, it has only its
// master's set (plus anything set on its own account). Create, update and every sync apply
// it, and the limits record (InheritedLimits) must not adopt the forced block as the
// profile's own, or removing the limit would leave it on.
//
// Drives the real CreateProfile and UpdateProfile routes and the real
// ProfilePolicySync.ApplyAsync against a modelled Jellyfin that stores each account's policy.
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

var tempDir = Path.Combine(Path.GetTempPath(), "homestead-unratedblock-" + Guid.NewGuid().ToString("N"));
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

(int status, string message) Call(string method, Guid caller, Dictionary<string, object> body)
{
    var route = ctrlType.GetMethod(method);
    if (route == null) return (-404, "no route " + method);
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
    catch (TargetInvocationException ex) { return (-500, ex.InnerException?.GetType().Name + ": " + ex.InnerException?.Message); }
    if (result is Task task)
    {
        try { task.GetAwaiter().GetResult(); }
        catch (Exception ex) { return (-500, ex.GetType().Name + ": " + ex.Message); }
        result = task.GetType().GetProperty("Result")?.GetValue(task);
    }
    var inner = result?.GetType().GetProperty("Result")?.GetValue(result) ?? result;
    return inner switch
    {
        ObjectResult o => (o.StatusCode ?? 200, o.Value as string),
        StatusCodeResult s => (s.StatusCode, null),
        _ => (-1, inner?.GetType().Name),
    };
}

int households = 0;
// A main account with its own row; returns its id. Its policy is set by the caller.
Guid Household(Action<UserPolicy> set = null)
{
    var id = Guid.NewGuid();
    var name = "house" + (++households);
    world.Add(id, name, World.NewPolicy(set));
    Map(id, id, name);
    return id;
}
Guid Create(Guid master, string name, string rating)
{
    var body = new Dictionary<string, object> { ["ProfileName"] = name };
    if (rating != null) body["MaxParentalRating"] = rating;
    var r = Call("CreateProfile", master, body);
    if (r.status != 200) { Console.WriteLine("    create " + name + ": " + r.status + " " + r.message); return Guid.Empty; }
    var row = mappings.Cast<object>().Last(m => (Guid)mapType.GetProperty("MasterUserId").GetValue(m) == master
        && (string)mapType.GetProperty("ProfileName").GetValue(m) == name);
    return (Guid)mapType.GetProperty("ProfileUserId").GetValue(row);
}
int Update(Guid master, Guid profile, string rating)
{
    var body = new Dictionary<string, object> { ["ProfileId"] = profile, ["ProfileName"] = (string)mapType.GetProperty("ProfileName").GetValue(RowOf(profile)) };
    if (rating != null) body["MaxParentalRating"] = rating;
    var r = Call("UpdateProfile", master, body);
    if (r.status != 200) Console.WriteLine("    update: " + r.status + " " + r.message);
    return r.status;
}
bool Sync(Guid profile)
{
    var t = (Task<bool>)apply.Invoke(null, new object[] { users, library, NullLogger.Instance, profile });
    return t.GetAwaiter().GetResult();
}
string Show(IEnumerable<UnratedItem> s) => s == null ? "(null)" : "[" + string.Join(",", s.Distinct().OrderBy(x => x)) + "]";
UnratedItem[] Block(Guid id) => (world.Policies[id].BlockUnratedItems ?? Array.Empty<UnratedItem>()).Distinct().OrderBy(x => x).ToArray();
bool Is(Guid id, params UnratedItem[] want) => Block(id).SequenceEqual(want.Distinct().OrderBy(x => x));
bool IsAll(Guid id) => Block(id).SequenceEqual(ALL);
int? Rating(Guid id) => world.Policies[id].MaxParentalRating;

// ── The rule itself ──────────────────────────────────────────────────────────
Console.WriteLine();
Console.WriteLine("── The rule ────────────────────────────────────────────────────");
{
    var blocks = limitsType.GetMethod("BlocksUnrated", Any);
    Ok("InheritedLimits.BlocksUnrated exists", blocks != null);
    bool B(int? r) => (bool)blocks.Invoke(null, new object[] { r });
    if (blocks != null)
    {
        Ok("score 0 (G) blocks", B(0));
        Ok("score 17 blocks (the boundary)", B(17));
        Ok("score 18 (R18) does not", !B(18));
        Ok("score 21 does not", !B(21));
        Ok("no limit does not", !B(null));
    }
    var every = (IReadOnlyList<UnratedItem>)limitsType.GetProperty("AgeLimitBlock", Any)?.GetValue(null);
    Ok("the forced block is every UnratedItem type (" + Show(every) + ")",
       every != null && every.OrderBy(x => x).SequenceEqual(ALL) && ALL.Length == 9);

    var resolve = limitsType.GetMethod("Resolve", Any);
    Ok("Resolve takes whether the profile is age-limited", resolve?.GetParameters().Length == 5);
    if (resolve?.GetParameters().Length == 5)
    {
    object R(object master, object account, object own, object last, bool limited)
        => resolve.Invoke(null, new[] { master, account, own, last, (object)limited });
    List<UnratedItem> Applied(object o) => (List<UnratedItem>)limitsCfg.GetProperty("BlockUnratedItems").GetValue(o.GetType().GetProperty("Applied").GetValue(o));
    List<UnratedItem> Own(object o) => (List<UnratedItem>)limitsCfg.GetProperty("BlockUnratedItems").GetValue(o.GetType().GetProperty("Own").GetValue(o));
    var on = R(Limits(UnratedItem.Book), Limits(), Limits(), Limits(UnratedItem.Book), true);
    Ok("Resolve with a limit applies everything (" + Show(Applied(on)) + ")", Applied(on).OrderBy(x => x).SequenceEqual(ALL));
    Ok("but the profile's own set stays empty (" + Show(Own(on)) + ")", Own(on).Count == 0);
    var off = R(Limits(UnratedItem.Book), Limits(ALL), Own(on) is var o1 ? Limits(o1.ToArray()) : null, Limits(ALL), false);
    Ok("the next resolve without the limit is the master's alone (" + Show(Applied(off)) + ")", Show(Applied(off)) == Show(new[] { UnratedItem.Book }));
    var noRecord = R(Limits(), Limits(UnratedItem.Movie), null, null, false);
    Ok("no limit, no record: today's behaviour (the account's own item is kept)", Show(Applied(noRecord)) == Show(new[] { UnratedItem.Movie }));
    }
}

// ── Create ───────────────────────────────────────────────────────────────────
Console.WriteLine();
Console.WriteLine("── Create ──────────────────────────────────────────────────────");
{
    var h = Household();
    var g = Create(h, "G", "0");
    Ok("a profile created with a G limit exists", g != Guid.Empty);
    Ok("its account has the limit (" + Rating(g) + ")", g != Guid.Empty && Rating(g) == 0);
    Ok("and blocks unrated items of every type (" + (g == Guid.Empty ? "" : Show(Block(g))) + ")", g != Guid.Empty && IsAll(g));
    Ok("recorded as Homestead's own write (" + Show(RecordBlock(g, "LastAppliedLimits")) + ")",
       g != Guid.Empty && RecordBlock(g, "LastAppliedLimits")?.OrderBy(x => x).SequenceEqual(ALL) == true);
    Ok("and not as the profile's own (" + Show(RecordBlock(g, "OwnLimits")) + ")",
       g != Guid.Empty && RecordBlock(g, "OwnLimits")?.Count == 0);
    // The first sync may rewrite the account for other reasons (create copies the master's
    // "all libraries" flag, the sync writes the list); the block is what is checked here.
    Sync(g);
    Ok("the first sync keeps the block", IsAll(g), Show(Block(g)));
    Ok("and does not adopt it as the profile's own", RecordBlock(g, "OwnLimits")?.Count == 0);
    Update(h, g, null);
    Ok("so removing the limit afterwards removes the block (" + Show(Block(g)) + ")", Is(g));

    var p17 = Create(h, "Seventeen", "17");
    Ok("created at 17: the full block", p17 != Guid.Empty && IsAll(p17), p17 == Guid.Empty ? "" : Show(Block(p17)));
    var p18 = Create(h, "Eighteen", "18");
    Ok("created at 18 (R18): no forced block", p18 != Guid.Empty && Is(p18), p18 == Guid.Empty ? "" : Show(Block(p18)));
    var none = Create(h, "Open", null);
    Ok("created with no limit: no forced block", none != Guid.Empty && Is(none) && Rating(none) == null);

    var hb = Household(u => u.BlockUnratedItems = new[] { UnratedItem.Music, UnratedItem.Book });
    var b18 = Create(hb, "Adult", "21");
    Ok("a master's own blocks are kept at 21 (" + (b18 == Guid.Empty ? "" : Show(Block(b18))) + ")", b18 != Guid.Empty && Is(b18, UnratedItem.Music, UnratedItem.Book));
    var bNone = Create(hb, "Open", null);
    Ok("and with no limit", bNone != Guid.Empty && Is(bNone, UnratedItem.Music, UnratedItem.Book));
    var bG = Create(hb, "Kids", "0");
    Ok("and with a G limit the block is everything", bG != Guid.Empty && IsAll(bG));

    // A master with a limit of its own: the profile's clamped rating decides.
    var hm = Household(u => u.MaxParentalRating = 13);
    var clamped = Create(hm, "Open", null);
    Ok("no limit under a master limited to 13 is clamped to 13 and blocks", clamped != Guid.Empty && Rating(clamped) == 13 && IsAll(clamped));
    var hr = Household(u => u.MaxParentalRating = 18);
    var clamped18 = Create(hr, "Open", null);
    Ok("under a master limited to 18 it is 18 and does not", clamped18 != Guid.Empty && Rating(clamped18) == 18 && Is(clamped18));
}

// ── Update ───────────────────────────────────────────────────────────────────
Console.WriteLine();
Console.WriteLine("── Update ──────────────────────────────────────────────────────");
{
    var h = Household(u => u.BlockUnratedItems = new[] { UnratedItem.Book });
    var p = Create(h, "Child", null);
    Ok("starts with the master's set only", p != Guid.Empty && Is(p, UnratedItem.Book), p == Guid.Empty ? "" : Show(Block(p)));

    Ok("adding a limit of 10: 200", Update(h, p, "10") == 200);
    Ok("the full block is on at once (" + Show(Block(p)) + ")", IsAll(p) && Rating(p) == 10);
    Sync(p); Sync(p);
    Ok("and survives two syncs", IsAll(p));

    Ok("removing the limit: 200", Update(h, p, null) == 200);
    Ok("the forced block is gone, the master's Book stays (" + Show(Block(p)) + ")", Is(p, UnratedItem.Book) && Rating(p) == null);
    Sync(p);
    Ok("and a sync does not bring it back", Is(p, UnratedItem.Book));

    Update(h, p, "17");
    Ok("17: blocked", IsAll(p));
    Update(h, p, "18");
    Ok("raised to 18: the forced block goes (" + Show(Block(p)) + ")", Is(p, UnratedItem.Book) && Rating(p) == 18);
    Sync(p);
    Ok("and stays gone after a sync", Is(p, UnratedItem.Book));
    Update(h, p, "0");
    Ok("lowered to 0 again: blocked", IsAll(p));

    // Something set on the profile's own account in Dashboard -> Users is the profile's.
    var q = Create(h, "Teen", null);
    var pol = World.Copy(world.Policies[q]);
    pol.BlockUnratedItems = new[] { UnratedItem.Book, UnratedItem.Music };
    world.Policies[q] = pol;
    Sync(q);
    Ok("an administrator's Music block on the profile is kept", Is(q, UnratedItem.Book, UnratedItem.Music));
    Update(h, q, "6");
    Ok("a limit adds everything", IsAll(q));
    Update(h, q, null);
    Ok("removing it leaves the master's Book and the administrator's Music (" + Show(Block(q)) + ")", Is(q, UnratedItem.Book, UnratedItem.Music));

    // The master's own row: Homestead never writes the master's policy.
    var masterBefore = Show(Block(h));
    world.Writes.Clear();
    var r = Call("UpdateProfile", h, new() { ["ProfileId"] = h, ["ProfileName"] = "house", ["MaxParentalRating"] = "0" });
    Ok("updating the main account's own row does not write its policy", r.status == 200 && !world.Writes.Contains(h) && Show(Block(h)) == masterBefore, r.status + " " + r.message);
}

// ── /update and a sync at the same time ──────────────────────────
// /update must take the sync's gate before it reads the account. Read first and gated later,
// a sync that ran in between (writing the account and the record) left the update comparing
// the old account with the new record: here, an administrator's Music block that the sync had
// just adopted read as "removed" and was dropped.
Console.WriteLine();
Console.WriteLine("── /update waits for a running sync before reading ──────────────");
{
    var enter = syncType.GetMethod("EnterAsync", Any);
    Ok("ProfilePolicySync.EnterAsync exists", enter != null);
    if (enter != null)
    {
        var h = Household();
        var p = Create(h, "Race", null);
        Ok("an 18+ style profile with no limit and no block", p != Guid.Empty && Is(p));

        // The test plays the running sync: it holds the gate...
        var held = ((Task<IDisposable>)enter.Invoke(null, null)).GetAwaiter().GetResult();
        var update = Task.Run(() => Update(h, p, null));
        Thread.Sleep(600);
        Ok("the update waits while a sync holds the gate", !update.IsCompleted);

        // ...and does what a sync does after an administrator ticked Music in Dashboard -> Users:
        // the account gets it, and the record adopts it as the profile's own.
        var pol = World.Copy(world.Policies[p]);
        pol.BlockUnratedItems = new[] { UnratedItem.Music };
        world.Policies[p] = pol;
        mapType.GetProperty("OwnLimits").SetValue(RowOf(p), Limits(UnratedItem.Music));
        mapType.GetProperty("LastAppliedLimits").SetValue(RowOf(p), Limits(UnratedItem.Music));
        held.Dispose();

        var finished = update.Wait(10000);
        Ok("then completes: 200", finished && update.Result == 200, finished ? update.Result.ToString() : "timed out");
        Ok("and keeps the administrator's Music, read after the sync (" + Show(Block(p)) + ")", Is(p, UnratedItem.Music));
        Ok("which stays the profile's own", Show(RecordBlock(p, "OwnLimits")) == Show(new[] { UnratedItem.Music }));
    }
}

// ── Sync: profiles made before unrated-items block ────────────────────────────────────────────
Console.WriteLine();
Console.WriteLine("── Sync fixes a profile made before unrated-items block ──────────────────────────");
{
    // As on the live server: a G limit, an empty block, and a record of that empty write.
    var h = Household();
    var p = Guid.NewGuid();
    world.Add(p, "old_g", World.NewPolicy(u => { u.MaxParentalRating = 0; u.IsHidden = true; }));
    var row = Map(p, h, "Old G");
    mapType.GetProperty("AllLibraries").SetValue(row, true);
    mapType.GetProperty("OwnLimits").SetValue(row, Limits());
    mapType.GetProperty("LastAppliedLimits").SetValue(row, Limits());
    Ok("before: no block", Is(p));
    Sync(p);
    Ok("after one switch: every type is blocked (" + Show(Block(p)) + ")", IsAll(p));
    Ok("the record says Homestead wrote it", RecordBlock(p, "LastAppliedLimits")?.OrderBy(x => x).SequenceEqual(ALL) == true);
    Ok("and the profile's own set is still empty", RecordBlock(p, "OwnLimits")?.Count == 0);
    world.Writes.Clear();
    Sync(p);
    Ok("the next switch has nothing to rewrite", !world.Writes.Contains(p) && IsAll(p));
    Ok("the update route removes the limit: 200", Update(h, p, null) == 200);
    Ok("and the block with it (" + Show(Block(p)) + ")", Is(p));

    // No record at all (a configuration older than the limits record).
    var p2 = Guid.NewGuid();
    world.Add(p2, "old_norec", World.NewPolicy(u => { u.MaxParentalRating = 7; u.IsHidden = true; }));
    var row2 = Map(p2, h, "Old NoRec");
    mapType.GetProperty("AllLibraries").SetValue(row2, true);
    Sync(p2);
    Ok("a profile with no record and a limit of 7 is blocked after a switch", IsAll(p2), Show(Block(p2)));
    Ok("and the block is not the profile's own", RecordBlock(p2, "OwnLimits")?.Count == 0);

    // Limit removed in Dashboard -> Users rather than through Homestead: the sync drops it.
    var pol = World.Copy(world.Policies[p2]); pol.MaxParentalRating = null; world.Policies[p2] = pol;
    Sync(p2);
    Ok("a limit removed in Dashboard -> Users drops the forced block at the next switch (" + Show(Block(p2)) + ")", Is(p2));

    // An old profile at R18 is left as it was.
    var p3 = Guid.NewGuid();
    world.Add(p3, "old_r18", World.NewPolicy(u => { u.MaxParentalRating = 18; u.IsHidden = true; }));
    var row3 = Map(p3, h, "Old R18");
    mapType.GetProperty("AllLibraries").SetValue(row3, true);
    mapType.GetProperty("LastAppliedLimits").SetValue(row3, Limits());
    Sync(p3);
    Ok("an old profile at 18 gets no forced block", Is(p3));
}

// ── The master's own blocks ──────────────────────────────────────────────────
Console.WriteLine();
Console.WriteLine("── The master's own blocks are kept ─────────────────────────────");
{
    var h = Household(u => u.BlockUnratedItems = new[] { UnratedItem.Movie, UnratedItem.Series });
    var p = Guid.NewGuid();
    world.Add(p, "m_kid", World.NewPolicy(u => { u.MaxParentalRating = 0; u.IsHidden = true; }));
    var row = Map(p, h, "Kid");
    mapType.GetProperty("AllLibraries").SetValue(row, true);
    mapType.GetProperty("LastAppliedLimits").SetValue(row, Limits());
    Sync(p);
    Ok("limited: everything", IsAll(p));
    var pol = World.Copy(world.Policies[p]); pol.MaxParentalRating = null; world.Policies[p] = pol;
    Sync(p);
    Ok("unlimited: the master's Movie and Series remain (" + Show(Block(p)) + ")", Is(p, UnratedItem.Movie, UnratedItem.Series));
    var mpol = World.Copy(world.Policies[h]); mpol.BlockUnratedItems = new[] { UnratedItem.Movie }; world.Policies[h] = mpol;
    Sync(p);
    Ok("and the master loosening to Movie loosens the profile (" + Show(Block(p)) + ")", Is(p, UnratedItem.Movie));
    Ok("the master's own policy was never written", !world.Writes.Contains(h));
}

try { Directory.Delete(tempDir, true); } catch { }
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
