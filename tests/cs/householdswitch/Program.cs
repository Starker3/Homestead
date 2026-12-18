using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Extensions.Json;
using Jellyfin.Plugin.Homestead.Auth;
using Jellyfin.Plugin.Homestead.Configuration;
using Jellyfin.Plugin.Homestead.Controllers;
using Jellyfin.Plugin.Homestead.Models;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Devices;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Session;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;

// ─────────────────────────────────────────────────────────────────────────────
// Homestead: switching a household TV to the main account's profile.
//
// When a Play is refused because the TV's profile can't watch the title, the main account's
// phone asks the TV to switch to the main account. The TV confirms every step with Homestead
// (a SendString anyone could send does nothing on its own), and the household PIN can be typed
// on the phone, which gives the TV a one-time approval to redeem.
//
// First the pure rules and the store (HouseholdSwitch, HouseholdSwitchStore), then the real
// routes with a modelled Jellyfin.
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

const BindingFlags Any = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
const BindingFlags Ctor = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
var asm = typeof(RemoteSwitchRequest).Assembly;
var rules = asm.GetType("Jellyfin.Plugin.Homestead.Auth.HouseholdSwitch", true);
var storeType = asm.GetType("Jellyfin.Plugin.Homestead.Auth.HouseholdSwitchStore", true);
var stateType = asm.GetType("Jellyfin.Plugin.Homestead.Auth.HouseholdSwitchState", true);
object Rule(string name, object[] args) => rules.GetMethod(name, Any).Invoke(null, args);
string Message(string name) => (string)rules.GetField(name, Any).GetValue(null);
T Prop<T>(object o, string name) => (T)o.GetType().GetProperty(name, Any).GetValue(o);
object StateOf(string name) => Enum.Parse(stateType, name);

var MAIN = Guid.NewGuid();
var KIDS = Guid.NewGuid();
var TEEN = Guid.NewGuid();
var OTHER = Guid.NewGuid();
var OTHERKID = Guid.NewGuid();

// The store's clock is passed in, so expiry is driven here rather than waited for.
var clock = new DateTime(2026, 11, 21, 12, 0, 0, DateTimeKind.Utc);
Func<DateTime> now = () => clock;
object NewStore() => Activator.CreateInstance(storeType, Ctor, null, new object[] { now }, null);
object Call(object store, string name, object[] args) => storeType.GetMethod(name, Any).Invoke(store, args);
object Open(object store, string session, string device, Guid tvUser)
    => Call(store, "Open", new object[] { session, device, tvUser, MAIN, "Bard", MAIN });
Guid IdOf(object request) => Prop<Guid>(request, "Id");
object Find(object store, Guid id) => Call(store, "Find", new object[] { id });
string Outcome(object store, string method, Guid id, string state = null)
    => (state == null ? Call(store, method, new object[] { id }) : Call(store, method, new object[] { id, StateOf(state) })).ToString();
string StateField(object request) => Prop<object>(request, "State").ToString();
string StateName(object request) => (string)Rule("StateName", new object[] { request, clock });
bool Throws(Action act)
{
    try { act(); return false; }
    catch (Exception e) when (e is ArgumentException || (e is TargetInvocationException t && t.InnerException is ArgumentException)) { return true; }
}
int Count(object store) => (int)storeType.GetProperty("Count", Any).GetValue(store);

Console.WriteLine();
Console.WriteLine("── Opening a request: one per TV, 60 seconds (SW4, SW6) ─────────");
{
    var store = NewStore();
    var first = Open(store, "s-kids-tv", "tvOS_bedroom", KIDS);
    Ok("a new request is Sent", StateField(first) == "Sent");
    Ok("  for 60 seconds", Prop<DateTime>(first, "ExpiresAt") == clock.AddSeconds(60), Prop<DateTime>(first, "ExpiresAt").ToString("O"));
    Ok("  with an id of its own", IdOf(first) != Guid.Empty);
    Ok("  and what the routes need", Prop<string>(first, "SessionId") == "s-kids-tv" && Prop<string>(first, "DeviceId") == "tvOS_bedroom"
        && Prop<Guid>(first, "TvUserId") == KIDS && Prop<Guid>(first, "TargetProfileId") == MAIN && Prop<string>(first, "TargetProfileName") == "Bard"
        && Prop<Guid>(first, "CreatedBy") == MAIN && !Prop<bool>(first, "Redeemed"));
    Ok("it's found by its id", Find(store, IdOf(first)) is object found && IdOf(found) == IdOf(first));
    Ok("an id nobody made finds nothing", Find(store, Guid.NewGuid()) == null);
    var second = Open(store, "s-kids-tv", "tvOS_bedroom", KIDS);
    Ok("a second request for the same TV replaces the first", Find(store, IdOf(first)) == null && Find(store, IdOf(second)) != null && Count(store) == 1);
    var third = Open(store, "s-kids-tv-again", "tvOS_bedroom", KIDS);
    Ok("  even from another session on that device (it's keyed on the device)", Find(store, IdOf(second)) == null && Find(store, IdOf(third)) != null && Count(store) == 1);
    var teen = Open(store, "s-teen-tv", "tizen_teen", TEEN);
    Ok("another TV's request is its own", Find(store, IdOf(third)) != null && Find(store, IdOf(teen)) != null && Count(store) == 2);
    Call(store, "Forget", new object[] { IdOf(teen) });
    Ok("a forgotten request is gone", Find(store, IdOf(teen)) == null && Count(store) == 1);
    var again = Open(store, "s-teen-tv", "tizen_teen", TEEN);
    Ok("  and its TV can be asked again", Find(store, IdOf(again)) != null && Count(store) == 2);
}
{
    var store = NewStore();
    var a = Open(store, "s1", "dev-x", KIDS);
    var b = Open(store, "s1", "dev-x", KIDS);
    Call(store, "Forget", new object[] { IdOf(a) });
    Ok("forgetting a replaced request leaves the new one", Find(store, IdOf(b)) != null && Count(store) == 1);
    var c = Open(store, "s1", "dev-x", KIDS);
    Ok("  and the next Open still replaces it", Find(store, IdOf(b)) == null && Find(store, IdOf(c)) != null && Count(store) == 1);
    Ok("a replaced request's id is NotFound for everything", Outcome(store, "Redeem", IdOf(a)) == "NotFound" && Outcome(store, "Approve", IdOf(a)) == "NotFound"
        && Outcome(store, "Report", IdOf(a), "Switched") == "NotFound" && Outcome(store, "CanTakePin", IdOf(a)) == "NotFound"
        && Outcome(store, "Redeem", IdOf(b)) == "NotFound" && Outcome(store, "Report", IdOf(b), "Declined") == "NotFound");
    Ok("an empty device id is refused", Throws(() => Open(store, "s1", "", KIDS)) && Throws(() => Open(store, "s1", null, KIDS)));
}

Console.WriteLine();
Console.WriteLine("── Sent → WaitingForPin → Approved → Switched (SW7) ────────────");
{
    var s = NewStore();
    var r = IdOf(Open(s, "s-kids-tv", "tvOS_bedroom", KIDS));
    Ok("Sent: no PIN is taken", Outcome(s, "CanTakePin", r) == "WrongState" && Outcome(s, "Approve", r) == "WrongState");
    Ok("Sent: no approval can be used", Outcome(s, "Redeem", r) == "WrongState");
    Ok("Sent → WaitingForPin", Outcome(s, "Report", r, "WaitingForPin") == "Done" && StateField(Find(s, r)) == "WaitingForPin");
    Ok("  reported again: Done, unchanged", Outcome(s, "Report", r, "WaitingForPin") == "Done" && StateField(Find(s, r)) == "WaitingForPin");
    Ok("WaitingForPin: a PIN may be taken (and taking it changes nothing)", Outcome(s, "CanTakePin", r) == "Done" && StateField(Find(s, r)) == "WaitingForPin");
    Ok("  no approval can be used yet", Outcome(s, "Redeem", r) == "WrongState");
    Ok("WaitingForPin → Approved", Outcome(s, "Approve", r) == "Done" && StateField(Find(s, r)) == "Approved");
    Ok("  approved once only", Outcome(s, "Approve", r) == "WrongState" && Outcome(s, "CanTakePin", r) == "WrongState");
    Ok("Approved: no going back to WaitingForPin", Outcome(s, "Report", r, "WaitingForPin") == "WrongState");
    Ok("Approved: the approval is used", Outcome(s, "Redeem", r) == "Done" && Prop<bool>(Find(s, r), "Redeemed"));
    Ok("  and stays Approved until the TV says it switched", StateField(Find(s, r)) == "Approved");
    Ok("  once only", Outcome(s, "Redeem", r) == "WrongState");
    Ok("Approved → Switched", Outcome(s, "Report", r, "Switched") == "Done" && StateField(Find(s, r)) == "Switched");
    Ok("  reported again: Done", Outcome(s, "Report", r, "Switched") == "Done");
    Ok("Switched is final: not Declined", Outcome(s, "Report", r, "Declined") == "WrongState" && StateField(Find(s, r)) == "Switched");
    Ok("  not WaitingForPin", Outcome(s, "Report", r, "WaitingForPin") == "WrongState");
    Ok("  no PIN, no approval", Outcome(s, "CanTakePin", r) == "WrongState" && Outcome(s, "Approve", r) == "WrongState" && Outcome(s, "Redeem", r) == "WrongState");
}
{
    var s = NewStore();
    var direct = IdOf(Open(s, "a", "dev-a", KIDS));
    Ok("Sent → Switched (no PIN needed)", Outcome(s, "Report", direct, "Switched") == "Done");
    var declined = IdOf(Open(s, "b", "dev-b", KIDS));
    Ok("Sent → Declined", Outcome(s, "Report", declined, "Declined") == "Done" && StateField(Find(s, declined)) == "Declined");
    Ok("  Declined is final: not Switched", Outcome(s, "Report", declined, "Switched") == "WrongState");
    Ok("  reported again: Done", Outcome(s, "Report", declined, "Declined") == "Done");
    var waiting = IdOf(Open(s, "c", "dev-c", KIDS));
    Outcome(s, "Report", waiting, "WaitingForPin");
    Ok("WaitingForPin → Declined (cancelled on the TV)", Outcome(s, "Report", waiting, "Declined") == "Done");
    var waiting2 = IdOf(Open(s, "d", "dev-d", KIDS));
    Outcome(s, "Report", waiting2, "WaitingForPin");
    Ok("WaitingForPin → Switched (the PIN typed on the TV)", Outcome(s, "Report", waiting2, "Switched") == "Done");
    var approved = IdOf(Open(s, "e", "dev-e", KIDS));
    Outcome(s, "Report", approved, "WaitingForPin");
    Outcome(s, "Approve", approved);
    Ok("Approved → Declined (cancelled as the approval came)", Outcome(s, "Report", approved, "Declined") == "Done");
    var other = IdOf(Open(s, "f", "dev-f", KIDS));
    Ok("Sent and Approved can't be reported (the route never passes them; the store refuses too)",
        Outcome(s, "Report", other, "Sent") == "WrongState" && Outcome(s, "Report", other, "Approved") == "WrongState" && StateField(Find(s, other)) == "Sent");
    var nobody = Guid.NewGuid();
    Ok("an unknown id: NotFound for everything", Outcome(s, "Report", nobody, "Switched") == "NotFound" && Outcome(s, "CanTakePin", nobody) == "NotFound"
        && Outcome(s, "Approve", nobody) == "NotFound" && Outcome(s, "Redeem", nobody) == "NotFound");
}

