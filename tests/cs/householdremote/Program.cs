using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Extensions.Json;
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
// Homestead: the household remote (Starkfin for iOS part 4, step B).
//
// Owner decision C2 (20 Nov): a phone controls the TVs of its own household through
// Homestead, never through Jellyfin's "remote control of other users", which reaches every
// user's devices. Only a household's main account may; another household's
// session answers as one that doesn't exist; every request reads the live sessions
// and configuration; only what a remote needs is relayed.
//
// First the pure rules (HouseholdRemote), then the real routes with a modelled Jellyfin.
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
var asm = typeof(RemotePlayRequest).Assembly;
var rules = asm.GetType("Jellyfin.Plugin.Homestead.Auth.HouseholdRemote", true);
object Rule(string name, object[] args) => rules.GetMethod(name, Any).Invoke(null, args);
T Get<T>(object record, string property) => (T)record.GetType().GetProperty(property).GetValue(record);
string Error(object check) => Get<string>(check, "Error");

var MAIN = Guid.NewGuid();
var KIDS = Guid.NewGuid();
var TEEN = Guid.NewGuid();
var OTHER = Guid.NewGuid();
var OTHERKID = Guid.NewGuid();
var LONER = Guid.NewGuid();
var GONE = Guid.NewGuid();

ProfileMapping Row(Guid profile, Guid master) => new ProfileMapping { ProfileUserId = profile, MasterUserId = master, ProfileName = "p" };
List<ProfileMapping> Household() => new()
{
    Row(MAIN, MAIN), Row(KIDS, MAIN), Row(TEEN, MAIN),
    Row(OTHER, OTHER), Row(OTHERKID, OTHER),
};
HashSet<Guid> Members(List<ProfileMapping> rows, Guid caller, params Guid[] retired)
    => (HashSet<Guid>)Rule("Members", new object[] { rows, retired.ToList(), caller });
bool Same(HashSet<Guid> set, params Guid[] ids) => set != null && set.SetEquals(ids);

Console.WriteLine();
Console.WriteLine("── Who is in a household (Members) ─────────────────────────────");
Ok("a main account's household is itself and its profiles", Same(Members(Household(), MAIN), MAIN, KIDS, TEEN));
Ok("another main account's is its own", Same(Members(Household(), OTHER), OTHER, OTHERKID));
Ok("a profile gets none: only the main account may use the remote", Members(Household(), KIDS) == null);
Ok("an account Homestead doesn't know is a household of one", Same(Members(Household(), LONER), LONER));
Ok("no caller, no household", Members(Household(), Guid.Empty) == null);
{
    var rows = Household();
    rows.Add(Row(GONE, MAIN));
    Ok("a retired profile is left out", Same(Members(rows, MAIN, GONE), MAIN, KIDS, TEEN));
    Ok("a retired account calling gets none", Members(Household(), GONE, GONE) == null);
}
{
    var rows = Household();
    rows.Add(Row(TEEN, OTHER));
    Ok("a profile two mains claim belongs to neither (its first main)", Same(Members(rows, MAIN), MAIN, KIDS));
    Ok("a profile two mains claim belongs to neither (its second)", Same(Members(rows, OTHER), OTHER, OTHERKID));
}
{
    var rows = Household();
    rows.Add(Row(LONER, Guid.Empty));
    Ok("a row with no main never makes its account a profile", Same(Members(rows, LONER), LONER));
}
{
    // A profile with its own PIN stays private: in 1.0.2 its main account had to
    // type that PIN to open it, so the remote mustn't show or control its TVs without one.
    var rows = Household();
    rows.First(r => r.ProfileUserId == KIDS).PinHash = "pbkdf2$stored";
    Ok("a profile with its own PIN is left out", Same(Members(rows, MAIN), MAIN, TEEN));
    Ok("  a profile without one stays in", Members(rows, MAIN).Contains(TEEN));
    rows.First(r => r.ProfileUserId == KIDS).PinHash = string.Empty;
    Ok("a cleared PIN (stored as \"\") is no PIN", Same(Members(rows, MAIN), MAIN, KIDS, TEEN));
    rows.First(r => r.ProfileUserId == KIDS).PinHash = null;
    rows.First(r => r.ProfileUserId == MAIN).PinHash = "pbkdf2$stored";
    Ok("the main account's own PIN changes nothing: its own TVs are its own", Same(Members(rows, MAIN), MAIN, KIDS, TEEN));
    rows.Add(new ProfileMapping { ProfileUserId = TEEN, MasterUserId = MAIN, ProfileName = "p", PinHash = "pbkdf2$stored" });
    Ok("a profile with two rows, one with a PIN, is left out", Same(Members(rows, MAIN), MAIN, KIDS));
}

Console.WriteLine();
Console.WriteLine("── Which sessions count (IsControllable, IsRecent, ClampWindow) ─");
var household = new HashSet<Guid> { MAIN, KIDS };
bool Controllable(Guid user, bool remote) => (bool)Rule("IsControllable", new object[] { user, remote, household });
Ok("a household profile's TV with remote control counts", Controllable(KIDS, true));
Ok("the main account's own TV counts", Controllable(MAIN, true));
Ok("another household's TV doesn't", !Controllable(OTHER, true));
Ok("a session with no user (a sign-in screen) doesn't", !Controllable(Guid.Empty, true));
Ok("a session without remote control doesn't", !Controllable(KIDS, false));

var now = new DateTime(2026, 11, 21, 12, 0, 0, DateTimeKind.Utc);
bool Recent(double secondsAgo, int window) => (bool)Rule("IsRecent", new object[] { now.AddSeconds(-secondsAgo), now, window });
Ok("active exactly 12 hours ago is recent", Recent(43200, 43200));
Ok("a second more isn't", !Recent(43201, 43200));
int Window(int? requested) => (int)Rule("ClampWindow", new object[] { requested });
Ok("no window asked: 12 hours", Window(null) == 43200);
Ok("under a minute becomes a minute", Window(10) == 60 && Window(-5) == 60);
Ok("a window within bounds is kept", Window(600) == 600);
Ok("over 12 hours becomes 12 hours", Window(999999) == 43200);