Console.WriteLine();
Console.WriteLine("── Expiry (SW6) ────────────────────────────────────────────────");
{
    var s = NewStore();
    var sent = IdOf(Open(s, "a", "dev-a", KIDS));
    var waiting = IdOf(Open(s, "b", "dev-b", KIDS));
    Outcome(s, "Report", waiting, "WaitingForPin");
    var approved = IdOf(Open(s, "c", "dev-c", KIDS));
    Outcome(s, "Report", approved, "WaitingForPin");
    Outcome(s, "Approve", approved);
    var switched = IdOf(Open(s, "d", "dev-d", KIDS));
    Outcome(s, "Report", switched, "Switched");
    var late = IdOf(Open(s, "e", "dev-e", KIDS));
    Outcome(s, "Report", late, "WaitingForPin");
    Outcome(s, "Approve", late);
    var lateSent = IdOf(Open(s, "f", "dev-f", KIDS));
    var lateWaiting = IdOf(Open(s, "g", "dev-g", KIDS));
    Outcome(s, "Report", lateWaiting, "WaitingForPin");
    var start = clock;
    clock = start.AddSeconds(59.9);
    Ok("at 59.9 s a request is still open", StateName(Find(s, sent)) == "Sent" && Outcome(s, "CanTakePin", waiting) == "Done");
    clock = start.AddSeconds(60);
    Ok("at 60 s it reads Expired", StateName(Find(s, sent)) == "Expired");
    Ok("  a WaitingForPin one too", StateName(Find(s, waiting)) == "Expired");
    Ok("  it takes no PIN", Outcome(s, "CanTakePin", waiting) == "Expired" && Outcome(s, "Approve", waiting) == "Expired");
    Ok("  an approval can't be used", Outcome(s, "Redeem", approved) == "Expired");
    Ok("  and nothing can be reported", Outcome(s, "Report", sent, "Switched") == "Expired" && Outcome(s, "Report", waiting, "Declined") == "Expired");
    Ok("a finished request keeps its state", StateName(Find(s, switched)) == "Switched" && Outcome(s, "Report", switched, "Switched") == "Done");
    Ok("  and still refuses a change", Outcome(s, "Report", switched, "Declined") == "WrongState");
    clock = start.AddSeconds(61);
    Ok("Switched at 61 s from Approved is taken, and reads Switched", Outcome(s, "Report", late, "Switched") == "Done" && StateName(Find(s, late)) == "Switched");
    Ok("  from WaitingForPin too", Outcome(s, "Report", lateWaiting, "Switched") == "Done" && StateName(Find(s, lateWaiting)) == "Switched");
    Ok("  but not from Sent", Outcome(s, "Report", lateSent, "Switched") == "Expired" && StateName(Find(s, lateSent)) == "Expired");
    Ok("  and Declined after expiry is still refused", Outcome(s, "Report", sent, "Declined") == "Expired");
    Ok("  a final request asked for the other final state is WrongState", Outcome(s, "Report", late, "Declined") == "WrongState");
    clock = start.AddSeconds(120);
    Ok("kept a minute after expiry", Find(s, sent) != null && Find(s, switched) != null);
    clock = start.AddSeconds(121);
    Ok("then forgotten", Find(s, sent) == null && Find(s, switched) == null && Count(s) == 0);
    var fresh = Open(s, "a", "dev-a", KIDS);
    Ok("  and its TV can be asked again", StateName(fresh) == "Sent" && Count(s) == 1);
}

Console.WriteLine();
Console.WriteLine("── An approval is used once, even all at once ──────────────────");
{
    var s = NewStore();
    var r = IdOf(Open(s, "s-kids-tv", "tvOS_bedroom", KIDS));
    Outcome(s, "Report", r, "WaitingForPin");
    Outcome(s, "Approve", r);
    var results = new System.Collections.Concurrent.ConcurrentBag<string>();
    using var barrier = new System.Threading.Barrier(32);
    var threads = Enumerable.Range(0, 32).Select(_ => new System.Threading.Thread(() =>
    {
        barrier.SignalAndWait();
        results.Add(Outcome(s, "Redeem", r));
    })).ToList();
    threads.ForEach(t => t.Start());
    threads.ForEach(t => t.Join());
    Ok("32 redeems at once: exactly one is Done", results.Count(x => x == "Done") == 1 && results.Count(x => x == "WrongState") == 31,
        string.Join(",", results.GroupBy(x => x).Select(g => g.Key + "×" + g.Count())));
}

Console.WriteLine();
Console.WriteLine("── Who may see and act (IsTvCaller, CanRead; SW1, SW2) ─────────");
{
    var request = Open(NewStore(), "s-kids-tv", "tvOS_bedroom", KIDS);
    bool TvCan(Guid caller, string device, bool target) => (bool)Rule("IsTvCaller", new object[] { request, caller, device, target });
    bool Reads(Guid caller, string device) => (bool)Rule("CanRead", new object[] { request, caller, device });
    Ok("the TV, on the profile it was on, from its device", TvCan(KIDS, "tvOS_bedroom", false));
    Ok("  not from another device", !TvCan(KIDS, "iOS_kids", false));
    Ok("  device ids compared exactly", !TvCan(KIDS, "TVOS_BEDROOM", false) && !TvCan(KIDS, "tvOS_bedroom ", false));
    Ok("  not without a device id", !TvCan(KIDS, null, false) && !TvCan(KIDS, "", false));
    Ok("another profile on that device can't", !TvCan(TEEN, "tvOS_bedroom", false) && !TvCan(TEEN, "tvOS_bedroom", true));
    Ok("the profile it was asked to switch to, on the TV, only where that's allowed (Switched, reads)",
        TvCan(MAIN, "tvOS_bedroom", true) && !TvCan(MAIN, "tvOS_bedroom", false));
    Ok("the account that asked reads it from any device", Reads(MAIN, "iOS_phone") && Reads(MAIN, null));
    Ok("the TV reads it", Reads(KIDS, "tvOS_bedroom"));
    Ok("nobody else does", !Reads(KIDS, "iOS_kids") && !Reads(TEEN, "tvOS_bedroom") && !Reads(OTHER, "tvOS_bedroom") && !Reads(OTHERKID, null));
}

Console.WriteLine();
Console.WriteLine("── What the phone may ask (CheckRequest) ───────────────────────");
{
    string Check(RemoteSwitchRequest r) => (string)Rule("CheckRequest", new object[] { r, MAIN });
    Ok("its own id, as Jellyfin writes it", Check(new RemoteSwitchRequest { ProfileId = MAIN.ToString("N") }) == null);
    Ok("  or with dashes, or in capitals", Check(new RemoteSwitchRequest { ProfileId = MAIN.ToString("D") }) == null
        && Check(new RemoteSwitchRequest { ProfileId = MAIN.ToString("N").ToUpperInvariant() }) == null);
    Ok("a profile's id isn't: own profile only", Check(new RemoteSwitchRequest { ProfileId = KIDS.ToString("N") }) == Message("OwnProfileOnlyMessage"));
    Ok("no id isn't", Check(new RemoteSwitchRequest()) == Message("NotAProfileIdMessage"));
    Ok("the empty id isn't", Check(new RemoteSwitchRequest { ProfileId = Guid.Empty.ToString("N") }) == Message("NotAProfileIdMessage"));
    Ok("something that isn't an id isn't", Check(new RemoteSwitchRequest { ProfileId = "zzqq" }) == Message("NotAProfileIdMessage"));
    Ok("no body isn't", Check(null) == Message("NoBodyMessage"));
    Ok("no answer echoes what was sent", new[] { "zzqq", "<b>", KIDS.ToString("N") }
        .All(v => !(Check(new RemoteSwitchRequest { ProfileId = v }) ?? "").Contains(v)));
}

Console.WriteLine();
Console.WriteLine("── What the TV may report (ParseReported) ──────────────────────");
{
    string Parsed(string v) => Rule("ParseReported", new object[] { v })?.ToString();
    Ok("WaitingForPin, Switched and Declined, whatever their case", Parsed("WaitingForPin") == "WaitingForPin"
        && Parsed("switched") == "Switched" && Parsed(" DECLINED ") == "Declined");
    foreach (var bad in new[] { "Sent", "Approved", "Expired", "0", "1", "2", "", null, "Switched2" })
    {
        Ok($"\"{bad ?? "(none)"}\" isn't", Parsed(bad) == null);
    }
}

Console.WriteLine();
Console.WriteLine("── Request ids and the SendString texts (SW9) ──────────────────");
{
    bool ParsesId(string v) => (bool)rules.GetMethod("TryParseRequestId", Any).Invoke(null, new object[] { v, Guid.Empty });
    var rid = Guid.NewGuid();
    Ok("a request id with or without dashes parses", ParsesId(rid.ToString("N")) && ParsesId(rid.ToString("D")));
    Ok("the empty id, junk, a path and nothing don't", !ParsesId(Guid.Empty.ToString("N")) && !ParsesId("zzqq") && !ParsesId("../list") && !ParsesId(null));
    Ok("ids are written as 32 lower-case hex digits", (string)Rule("RequestIdText", new object[] { rid }) == rid.ToString("N"));
    Ok("the switch text", (string)Rule("SwitchMessage", new object[] { rid }) == "starkfin:switch-profile:v1:" + rid.ToString("N"));
    Ok("the approval text", (string)Rule("ApprovedMessage", new object[] { rid }) == "starkfin:switch-approved:v1:" + rid.ToString("N"));
    var relay = (GeneralCommand)Rule("Relay", new object[] { "starkfin:switch-profile:v1:" + rid.ToString("N"), MAIN });
    Ok("relayed as Jellyfin's SendString", relay.Name == GeneralCommandType.SendString, relay.Name.ToString());
    Ok("  with the text as its String argument and nothing else", relay.Arguments.Count == 1
        && relay.Arguments["String"] == "starkfin:switch-profile:v1:" + rid.ToString("N"));
    Ok("  and the main account in control", relay.ControllingUserId == MAIN);
}

Console.WriteLine();
Console.WriteLine("── What the routes send (JSON, as Jellyfin writes it) ──────────");
{
    var request = Open(NewStore(), "s-kids-tv", "tvOS_bedroom", KIDS);
    var view = (HouseholdSwitchView)Rule("View", new object[] { request, clock });
    Ok("the view says Sent, the main account by id and name, the TV and the expiry", view.State == "Sent" && view.TargetProfileId == MAIN.ToString("N")
        && view.TargetProfileName == "Bard" && view.DeviceId == "tvOS_bedroom" && view.ExpiresAt == clock.AddSeconds(60));
    var json = JsonSerializer.Serialize(view, JsonDefaults.PascalCaseOptions);
    using (var doc = JsonDocument.Parse(json))
    {
        var keys = doc.RootElement.EnumerateObject().Select(p => p.Name).OrderBy(k => k, StringComparer.Ordinal).ToList();
        Ok("  as exactly DeviceId, ExpiresAt, State, TargetProfileId, TargetProfileName", keys.SequenceEqual(new[] { "DeviceId", "ExpiresAt", "State", "TargetProfileId", "TargetProfileName" }), json);
        var expires = doc.RootElement.GetProperty("ExpiresAt").GetString();
        Ok("  ExpiresAt in UTC, ending Z, and read back exactly", expires.EndsWith("Z", StringComparison.Ordinal)
            && DateTime.Parse(expires, null, System.Globalization.DateTimeStyles.RoundtripKind) == view.ExpiresAt, expires);
    }
    var created = new HouseholdSwitchCreated { RequestId = Guid.NewGuid().ToString("N"), ExpiresAt = clock.AddSeconds(60) };
    var createdJson = JsonSerializer.Serialize(created, JsonDefaults.PascalCaseOptions);
    using (var doc = JsonDocument.Parse(createdJson))
    {
        var keys = doc.RootElement.EnumerateObject().Select(p => p.Name).OrderBy(k => k, StringComparer.Ordinal).ToList();
        Ok("step 1's answer is exactly ExpiresAt and RequestId", keys.SequenceEqual(new[] { "ExpiresAt", "RequestId" }), createdJson);
    }
}

// ── The routes, with a modelled Jellyfin ───────────────────────────────────────

var tempDir = Path.Combine(Path.GetTempPath(), "homestead-householdswitch-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(tempDir);
var plugin = new Jellyfin.Plugin.Homestead.Plugin(new StubPaths(tempDir), new StubXml());
var config = plugin.Configuration;
ProfileMapping Row(Guid profile, Guid master) => new ProfileMapping { ProfileUserId = profile, MasterUserId = master, ProfileName = "p" };
config.Mappings.AddRange(new[] { Row(MAIN, MAIN), Row(KIDS, MAIN), Row(TEEN, MAIN), Row(OTHER, OTHER), Row(OTHERKID, OTHER) });
const string HouseholdPin = "4321";
var mainRow = config.Mappings.First(m => m.ProfileUserId == MAIN);
mainRow.PinHash = PinHasher.Hash(HouseholdPin);

// The routes' store, on a clock this harness moves.
var routeClock = DateTime.UtcNow;
var sharedStore = storeType.GetProperty("Shared", Any);
sharedStore.SetValue(null, Activator.CreateInstance(storeType, Ctor, null, new object[] { (Func<DateTime>)(() => routeClock) }, null));
int Pending() => Count(sharedStore.GetValue(null));

var world = new World();
foreach (var (uid, name) in new[] { (MAIN, "Bard"), (KIDS, "Bard_kids"), (TEEN, "Bard_teen"), (OTHER, "Neighbour"), (OTHERKID, "Neighbour_kid") })
{
    world.AddUser(uid, name);
}
var users = World.Create<IUserManager>(world);
var sessions = World.Create<ISessionManager>(world);
var devices = World.Create<IDeviceManager>(world);
var library = World.Create<ILibraryManager>(world);
var network = World.Create<INetworkManager>(world);

SessionInfo Session(string sid, Guid user, string device, bool remote = true)
{
    var s = new SessionInfo(sessions, NullLogger.Instance)
    {
        Id = sid,
        UserId = user,
        DeviceId = device,
        DeviceName = device,
        Client = "Starkfin tvOS",
        LastActivityDate = DateTime.UtcNow.AddSeconds(-30),
        Capabilities = new ClientCapabilities
        {
            SupportsMediaControl = remote,
            PlayableMediaTypes = new[] { MediaType.Video },
            SupportedCommands = new[] { GeneralCommandType.SetAudioStreamIndex },
        },
    };
    if (remote) s.AddController(World.Create<ISessionController>(world));
    world.Sessions.Add(s);
    return s;
}

Session("s-main-phone", MAIN, "iOS_phone");
Session("s-main-tv", MAIN, "tvOS_den");
Session("s-kids-tv", KIDS, "tvOS_bedroom");
Session("s-kids-den", KIDS, "tvOS_den");
Session("s-teen-tv", TEEN, "tizen_teen");
Session("s-other-tv", OTHER, "tizen_neighbour");
Session("s-kids-noremote", KIDS, "web_kids", remote: false);
Session("s-kids-nodevice", KIDS, null);

var log = new ListLogger<HouseholdRemoteController>();
const string Ip = "203.0.113.7";
const string Tv = "tvOS_bedroom";
string Auth(string device) => device == null
    ? "MediaBrowser Client=\"Starkfin\", Version=\"1.0\", Token=\"t\""
    : "MediaBrowser Client=\"Starkfin\", Device=\"" + device + "\", DeviceId=\"" + device + "\", Version=\"1.0\", Token=\"t\"";

// tokenDevice: the device the caller's token belongs to (Jellyfin's device record), when it isn't
// the header's. The modelled token is "<user>|<device>"; World answers GetDevices from it.
Result Run(Guid? caller, Func<HouseholdRemoteController, object> route, string device = "iOS_phone", string tokenDevice = null)
{
    var c = new HouseholdRemoteController(users, sessions, devices, library, network, log);
    var http = new DefaultHttpContext();
    if (caller != null)
    {
        http.User = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim("Jellyfin-UserId", caller.Value.ToString()),
            new Claim("Jellyfin-Token", caller.Value.ToString("N") + "|" + (tokenDevice ?? device ?? "none")),
        }, "test"));
    }
    http.Connection.RemoteIpAddress = IPAddress.Parse(Ip);
    http.Request.Headers["Authorization"] = Auth(device);
    c.ControllerContext = new ControllerContext { HttpContext = http };

    var result = route(c);
    if (result is Task task)
    {
        task.GetAwaiter().GetResult();
        result = task.GetType().GetProperty("Result")?.GetValue(task);
    }
    if (result is IConvertToActionResult convertible) result = convertible.Convert();

    string Header(string name) => http.Response.Headers.TryGetValue(name, out var v) ? v.ToString() : null;
    return result switch
    {
        ObjectResult o => new Result(o.StatusCode ?? 200, o.Value as string, Header("X-Homestead-Refusal"), o.Value, Header("Retry-After")),
        StatusCodeResult s => new Result(s.StatusCode, null, Header("X-Homestead-Refusal"), null, Header("Retry-After")),
        _ => new Result(-1, result?.GetType().Name, null, null, null),
    };
}

var limiterType = asm.GetType("Jellyfin.Plugin.Homestead.Controllers.RateLimiter", true);
var budgetType = asm.GetType("Jellyfin.Plugin.Homestead.Controllers.PinBudget", true);
void ResetLimits()
{
    foreach (var name in new[] { "RemoteReads", "RemoteCommands", "Pin", "AccountPin", "AccountPinDaily" })
    {
        var instance = limiterType.GetField(name, Any).GetValue(null);
        foreach (var account in new[] { MAIN, KIDS, TEEN, OTHER, OTHERKID })
        {
            limiterType.GetMethod("Reset").Invoke(instance, new object[] { account.ToString("N") });
            limiterType.GetMethod("Reset").Invoke(instance, new object[] { Ip + "_" + account });
        }
    }
}
// verify-pin's two counts for the main account's PIN: its address-and-profile key ("<ip>_<id>",
// the id with dashes, as verify-pin writes it) and the account's allowance (PinBudget).
bool AddressLimited() => (bool)limiterType.GetMethod("IsRateLimited").Invoke(limiterType.GetField("Pin", Any).GetValue(null), new object[] { Ip + "_" + MAIN });
TimeSpan BudgetWait() => (TimeSpan)budgetType.GetMethod("RetryAfter", Any).Invoke(null, new object[] { MAIN });
string NoGuids(string text) => Regex.Replace(text ?? "", "[0-9a-fA-F-]{32,36}", "");

Result Ask(Guid caller, string session, string profileId = null)
    => Run(caller, c => c.RequestSwitch(session, new RemoteSwitchRequest { ProfileId = profileId ?? caller.ToString("N") }));
Guid Asked(string session = "s-kids-tv")
{
    var r = Ask(MAIN, session);
    return r.Status == 202 && r.Value is HouseholdSwitchCreated created ? Guid.Parse(created.RequestId) : Guid.Empty;
}
Result Read(Guid caller, Guid rid, string device) => Run(caller, c => c.GetSwitchRequest(rid.ToString("N")), device);
string StateNow(Guid rid)
{
    var r = Read(MAIN, rid, "iOS_phone");
    return r.Status == 200 && r.Value is HouseholdSwitchView view ? view.State : "(" + r.Status + ")";
}
Result Report(Guid caller, Guid rid, string device, string state)
    => Run(caller, c => c.ReportSwitchState(rid.ToString("N"), new RemoteSwitchStateRequest { State = state }), device);
Result Pin(Guid caller, Guid rid, string pin)
    => Run(caller, c => c.SubmitSwitchPin(rid.ToString("N"), new RemoteSwitchPinRequest { Pin = pin }));
Result Redeem(Guid caller, Guid rid, string device) => Run(caller, c => c.RedeemSwitchApproval(rid.ToString("N")), device);
List<GeneralCommand> Strings(int since) => world.Sent.Skip(since)
    .Where(s => s.Command is GeneralCommand g && g.Name == GeneralCommandType.SendString)
    .Select(s => (GeneralCommand)s.Command).ToList();

var noSuchTv = "That TV isn't available.";
var notFound = Message("NotFoundMessage");
var expired = Message("ExpiredMessage");

Console.WriteLine();
Console.WriteLine("── Step 1: POST remote/sessions/{id}/switch ────────────────────");
ResetLimits();
Ok("without a sign-in: 401", Run(null, c => c.RequestSwitch("s-kids-tv", new RemoteSwitchRequest { ProfileId = MAIN.ToString("N") })).Status == 401);
{
    var before = world.Sent.Count;
    var r = Ask(MAIN, "s-kids-tv");
    var created = r.Value as HouseholdSwitchCreated;
    Ok("the main account asks its Kids profile's TV to switch: 202", r.Status == 202 && created != null, r.Status + " " + r.Text);
    Ok("  with a request id of 32 lower-case hex digits", created != null && Regex.IsMatch(created.RequestId, "^[0-9a-f]{32}$"), created?.RequestId);
    Ok("  that runs out in 60 seconds", created != null && created.ExpiresAt == routeClock.AddSeconds(60));
    var sent = world.Sent.Skip(before).ToList();
    Ok("  one general command reaches Jellyfin, for that TV, with no controlling session",
        sent.Count == 1 && sent[0].Kind == "SendGeneralCommand" && sent[0].To == "s-kids-tv" && string.IsNullOrEmpty(sent[0].From),
        string.Join(",", sent.Select(s => s.Kind + ">" + s.To)));
    if (sent.Count == 1 && sent[0].Command is GeneralCommand g && created != null)
    {
        Ok("  SendString, String = starkfin:switch-profile:v1:<RequestId>, nothing else", g.Name == GeneralCommandType.SendString
            && g.Arguments.Count == 1 && g.Arguments["String"] == "starkfin:switch-profile:v1:" + created.RequestId, g.Name + " " + string.Join(",", g.Arguments));
        Ok("  with the main account in control", g.ControllingUserId == MAIN);
    }
    else
    {
        Ok("  SendString, String = starkfin:switch-profile:v1:<RequestId>, nothing else", false);
    }
}
Ok("the caller's id with dashes asks the same", Ask(MAIN, "s-teen-tv", MAIN.ToString("D")).Status == 202);
{
    var before = world.Sent.Count;
    var missing = Ask(MAIN, "no-such-session");
    Ok("a session that doesn't exist: 404", missing.Status == 404 && missing.Text == noSuchTv, missing.Status + " " + missing.Text);
    var kids = Ask(KIDS, "s-kids-tv");
    Ok("a profile can't ask, even for its own TV: 403 main-account-required", kids.Status == 403 && kids.Refusal == "main-account-required", kids.Status + " " + kids.Refusal);
    var other = Ask(OTHER, "s-kids-tv");
    Ok("another household's main: 404, exactly as a session that doesn't exist", other.Status == 404 && other.Text == missing.Text && other.Refusal == missing.Refusal);
    Ok("  another household's TV: 404", Ask(MAIN, "s-other-tv").Status == 404);
    Ok("  a session without remote control: 404", Ask(MAIN, "s-kids-noremote").Status == 404);
    Ok("  a session with no device id: 404", Ask(MAIN, "s-kids-nodevice").Status == 404);
    var kidsTarget = Ask(MAIN, "s-kids-tv", KIDS.ToString("N"));
    Ok("a switch to anyone but the caller: 400, own profile only", kidsTarget.Status == 400 && kidsTarget.Text == Message("OwnProfileOnlyMessage"), kidsTarget.Text);
    Ok("  no profile id, or one that isn't an id: 400", Ask(MAIN, "s-kids-tv", "").Status == 400 && Ask(MAIN, "s-kids-tv", "zzqq").Status == 400);
    Ok("  without echoing it", !(Ask(MAIN, "s-kids-tv", "zzqq").Text ?? "").Contains("zzqq"));
    Ok("  no body: 400", Run(MAIN, c => c.RequestSwitch("s-kids-tv", null)).Status == 400);
    var own = Ask(MAIN, "s-main-tv");
    Ok("the main account's own TV: 409, already on its profile", own.Status == 409 && own.Text == Message("AlreadyOnProfileMessage"), own.Status + " " + own.Text);
    Ok("  and none of these reached Jellyfin", world.Sent.Count == before);
}
{
    var before = Pending();
    world.FailNextSend = new System.Net.WebSockets.WebSocketException("socket for s-kids-den closed");
    var r = Ask(MAIN, "s-kids-den");
    Ok("a TV whose socket fails: 503, Play's words", r.Status == 503 && r.Text == "The TV didn't get that. Try again.", r.Status + " " + r.Text);
    Ok("  and no request is kept for it (SW5)", Pending() == before, Pending() + " vs " + before);
    world.FailNextSend = new MediaBrowser.Common.Extensions.ResourceNotFoundException("Session s-kids-den not found.");
    var gone = Ask(MAIN, "s-kids-den");
    Ok("a TV whose session ends as it's asked: 404, and nothing kept", gone.Status == 404 && Pending() == before, gone.Status.ToString());
}
{
    var first = Asked();
    var second = Asked();
    Ok("asking the same TV again replaces the request: the first answers 404", Read(MAIN, first, "iOS_phone").Status == 404);
    Ok("  the second is there", Read(MAIN, second, "iOS_phone").Status == 200);
    var teen = Asked("s-teen-tv");
    Ok("another TV's request is its own", Read(MAIN, teen, "iOS_phone").Status == 200 && Read(MAIN, second, "iOS_phone").Status == 200);
}

Console.WriteLine();
Console.WriteLine("── Step 3: GET remote/switch/{requestId} ───────────────────────");
ResetLimits();
{
    log.Entries.Clear();
    var rid = Asked();
    var r = Read(KIDS, rid, Tv);
    var view = r.Value as HouseholdSwitchView;
    Ok("the TV, on its Kids profile, reads it: 200", r.Status == 200 && view != null, r.Status + " " + r.Text);
    Ok("  Sent, to the main account by id and name, on this TV, with its expiry", view != null && view.State == "Sent"
        && view.TargetProfileId == MAIN.ToString("N") && view.TargetProfileName == "Bard" && view.DeviceId == Tv
        && view.ExpiresAt == routeClock.AddSeconds(60));
    Ok("the phone that asked reads it", Read(MAIN, rid, "iOS_phone").Status == 200);
    Ok("  and so does the TV once it's on the main account", Read(MAIN, rid, Tv).Status == 200);
    var unknown = Read(MAIN, Guid.NewGuid(), "iOS_phone");
    Ok("an id nobody made: 404", unknown.Status == 404 && unknown.Text == notFound);
    var others = new[] { Read(KIDS, rid, "iOS_kids"), Read(TEEN, rid, Tv), Read(OTHER, rid, Tv), Read(OTHERKID, rid, "tvOS_neighbour_kid") };
    Ok("Kids on another device, another profile on the TV, another household: 404 each, the same answer",
        others.All(x => x.Status == 404 && x.Text == unknown.Text), string.Join(" ", others.Select(x => x.Status)));
    Ok("  something that isn't an id: 404", Run(MAIN, c => c.GetSwitchRequest("../list")).Status == 404 && Run(MAIN, c => c.GetSwitchRequest(null)).Status == 404);
    Ok("without a sign-in: 401", Run(null, c => c.GetSwitchRequest(rid.ToString("N"))).Status == 401);
    ResetLimits();
    Ok("the TV's profile with no DeviceId in its header: 404 on the read", Read(KIDS, rid, null).Status == 404);
    Ok("  and with the device id in another case: 404", Read(KIDS, rid, Tv.ToUpperInvariant()).Status == 404);
    Ok("  and on the report", Report(KIDS, rid, null, "WaitingForPin").Status == 404 && Report(KIDS, rid, Tv.ToUpperInvariant(), "WaitingForPin").Status == 404);
    Ok("  and on the redeem", Redeem(KIDS, rid, null).Status == 404 && Redeem(KIDS, rid, Tv.ToUpperInvariant()).Status == 404);
    Ok("  while the TV itself still reads it", Read(KIDS, rid, Tv).Status == 200);
    Ok("a refused read is logged as a warning, by ids", log.Entries.Any(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning
        && e.Text.Contains(rid.ToString()) && e.Text.Contains(OTHER.ToString())), string.Join(" | ", log.Entries.Select(e => e.Text)));
}