Console.WriteLine();
Console.WriteLine("── What a Play may carry (CheckPlay, H8) ───────────────────────");
var item = Guid.NewGuid();
List<string> Ids(int count) => Enumerable.Range(0, count).Select(i => i == 0 ? item.ToString("N") : Guid.NewGuid().ToString("N")).ToList();
object Play(RemotePlayRequest r) => Rule("CheckPlay", new object[] { r });
{
    var check = Play(new RemotePlayRequest { ItemIds = Ids(1), PlayCommand = "PlayNow" });
    Ok("a Play of one item is relayed", Error(check) == null, Error(check));
    Ok("  with that item", Get<Guid[]>(check, "ItemIds").SequenceEqual(new[] { item }));
    Ok("  as PlayNow", Get<PlayCommand>(check, "Command") == PlayCommand.PlayNow);
}
Ok("shuffle is relayed, whatever its case",
    Get<PlayCommand>(Play(new RemotePlayRequest { ItemIds = Ids(1), PlayCommand = "playshuffle" }), "Command") == PlayCommand.PlayShuffle);
{
    var check = Play(new RemotePlayRequest { ItemIds = Ids(1) });
    Ok("no command is PlayNow", Error(check) == null && Get<PlayCommand>(check, "Command") == PlayCommand.PlayNow);
}
Ok("an instant mix isn't relayed", Error(Play(new RemotePlayRequest { ItemIds = Ids(1), PlayCommand = "PlayInstantMix" })) != null);
Ok("a command given as a number isn't relayed", Error(Play(new RemotePlayRequest { ItemIds = Ids(1), PlayCommand = "1" })) != null);
Ok("no body is refused", Error(Play(null)) != null);
Ok("no items are refused", Error(Play(new RemotePlayRequest { ItemIds = new List<string>() })) != null);
Ok("something that isn't an id is refused", Error(Play(new RemotePlayRequest { ItemIds = new List<string> { "undefined" } })) != null);
Ok("the empty id is refused", Error(Play(new RemotePlayRequest { ItemIds = new List<string> { Guid.Empty.ToString("N") } })) != null);
Ok("50 items are relayed", Error(Play(new RemotePlayRequest { ItemIds = Ids(50) })) == null);
Ok("51 aren't", Error(Play(new RemotePlayRequest { ItemIds = Ids(51) })) != null);
Ok("a start before the beginning is refused", Error(Play(new RemotePlayRequest { ItemIds = Ids(1), StartPositionTicks = -1 })) != null);
Ok("a version id over 64 characters is refused", Error(Play(new RemotePlayRequest { ItemIds = Ids(1), MediaSourceId = new string('a', 65) })) != null);
Ok("subtitles off (-1) is relayed", Error(Play(new RemotePlayRequest { ItemIds = Ids(1), SubtitleStreamIndex = -1 })) == null);
Ok("subtitle track -2 isn't", Error(Play(new RemotePlayRequest { ItemIds = Ids(1), SubtitleStreamIndex = -2 })) != null);
Ok("audio track -1 isn't", Error(Play(new RemotePlayRequest { ItemIds = Ids(1), AudioStreamIndex = -1 })) != null);
Ok("a start index outside the list isn't", Error(Play(new RemotePlayRequest { ItemIds = Ids(1), StartIndex = 1 })) != null);
Ok("a start index in the list is", Error(Play(new RemotePlayRequest { ItemIds = Ids(2), StartIndex = 1 })) == null);

Console.WriteLine();
Console.WriteLine("── Playback commands (CheckPlaystate, H8) ──────────────────────");
object State(RemotePlaystateRequest r) => Rule("CheckPlaystate", new object[] { r });
{
    var check = State(new RemotePlaystateRequest { Command = "PlayPause", SeekPositionTicks = 99 });
    Ok("play/pause is relayed", Error(check) == null && Get<PlaystateCommand>(check, "Command") == PlaystateCommand.PlayPause);
    Ok("  and a position sent with it is dropped", Get<long?>(check, "SeekPositionTicks") == null);
}
{
    var check = State(new RemotePlaystateRequest { Command = "seek", SeekPositionTicks = 10 });
    Ok("a seek is relayed with its position", Error(check) == null && Get<long?>(check, "SeekPositionTicks") == 10);
}
Ok("a seek without a position isn't", Error(State(new RemotePlaystateRequest { Command = "Seek" })) != null);
Ok("a seek before the beginning isn't", Error(State(new RemotePlaystateRequest { Command = "Seek", SeekPositionTicks = -1 })) != null);
Ok("an unknown command isn't", Error(State(new RemotePlaystateRequest { Command = "Explode" })) != null);
Ok("a command given as a number isn't", Error(State(new RemotePlaystateRequest { Command = "5" })) != null);
Ok("no command isn't", Error(State(new RemotePlaystateRequest())) != null);
Ok("no body isn't", Error(State(null)) != null);

Console.WriteLine();
Console.WriteLine("── Tracks and volume, nothing else (CheckGeneralCommand, H8) ──");
object General(string name, Dictionary<string, string> args = null)
    => Rule("CheckGeneralCommand", new object[] { new RemoteGeneralCommandRequest { Name = name, Arguments = args } });
Dictionary<string, string> Args(object check) => Get<Dictionary<string, string>>(check, "Arguments");
{
    var check = General("SetVolume", new Dictionary<string, string> { ["volume"] = "30" });
    Ok("a volume is relayed", Error(check) == null && Get<GeneralCommandType>(check, "Name") == GeneralCommandType.SetVolume, Error(check));
    Ok("  as Volume=30 and nothing else", Args(check).Count == 1 && Args(check)["Volume"] == "30");
}
Ok("a volume over 100 isn't", Error(General("SetVolume", new Dictionary<string, string> { ["Volume"] = "101" })) != null);
Ok("a volume that isn't a number isn't", Error(General("SetVolume", new Dictionary<string, string> { ["Volume"] = "loud" })) != null);
Ok("a volume command without a volume isn't", Error(General("SetVolume")) != null);
{
    var check = General("SetAudioStreamIndex", new Dictionary<string, string> { ["Index"] = "2" });
    Ok("an audio track is relayed", Error(check) == null && Args(check)["Index"] == "2");
}
Ok("audio track -1 isn't", Error(General("SetAudioStreamIndex", new Dictionary<string, string> { ["Index"] = "-1" })) != null);
Ok("subtitles off (-1) is relayed", Error(General("SetSubtitleStreamIndex", new Dictionary<string, string> { ["Index"] = "-1" })) == null);
{
    var check = General("Mute", new Dictionary<string, string> { ["Text"] = "hello" });
    Ok("mute is relayed", Error(check) == null);
    Ok("  without the arguments sent with it", Args(check).Count == 0);
}
Ok("unmute is relayed", Error(General("Unmute")) == null);
foreach (var refused in new[] { "DisplayMessage", "SendString", "SendKey", "GoHome", "MoveUp", "Select", "Back", "ToggleMute", "DisplayContent", "SetVolume2", "23" })
{
    Ok(refused + " isn't relayed", Error(General(refused)) != null);
}
Ok("no body isn't", Error(Rule("CheckGeneralCommand", new object[] { null })) != null);

Console.WriteLine();
Console.WriteLine("── Pinned bounds ───────────────────────────────");
{
    var rows = Household();
    rows.RemoveAll(r => r.ProfileUserId == TEEN);
    rows.Add(Row(TEEN, OTHER));
    Ok("a profile moved to another main is no longer a member", Same(Members(rows, MAIN), MAIN, KIDS));
    Ok("  and is a member of the new main", Same(Members(rows, OTHER), OTHER, OTHERKID, TEEN));
}
Ok("null mappings and null retired: a household of one", Same((HashSet<Guid>)Rule("Members", new object[] { null, null, MAIN }), MAIN));
{
    var rows = Household();
    rows.Add(Row(Guid.Empty, MAIN));
    var members = Members(rows, MAIN);
    Ok("an empty-Guid profile row is skipped", Same(members, MAIN, KIDS, TEEN) && !members.Contains(Guid.Empty));
}
Ok("audio track 10000 isn't relayed (Play)", Error(Play(new RemotePlayRequest { ItemIds = Ids(1), AudioStreamIndex = 10000 })) != null);
Ok("audio track 9999 is relayed (Play)", Error(Play(new RemotePlayRequest { ItemIds = Ids(1), AudioStreamIndex = 9999 })) == null);
Ok("subtitle track 10000 isn't relayed (Play)", Error(Play(new RemotePlayRequest { ItemIds = Ids(1), SubtitleStreamIndex = 10000 })) != null);
Ok("a general audio Index far out of range isn't", Error(General("SetAudioStreamIndex", new Dictionary<string, string> { ["Index"] = "10000" })) != null);
Ok("a general subtitle Index far out of range isn't", Error(General("SetSubtitleStreamIndex", new Dictionary<string, string> { ["Index"] = "99999999" })) != null);
Ok("a general Index that overflows an int isn't", Error(General("SetAudioStreamIndex", new Dictionary<string, string> { ["Index"] = "99999999999" })) != null);
Ok("subtitle Index -2 isn't", Error(General("SetSubtitleStreamIndex", new Dictionary<string, string> { ["Index"] = "-2" })) != null);
Ok("volume -1 isn't", Error(General("SetVolume", new Dictionary<string, string> { ["Volume"] = "-1" })) != null);
Ok("volume 101 isn't", Error(General("SetVolume", new Dictionary<string, string> { ["Volume"] = "101" })) != null);
Ok("volume 0 and 100 are", Error(General("SetVolume", new Dictionary<string, string> { ["Volume"] = "0" })) == null
    && Error(General("SetVolume", new Dictionary<string, string> { ["Volume"] = "100" })) == null);
Ok("a version id of 64 characters isn't (must be 32 hex)", Error(Play(new RemotePlayRequest { ItemIds = Ids(1), MediaSourceId = new string('a', 64) })) != null);
Ok("a non-hex 32-character version id isn't", Error(Play(new RemotePlayRequest { ItemIds = Ids(1), MediaSourceId = new string('g', 32) })) != null);
Ok("a dashed GUID version id isn't", Error(Play(new RemotePlayRequest { ItemIds = Ids(1), MediaSourceId = Guid.NewGuid().ToString("D") })) != null);
Ok("a 32-hex version id is relayed", Error(Play(new RemotePlayRequest { ItemIds = Ids(1), MediaSourceId = Guid.NewGuid().ToString("N") })) == null);
Ok("an upper-case 32-hex version id is relayed", Error(Play(new RemotePlayRequest { ItemIds = Ids(1), MediaSourceId = Guid.NewGuid().ToString("N").ToUpperInvariant() })) == null);
Ok("no version id is relayed", Error(Play(new RemotePlayRequest { ItemIds = Ids(1), MediaSourceId = null })) == null);
Ok("a negative seek says so", (Error(State(new RemotePlaystateRequest { Command = "Seek", SeekPositionTicks = -1 })) ?? "").Contains("negative"));

// ── The routes, with a modelled Jellyfin ───────────────────────────────────────

var tempDir = Path.Combine(Path.GetTempPath(), "homestead-householdremote-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(tempDir);
var plugin = new Jellyfin.Plugin.Homestead.Plugin(new StubPaths(tempDir), new StubXml());
var config = plugin.Configuration;
config.Mappings.AddRange(Household());

var world = new World();
foreach (var (id, name) in new[] { (MAIN, "Bard"), (KIDS, "Bard_kids"), (TEEN, "Bard_teen"), (OTHER, "Neighbour"), (OTHERKID, "Neighbour_kid"), (LONER, "Loner") })
{
    world.AddUser(id, name);
}
var users = World.Create<IUserManager>(world);
var sessions = World.Create<ISessionManager>(world);
var devices = World.Create<IDeviceManager>(world);
var library = World.Create<ILibraryManager>(world);
var network = World.Create<INetworkManager>(world);

SessionInfo Session(string id, Guid user, string device, bool remote = true, double secondsAgo = 30, string client = "Starkfin tvOS")
{
    var s = new SessionInfo(sessions, NullLogger.Instance)
    {
        Id = id,
        UserId = user,
        DeviceId = device,
        DeviceName = device,
        Client = client,
        LastActivityDate = DateTime.UtcNow.AddSeconds(-secondsAgo),
        Capabilities = new ClientCapabilities
        {
            SupportsMediaControl = remote,
            PlayableMediaTypes = new[] { MediaType.Video },
            SupportedCommands = new[] { GeneralCommandType.SetAudioStreamIndex, GeneralCommandType.SetVolume },
        },
    };
    if (remote) s.AddController(World.Create<ISessionController>(world));
    world.Sessions.Add(s);
    return s;
}

var phone = Session("s-main-phone", MAIN, "iOS_phone", client: "Starkfin iOS");
world.Controller = phone;
var mainTv = Session("s-main-tv", MAIN, "tvOS_den");
var kidsTv = Session("s-kids-tv", KIDS, "tvOS_bedroom");
var teenTv = Session("s-teen-tv", TEEN, "tizen_teen", secondsAgo: 300);
var otherTv = Session("s-other-tv", OTHER, "tizen_neighbour");
var otherKidTv = Session("s-otherkid-tv", OTHERKID, "tvOS_neighbour_kid");
var userless = Session("s-userless", Guid.Empty, "tvOS_signin");
var kidsNoRemote = Session("s-kids-noremote", KIDS, "web_kids", remote: false);
var kidsOld = Session("s-kids-old", KIDS, "tvOS_attic", secondsAgo: 13 * 3600);

var ITEM_KIDS = Guid.NewGuid();
var ITEM_ADULT = Guid.NewGuid();
world.Visible.Add((ITEM_KIDS, KIDS));
world.Visible.Add((ITEM_KIDS, MAIN));
world.Visible.Add((ITEM_ADULT, MAIN));

Console.WriteLine();
Console.WriteLine("── The model ───────────────────────────────────────────────────");
Ok("a TV with an open socket takes remote control", kidsTv.SupportsRemoteControl);
Ok("one without doesn't", !kidsNoRemote.SupportsRemoteControl);
{
    // Jellyfin 12.4's SessionManager.AssertCanControl: a session may send to another user's
    // session only when its user has "Allow remote control of other users". So the relay can't
    // send from the main account's own (phone) session; the model refuses exactly as 12.4 does.
    var before = world.Sent.Count;
    Exception thrown = null;
    try { sessions.SendPlaystateCommand("s-main-phone", "s-kids-tv", new PlaystateRequest { Command = PlaystateCommand.PlayPause }, default); }
    catch (Exception e) { thrown = e; }
    Ok("Jellyfin refuses the main's own session on its profile's TV (12.4's AssertCanControl)",
        thrown is System.Security.SecurityException && world.Sent.Count == before, thrown?.GetType().Name);
    var own = sessions.SendPlaystateCommand("s-main-phone", "s-main-tv", new PlaystateRequest { Command = PlaystateCommand.PlayPause }, default);
    Ok("  but not on its own TV", own.IsCompletedSuccessfully && world.Sent.Count == before + 1);
    world.Sent.RemoveAt(world.Sent.Count - 1);

    Exception missing = null;
    try { sessions.SendGeneralCommand(null, "no-such-session", new GeneralCommand { Name = GeneralCommandType.Mute }, default); }
    catch (Exception e) { missing = e; }
    var missingPlay = sessions.SendPlayCommand(null, "no-such-session", new PlayRequest(), default);
    Ok("with no controlling session, a session that doesn't exist is still refused: thrown at once by a command",
        missing is MediaBrowser.Common.Extensions.ResourceNotFoundException, missing?.GetType().Name);
    Ok("  and as a faulted task by a Play (which is async)",
        missingPlay.IsFaulted && missingPlay.Exception.InnerException is MediaBrowser.Common.Extensions.ResourceNotFoundException);
    Ok("  and nothing is sent", world.Sent.Count == before);
}

var log = new ListLogger<HouseholdRemoteController>();

const string PhoneAuth = "MediaBrowser Client=\"Starkfin iOS\", Device=\"iPhone\", DeviceId=\"iOS_phone\", Version=\"1.0\", Token=\"t\"";

(int Status, string Text, string Refusal, object Value, string RetryAfter) Run(Guid? caller, Func<HouseholdRemoteController, object> route, string authorization = PhoneAuth)
{
    var c = new HouseholdRemoteController(users, sessions, devices, library, network, log);
    var http = new DefaultHttpContext();
    if (caller != null)
    {
        http.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("Jellyfin-UserId", caller.Value.ToString()) }, "test"));
    }
    http.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.7");
    if (authorization != null) http.Request.Headers["Authorization"] = authorization;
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
        ObjectResult o => (o.StatusCode ?? 200, o.Value as string, Header("X-Homestead-Refusal"), o.Value, Header("Retry-After")),
        StatusCodeResult s => (s.StatusCode, null, Header("X-Homestead-Refusal"), null, Header("Retry-After")),
        _ => (-1, result?.GetType().Name, null, null, null),
    };
}