Console.WriteLine();
Console.WriteLine("── Step 4: POST remote/switch/{requestId}/state ────────────────");
ResetLimits();
{
    var rid = Asked();
    Ok("a state from another device: 404", Report(KIDS, rid, "iOS_kids", "WaitingForPin").Status == 404);
    Ok("  from another profile on the TV: 404", Report(TEEN, rid, Tv, "WaitingForPin").Status == 404);
    Ok("  WaitingForPin from the main account's token on the TV: 404 (only Switched is taken from it)", Report(MAIN, rid, Tv, "WaitingForPin").Status == 404);
    foreach (var bad in new[] { "Approved", "Sent", "Expired", "1", "", null })
    {
        var r = Report(KIDS, rid, Tv, bad);
        Ok($"a state of {bad ?? "(none)"} from the TV: 400", r.Status == 400 && r.Text == Message("UnknownStateMessage"), r.Status + " " + r.Text);
    }
    Ok("the TV reports WaitingForPin: 204", Report(KIDS, rid, Tv, "WaitingForPin").Status == 204);
    Ok("  the phone sees it", StateNow(rid) == "WaitingForPin", StateNow(rid));
    Ok("  reported again: 204", Report(KIDS, rid, Tv, "WaitingForPin").Status == 204);
    Ok("Switched from the main account's token on the phone: 404 (it isn't the TV)", Report(MAIN, rid, "iOS_phone", "Switched").Status == 404);
    Ok("Switched from the main account's token on the TV (its new profile): 204", Report(MAIN, rid, Tv, "Switched").Status == 204);
    Ok("  the phone sees Switched", StateNow(rid) == "Switched");
    Ok("  reported again: 204", Report(KIDS, rid, Tv, "Switched").Status == 204);
    var late = Report(KIDS, rid, Tv, "Declined");
    Ok("  Declined after it: 409", late.Status == 409 && late.Text == Message("StateRefusedMessage"), late.Status + " " + late.Text);
    Ok("  WaitingForPin after it: 409", Report(KIDS, rid, Tv, "WaitingForPin").Status == 409);
}
{
    var rid = Asked();
    Ok("Switched straight from Sent (no PIN needed): 204", Report(KIDS, rid, Tv, "Switched").Status == 204 && StateNow(rid) == "Switched");
    var rid2 = Asked();
    Ok("Declined from the main account's token on the TV: 404 (only the TV's own profile cancels)", Report(MAIN, rid2, Tv, "Declined").Status == 404);
    Ok("Declined from the TV: 204", Report(KIDS, rid2, Tv, "Declined").Status == 204 && StateNow(rid2) == "Declined");
    Ok("  then Switched: 409", Report(MAIN, rid2, Tv, "Switched").Status == 409);
}
{
    var rid = Asked();
    routeClock = routeClock.AddSeconds(60);
    var late = Report(KIDS, rid, Tv, "WaitingForPin");
    Ok("a minute on: 409, it has run out", late.Status == 409 && late.Text == expired, late.Status + " " + late.Text);
    Ok("  the phone reads Expired", StateNow(rid) == "Expired", StateNow(rid));
    routeClock = routeClock.AddSeconds(61);
    Ok("a minute after that it's forgotten: 404", Read(MAIN, rid, "iOS_phone").Status == 404);
}
{
    // Ruling C3: the TV that was already switching when the minute ran out can still say so.
    var waiting = Asked();
    Report(KIDS, waiting, Tv, "WaitingForPin");
    routeClock = routeClock.AddSeconds(60);
    Ok("Switched after the minute, from WaitingForPin: 204", Report(MAIN, waiting, Tv, "Switched").Status == 204 && StateNow(waiting) == "Switched");
    var approved = Asked();
    Report(KIDS, approved, Tv, "WaitingForPin");
    Ok("  (a PIN in time: 204)", Pin(MAIN, approved, HouseholdPin).Status == 204);
    routeClock = routeClock.AddSeconds(60);
    Ok("  and from Approved: 204", Report(MAIN, approved, Tv, "Switched").Status == 204 && StateNow(approved) == "Switched");
    var wrong = Report(KIDS, approved, Tv, "Declined");
    Ok("  a final request asked for the other final state after the minute: 409, can't change", wrong.Status == 409 && wrong.Text == Message("StateRefusedMessage"), wrong.Status + " " + wrong.Text);
    var sent = Asked();
    routeClock = routeClock.AddSeconds(60);
    var never = Report(MAIN, sent, Tv, "Switched");
    Ok("  Switched after the minute from Sent: 409, it has run out", never.Status == 409 && never.Text == expired, never.Status + " " + never.Text);
}

Console.WriteLine();
Console.WriteLine("── Step 5: POST remote/switch/{requestId}/pin (SW8) ────────────");
ResetLimits();
{
    log.Entries.Clear();
    var rid = Asked();
    var early = Enumerable.Range(0, 6).Select(_ => Pin(MAIN, rid, "0000")).ToList();
    Ok("a PIN before the TV asks for one: 409", early.All(x => x.Status == 409 && x.Text == Message("NotWaitingForPinMessage")),
        string.Join(" ", early.Select(x => x.Status)));
    Ok("  and none of the six was counted as a guess", BudgetWait() == TimeSpan.Zero && !AddressLimited());
    Report(KIDS, rid, Tv, "WaitingForPin");
    var before = world.Sent.Count;
    var kids = Pin(KIDS, rid, HouseholdPin);
    Ok("the TV's profile can't type the household PIN here: 404, as an unknown id", kids.Status == 404 && kids.Text == Message("NotFoundMessage")
        && kids.Refusal == null, kids.Status + " " + kids.Refusal);
    Ok("another household's main: 404", Pin(OTHER, rid, HouseholdPin).Status == 404);
    Ok("  neither of those used any of the PIN allowance", BudgetWait() == TimeSpan.Zero && !AddressLimited());
    var blankPins = new[] { "", null, "   " }.Select(p => Pin(MAIN, rid, p)).ToList();
    Ok("an empty or missing PIN: 400 Invalid PIN., and it's no guess (the allowance is untouched)",
        blankPins.Take(2).All(x => x.Status == 400 && x.Text == "Invalid PIN.") && BudgetWait() == TimeSpan.Zero && !AddressLimited(),
        string.Join(" ", blankPins.Select(x => x.Status + " " + x.Text)));
    Ok("  the request still waits", StateNow(rid) == "WaitingForPin");
    var wrong = Pin(MAIN, rid, "1234");
    Ok("a wrong PIN: 400 Invalid PIN., as verify-pin says it", wrong.Status == 400 && wrong.Text == "Invalid PIN.", wrong.Status + " " + wrong.Text);
    Ok("  the request still waits, and nothing reached the TV", StateNow(rid) == "WaitingForPin" && world.Sent.Count == before);
    var right = Pin(MAIN, rid, HouseholdPin);
    Ok("the household PIN: 204", right.Status == 204, right.Status + " " + right.Text);
    Ok("  both PIN counts start again", BudgetWait() == TimeSpan.Zero && !AddressLimited());
    Ok("  the phone sees Approved", StateNow(rid) == "Approved", StateNow(rid));
    var sent = Strings(before);
    Ok("  the TV gets SendString starkfin:switch-approved:v1:<RequestId>, the main account in control", sent.Count == 1
        && sent[0].Arguments["String"] == "starkfin:switch-approved:v1:" + rid.ToString("N") && sent[0].ControllingUserId == MAIN
        && world.Sent.Last().To == "s-kids-tv", string.Join(",", sent.Select(g => g.Arguments["String"])));
    Ok("  a PIN again: 409", Pin(MAIN, rid, HouseholdPin).Status == 409);
    Ok("the PIN is never logged", log.Entries.All(e => !NoGuids(e.Text).Contains(HouseholdPin) && !NoGuids(e.Text).Contains("1234")),
        string.Join(" | ", log.Entries.Select(e => e.Text)));
}
ResetLimits();
{
    var rid = Asked();
    Report(KIDS, rid, Tv, "WaitingForPin");
    var wrongs = Enumerable.Range(0, 5).Select(_ => Pin(MAIN, rid, "1234").Status).ToList();
    var sixth = Pin(MAIN, rid, HouseholdPin);
    Ok("five wrong PINs: 400 each", wrongs.All(s => s == 400), string.Join(" ", wrongs));
    Ok("  the sixth, even the right one: 429 with Retry-After, as verify-pin", sixth.Status == 429 && !string.IsNullOrEmpty(sixth.RetryAfter), sixth.Status + " " + sixth.Text);
    Ok("  counted where verify-pin counts: this address for the main account, and the account's allowance", AddressLimited() && BudgetWait() > TimeSpan.Zero);
    Ok("  and the request still waits", StateNow(rid) == "WaitingForPin");
}
ResetLimits();
{
    var rid = Asked();
    Report(KIDS, rid, Tv, "WaitingForPin");
    var saved = mainRow.PinHash;
    mainRow.PinHash = string.Empty;
    var none = Pin(MAIN, rid, "0000");
    Ok("a main account with no PIN: 409, and nothing is approved without one", none.Status == 409 && none.Text == Message("NoHouseholdPinMessage")
        && StateNow(rid) == "WaitingForPin", none.Status + " " + none.Text);
    Ok("  and no guess was counted", BudgetWait() == TimeSpan.Zero && !AddressLimited());
    mainRow.PinHash = saved;
    routeClock = routeClock.AddSeconds(60);
    var late = Pin(MAIN, rid, HouseholdPin);
    Ok("a minute on: 409, it has run out", late.Status == 409 && late.Text == expired, late.Status + " " + late.Text);
    Ok("  and the late PIN used none of the allowance", BudgetWait() == TimeSpan.Zero && !AddressLimited());
}
{
    var rid = Asked();
    Report(KIDS, rid, Tv, "WaitingForPin");
    world.FailNextSend = new System.Net.WebSockets.WebSocketException("socket for s-kids-tv closed");
    var r = Pin(MAIN, rid, HouseholdPin);
    Ok("the right PIN when the TV's socket fails: 503", r.Status == 503, r.Status + " " + r.Text);
    Ok("  the approval stands, and the TV can still use it (SW5)", StateNow(rid) == "Approved" && Redeem(KIDS, rid, Tv).Status == 204);
}
ResetLimits();
{
    // The TV's session ended after the PIN was typed: the approval stands, and the TV can still use it.
    var rid = Asked();
    Report(KIDS, rid, Tv, "WaitingForPin");
    var tvSession = world.Sessions.First(x => x.Id == "s-kids-tv");
    world.Sessions.Remove(tvSession);
    var before = world.Sent.Count;
    var r = Pin(MAIN, rid, HouseholdPin);
    Ok("the right PIN when the TV's session has gone: 404 That TV isn't available.", r.Status == 404 && r.Text == noSuchTv, r.Status + " " + r.Text);
    Ok("  the request is still Approved, nothing was sent, and the TV can redeem it", StateNow(rid) == "Approved" && world.Sent.Count == before && Redeem(KIDS, rid, Tv).Status == 204);
    world.Sessions.Add(tvSession);
}
{
    // The TV reconnected after the request was made: its session id changed, its device and profile didn't.
    var rid = Asked();
    Report(KIDS, rid, Tv, "WaitingForPin");
    var tvSession = world.Sessions.First(x => x.Id == "s-kids-tv");
    tvSession.Id = "s-kids-tv-2";
    var before = world.Sent.Count;
    var r = Pin(MAIN, rid, HouseholdPin);
    tvSession.Id = "s-kids-tv";
    Ok("the right PIN when the TV's session id changed: 204, and the approval goes to the new session",
        r.Status == 204 && Strings(before).Count == 1 && world.Sent.Last().To == "s-kids-tv-2", r.Status + " " + r.Text);
}
ResetLimits();
{
    // The TV is signed in as someone else by the time the PIN is right: it isn't sent the approval.
    var rid = Asked();
    Report(KIDS, rid, Tv, "WaitingForPin");
    var tvSession = world.Sessions.First(x => x.Id == "s-kids-tv");
    tvSession.UserId = TEEN;
    var before = world.Sent.Count;
    var r = Pin(MAIN, rid, HouseholdPin);
    tvSession.UserId = KIDS;
    Ok("the right PIN when the TV's session is now another profile's: 404 That TV isn't available.", r.Status == 404 && r.Text == noSuchTv, r.Status + " " + r.Text);
    Ok("  the approval is kept and nothing was sent", StateNow(rid) == "Approved" && Strings(before).Count == 0);
}
ResetLimits();
{
    // Two correct PINs at once: one approves, one is told it isn't waiting, and the TV gets one message.
    var rid = Asked();
    Report(KIDS, rid, Tv, "WaitingForPin");
    var before = world.Sent.Count;
    var answers = new System.Collections.Concurrent.ConcurrentBag<Result>();
    using var gate = new System.Threading.Barrier(2);
    var racers = Enumerable.Range(0, 2).Select(_ => new System.Threading.Thread(() =>
    {
        gate.SignalAndWait();
        answers.Add(Pin(MAIN, rid, HouseholdPin));
    })).ToList();
    racers.ForEach(t => t.Start());
    racers.ForEach(t => t.Join());
    Ok("two correct PINs at once: one 204, one 409", answers.Count(a => a.Status == 204) == 1 && answers.Count(a => a.Status == 409) == 1,
        string.Join(" ", answers.Select(a => a.Status)));
    Ok("  and exactly one approval reaches the TV", Strings(before).Count(g => g.Arguments["String"] == "starkfin:switch-approved:v1:" + rid.ToString("N")) == 1);
}

Console.WriteLine();
Console.WriteLine("── Step 7: POST remote/switch/{requestId}/redeem ───────────────");
ResetLimits();
{
    var rid = Asked();
    Ok("before any approval: 409", Redeem(KIDS, rid, Tv).Status == 409);
    Report(KIDS, rid, Tv, "WaitingForPin");
    Ok("  while waiting for the PIN: 409", Redeem(KIDS, rid, Tv).Status == 409);
    Pin(MAIN, rid, HouseholdPin);
    Ok("another device: 404", Redeem(KIDS, rid, "iOS_kids").Status == 404);
    Ok("the main account's token, even on the TV: 404", Redeem(MAIN, rid, Tv).Status == 404);
    Ok("another profile on the TV: 404", Redeem(TEEN, rid, Tv).Status == 404);
    Ok("the TV, on its Kids profile: 204", Redeem(KIDS, rid, Tv).Status == 204);
    var again = Redeem(KIDS, rid, Tv);
    Ok("  once only: 409", again.Status == 409 && again.Text == Message("RedeemRefusedMessage"), again.Status + " " + again.Text);
    Ok("  then Switched: 204", Report(MAIN, rid, Tv, "Switched").Status == 204);
}
{
    var rid = Asked();
    Report(KIDS, rid, Tv, "WaitingForPin");
    Pin(MAIN, rid, HouseholdPin);
    routeClock = routeClock.AddSeconds(60);
    var late = Redeem(KIDS, rid, Tv);
    Ok("an approval not used within the minute: 409", late.Status == 409 && late.Text == expired, late.Status + " " + late.Text);
}
{
    var rid = Asked();
    Report(KIDS, rid, Tv, "WaitingForPin");
    Pin(MAIN, rid, HouseholdPin);
    Asked();
    Ok("an approval for a request since replaced: 404", Redeem(KIDS, rid, Tv).Status == 404);
}
Ok("without a sign-in: 401", Run(null, c => c.RedeemSwitchApproval(Guid.NewGuid().ToString("N")), Tv).Status == 401);

Console.WriteLine();
Console.WriteLine("── Limits (SW10) ───────────────────────────────────────────────");
ResetLimits();
{
    var spent = Enumerable.Range(0, 60).Select(_ => Run(MAIN, c => c.RelayPlaystate("s-kids-tv", new RemotePlaystateRequest { Command = "PlayPause" })).Status).ToList();
    var r = Ask(MAIN, "s-kids-tv");
    Ok("asking counts with the relays: after 60 commands in a minute, 429 with Retry-After", spent.All(s => s == 204) && r.Status == 429
        && !string.IsNullOrEmpty(r.RetryAfter), string.Join(",", spent.Distinct()) + " then " + r.Status);
}
ResetLimits();
{
    var rid = Asked();
    var reads = Enumerable.Range(0, 240).Select(_ => Read(MAIN, rid, "iOS_phone").Status).ToList();
    var r = Read(MAIN, rid, "iOS_phone");
    Ok("reads count with the TV list: 240 a minute, then 429", reads.All(s => s == 200) && r.Status == 429, string.Join(",", reads.Distinct()) + " then " + r.Status);
    Ok("  per account: the TV's own reads are its own", Read(KIDS, rid, Tv).Status == 200);
}
ResetLimits();
{
    var rid = Asked();
    var listed = Enumerable.Range(0, 200).Select(_ => Run(MAIN, c => c.GetHouseholdSessions(null)).Status).ToList();
    var reads = Enumerable.Range(0, 40).Select(_ => Read(MAIN, rid, "iOS_phone").Status).ToList();
    var over = Read(MAIN, rid, "iOS_phone");
    Ok("reads are shared with GET remote/sessions: 200 listings and 40 reads use the 240, the next is 429",
        listed.All(s => s == 200) && reads.All(s => s == 200) && over.Status == 429, string.Join(",", listed.Distinct()) + " " + string.Join(",", reads.Distinct()) + " then " + over.Status);
}
ResetLimits();
{
    var rid = Asked();
    var reports = Enumerable.Range(0, 60).Select(_ => Report(KIDS, rid, Tv, "WaitingForPin").Status).ToList();
    Ok("the TV's reports count against its own account's 60 a minute", reports.All(s => s == 204) && Report(KIDS, rid, Tv, "WaitingForPin").Status == 429);
    Ok("  not the main account's", Pin(MAIN, rid, HouseholdPin).Status == 204);
}

Console.WriteLine();
Console.WriteLine("── The log (SW11) ──────────────────────────────────────────────");
ResetLimits();
{
    log.Entries.Clear();
    var rid = Asked();
    Report(KIDS, rid, Tv, "WaitingForPin");
    Pin(MAIN, rid, HouseholdPin);
    Redeem(KIDS, rid, Tv);
    Report(MAIN, rid, Tv, "Switched");
    var info = log.Entries.Where(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Information).Select(e => e.Text).ToList();
    Ok("a request is logged with the caller, the TV's session and user, and the request id", info.Any(t => t.Contains(MAIN.ToString())
        && t.Contains("s-kids-tv") && t.Contains(KIDS.ToString()) && t.Contains(rid.ToString())), string.Join(" | ", info));
    Ok("the approval, the states and the approval's use are logged by the request id", info.Count(t => t.Contains(rid.ToString())) >= 5, string.Join(" | ", info));
    Ok("no line carries the PIN, a name or an exception", log.Entries.All(e => e.Error == null && !NoGuids(e.Text).Contains(HouseholdPin)
        && !e.Text.Contains("Bard")), string.Join(" | ", log.Entries.Select(e => e.Text)));
}


// ── Homestead 1.0.5: held plays, the PIN on the phone ─────────────────────
// A phone's Play reaches a TV on Who's Watching whose profile needs a PIN. The TV tells
// Homestead, the phone finds it, follows it and may type the PIN; the TV
// redeems and reports as for a switch. Same store as TV switch: one request per TV device.

var heldKindType = asm.GetType("Jellyfin.Plugin.Homestead.Auth.HeldPlayPinKind", true);
var requestKindType = asm.GetType("Jellyfin.Plugin.Homestead.Auth.HouseholdRequestKind", true);
object PinKindOf(string name) => Enum.Parse(heldKindType, name);
object OpenHeld(object store, string session, string device, Guid profile, string name, string kind)
    => Call(store, "OpenHeldPlay", new object[] { session, device, profile, name, PinKindOf(kind) });
var PINKID = Guid.NewGuid();
var LONER = Guid.NewGuid();
var SHARED = Guid.NewGuid();
var RETIRED = Guid.NewGuid();
var MAIN3 = Guid.NewGuid();
var KID3 = Guid.NewGuid();
var RETMAIN = Guid.NewGuid();
var RETMAINKID = Guid.NewGuid();

Console.WriteLine();
Console.WriteLine("── Held plays: the PIN kinds ─────────────────────────────");
{
    string Parsed(string value) => Rule("ParsePinKind", new object[] { value })?.ToString() ?? "(none)";
    Ok("Household, Profile and TVOnly by name, ignoring case and spaces",
        Parsed("Household") == "Household" && Parsed("profile") == "Profile" && Parsed(" TVONLY ") == "TVOnly",
        Parsed("Household") + " " + Parsed("profile") + " " + Parsed(" TVONLY "));
    Ok("  never a number, a state, a near miss, or nothing", new[] { "0", "2", "Sent", "TV Only", "", null }.All(v => Parsed(v) == "(none)"),
        string.Join(",", new[] { "0", "2", "Sent", "TV Only", "", null }.Select(Parsed)));
}

Console.WriteLine();
Console.WriteLine("── Held plays: who is in a household ────────────────");
{
    ProfileMapping R(Guid profile, Guid master, string pin = null)
        => new ProfileMapping { ProfileUserId = profile, MasterUserId = master, ProfileName = "p", PinHash = pin };
    var rows = new List<ProfileMapping>
    {
        R(MAIN, MAIN, PinHasher.Hash("4321")), R(KIDS, MAIN), R(PINKID, MAIN, PinHasher.Hash("2580")), R(OTHER, OTHER), R(OTHERKID, OTHER),
        R(SHARED, MAIN), R(SHARED, OTHER), R(RETIRED, MAIN), R(KID3, MAIN3), R(RETMAIN, RETMAIN), R(RETMAINKID, RETMAIN),
    };
    var retired = new List<Guid> { RETIRED, RETMAIN };
    Guid? MainOf(Guid user) => (Guid?)Rule("MainOf", new object[] { rows, retired, user });
    bool Member(Guid user) => (bool)Rule("IsHouseholdMember", new object[] { rows, retired, user });
    bool OwnPin(Guid user) => (bool)Rule("HasOwnProfilePin", new object[] { rows, retired, user });
    Ok("a profile's main account is its one main", MainOf(KIDS) == MAIN && MainOf(PINKID) == MAIN && MainOf(OTHERKID) == OTHER && MainOf(KID3) == MAIN3);
    Ok("  a main account, an account with no row, a profile two mains claim, a retired profile, and the profile of a retired main have none",
        MainOf(MAIN) == null && MainOf(LONER) == null && MainOf(SHARED) == null && MainOf(RETIRED) == null && MainOf(RETMAINKID) == null);
    Ok("household members: a main account with its own row, one with only profiles, and profiles",
        Member(MAIN) && Member(MAIN3) && Member(KIDS) && Member(PINKID) && Member(OTHERKID));
    Ok("  not: an account with no row, a profile two mains claim, a retired profile, a retired main or its profile",
        !Member(LONER) && !Member(SHARED) && !Member(RETIRED) && !Member(RETMAIN) && !Member(RETMAINKID));
    Ok("a profile's own PIN: only a household profile with one", OwnPin(PINKID) && !OwnPin(KIDS) && !OwnPin(LONER) && !OwnPin(SHARED));
    Ok("  a main account's PIN is the household PIN, not a profile PIN", !OwnPin(MAIN));
}

Console.WriteLine();
Console.WriteLine("── Held plays in the store: one per TV, either kind ──────");
{
    var store = NewStore();
    var held = OpenHeld(store, "s-kids-tv", "tvOS_bedroom", KIDS, "Kids", "Household");
    Ok("a held play starts WaitingForPin, for 60 seconds", StateField(held) == "WaitingForPin" && Prop<DateTime>(held, "ExpiresAt") == clock.AddSeconds(60));
    Ok("  it's a held play, for the TV's own profile, with its kind", Prop<object>(held, "Kind").ToString() == "HeldPlay"
        && Prop<Guid>(held, "TvUserId") == KIDS && Prop<Guid>(held, "TargetProfileId") == KIDS && Prop<Guid>(held, "CreatedBy") == KIDS
        && Prop<string>(held, "TargetProfileName") == "Kids" && Prop<object>(held, "PinKind")?.ToString() == "Household"
        && Prop<string>(held, "DeviceId") == "tvOS_bedroom" && Prop<string>(held, "SessionId") == "s-kids-tv");
    Ok("  found by its id and by its device", IdOf(Find(store, IdOf(held))) == IdOf(held)
        && IdOf(Call(store, "FindByDevice", new object[] { "tvOS_bedroom" })) == IdOf(held));
    Ok("  a device with nothing finds nothing", Call(store, "FindByDevice", new object[] { "tvOS_den" }) == null);
    var sw = Open(store, "s-kids-tv", "tvOS_bedroom", KIDS);
    Ok("a switch request for that TV replaces the held play", Find(store, IdOf(held)) == null && Find(store, IdOf(sw)) != null && Count(store) == 1);
    Ok("  and a switch request is a Switch", Prop<object>(sw, "Kind").ToString() == "Switch" && Prop<object>(sw, "PinKind") == null);
    var held2 = OpenHeld(store, "s-kids-tv", "tvOS_bedroom", KIDS, "Kids", "Profile");
    Ok("a held play for that TV replaces the switch request", Find(store, IdOf(sw)) == null && Find(store, IdOf(held2)) != null && Count(store) == 1);
    Ok("  another TV's held play is its own", OpenHeld(store, "s-teen-tv", "tizen_teen", TEEN, "Teen", "TVOnly") is object t && Find(store, IdOf(held2)) != null && Count(store) == 2);
    Ok("WaitingForPin again: Done; the PIN can be taken", Outcome(store, "Report", IdOf(held2), "WaitingForPin") == "Done" && Outcome(store, "CanTakePin", IdOf(held2)) == "Done");
    Ok("approved, redeemed once, then Switched", Outcome(store, "Approve", IdOf(held2)) == "Done" && StateField(Find(store, IdOf(held2))) == "Approved"
        && Outcome(store, "Redeem", IdOf(held2)) == "Done" && Outcome(store, "Redeem", IdOf(held2)) == "WrongState"
        && Outcome(store, "Report", IdOf(held2), "Switched") == "Done" && StateField(Find(store, IdOf(held2))) == "Switched");
    var held3 = OpenHeld(store, "s-kids-tv", "tvOS_bedroom", KIDS, "Kids", "Household");
    clock = clock.AddSeconds(60);
    Ok("a minute on: the PIN is refused as run out", Outcome(store, "CanTakePin", IdOf(held3)) == "Expired" && Outcome(store, "Approve", IdOf(held3)) == "Expired");
    Ok("  but the TV's late Switched (PIN typed on the TV just in time) is still taken (SW6)", Outcome(store, "Report", IdOf(held3), "Switched") == "Done");
    clock = clock.AddSeconds(61);
    Ok("  and it's forgotten a minute after that", Find(store, IdOf(held3)) == null && Call(store, "FindByDevice", new object[] { "tvOS_bedroom" }) == null);
}