void ResetLimits()
{
    var limiter = asm.GetType("Jellyfin.Plugin.Homestead.Controllers.RateLimiter", true);
    foreach (var name in new[] { "RemoteReads", "RemoteCommands" })
    {
        var instance = limiter.GetField(name, Any)?.GetValue(null);
        if (instance == null) continue;
        foreach (var id in new[] { MAIN, KIDS, TEEN, OTHER, OTHERKID, LONER })
        {
            limiter.GetMethod("Reset").Invoke(instance, new object[] { id.ToString("N") });
        }
    }
}

List<string> Listed(Guid caller, int? window = null)
{
    var r = Run(caller, c => c.GetHouseholdSessions(window));
    return r.Status == 200 ? ((IEnumerable<HouseholdRemoteSession>)r.Value).Select(s => s.Id).OrderBy(x => x, StringComparer.Ordinal).ToList() : null;
}
bool Lists(List<string> ids, params string[] expected)
    => ids != null && ids.SequenceEqual(expected.OrderBy(x => x, StringComparer.Ordinal));
string Show(List<string> ids) => ids == null ? "(refused)" : string.Join(", ", ids);

RemotePlayRequest PlayOf(Guid itemId) => new RemotePlayRequest
{
    ItemIds = new List<string> { itemId.ToString("N") },
    PlayCommand = "PlayNow",
    StartPositionTicks = 6_000_000_000,
    SubtitleStreamIndex = -1,
};
(int Status, string Text, string Refusal, object Value, string RetryAfter) PlayOn(Guid caller, string session, Guid itemId, string authorization = PhoneAuth)
    => Run(caller, c => c.RelayPlay(session, PlayOf(itemId)), authorization);
(int Status, string Text, string Refusal, object Value, string RetryAfter) Pause(Guid caller, string session)
    => Run(caller, c => c.RelayPlaystate(session, new RemotePlaystateRequest { Command = "PlayPause" }));

Console.WriteLine();
Console.WriteLine("── GET remote/sessions ─────────────────────────────────────────");
ResetLimits();
Ok("without a sign-in: 401", Run(null, c => c.GetHouseholdSessions(null)).Status == 401);
{
    var ids = Listed(MAIN);
    Ok("the main account sees its own TVs and its profiles' (and its phone)",
        Lists(ids, "s-main-phone", "s-main-tv", "s-kids-tv", "s-teen-tv"), Show(ids));
}
Ok("  not another household's, a sign-in screen, one without remote control or one idle 13 hours",
    !Listed(MAIN).Intersect(new[] { "s-other-tv", "s-otherkid-tv", "s-userless", "s-kids-noremote", "s-kids-old" }).Any());
Ok("  a shorter window leaves out a TV idle 5 minutes", !Listed(MAIN, 60).Contains("s-teen-tv") && Listed(MAIN, 60).Contains("s-kids-tv"));
{
    var r = Run(KIDS, c => c.GetHouseholdSessions(null));
    Ok("a profile is refused with 403", r.Status == 403, r.Status + " " + r.Text);
    Ok("  marked main-account-required", r.Refusal == "main-account-required", r.Refusal);
}
Ok("another household's main sees only its own", Lists(Listed(OTHER), "s-other-tv", "s-otherkid-tv"), Show(Listed(OTHER)));
Ok("an account Homestead doesn't know sees only its own (none here)", Lists(Listed(LONER)), Show(Listed(LONER)));
{
    var row = ((IEnumerable<HouseholdRemoteSession>)Run(MAIN, c => c.GetHouseholdSessions(null)).Value).First(s => s.Id == "s-kids-tv");
    Ok("a listed TV says whose it is and what it takes", row.UserId == KIDS && row.DeviceId == "tvOS_bedroom"
        && row.SupportsRemoteControl && row.PlayableMediaTypes.SequenceEqual(new[] { MediaType.Video }));
}

Console.WriteLine();
Console.WriteLine("── POST remote/sessions/{id}/play ──────────────────────────────");
ResetLimits();
{
    var before = world.Sent.Count;
    var r = PlayOn(MAIN, "s-kids-tv", ITEM_KIDS);
    Ok("the main account plays on its Kids profile's TV: 204", r.Status == 204, r.Status + " " + r.Text);
    var sent = world.Sent.Skip(before).ToList();
    Ok("  one Play reaches Jellyfin", sent.Count == 1 && sent[0].Kind == "SendPlayCommand", string.Join(",", sent.Select(s => s.Kind)));
    if (sent.Count == 1)
    {
        var command = (PlayRequest)sent[0].Command;
        // No controlling session: Homestead has made the household check, and Jellyfin 12.4
        // would refuse the phone's own session on another user's TV (see "The model").
        Ok("  to that session, with no controlling session", sent[0].To == "s-kids-tv" && string.IsNullOrEmpty(sent[0].From), sent[0].From);
        Ok("  with the item, the start and subtitles off", command.ItemIds.SequenceEqual(new[] { ITEM_KIDS })
            && command.StartPositionTicks == 6_000_000_000 && command.SubtitleStreamIndex == -1 && command.PlayCommand == PlayCommand.PlayNow);
        Ok("  and the main account in control", command.ControllingUserId == MAIN);
    }
    Ok("  and no session is made or touched for the phone", world.ActivityDevices.Count == 0, string.Join(",", world.ActivityDevices));
}
Ok("on its own TV, a title only it can see plays", PlayOn(MAIN, "s-main-tv", ITEM_ADULT).Status == 204);
{
    var before = world.Sent.Count;
    var r = PlayOn(MAIN, "s-kids-tv", ITEM_ADULT);
    Ok("a title the Kids profile can't see is refused on its TV: 403", r.Status == 403, r.Status + " " + r.Text);
    Ok("  marked profile-limits", r.Refusal == "profile-limits", r.Refusal);
    Ok("  and the TV never gets the id", world.Sent.Count == before);
}
{
    var before = world.Sent.Count;
    var other = PlayOn(MAIN, "s-other-tv", ITEM_KIDS);
    var missing = PlayOn(MAIN, "no-such-session", ITEM_KIDS);
    Ok("another household's TV: 404", other.Status == 404, other.Status + " " + other.Text);
    Ok("  exactly as a session that doesn't exist", missing.Status == 404 && other.Text == missing.Text && other.Refusal == missing.Refusal);
    Ok("  a sign-in screen: 404", PlayOn(MAIN, "s-userless", ITEM_KIDS).Status == 404);
    Ok("  a session without remote control: 404", PlayOn(MAIN, "s-kids-noremote", ITEM_KIDS).Status == 404);
    Ok("  and nothing reaches Jellyfin", world.Sent.Count == before);
}
{
    var before = world.Sent.Count;
    var r = PlayOn(KIDS, "s-kids-tv", ITEM_KIDS);
    Ok("a profile can't use the relay, even to its own TV: 403 main-account-required", r.Status == 403 && r.Refusal == "main-account-required", r.Status + " " + r.Refusal);
    Ok("another household's main can't reach this household's TV: 404", PlayOn(OTHER, "s-kids-tv", ITEM_KIDS).Status == 404);
    Ok("without a sign-in: 401", Run(null, c => c.RelayPlay("s-kids-tv", PlayOf(ITEM_KIDS))).Status == 401);
    Ok("an instant mix: 400", Run(MAIN, c => c.RelayPlay("s-kids-tv", new RemotePlayRequest { ItemIds = new List<string> { ITEM_KIDS.ToString("N") }, PlayCommand = "PlayInstantMix" })).Status == 400);
    Ok("  and none of these reaches Jellyfin", world.Sent.Count == before);
}