Console.WriteLine();
Console.WriteLine("── Held plays: who sees one, what H2 shows ───────────");
{
    ProfileMapping R(Guid profile, Guid master, string pin = null)
        => new ProfileMapping { ProfileUserId = profile, MasterUserId = master, ProfileName = "p", PinHash = pin };
    var rows = new List<ProfileMapping> { R(MAIN, MAIN), R(KIDS, MAIN), R(TEEN, MAIN), R(PINKID, MAIN, PinHasher.Hash("2580")), R(OTHER, OTHER), R(OTHERKID, OTHER) };
    var retired = new List<Guid>();
    var store = NewStore();
    var held = OpenHeld(store, "s-kids-tv", "tvOS_bedroom", KIDS, "Kids", "Household");
    bool Sees(object request, Guid caller) => (bool)Rule("CanSeeHeldPlay", new object[] { request, caller, rows, retired });
    Ok("the held play's profile and its main account see it", Sees(held, KIDS) && Sees(held, MAIN));
    Ok("  a sibling profile, another household's main or profile, and an account outside any household don't",
        !Sees(held, TEEN) && !Sees(held, OTHER) && !Sees(held, OTHERKID) && !Sees(held, LONER));
    var pinned = OpenHeld(store, "s-pin-tv", "tvOS_pin", PINKID, "Pin kid", "Profile");
    Ok("a profile with its own PIN: its main account sees its held play", Sees(pinned, MAIN) && Sees(pinned, PINKID) && !Sees(pinned, TEEN));
    var mains = OpenHeld(store, "s-main-tv", "tvOS_den", MAIN, "Bard", "Household");
    Ok("the main account's own held play: the main account, not its profiles", Sees(mains, MAIN) && !Sees(mains, KIDS));
    var sw = Open(store, "s-den", "tvOS_den", KIDS);
    Ok("a switch request is never a held play to see", !Sees(sw, MAIN) && !Sees(sw, KIDS));
    rows.RemoveAll(r => r.ProfileUserId == KIDS);
    rows.Add(R(KIDS, OTHER));
    Ok("a profile moved to another household: its old main account no longer sees it", !Sees(held, MAIN) && Sees(held, OTHER) && Sees(held, KIDS));
    retired.Add(KIDS);
    Ok("  a retired profile: no main account sees it", !Sees(held, OTHER) && !Sees(held, MAIN));

    bool Waiting(object request) => (bool)Rule("IsWaitingHeldPlay", new object[] { request, clock });
    Ok("H2 shows a held play WaitingForPin", Waiting(Find(store, IdOf(held))));
    Call(store, "Approve", new object[] { IdOf(held) });
    Ok("  or Approved", Waiting(Find(store, IdOf(held))));
    Call(store, "Report", new object[] { IdOf(held), StateOf("Declined") });
    Ok("  not Declined", !Waiting(Find(store, IdOf(held))));
    Call(store, "Report", new object[] { IdOf(pinned), StateOf("Switched") });
    Ok("  not Switched", !Waiting(Find(store, IdOf(pinned))));
    Ok("  not a switch request", !Waiting(Find(store, IdOf(sw))));
    var late = OpenHeld(store, "s-kids-tv", "tvOS_bedroom", KIDS, "Kids", "TVOnly");
    clock = clock.AddSeconds(60);
    Ok("  not once it has run out", !Waiting(Find(store, IdOf(late))));

    var fresh = OpenHeld(store, "s-kids-tv", "tvOS_bedroom", KIDS, "Kids", "TVOnly");
    var view = (HouseholdHeldPlayView)Rule("HeldPlayView", new object[] { fresh, clock, null });
    Ok("the view: request id, state, profile by id and name, PIN kind, expiry", view.RequestId == IdOf(fresh).ToString("N") && view.State == "WaitingForPin"
        && view.ProfileId == KIDS.ToString("N") && view.ProfileName == "Kids" && view.PinKind == "TVOnly" && view.ExpiresAt == clock.AddSeconds(60));
    var json = JsonSerializer.Serialize(view, JsonDefaults.PascalCaseOptions);
    using var doc = JsonDocument.Parse(json);
    var keys = doc.RootElement.EnumerateObject().Select(p => p.Name).OrderBy(k => k, StringComparer.Ordinal).ToList();
    Ok("  as exactly ExpiresAt, PinKind, ProfileId, ProfileName, RequestId, State", keys.SequenceEqual(new[] { "ExpiresAt", "PinKind", "ProfileId", "ProfileName", "RequestId", "State" }), json);
    clock = clock.AddSeconds(60);
    Ok("  Expired once it has run out", ((HouseholdHeldPlayView)Rule("HeldPlayView", new object[] { fresh, clock, null })).State == "Expired");
}

// ── The held-play routes, with the modelled Jellyfin above ───────────────────────────────

config.Mappings.First(m => m.ProfileUserId == KIDS).ProfileName = "Kids";
const string ProfilePin = "2580";
var pinRow = new ProfileMapping { ProfileUserId = PINKID, MasterUserId = MAIN, ProfileName = "Pin kid", PinHash = PinHasher.Hash(ProfilePin) };
config.Mappings.Add(pinRow);
world.AddUser(PINKID, "Bard_pin");
world.AddUser(LONER, "Loner");
Session("s-pin-tv", PINKID, "tvOS_pin");
Session("s-loner-tv", LONER, "tvOS_loner");
Session("s-kids-phone", KIDS, "iOS_kids");
const string PinTv = "tvOS_pin";
var noHeldPlay = Message("NoHeldPlayMessage");

void ResetHeld()
{
    ResetLimits();
    foreach (var name in new[] { "RemoteReads", "RemoteCommands", "Pin", "AccountPin", "AccountPinDaily" })
    {
        var instance = limiterType.GetField(name, Any).GetValue(null);
        foreach (var account in new[] { PINKID, LONER })
        {
            limiterType.GetMethod("Reset").Invoke(instance, new object[] { account.ToString("N") });
            limiterType.GetMethod("Reset").Invoke(instance, new object[] { Ip + "_" + account });
        }
    }
}
bool ProfileAddressLimited() => (bool)limiterType.GetMethod("IsRateLimited").Invoke(limiterType.GetField("Pin", Any).GetValue(null), new object[] { Ip + "_" + PINKID });
TimeSpan ProfileBudgetWait() => (TimeSpan)budgetType.GetMethod("RetryAfter", Any).Invoke(null, new object[] { PINKID });

Result Hold(Guid? caller, string kind, string device) => Run(caller, c => c.OpenHeldPlay(new RemoteHeldPlayRequest { PinKind = kind }), device);
Guid Held(Guid caller, string kind, string device)
{
    var r = Hold(caller, kind, device);
    return r.Status == 201 && r.Value is HouseholdSwitchCreated created ? Guid.Parse(created.RequestId) : Guid.Empty;
}
Result Peek(Guid? caller, string session, string device = "iOS_phone") => Run(caller, c => c.GetHeldPlay(session), device);
HouseholdHeldPlayView HeldView(Result r) => r.Value as HouseholdHeldPlayView;
string HeldStateNow(Guid rid)
{
    var r = Read(MAIN, rid, "iOS_phone");
    return r.Status == 200 && r.Value is HouseholdHeldPlayView view ? view.State : "(" + r.Status + ")";
}

Console.WriteLine();
Console.WriteLine("── H1: POST remote/held-play ───────────────────────────────────");
ResetHeld();
{
    Ok("without a sign-in: 401", Hold(null, "Household", Tv).Status == 401);
    var before = world.Sent.Count;
    var r = Hold(KIDS, "Household", Tv);
    var created = r.Value as HouseholdSwitchCreated;
    Ok("the Kids TV opens a held play for the household PIN: 201", r.Status == 201 && created != null, r.Status + " " + r.Text);
    Ok("  with a request id of 32 lower-case hex digits, for 60 seconds", created != null && Regex.IsMatch(created.RequestId, "^[0-9a-f]{32}$")
        && created.ExpiresAt == routeClock.AddSeconds(60));
    Ok("  and nothing is sent to any TV", world.Sent.Count == before);
    var rid = created != null ? Guid.Parse(created.RequestId) : Guid.Empty;
    var seen = HeldView(Read(MAIN, rid, "iOS_phone"));
    Ok("  it's WaitingForPin, for Kids (its Homestead name), Household (as the main account reads it)", seen != null && seen.State == "WaitingForPin" && seen.ProfileId == KIDS.ToString("N")
        && seen.ProfileName == "Kids" && seen.PinKind == "Household", seen == null ? "(no view)" : seen.State + " " + seen.ProfileName + " " + seen.PinKind);

    var noBody = Run(KIDS, c => c.OpenHeldPlay(null), Tv);
    Ok("no body: 400", noBody.Status == 400 && noBody.Text == Message("NoHeldPlayBodyMessage"), noBody.Status + " " + noBody.Text);
    var badKinds = new[] { "Sent", "1", "", "TV Only", "zzqq" }.Select(k => Hold(KIDS, k, Tv)).ToList();
    Ok("an unknown kind, a number, nothing: 400, without echoing it", badKinds.All(x => x.Status == 400 && x.Text == Message("UnknownPinKindMessage")),
        string.Join(" ", badKinds.Select(x => x.Status + ":" + x.Text)));
    var kidsProfile = Hold(KIDS, "Profile", Tv);
    Ok("Profile for a profile without its own PIN: 400", kidsProfile.Status == 400 && kidsProfile.Text == Message("NoOwnPinMessage"), kidsProfile.Status + " " + kidsProfile.Text);
    Ok("  Profile for the main account (its PIN is the household PIN): 400", Hold(MAIN, "Profile", "tvOS_den").Status == 400);
    Ok("  Profile for a profile with its own PIN: 201", Hold(PINKID, "Profile", PinTv).Status == 201);
    var loner = Hold(LONER, "Household", "tvOS_loner");
    Ok("Household for an account outside any household: 400", loner.Status == 400 && loner.Text == Message("NotInHouseholdMessage"), loner.Status + " " + loner.Text);
    Ok("  Household for the main account itself: 201", Hold(MAIN, "Household", "tvOS_den").Status == 201);
    Ok("TVOnly for anyone signed in, even outside a household: 201", Hold(LONER, "TVOnly", "tvOS_loner").Status == 201 && Hold(TEEN, "tvonly", "tizen_teen").Status == 201);
    var nowhere = Hold(KIDS, "Household", "tvOS_nowhere");
    Ok("no live session of the caller on the header's device: 404", nowhere.Status == 404 && nowhere.Text == noSuchTv, nowhere.Status + " " + nowhere.Text);
    Ok("  another profile's TV: 404", Hold(KIDS, "Household", "tizen_teen").Status == 404);
    Ok("  no device id and no token device: 404", Hold(KIDS, "Household", null).Status == 404);
    var spoofed = Run(KIDS, c => c.OpenHeldPlay(new RemoteHeldPlayRequest { PinKind = "Household" }), Tv, tokenDevice: "iOS_kids");
    Ok("Kids' iPad naming the Kids TV's device id in its header: 404, its token belongs to another device",
        spoofed.Status == 404 && spoofed.Text == noSuchTv, spoofed.Status + " " + spoofed.Text);
    var noHeader = Run(KIDS, c => c.OpenHeldPlay(new RemoteHeldPlayRequest { PinKind = "Household" }), null, tokenDevice: Tv);
    Ok("  no DeviceId in the header: the token's device is used, 201", noHeader.Status == 201, noHeader.Status + " " + noHeader.Text);
    Ok("  and no device record for the token: 404", Run(KIDS, c => c.OpenHeldPlay(new RemoteHeldPlayRequest { PinKind = "Household" }), Tv, tokenDevice: "none").Status == 404);
}
ResetHeld();
{
    var held = Held(KIDS, "Household", Tv);
    var sw = Asked();
    Ok("a switch request for the TV replaces its held play: the held play answers 404", held != Guid.Empty && sw != Guid.Empty
        && Read(KIDS, held, Tv).Status == 404 && Read(MAIN, sw, "iOS_phone").Status == 200);
    var held2 = Held(KIDS, "TVOnly", Tv);
    Ok("  and a held play replaces the switch request", Read(MAIN, sw, "iOS_phone").Status == 404 && Read(MAIN, held2, "iOS_phone").Status == 200);
    var held3 = Held(KIDS, "Household", Tv);
    Ok("  and an older held play", Read(MAIN, held2, "iOS_phone").Status == 404 && Read(MAIN, held3, "iOS_phone").Status == 200);
}
ResetHeld();
{
    var spent = Enumerable.Range(0, 60).Select(_ => Hold(KIDS, "Household", Tv).Status).ToList();
    var over = Hold(KIDS, "Household", Tv);
    Ok("H1 counts with the remote commands: 60 a minute, then 429 with Retry-After", spent.All(s => s == 201) && over.Status == 429 && !string.IsNullOrEmpty(over.RetryAfter),
        string.Join(",", spent.Distinct()) + " then " + over.Status);
}

Console.WriteLine();
Console.WriteLine("── H2: GET remote/sessions/{sessionId}/held-play ───────────────");
ResetHeld();
// A store of its own, so the held plays opened above (on the Teen TV and others) don't show here.
sharedStore.SetValue(null, Activator.CreateInstance(storeType, Ctor, null, new object[] { (Func<DateTime>)(() => routeClock) }, null));
{
    Ok("without a sign-in: 401", Peek(null, "s-kids-tv").Status == 401);
    var rid = Held(KIDS, "Household", Tv);
    var main = Peek(MAIN, "s-kids-tv");
    var view = HeldView(main);
    Ok("the main account finds its Kids TV's held play: 200", main.Status == 200 && view != null, main.Status + " " + main.Text);
    Ok("  with the request id, WaitingForPin, Kids by id and name, Household, the expiry", view != null && view.RequestId == rid.ToString("N")
        && view.State == "WaitingForPin" && view.ProfileId == KIDS.ToString("N") && view.ProfileName == "Kids" && view.PinKind == "Household"
        && view.ExpiresAt == routeClock.AddSeconds(60));
    var kidsView = HeldView(Peek(KIDS, "s-kids-tv", "iOS_kids"));
    Ok("Kids' own phone finds it too, as TVOnly: the household PIN is the main account's to type", kidsView != null && kidsView.PinKind == "TVOnly"
        && kidsView.RequestId == rid.ToString("N"), kidsView?.PinKind);
    Ok("  H3 says the same to Kids' phone, and Household to the main account", HeldView(Read(KIDS, rid, "iOS_kids"))?.PinKind == "TVOnly"
        && HeldView(Read(MAIN, rid, "iOS_phone"))?.PinKind == "Household");
    var unknown = Peek(MAIN, "no-such-session");
    var strangers = new[] { Peek(TEEN, "s-kids-tv", "tizen_teen"), Peek(OTHER, "s-kids-tv"), Peek(OTHERKID, "s-kids-tv"), Peek(LONER, "s-kids-tv"), unknown };
    Ok("a sibling profile, another household, an outsider, an unknown session: 404 each, the same answer",
        strangers.All(x => x.Status == 404 && x.Text == noHeldPlay), string.Join(" ", strangers.Select(x => x.Status + ":" + x.Text)));
    Ok("another of Kids' TVs (another device): 404", Peek(MAIN, "s-kids-den").Status == 404);
    Ok("a TV with no held play: 404", Peek(MAIN, "s-teen-tv").Status == 404);
    Pin(MAIN, rid, HouseholdPin);
    Ok("an Approved held play still shows", HeldView(Peek(MAIN, "s-kids-tv"))?.State == "Approved");
    Report(KIDS, rid, Tv, "Switched");
    Ok("a Switched one doesn't (404), though H3 still reads it", Peek(MAIN, "s-kids-tv").Status == 404 && HeldStateNow(rid) == "Switched");
}
ResetHeld();
{
    var rid = Held(KIDS, "Household", Tv);
    Report(KIDS, rid, Tv, "Declined");
    Ok("a Declined one: 404, H3 reads Declined", Peek(MAIN, "s-kids-tv").Status == 404 && HeldStateNow(rid) == "Declined");
    var rid2 = Held(KIDS, "Household", Tv);
    routeClock = routeClock.AddSeconds(60);
    Ok("one that has run out: 404, H3 reads Expired", Peek(MAIN, "s-kids-tv").Status == 404 && HeldStateNow(rid2) == "Expired");
    Asked();
    Ok("a switch request on the TV: 404", Peek(MAIN, "s-kids-tv").Status == 404);
    Held(KIDS, "Household", Tv);
    var tvSession = world.Sessions.First(x => x.Id == "s-kids-tv");
    tvSession.UserId = TEEN;
    var moved = Peek(MAIN, "s-kids-tv");
    tvSession.UserId = KIDS;
    Ok("the TV now on another profile: Kids' held play doesn't show for it", moved.Status == 404);
    var pinned = Held(PINKID, "Profile", PinTv);
    var pv = HeldView(Peek(MAIN, "s-pin-tv"));
    Ok("a profile with its own PIN: its main account finds the held play", pv != null && pv.RequestId == pinned.ToString("N") && pv.PinKind == "Profile");
}
ResetHeld();
{
    Held(KIDS, "Household", Tv);
    var reads = Enumerable.Range(0, 240).Select(_ => Peek(MAIN, "s-kids-tv").Status).ToList();
    var over = Peek(MAIN, "s-kids-tv");
    Ok("H2 counts with the remote reads: 240 a minute, then 429", reads.All(s => s == 200) && over.Status == 429, string.Join(",", reads.Distinct()) + " then " + over.Status);
}

Console.WriteLine();
Console.WriteLine("── H3: GET remote/switch/{requestId} for a held play ───────────");
ResetHeld();
{
    var rid = Held(KIDS, "TVOnly", Tv);
    var answers = new[] { Read(MAIN, rid, "iOS_phone"), Read(KIDS, rid, "iOS_kids"), Read(KIDS, rid, Tv) };
    Ok("the main account, Kids' phone and the TV read it, in H2's shape", answers.All(x => x.Status == 200 && HeldView(x)?.RequestId == rid.ToString("N")
        && HeldView(x).PinKind == "TVOnly"), string.Join(" ", answers.Select(x => x.Status)));
    var others = new[] { Read(TEEN, rid, "tizen_teen"), Read(OTHER, rid, "iOS_phone"), Read(LONER, rid, "tvOS_loner") };
    Ok("a sibling, another household, an outsider: 404, as an unknown id", others.All(x => x.Status == 404 && x.Text == notFound), string.Join(" ", others.Select(x => x.Status)));
    var sw = Asked();
    Ok("a switch request still answers in the TV switch's shape", Read(MAIN, sw, "iOS_phone").Value is HouseholdSwitchView);
}

Console.WriteLine();
Console.WriteLine("── H4: POST remote/switch/{requestId}/pin for a held play ──────");
ResetHeld();
{
    log.Entries.Clear();
    var rid = Held(KIDS, "TVOnly", Tv);
    var tvOnly = Pin(MAIN, rid, HouseholdPin);
    Ok("TVOnly: 409, the PIN is typed on the TV", tvOnly.Status == 409 && tvOnly.Text == Message("TvOnlyPinMessage"), tvOnly.Status + " " + tvOnly.Text);
    Ok("  and it was no guess", BudgetWait() == TimeSpan.Zero && !AddressLimited());
    Ok("  the request still waits", HeldStateNow(rid) == "WaitingForPin");
}
ResetHeld();
{
    var rid = Held(KIDS, "Household", Tv);
    Ok("a sibling, another household, an outsider can't type it: 404 each",
        new[] { Pin(TEEN, rid, HouseholdPin), Pin(OTHER, rid, HouseholdPin), Pin(LONER, rid, HouseholdPin) }.All(x => x.Status == 404 && x.Text == notFound));
    Ok("  and none used the allowance", BudgetWait() == TimeSpan.Zero && !AddressLimited());
    var blank = Pin(MAIN, rid, "");
    Ok("an empty PIN: 400 Invalid PIN., no guess", blank.Status == 400 && blank.Text == "Invalid PIN." && BudgetWait() == TimeSpan.Zero && !AddressLimited());
    var before = world.Sent.Count;
    var wrong = Pin(MAIN, rid, "1234");
    Ok("Household, a wrong PIN: 400 Invalid PIN., still waiting, nothing sent", wrong.Status == 400 && wrong.Text == "Invalid PIN."
        && HeldStateNow(rid) == "WaitingForPin" && world.Sent.Count == before, wrong.Status + " " + wrong.Text);
    var right = Pin(MAIN, rid, HouseholdPin);
    Ok("Household, the main account's PIN: 204, Approved", right.Status == 204 && HeldStateNow(rid) == "Approved", right.Status + " " + right.Text);
    var sent = Strings(before);
    Ok("  the TV gets one SendString starkfin:switch-approved:v1:<RequestId>", sent.Count == 1
        && sent[0].Arguments["String"] == "starkfin:switch-approved:v1:" + rid.ToString("N") && world.Sent.Last().To == "s-kids-tv",
        string.Join(",", sent.Select(g => g.Arguments["String"])));
    Ok("  both of the main account's PIN counts start again", BudgetWait() == TimeSpan.Zero && !AddressLimited());
    Ok("  a PIN again: 409", Pin(MAIN, rid, HouseholdPin).Status == 409);
}
ResetHeld();
{
    var rid = Held(KIDS, "Household", Tv);
    var fromKids = Pin(KIDS, rid, HouseholdPin);
    Ok("Household, typed on Kids' own phone: 409 typed on the TV, no guess, still waiting", fromKids.Status == 409
        && fromKids.Text == Message("TvOnlyPinMessage") && BudgetWait() == TimeSpan.Zero && !AddressLimited() && HeldStateNow(rid) == "WaitingForPin",
        fromKids.Status + " " + fromKids.Text);
    Ok("  the main account types it: 204", Pin(MAIN, rid, HouseholdPin).Status == 204 && HeldStateNow(rid) == "Approved");
    var own = Held(MAIN, "Household", "tvOS_den");
    var before = world.Sent.Count;
    Ok("Household on the main account's own TV: 204, the approval goes there", Pin(MAIN, own, HouseholdPin).Status == 204 && world.Sent.Last().To == "s-main-tv"
        && Strings(before).Count == 1);
}
ResetHeld();
{
    var rid = Held(KIDS, "Household", Tv);
    var wrongs = Enumerable.Range(0, 5).Select(_ => Pin(MAIN, rid, "1234").Status).ToList();
    var sixth = Pin(MAIN, rid, HouseholdPin);
    Ok("Household: five wrong PINs, then 429 with Retry-After, even for the right one", wrongs.All(s => s == 400) && sixth.Status == 429 && !string.IsNullOrEmpty(sixth.RetryAfter),
        string.Join(" ", wrongs) + " then " + sixth.Status);
    Ok("  counted where verify-pin counts the main account's PIN", AddressLimited() && BudgetWait() > TimeSpan.Zero);
}
ResetHeld();
{
    var rid = Held(KIDS, "Household", Tv);
    var saved = mainRow.PinHash;
    mainRow.PinHash = string.Empty;
    var none = Pin(MAIN, rid, "0000");
    mainRow.PinHash = saved;
    Ok("Household with no household PIN: 409, nothing approved, no guess", none.Status == 409 && none.Text == Message("NoHouseholdPinMessage")
        && HeldStateNow(rid) == "WaitingForPin" && BudgetWait() == TimeSpan.Zero, none.Status + " " + none.Text);
}
ResetHeld();
{
    var rid = Held(PINKID, "Profile", PinTv);
    var household = Pin(MAIN, rid, HouseholdPin);
    Ok("Profile: the household PIN isn't the profile's: 400", household.Status == 400 && household.Text == "Invalid PIN.", household.Status + " " + household.Text);
    Ok("  counted on the profile, not the main account", ProfileBudgetWait() == TimeSpan.Zero && BudgetWait() == TimeSpan.Zero && !AddressLimited());
    var before = world.Sent.Count;
    var right = Pin(MAIN, rid, ProfilePin);
    Ok("Profile: the profile's own PIN: 204, Approved, the approval to its TV", right.Status == 204 && HeldStateNow(rid) == "Approved"
        && Strings(before).Count == 1 && world.Sent.Last().To == "s-pin-tv", right.Status + " " + right.Text);
}
ResetHeld();
{
    var rid = Held(PINKID, "Profile", PinTv);
    var wrongs = Enumerable.Range(0, 5).Select(_ => Pin(MAIN, rid, "1111").Status).ToList();
    var sixth = Pin(MAIN, rid, ProfilePin);
    Ok("Profile: five wrong PINs, then 429", wrongs.All(s => s == 400) && sixth.Status == 429, string.Join(" ", wrongs) + " then " + sixth.Status);
    Ok("  counted where verify-pin counts that profile's PIN (address and the profile's allowance)", ProfileAddressLimited() && ProfileBudgetWait() > TimeSpan.Zero);
    Ok("  and not on the main account", !AddressLimited() && BudgetWait() == TimeSpan.Zero);
}
ResetHeld();
{
    var rid = Held(PINKID, "Profile", PinTv);
    var saved = pinRow.PinHash;
    pinRow.PinHash = string.Empty;
    var none = Pin(MAIN, rid, ProfilePin);
    pinRow.PinHash = saved;
    Ok("Profile, its PIN removed since: 409, no guess", none.Status == 409 && none.Text == Message("NoProfilePinMessage") && ProfileBudgetWait() == TimeSpan.Zero,
        none.Status + " " + none.Text);
    var late = Held(KIDS, "Household", Tv);
    routeClock = routeClock.AddSeconds(60);
    var expiredPin = Pin(MAIN, late, HouseholdPin);
    Ok("a minute on: 409 run out, no guess", expiredPin.Status == 409 && expiredPin.Text == expired && BudgetWait() == TimeSpan.Zero && !AddressLimited());
    var declined = Held(KIDS, "Household", Tv);
    Report(KIDS, declined, Tv, "Declined");
    Ok("cancelled on the TV: 409", Pin(MAIN, declined, HouseholdPin).Status == 409);
    Ok("the PINs are never logged", log.Entries.All(e => !NoGuids(e.Text).Contains(HouseholdPin) && !NoGuids(e.Text).Contains(ProfilePin)),
        string.Join(" | ", log.Entries.Select(e => e.Text)));
}