{
    var r = PlayOn(MAIN, "s-kids-tv", ITEM_KIDS, "MediaBrowser Client=\"Starkfin iOS\", Version=\"1.0\", Token=\"t\"");
    Ok("a header without a device id makes no difference (no session of the caller's is used): 204", r.Status == 204, r.Status + " " + r.Text);
}

Console.WriteLine();
Console.WriteLine("── POST remote/sessions/{id}/playstate and /command ────────────");
ResetLimits();
{
    var before = world.Sent.Count;
    Ok("play/pause on the Kids TV: 204", Pause(MAIN, "s-kids-tv").Status == 204);
    var seek = Run(MAIN, c => c.RelayPlaystate("s-kids-tv", new RemotePlaystateRequest { Command = "Seek", SeekPositionTicks = 1234 }));
    Ok("a seek: 204", seek.Status == 204);
    var sent = world.Sent.Skip(before).ToList();
    Ok("  both reach Jellyfin as playstate commands", sent.Count == 2 && sent.All(s => s.Kind == "SendPlaystateCommand" && s.To == "s-kids-tv"));
    if (sent.Count == 2)
    {
        var pause = (PlaystateRequest)sent[0].Command;
        var to = (PlaystateRequest)sent[1].Command;
        Ok("  PlayPause, with the main account in control", pause.Command == PlaystateCommand.PlayPause && pause.ControllingUserId == MAIN.ToString("N"));
        Ok("  Seek to 1234", to.Command == PlaystateCommand.Seek && to.SeekPositionTicks == 1234);
    }
}
{
    var before = world.Sent.Count;
    var volume = Run(MAIN, c => c.RelayCommand("s-kids-tv", new RemoteGeneralCommandRequest { Name = "SetVolume", Arguments = new Dictionary<string, string> { ["Volume"] = "30" } }));
    Ok("a volume on the Kids TV: 204", volume.Status == 204, volume.Status + " " + volume.Text);
    var sent = world.Sent.Skip(before).ToList();
    if (sent.Count == 1 && sent[0].Command is GeneralCommand general)
    {
        Ok("  reaches Jellyfin as SetVolume 30, with the main account in control", general.Name == GeneralCommandType.SetVolume
            && general.Arguments.TryGetValue("Volume", out var v) && v == "30" && general.ControllingUserId == MAIN);
    }
    else
    {
        Ok("  reaches Jellyfin as one general command", false, string.Join(",", sent.Select(s => s.Kind)));
    }
}
{
    var before = world.Sent.Count;
    Ok("a message on the Kids TV: 400", Run(MAIN, c => c.RelayCommand("s-kids-tv", new RemoteGeneralCommandRequest { Name = "DisplayMessage", Arguments = new Dictionary<string, string> { ["Text"] = "hi" } })).Status == 400);
    Ok("play/pause on another household's TV: 404", Pause(MAIN, "s-other-tv").Status == 404);
    Ok("a volume on another household's profile's TV: 404", Run(MAIN, c => c.RelayCommand("s-otherkid-tv", new RemoteGeneralCommandRequest { Name = "Mute" })).Status == 404);
    Ok("  and none of these reaches Jellyfin", world.Sent.Count == before);
}

Console.WriteLine();
Console.WriteLine("── Every request reads things as they are now ─────────────");
ResetLimits();
{
    world.Sessions.Remove(kidsTv);
    Ok("a TV whose session ended: 404", Pause(MAIN, "s-kids-tv").Status == 404);
    world.Sessions.Add(kidsTv);

    kidsTv.UserId = OTHER;
    Ok("a TV session another user took over: 404", Pause(MAIN, "s-kids-tv").Status == 404);
    Ok("  and it's no longer listed", !Listed(MAIN).Contains("s-kids-tv"));
    kidsTv.UserId = KIDS;

    var row = config.Mappings.First(m => m.ProfileUserId == KIDS);
    row.MasterUserId = OTHER;
    Ok("a profile moved to another main: its old main gets 404", Pause(MAIN, "s-kids-tv").Status == 404);
    Ok("  and its new main lists its TV", Listed(OTHER).Contains("s-kids-tv"));
    row.MasterUserId = MAIN;

    config.Mappings.Remove(row);
    Ok("a deleted profile: 404", Pause(MAIN, "s-kids-tv").Status == 404);
    config.RetiredProfileUserIds.Add(KIDS);
    Ok("a retired one: 404", Pause(MAIN, "s-kids-tv").Status == 404);
    config.RetiredProfileUserIds.Remove(KIDS);
    config.Mappings.Add(row);
    Ok("put back, it's controllable again", Pause(MAIN, "s-kids-tv").Status == 204);
}
{
    // A profile with its own PIN stays private, decided on every request.
    var row = config.Mappings.First(m => m.ProfileUserId == KIDS);
    var before = world.Sent.Count;
    row.PinHash = "pbkdf2$stored";
    Ok("a profile given a PIN: its TV is no longer listed", !Listed(MAIN).Contains("s-kids-tv"), Show(Listed(MAIN)));
    Ok("  a profile without one still is", Listed(MAIN).Contains("s-teen-tv"));
    Ok("  and so are the main account's own", Listed(MAIN).Contains("s-main-tv") && Listed(MAIN).Contains("s-main-phone"));
    var missing = Pause(MAIN, "no-such-session");
    var pause = Pause(MAIN, "s-kids-tv");
    var play = PlayOn(MAIN, "s-kids-tv", ITEM_KIDS);
    var volume = Run(MAIN, c => c.RelayCommand("s-kids-tv", new RemoteGeneralCommandRequest { Name = "Mute" }));
    Ok("  a pause, a Play or a mute on its TV: 404", pause.Status == 404 && play.Status == 404 && volume.Status == 404,
        pause.Status + " " + play.Status + " " + volume.Status);
    Ok("  exactly as a session that doesn't exist", pause.Text == missing.Text && play.Text == missing.Text
        && pause.Refusal == missing.Refusal && play.Refusal == missing.Refusal);
    Ok("  and nothing reaches the TV", world.Sent.Count == before);

    var mainRow = config.Mappings.First(m => m.ProfileUserId == MAIN);
    mainRow.PinHash = "pbkdf2$stored";
    Ok("the main account's own PIN doesn't hide its own TVs", Listed(MAIN).Contains("s-main-tv") && Pause(MAIN, "s-main-tv").Status == 204);
    mainRow.PinHash = null;

    row.PinHash = string.Empty;
    Ok("the PIN removed (stored as \"\"): listed again", Listed(MAIN).Contains("s-kids-tv"));
    Ok("  and controllable again", Pause(MAIN, "s-kids-tv").Status == 204);
    row.PinHash = null;
}