Console.WriteLine();
Console.WriteLine("── /pin answers 404 for an id the caller can't use ────────");
ResetHeld();
{
    var unknown = Pin(KIDS, Guid.NewGuid(), HouseholdPin);
    var malformed = Run(KIDS, c => c.SubmitSwitchPin("not-an-id", new RemoteSwitchPinRequest { Pin = HouseholdPin }));
    Ok("a profile with an unknown or malformed id: 404, not main-account-required", unknown.Status == 404 && unknown.Text == notFound
        && malformed.Status == 404 && malformed.Text == notFound && unknown.Refusal == null, unknown.Status + " " + malformed.Status + " " + unknown.Refusal);
    Ok("  the main account with an unknown id: the same 404", Pin(MAIN, Guid.NewGuid(), HouseholdPin) is var m && m.Status == 404 && m.Text == notFound);
    var gone = Held(KIDS, "Household", Tv);
    routeClock = routeClock.AddSeconds(121);
    var late = Pin(KIDS, gone, HouseholdPin);
    Ok("Kids' phone, a held play already forgotten: 404, not main-account-required", late.Status == 404 && late.Refusal == null, late.Status + " " + late.Refusal);
    Ok("  and no guess was counted", BudgetWait() == TimeSpan.Zero && !AddressLimited());
}

Console.WriteLine();
Console.WriteLine("── One allowance across doors: verify-pin, then H4 ────────");
ResetHeld();
{
    Result Verify(Guid profile, string pin)
    {
        var pc = new ProfilesController(users, sessions, devices, library, network, NullLogger<ProfilesController>.Instance);
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("Jellyfin-UserId", MAIN.ToString()) }, "test")),
        };
        http.Connection.RemoteIpAddress = IPAddress.Parse(Ip);
        http.Request.Headers["Authorization"] = Auth("iOS_phone");
        pc.ControllerContext = new ControllerContext { HttpContext = http };
        var result = pc.VerifyPin(new SwitchProfileRequest { ProfileId = profile, Pin = pin });
        return result switch
        {
            ObjectResult o => new Result(o.StatusCode ?? 200, o.Value as string, null, o.Value, null),
            StatusCodeResult sc => new Result(sc.StatusCode, null, null, null, null),
            _ => new Result(-1, result?.GetType().Name, null, null, null),
        };
    }

    var atVerify = Enumerable.Range(0, 3).Select(_ => Verify(MAIN, "1234").Status).ToList();
    var rid = Held(KIDS, "Household", Tv);
    var atH4 = Enumerable.Range(0, 2).Select(_ => Pin(MAIN, rid, "1234").Status).ToList();
    var sixth = Pin(MAIN, rid, HouseholdPin);
    Ok("three wrong household PINs at verify-pin, two at H4: 400 each", atVerify.All(x => x == 400) && atH4.All(x => x == 400),
        string.Join(" ", atVerify) + " | " + string.Join(" ", atH4));
    Ok("  the sixth guess, at H4 and even the right PIN: 429 (one allowance)", sixth.Status == 429, sixth.Status + " " + sixth.Text);
    ResetHeld();
    var pinRid = Held(PINKID, "Profile", PinTv);
    var profileAtVerify = Enumerable.Range(0, 4).Select(_ => Verify(PINKID, "1111").Status).ToList();
    var profileAtH4 = Pin(MAIN, pinRid, "1111");
    var profileSixth = Pin(MAIN, pinRid, ProfilePin);
    Ok("a profile's own PIN: four wrong at verify-pin, one at H4, then 429", profileAtVerify.All(x => x == 400) && profileAtH4.Status == 400 && profileSixth.Status == 429,
        string.Join(" ", profileAtVerify) + " | " + profileAtH4.Status + " " + profileSixth.Status);
}

Console.WriteLine();
Console.WriteLine("── H5: the TV redeems and reports a held play ──────────────────");
ResetHeld();
{
    var rid = Held(KIDS, "Household", Tv);
    Ok("before the approval: 409", Redeem(KIDS, rid, Tv).Status == 409);
    Pin(MAIN, rid, HouseholdPin);
    Ok("another device, the main account, another profile on the TV: 404 each",
        new[] { Redeem(KIDS, rid, "tvOS_den"), Redeem(MAIN, rid, Tv), Redeem(TEEN, rid, Tv), Redeem(KIDS, rid, "iOS_kids") }.All(x => x.Status == 404));
    Ok("the TV: 204, once (then 409)", Redeem(KIDS, rid, Tv).Status == 204 && Redeem(KIDS, rid, Tv).Status == 409);
    Ok("  Switched from another device: 404", Report(KIDS, rid, "iOS_kids", "Switched").Status == 404);
    Ok("  Switched from the TV: 204, H3 reads Switched", Report(KIDS, rid, Tv, "Switched").Status == 204 && HeldStateNow(rid) == "Switched");
    Ok("  then nothing changes it: Declined 409", Report(KIDS, rid, Tv, "Declined").Status == 409);
}
ResetHeld();
{
    var rid = Held(KIDS, "Household", Tv);
    Ok("the PIN typed on the TV first: Switched without an approval, 204", Report(KIDS, rid, Tv, "Switched").Status == 204);
    Ok("  and a PIN on the phone after it: 409", Pin(MAIN, rid, HouseholdPin).Status == 409);
    var late = Held(KIDS, "Household", Tv);
    routeClock = routeClock.AddSeconds(60);
    Ok("Switched just after the minute (SW6): 204", Report(KIDS, late, Tv, "Switched").Status == 204);
    var gone = Held(KIDS, "Household", Tv);
    Pin(MAIN, gone, HouseholdPin);
    routeClock = routeClock.AddSeconds(60);
    Ok("an approval not used within the minute: 409", Redeem(KIDS, gone, Tv).Status == 409);
}

Console.WriteLine();
Console.WriteLine("── Held plays: the log ───────────────────────────────────");
ResetHeld();
{
    log.Entries.Clear();
    var rid = Held(KIDS, "Household", Tv);
    Pin(MAIN, rid, HouseholdPin);
    Redeem(KIDS, rid, Tv);
    Report(KIDS, rid, Tv, "Switched");
    var info = log.Entries.Where(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Information).Select(e => e.Text).ToList();
    Ok("a held play is logged with the TV's profile, session and the request id", info.Any(t => t.Contains(KIDS.ToString()) && t.Contains("s-kids-tv")
        && t.Contains(rid.ToString())), string.Join(" | ", info));
    Ok("  and its approval", info.Any(t => t.Contains(MAIN.ToString()) && t.Contains(rid.ToString()) && t.Contains("held play")), string.Join(" | ", info));
    Ok("no line carries a PIN, a name or an exception", log.Entries.All(e => e.Error == null && !NoGuids(e.Text).Contains(HouseholdPin)
        && !e.Text.Contains("Kids") && !e.Text.Contains("Bard")), string.Join(" | ", log.Entries.Select(e => e.Text)));
    Held(KIDS, "Household", Tv);
    log.Entries.Clear();
    var rid2 = Held(KIDS, "Household", Tv);
    Peek(OTHER, "s-kids-tv");
    Read(OTHER, rid2, "iOS_phone");
    Ok("a stranger's call on a real held play is a warning, by ids", log.Entries.Any(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning
        && e.Text.Contains(OTHER.ToString()) && e.Text.Contains(rid2.ToString())), string.Join(" | ", log.Entries.Select(e => e.Text)));
}

Console.WriteLine();
Console.WriteLine("  " + pass + " passed, " + fails.Count + " failed");
return fails.Count == 0 ? 0 : 1;

/// <summary>What a route answered.</summary>
public record Result(int Status, string Text, string Refusal, object Value, string RetryAfter);

/// <summary>A modelled Jellyfin: users, sessions, what each user can see, and what was sent to TVs.</summary>
public class World
{
    public Dictionary<Guid, User> Users = new();
    public List<SessionInfo> Sessions = new();
    public HashSet<(Guid Item, Guid User)> Visible = new();
    public List<(string Kind, string From, string To, object Command)> Sent = new();
    /// <summary>Thrown by the next send that gets past Jellyfin's own checks, then cleared.</summary>
    public Exception FailNextSend;

    public void AddUser(Guid id, string name)
    {
        var u = (User)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(User));
        typeof(User).GetProperty("Username").SetValue(u, name);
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
                return args[0] is Guid id && W.Users.TryGetValue(id, out var user) ? user : null;
            case "get_Sessions":
                return W.Sessions.ToList();
            case "SendPlayCommand":
            case "SendPlaystateCommand":
            case "SendGeneralCommand":
            {
                // Jellyfin 12.4's SessionManager, in its order, as tests/cs/householdremote models it:
                // SendPlayCommand's failures come back as a faulted task, the others' are thrown.
                var from = (string)args[0];
                var to = (string)args[1];
                Exception failure = null;
                var target = W.Sessions.FirstOrDefault(s => s.Id == to);
                if (target == null)
                {
                    failure = new MediaBrowser.Common.Extensions.ResourceNotFoundException("Session " + to + " not found.");
                }
                else if (!string.IsNullOrEmpty(from))
                {
                    // AssertCanControl, for a controlling user without "Allow remote control of other users".
                    var controlling = W.Sessions.FirstOrDefault(s => s.Id == from);
                    if (controlling == null)
                    {
                        failure = new MediaBrowser.Common.Extensions.ResourceNotFoundException("Session " + from + " not found.");
                    }
                    else if (controlling.UserId != Guid.Empty && target.UserId != Guid.Empty && !target.ContainsUser(controlling.UserId))
                    {
                        failure = new System.Security.SecurityException("The current user does not have permission to remote control other users.");
                    }
                }
                if (failure == null && W.FailNextSend != null)
                {
                    failure = W.FailNextSend;
                    W.FailNextSend = null;
                }
                if (failure != null)
                {
                    if (m.Name == "SendPlayCommand") return Task.FromException(failure);
                    throw failure;
                }
                W.Sent.Add((m.Name, from, to, args[2]));
                return Task.CompletedTask;
            }
            case "GetDevices" when args.Length == 1 && args[0] is Jellyfin.Data.Queries.DeviceQuery query:
            {
                // The modelled token is "<user>|<device>" (Run); "none" has no device record.
                var parts = (query.AccessToken ?? "").Split('|');
                var items = new List<Jellyfin.Database.Implementations.Entities.Security.Device>();
                if (parts.Length == 2 && parts[1] != "none" && Guid.TryParse(parts[0], out var owner))
                {
                    items.Add(new Jellyfin.Database.Implementations.Entities.Security.Device(owner, "Starkfin", "1.0", parts[1], parts[1]));
                }
                return new MediaBrowser.Model.Querying.QueryResult<Jellyfin.Database.Implementations.Entities.Security.Device>(items);
            }
            case "GetItemById" when m.IsGenericMethod && args.Length == 2 && args[1] is User viewer:
            {
                var itemId = (Guid)args[0];
                return W.Visible.Contains((itemId, viewer.Id)) ? new Movie { Id = itemId } : null;
            }
            case "get_SupportsMediaControl":
            case "get_IsSessionActive":
                return true;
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

/// <summary>Every log line the controller writes, formatted, with the exception it carried.</summary>
public class ListLogger<T> : Microsoft.Extensions.Logging.ILogger<T>
{
    public List<(Microsoft.Extensions.Logging.LogLevel Level, string Text, Exception Error)> Entries = new();
    public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel level) => true;
    public void Log<TState>(Microsoft.Extensions.Logging.LogLevel level, Microsoft.Extensions.Logging.EventId id, TState state, Exception error, Func<TState, Exception, string> formatter)
        => Entries.Add((level, formatter(state, error), error));
}