Console.WriteLine();
Console.WriteLine("── When Jellyfin's own send fails ──────────────────────────────");
ResetLimits();
var profileLimits = (string)rules.GetField("ProfileLimitsMessage", Any).GetValue(null);
var noSuchTv = (string)rules.GetField("NoSuchTvMessage", Any).GetValue(null);
var unreachable = (string)typeof(HouseholdRemoteController).GetField("TvUnreachableMessage", Any)?.GetValue(null);
(int Status, string Text, string Refusal, object Value, string RetryAfter) Volume(string session)
    => Run(MAIN, c => c.RelayCommand(session, new RemoteGeneralCommandRequest { Name = "SetVolume", Arguments = new Dictionary<string, string> { ["Volume"] = "30" } }));
bool LogClean() => log.Entries.All(e => e.Error == null && !e.Text.Contains("Bard_kids") && !e.Text.Contains("closed"));
{
    world.NoPlayback.Add(KIDS);
    log.Entries.Clear();
    var before = world.Sent.Count;
    var r = PlayOn(MAIN, "s-kids-tv", ITEM_KIDS);
    Ok("a TV whose profile may not play media at all: 403 profile-limits", r.Status == 403 && r.Refusal == "profile-limits", r.Status + " " + r.Refusal + " " + r.Text);
    Ok("  in Homestead's own words, not Jellyfin's (which names the profile)", r.Text == profileLimits && !r.Text.Contains("Bard_kids"), r.Text);
    Ok("  logged by ids only: no name, no exception", LogClean() && log.Entries.Any(e => e.Text.Contains(KIDS.ToString()) && e.Text.Contains("s-kids-tv")),
        string.Join(" | ", log.Entries.Select(e => e.Text + (e.Error == null ? "" : " [" + e.Error.GetType().Name + "]"))));
    Ok("  and nothing reached the TV", world.Sent.Count == before);
    world.NoPlayback.Remove(KIDS);
}
{
    log.Entries.Clear();
    world.FailNextSend = new ArgumentException("Bard_kids: something else went wrong.");
    var other = PlayOn(MAIN, "s-kids-tv", ITEM_KIDS);
    Ok("any other ArgumentException isn't taken for a profile's limits", other.Status == 503 && other.Refusal == null, other.Status + " " + other.Refusal);
    world.FailNextSend = new ArgumentNullException("command");
    var nullArg = PlayOn(MAIN, "s-kids-tv", ITEM_KIDS);
    Ok("  nor an ArgumentNullException", nullArg.Status == 503 && nullArg.Refusal == null, nullArg.Status + " " + nullArg.Refusal);
    world.FailNextSend = new ArgumentException("Bard_kids is not allowed to play media.", "itemIds");
    var withParam = PlayOn(MAIN, "s-kids-tv", ITEM_KIDS);
    Ok("  nor one with Jellyfin's words but a parameter name (not the one Jellyfin throws)", withParam.Status == 503, withParam.Status.ToString());
    Ok("  and Jellyfin's text isn't passed on", other.Text == unreachable && !other.Text.Contains("Bard_kids"), other.Text);
    Ok("  nor logged", LogClean(), string.Join(" | ", log.Entries.Select(e => e.Text)));
}
{
    var missing = PlayOn(MAIN, "no-such-session", ITEM_KIDS);
    world.FailNextSend = new MediaBrowser.Common.Extensions.ResourceNotFoundException("Session s-kids-tv not found.");
    var play = PlayOn(MAIN, "s-kids-tv", ITEM_KIDS);
    Ok("a TV whose session ends between Homestead's check and Jellyfin's: 404, as one that doesn't exist",
        play.Status == 404 && play.Text == missing.Text && play.Text == noSuchTv, play.Status + " " + play.Text);
    world.FailNextSend = new MediaBrowser.Common.Extensions.ResourceNotFoundException("Session s-kids-tv not found.");
    Ok("  a pause too (thrown before Jellyfin returns a task)", Pause(MAIN, "s-kids-tv").Status == 404);
    world.FailNextSend = new MediaBrowser.Common.Extensions.ResourceNotFoundException("Session s-kids-tv not found.");
    Ok("  and a volume", Volume("s-kids-tv").Status == 404);
}
{
    log.Entries.Clear();
    var before = world.Sent.Count;
    world.FailNextSend = new System.Net.WebSockets.WebSocketException("socket for s-kids-tv closed");
    var r = Pause(MAIN, "s-kids-tv");
    Ok("a send the TV's socket fails: 503", r.Status == 503, r.Status + " " + r.Text);
    Ok("  in Homestead's own words: no Jellyfin text, no ids", unreachable != null && r.Text == unreachable
        && !r.Text.Contains("s-kids-tv") && !r.Text.Contains("closed"), r.Text);
    Ok("  logged without the exception's text", LogClean() && log.Entries.Any(e => e.Text.Contains("s-kids-tv")),
        string.Join(" | ", log.Entries.Select(e => e.Text)));
    world.FailNextSend = new IOException("broken pipe");
    Ok("  a Play's too", PlayOn(MAIN, "s-kids-tv", ITEM_KIDS).Status == 503);
    world.FailNextSend = new ObjectDisposedException("socket");
    Ok("  and a volume's", Volume("s-kids-tv").Status == 503);
    Ok("  and none of them was sent", world.Sent.Count == before);
    Ok("the next one goes through again", Pause(MAIN, "s-kids-tv").Status == 204);
}

Console.WriteLine();
Console.WriteLine("── Rate limits ────────────────────────────────────────────");
ResetLimits();
{
    var statuses = Enumerable.Range(0, 240).Select(_ => Run(MAIN, c => c.GetHouseholdSessions(null)).Status).ToList();
    var refused = Run(MAIN, c => c.GetHouseholdSessions(null));
    Ok("240 reads a minute are answered", statuses.All(s => s == 200), string.Join(",", statuses.Distinct()));
    Ok("  the 241st is 429", refused.Status == 429, refused.Status.ToString());
    Ok("  with Retry-After", !string.IsNullOrEmpty(refused.RetryAfter));
    Ok("  and only that account is limited", Run(OTHER, c => c.GetHouseholdSessions(null)).Status == 200);
}
ResetLimits();
{
    var before = world.Sent.Count;
    var statuses = Enumerable.Range(0, 60).Select(_ => Pause(MAIN, "s-kids-tv").Status).ToList();
    var refused = Pause(MAIN, "s-kids-tv");
    Ok("60 commands a minute are relayed", statuses.All(s => s == 204), string.Join(",", statuses.Distinct()));
    Ok("  the 61st is 429 and isn't relayed", refused.Status == 429 && world.Sent.Count == before + 60);
}
ResetLimits();

Console.WriteLine();
Console.WriteLine("── What the list sends ────────────────────────────────────");
{
    var json = JsonSerializer.Serialize(HouseholdRemoteSession.From(kidsTv), JsonDefaults.PascalCaseOptions);
    using var doc = JsonDocument.Parse(json);
    var keys = doc.RootElement.EnumerateObject().Select(p => p.Name).ToHashSet();
    var allowed = new HashSet<string>
    {
        "Id", "UserId", "DeviceId", "DeviceName", "Client", "LastActivityDate", "LastPlaybackCheckIn",
        "SupportsMediaControl", "SupportsRemoteControl", "PlayableMediaTypes", "SupportedCommands", "NowPlayingItem", "PlayState",
    };
    Ok("only the remote's fields", keys.IsSubsetOf(allowed), string.Join(",", keys.Except(allowed)));
    Ok("  including everything the phone reads",
        new[] { "Id", "UserId", "DeviceId", "DeviceName", "Client", "LastActivityDate", "SupportsMediaControl", "PlayableMediaTypes", "SupportedCommands" }.All(keys.Contains), json);
    Ok("  never the TV's address", !keys.Contains("RemoteEndPoint"));
    Ok("  ids written as Jellyfin writes them", doc.RootElement.GetProperty("UserId").GetString() == JsonSerializer.Serialize(KIDS, JsonDefaults.PascalCaseOptions).Trim('"'));
    Ok("  media types by name", doc.RootElement.GetProperty("PlayableMediaTypes")[0].GetString() == "Video");
}

Console.WriteLine();
Console.WriteLine("── What the list sends of the title playing ──────────────");
{
    // Jellyfin fills a session's now-playing item with nearly every field (SessionManager.GetItemInfo
    // drops only a few), including the file's path on the server, the overview, provider ids, and
    // the streams with an external subtitle's path and delivery URL. A remote needs the title, the
    // episode and the tracks; the list reads once a second, so the rest is weight as well as a leak.
    var video = new MediaBrowser.Model.Entities.MediaStream { Type = MediaBrowser.Model.Entities.MediaStreamType.Video, Index = 0, Codec = "hevc", Width = 3840, Height = 2160 };
    var audio = new MediaBrowser.Model.Entities.MediaStream
    {
        Type = MediaBrowser.Model.Entities.MediaStreamType.Audio, Index = 1, Codec = "eac3", Profile = "Dolby Digital Plus",
        Language = "eng", Title = "Surround", ChannelLayout = "5.1", Channels = 6, IsDefault = true,
        LocalizedDefault = "Default", LocalizedUndefined = "Undefined", LocalizedLanguage = "English",
        Path = "/media/secret/film.mkv", BitRate = 640000, SampleRate = 48000, Comment = "internal",
    };
    var subtitle = new MediaBrowser.Model.Entities.MediaStream
    {
        Type = MediaBrowser.Model.Entities.MediaStreamType.Subtitle, Index = 3, Codec = "srt", Language = "fre",
        IsExternal = true, IsForced = true, IsHearingImpaired = true, IsOriginal = true,
        LocalizedExternal = "External", LocalizedForced = "Forced", LocalizedHearingImpaired = "SDH",
        LocalizedLanguage = "French", LocalizedOriginal = "Original", LocalizedUndefined = "Undefined",
        Path = "/media/secret/film.fr.srt", DeliveryUrl = "/Videos/x/Subtitles/3/0/Stream.srt?api_key=secret",
        DeliveryMethod = MediaBrowser.Model.Dlna.SubtitleDeliveryMethod.External, IsExternalUrl = false, SupportsExternalStream = true,
    };
    var title = new MediaBrowser.Model.Dto.BaseItemDto
    {
        Id = Guid.NewGuid(), ServerId = "server", Name = "Pilot", Type = BaseItemKind.Episode, MediaType = MediaType.Video,
        SeriesId = Guid.NewGuid(), SeriesName = "The Show", SeasonId = Guid.NewGuid(), SeasonName = "Season 1",
        ParentIndexNumber = 1, IndexNumber = 2, ProductionYear = 2020, RunTimeTicks = 26_000_000_000,
        OfficialRating = "PG", CommunityRating = 7.5f,
        ImageTags = new Dictionary<MediaBrowser.Model.Entities.ImageType, string> { [MediaBrowser.Model.Entities.ImageType.Primary] = "tag" },
        SeriesPrimaryImageTag = "series-tag",
        Path = "/media/secret/film.mkv", Overview = "What happens.", Taglines = new[] { "A tagline" }, Genres = new[] { "Drama" },
        ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "1" }, OriginalTitle = "Original", SortName = "pilot",
        MediaStreams = new[] { video, audio, subtitle },
    };
    var playing = new SessionInfo(sessions, NullLogger.Instance) { Id = "s-playing", UserId = KIDS, DeviceId = "tvOS_playing", Client = "Starkfin tvOS" };
    playing.NowPlayingItem = title;

    var row = HouseholdRemoteSession.From(playing);
    var sent = row.NowPlayingItem;

    // Every settable property outside the allowed list is left as a fresh object has it.
    List<string> Leaks(object trimmed, object fresh, ISet<string> allowed)
        => trimmed.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanWrite && p.GetIndexParameters().Length == 0 && !allowed.Contains(p.Name))
            .Where(p =>
            {
                var a = p.GetValue(trimmed);
                var b = p.GetValue(fresh);
                if (Equals(a, b)) return false;
                if (a is System.Collections.IEnumerable ea && b is System.Collections.IEnumerable eb && a is not string)
                    return ea.Cast<object>().Any() || eb.Cast<object>().Any();
                return true;
            })
            .Select(p => p.Name).ToList();

    var allowedItem = new HashSet<string>
    {
        "Id", "ServerId", "Name", "Type", "MediaType", "IsFolder", "SeriesId", "SeriesName", "SeasonId", "SeasonName",
        "ParentIndexNumber", "IndexNumber", "IndexNumberEnd", "ProductionYear", "RunTimeTicks",
        "OfficialRating", "CommunityRating", "CriticRating", "ImageTags", "BackdropImageTags",
        "ParentBackdropItemId", "ParentBackdropImageTags", "ParentThumbItemId", "ParentThumbImageTag",
        "ParentPrimaryImageItemId", "ParentPrimaryImageTag", "SeriesPrimaryImageTag", "SeriesThumbImageTag",
        "PrimaryImageAspectRatio", "Album", "AlbumId", "AlbumArtist", "Artists", "ChannelId", "ChannelName", "MediaStreams",
    };
    var allowedStream = new HashSet<string>
    {
        "Type", "Index", "Codec", "Profile", "Language", "Title", "Channels", "ChannelLayout",
        "IsDefault", "IsForced", "IsHearingImpaired", "IsExternal", "IsOriginal",
        "LocalizedUndefined", "LocalizedDefault", "LocalizedForced", "LocalizedExternal",
        "LocalizedHearingImpaired", "LocalizedLanguage", "LocalizedOriginal",
    };

    Ok("a playing TV's title is sent", sent != null);
    if (sent != null)
    {
        Ok("  only the remote's fields of it", Leaks(sent, new MediaBrowser.Model.Dto.BaseItemDto(), allowedItem).Count == 0,
            string.Join(",", Leaks(sent, new MediaBrowser.Model.Dto.BaseItemDto(), allowedItem)));
        Ok("  never the file's path, the overview or provider ids", sent.Path == null && sent.Overview == null && sent.ProviderIds == null);
        Ok("  with everything the phone reads", sent.Id == title.Id && sent.Name == "Pilot" && sent.Type == BaseItemKind.Episode
            && sent.SeriesId == title.SeriesId && sent.SeriesName == "The Show" && sent.ParentIndexNumber == 1 && sent.IndexNumber == 2
            && sent.ProductionYear == 2020 && sent.RunTimeTicks == 26_000_000_000 && sent.OfficialRating == "PG"
            && sent.ImageTags[MediaBrowser.Model.Entities.ImageType.Primary] == "tag" && sent.SeriesPrimaryImageTag == "series-tag");
        var streams = sent.MediaStreams ?? Array.Empty<MediaBrowser.Model.Entities.MediaStream>();
        Ok("  the audio and subtitle tracks, not the video", streams.Select(x => x.Index).SequenceEqual(new[] { 1, 3 }),
            string.Join(",", streams.Select(x => x.Index)));
        Ok("  each with only a track's fields", streams.All(x => Leaks(x, new MediaBrowser.Model.Entities.MediaStream(), allowedStream).Count == 0),
            string.Join(";", streams.Select(x => string.Join(",", Leaks(x, new MediaBrowser.Model.Entities.MediaStream(), allowedStream)))));
        Ok("  never a subtitle's path or delivery URL", streams.All(x => x.Path == null && x.DeliveryUrl == null));
        Ok("  named exactly as Jellyfin names them", streams.Length == 2
            && streams[0].DisplayTitle == audio.DisplayTitle && streams[1].DisplayTitle == subtitle.DisplayTitle,
            string.Join(" | ", streams.Select(x => x.DisplayTitle)) + " vs " + audio.DisplayTitle + " | " + subtitle.DisplayTitle);
        Ok("  and the TV's own session is left as it was", playing.NowPlayingItem == title && title.Path != null
            && title.MediaStreams.Length == 3 && subtitle.Path != null && subtitle.DeliveryUrl != null);

        var json = JsonSerializer.Serialize(row, JsonDefaults.PascalCaseOptions);
        Ok("  nor do they reach the JSON", !json.Contains("/media/secret") && !json.Contains("api_key") && !json.Contains("What happens"), json);
    }
    Ok("a TV playing nothing sends no title", HouseholdRemoteSession.From(kidsTv).NowPlayingItem == null);
}

Console.WriteLine("── 1.0.4: quality (SW13); Show on TV stays out ──────────────────");
ResetLimits();
{
    var check = General("SetMaxStreamingBitrate", new Dictionary<string, string> { ["bitrate"] = "8000000", ["Extra"] = "x" });
    Ok("a quality (bitrate) passes the rules", Error(check) == null && Get<GeneralCommandType>(check, "Name") == GeneralCommandType.SetMaxStreamingBitrate, Error(check));
    Ok("  as Bitrate=8000000 and nothing else", Args(check).Count == 1 && Args(check)["Bitrate"] == "8000000");
}
Ok("the highest bitrate an int holds passes", Error(General("SetMaxStreamingBitrate", new Dictionary<string, string> { ["Bitrate"] = "2147483647" })) == null);
foreach (var bad in new[] { "0", "-1", "8.5", "fast", "", "2147483648", "99999999999" })
{
    Ok($"a bitrate of \"{bad}\" doesn't", Error(General("SetMaxStreamingBitrate", new Dictionary<string, string> { ["Bitrate"] = bad })) != null);
}
Ok("a quality without a bitrate doesn't", Error(General("SetMaxStreamingBitrate")) != null);
Ok("DisplayContent (Show on TV, dropped 21 Nov) still doesn't pass the rules, even with a title the TV can see",
    Error(General("DisplayContent", new Dictionary<string, string> { ["ItemId"] = ITEM_KIDS.ToString("N"), ["ItemType"] = "Movie", ["ItemName"] = "x" })) != null);

RemoteGeneralCommandRequest Quality(string bitrate) => new RemoteGeneralCommandRequest
{
    Name = "SetMaxStreamingBitrate",
    Arguments = new Dictionary<string, string> { ["Bitrate"] = bitrate },
};
{
    var before = world.Sent.Count;
    var r = Run(MAIN, c => c.RelayCommand("s-kids-tv", Quality("8000000")));
    Ok("a quality on the Kids TV: 204", r.Status == 204, r.Status + " " + r.Text);
    var sent = world.Sent.Skip(before).ToList();
    Ok("  reaches Jellyfin as SetMaxStreamingBitrate 8000000, with the main account in control", sent.Count == 1 && sent[0].Command is GeneralCommand g
        && g.Name == GeneralCommandType.SetMaxStreamingBitrate && g.Arguments.Count == 1 && g.Arguments["Bitrate"] == "8000000" && g.ControllingUserId == MAIN,
        string.Join(",", sent.Select(s => s.Kind)));
    var zero = Run(MAIN, c => c.RelayCommand("s-kids-tv", Quality("0")));
    Ok("a quality of 0: 400, and nothing more reaches Jellyfin", zero.Status == 400 && world.Sent.Count == before + 1, zero.Status.ToString());
    Ok("another household's TV: 404", Run(MAIN, c => c.RelayCommand("s-other-tv", Quality("8000000"))).Status == 404);
    Ok("a profile's quality: 403 main-account-required", Run(KIDS, c => c.RelayCommand("s-kids-tv", Quality("8000000"))).Refusal == "main-account-required");
}
{
    var before = world.Sent.Count;
    var show = Run(MAIN, c => c.RelayCommand("s-kids-tv", new RemoteGeneralCommandRequest
    {
        Name = "DisplayContent",
        Arguments = new Dictionary<string, string> { ["ItemId"] = ITEM_KIDS.ToString("N"), ["ItemType"] = "Movie", ["ItemName"] = "x" },
    }));
    Ok("DisplayContent on the Kids TV, a title it can see: still 400", show.Status == 400, show.Status + " " + show.Text);
    Ok("  and nothing reaches Jellyfin", world.Sent.Count == before);
}
ResetLimits();

Console.WriteLine();
Console.WriteLine("  " + pass + " passed, " + fails.Count + " failed");
return fails.Count == 0 ? 0 : 1;

/// <summary>A modelled Jellyfin: users, sessions, what each user can see, and what was sent to TVs.</summary>
public class World
{
    public Dictionary<Guid, User> Users = new();
    public List<SessionInfo> Sessions = new();
    public HashSet<(Guid Item, Guid User)> Visible = new();
    public List<(string Kind, string From, string To, object Command)> Sent = new();
    public List<string> ActivityDevices = new();
    public SessionInfo Controller;
    /// <summary>Users Jellyfin won't let play media at all (its GetPlayAccess).</summary>
    public HashSet<Guid> NoPlayback = new();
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
            case "LogSessionActivity":
                W.ActivityDevices.Add((string)args[2]);
                return Task.FromResult(W.Controller);
            case "SendPlayCommand":
            case "SendPlaystateCommand":
            case "SendGeneralCommand":
            {
                // Jellyfin 12.4's SessionManager, in its order. SendPlayCommand is async, so what it
                // throws comes back as a faulted task; SendPlaystateCommand and SendGeneralCommand
                // aren't, so theirs is thrown before any task exists.
                var from = (string)args[0];
                var to = (string)args[1];
                Exception failure = null;
                var target = W.Sessions.FirstOrDefault(s => s.Id == to);
                if (target == null)
                {
                    // GetSessionToRemoteControl, with or without a controlling session.
                    failure = new MediaBrowser.Common.Extensions.ResourceNotFoundException("Session " + to + " not found.");
                }
                else if (m.Name == "SendPlayCommand" && W.NoPlayback.Contains(target.UserId))
                {
                    // "may play media at all" (GetPlayAccess), named by the TV user's name.
                    failure = new ArgumentException(W.Users[target.UserId].Username + " is not allowed to play media.");
                }
                else if (!string.IsNullOrEmpty(from))
                {
                    // AssertCanControl, for a controlling user without "Allow remote control of other
                    // users" (nobody in this model has it): only a session with no user or its own.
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
                    // The TV's socket, or anything else a test makes Jellyfin throw.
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
