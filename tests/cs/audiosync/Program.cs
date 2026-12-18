using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Homestead.Auth;
using Jellyfin.Plugin.Homestead.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Dto;

// ─────────────────────────────────────────────────────────────────────────────
// Homestead (1.0.5, owner, 24 Nov): profiles follow their main account's audio
// settings, "Play default audio track regardless of language" (PlayDefaultAudioTrack) and
// "Preferred audio language" (AudioLanguagePreference), unless a profile changed its own.
//
// First the rule (AudioSettingsSync.Decide), then whole runs against a modelled Jellyfin user
// manager that records every configuration it's asked to write, then a new profile's settings.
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
var asm = typeof(GivenAudioSettings).Assembly;
var sync = asm.GetType("Jellyfin.Plugin.Homestead.Auth.AudioSettingsSync", true);
var valuesType = asm.GetType("Jellyfin.Plugin.Homestead.Auth.AudioValues", true);
object V(bool play, string lang) => Activator.CreateInstance(valuesType, play, lang);
string Decide(object main, object profile, object record, out object newRecord)
{
    var result = sync.GetMethod("Decide", Any).Invoke(null, new[] { main, profile, record });
    var t = result.GetType();
    newRecord = t.GetField("Item2").GetValue(result);
    return t.GetField("Item1").GetValue(result).ToString();
}
string Show(object values) => values == null ? "(none)"
    : valuesType.GetProperty("PlayDefaultAudioTrack").GetValue(values) + "/" + (valuesType.GetProperty("AudioLanguagePreference").GetValue(values) ?? "null");

Console.WriteLine();
Console.WriteLine("── The rule (spec §3) ──────────────────────────────────────────");
{
    var main = V(false, "eng");
    Ok("equal to the main account's: in step, and the record becomes the main's", Decide(main, V(false, "eng"), V(true, null), out var r1) == "InStep" && Show(r1) == "False/eng", Show(r1));
    Ok("  languages compare ignoring case", Decide(main, V(false, "ENG"), null, out _) == "InStep");
    Ok("  and none is the same as empty", Decide(V(true, null), V(true, ""), V(false, "fre"), out _) == "InStep");
    Ok("equal to the record (what Homestead last gave it): it follows, record the main's",
        Decide(main, V(true, "fre"), V(true, "fre"), out var r2) == "Follows" && Show(r2) == "False/eng", Show(r2));
    Ok("neither: the profile's own choice, left alone, the record kept", Decide(main, V(true, "jpn"), V(true, "fre"), out var r3) == "OwnChoice" && Show(r3) == "True/fre", Show(r3));
    Ok("  one value its own is enough (the switch)", Decide(main, V(false, "fre"), V(true, "fre"), out _) == "OwnChoice");
    Ok("first run (no record): Jellyfin's defaults (true, no language) count as following", Decide(main, V(true, null), null, out var r4) == "Follows" && Show(r4) == "False/eng");
    Ok("  and true with an empty language", Decide(main, V(true, ""), null, out _) == "Follows");
    Ok("first run otherwise: its own choice, still no record", Decide(main, V(false, "jpn"), null, out var r5) == "OwnChoice" && r5 == null);
    Ok("first run, value by value: (true, the main's language) under a main of (false, eng) follows",
        Decide(main, V(true, "eng"), null, out var r7) == "Follows" && Show(r7) == "False/eng");
    Ok("  as Homestead's create before 1.0.5 left it: the main's language in another case, the switch at true", Decide(main, V(true, "ENG"), null, out _) == "Follows");
    Ok("  (false, deu) under (false, eng): its own language, its own choice", Decide(main, V(false, "deu"), null, out var r8) == "OwnChoice" && r8 == null);
    Ok("  (true, fre) under (false, eng): its own choice", Decide(main, V(true, "fre"), null, out _) == "OwnChoice");
    Ok("  (false, none) under (true, eng): a switch of its own, its own choice", Decide(V(true, "eng"), V(false, null), null, out _) == "OwnChoice");
    Ok("set back to match the main account: in step, so it follows again", Decide(main, V(false, "eng"), V(true, "fre"), out var r6) == "InStep" && Show(r6) == "False/eng"
        && Decide(V(true, "deu"), V(false, "eng"), r6, out _) == "Follows");
}

// ── Whole runs, with a modelled Jellyfin ────────────────────────────────────────────────

var tempDir = Path.Combine(Path.GetTempPath(), "homestead-audiosync-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(tempDir);
var plugin = new Jellyfin.Plugin.Homestead.Plugin(new StubPaths(tempDir), new StubXml());
var config = plugin.Configuration;

var MAIN = Guid.NewGuid();
var KIDS = Guid.NewGuid();
var TEEN = Guid.NewGuid();
var FRESH = Guid.NewGuid();
var OWN = Guid.NewGuid();
var RETIRED = Guid.NewGuid();
var SHARED = Guid.NewGuid();
var OTHER = Guid.NewGuid();
var OTHERKID = Guid.NewGuid();
var LONER = Guid.NewGuid();
ProfileMapping Row(Guid profile, Guid master, GivenAudioSettings given = null) => new() { ProfileUserId = profile, MasterUserId = master, ProfileName = "p", LastGivenAudio = given };
GivenAudioSettings Given(bool play, string lang) => new() { PlayDefaultAudioTrack = play, AudioLanguagePreference = lang };
config.Mappings.AddRange(new[]
{
    Row(MAIN, MAIN), Row(KIDS, MAIN, Given(true, null)), Row(TEEN, MAIN, Given(true, null)), Row(FRESH, MAIN), Row(OWN, MAIN),
    Row(RETIRED, MAIN), Row(SHARED, MAIN), Row(SHARED, OTHER), Row(OTHER, OTHER), Row(OTHERKID, OTHER),
});
config.RetiredProfileUserIds.Add(RETIRED);

var world = new World();
UserConfiguration Conf(bool play, string lang) => new()
{
    PlayDefaultAudioTrack = play,
    AudioLanguagePreference = lang,
    SubtitleLanguagePreference = "spa",
    EnableNextEpisodeAutoPlay = false,
    HidePlayedInLatest = false,
    OrderedViews = new[] { Guid.NewGuid() },
    MyMediaExcludes = new[] { Guid.NewGuid() },
    CastReceiverId = "cast-1",
};
world.Add(MAIN, "bard", Conf(true, null));
world.Add(KIDS, "bard_kids", Conf(true, null));
world.Add(TEEN, "bard_teen", Conf(true, "jpn"));     // changed its own after Homestead gave it (true, none)
world.Add(FRESH, "bard_fresh", Conf(true, null));    // from before 1.0.5: no record, Jellyfin's defaults
world.Add(OWN, "bard_own", Conf(false, "deu"));      // from before 1.0.5: no record, its own choice
world.Add(RETIRED, "bard_retired", Conf(true, null));
world.Add(SHARED, "bard_shared", Conf(true, null));
world.Add(OTHER, "neighbour", Conf(true, "fre"));
world.Add(OTHERKID, "neighbour_kid", Conf(true, null));
world.Add(LONER, "loner", Conf(true, null));
var users = World.Create<IUserManager>(world);
var log = new ListLogger();

int Run() => ((Task<int>)sync.GetMethod("RunAsync", Any).Invoke(null, new object[] { users, log, default(System.Threading.CancellationToken) })).GetAwaiter().GetResult();
ProfileMapping RowOf(Guid id) => config.Mappings.First(m => m.ProfileUserId == id);
string Values(Guid id) => world.Configs[id].PlayDefaultAudioTrack + "/" + (world.Configs[id].AudioLanguagePreference ?? "null");
string RecordOf(Guid id) => RowOf(id).LastGivenAudio is GivenAudioSettings a ? a.PlayDefaultAudioTrack + "/" + (a.AudioLanguagePreference ?? "null") : "(none)";
string Json(UserConfiguration c) => JsonSerializer.Serialize(c);

Console.WriteLine();
Console.WriteLine("── A run while the main account has Jellyfin's defaults ────────");
{
    var given = Run();
    Ok("only the neighbour's kid (no record, Jellyfin's defaults) is given its own main's French: KIDS and FRESH are in step",
        given == 1 && world.Writes.All(w => w.Id == OTHERKID) && Values(OTHERKID) == "True/fre", given + " " + string.Join(",", world.Writes.Select(w => w.Id)));
    Ok("  FRESH (no record) is now recorded as in step", RecordOf(FRESH) == "True/null", RecordOf(FRESH));
    Ok("  OWN (no record, its own choice) still has no record", RecordOf(OWN) == "(none)");
    Ok("  TEEN keeps its own choice", Values(TEEN) == "True/jpn" && RecordOf(TEEN) == "True/null");
}

Console.WriteLine();
Console.WriteLine("── The main account changes its audio settings ─────────────────");
{
    var kidsBefore = world.Configs[KIDS];
    world.Configs[MAIN].PlayDefaultAudioTrack = false;
    world.Configs[MAIN].AudioLanguagePreference = "eng";
    log.Entries.Clear();
    var given = Run();
    Ok("KIDS and FRESH follow: two profiles given the main's values", given == 2 && Values(KIDS) == "False/eng" && Values(FRESH) == "False/eng",
        given + " " + Values(KIDS) + " " + Values(FRESH));
    Ok("  and their records say so", RecordOf(KIDS) == "False/eng" && RecordOf(FRESH) == "False/eng");
    Ok("a profile changed on its own stays: TEEN", Values(TEEN) == "True/jpn" && RecordOf(TEEN) == "True/null");
    Ok("  and OWN", Values(OWN) == "False/deu" && RecordOf(OWN) == "(none)");
    Ok("the main account itself is never written", !world.Writes.Any(w => w.Id == MAIN || w.Id == OTHER));
    Ok("a retired profile and one two mains claim are left alone", Values(RETIRED) == "True/null" && Values(SHARED) == "True/null"
        && !world.Writes.Any(w => w.Id == RETIRED || w.Id == SHARED));
    Ok("another household's profile follows its own main, not this one", Values(OTHERKID) == "True/fre" && RecordOf(OTHERKID) == "True/fre", Values(OTHERKID));
    Ok("an account outside any household is never written", !world.Writes.Any(w => w.Id == LONER));
    var kidsWrite = world.Writes.Last(w => w.Id == KIDS).Config;
    var expected = JsonSerializer.Deserialize<UserConfiguration>(JsonSerializer.Serialize(kidsBefore));
    expected.PlayDefaultAudioTrack = false;
    expected.AudioLanguagePreference = "eng";
    Ok("only the two values change: every other configuration field is written back as it was", Json(kidsWrite) == Json(expected), Json(kidsWrite));
    var info = log.Entries.Where(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Information).Select(e => e.Text).ToList();
    var debug = log.Entries.Where(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Debug).Select(e => e.Text).ToList();
    Ok("each change is logged by ids", info.Any(t => t.Contains(KIDS.ToString()) && t.Contains(MAIN.ToString())) && info.Any(t => t.Contains(FRESH.ToString())), string.Join(" | ", info));
    Ok("  names only at debug level", !info.Any(t => t.Contains("bard")) && debug.Any(t => t.Contains("bard_kids") && t.Contains("bard")), string.Join(" | ", debug));
    var writes = world.Writes.Count;
    Ok("a second run gives nothing and writes nothing", Run() == 0 && world.Writes.Count == writes);
}

Console.WriteLine();
Console.WriteLine("── Own choices, and setting one back ───────────────────────────");
{
    world.Configs[KIDS].AudioLanguagePreference = "fre";    // the Kids profile picks French itself
    world.Configs[MAIN].AudioLanguagePreference = "ita";
    Run();
    Ok("a profile that chose its own language keeps it when the main changes again", Values(KIDS) == "False/fre" && RecordOf(KIDS) == "False/eng", Values(KIDS));
    Ok("  while one that follows gets the new value", Values(FRESH) == "False/ita" && RecordOf(FRESH) == "False/ita");
    world.Configs[KIDS].AudioLanguagePreference = "ITA";    // set back to match the main
    Run();
    Ok("set back to match the main account: in step, nothing written, recorded", Values(KIDS) == "False/ITA" && RecordOf(KIDS) == "False/ita", RecordOf(KIDS));
    world.Configs[MAIN].PlayDefaultAudioTrack = true;
    Run();
    Ok("  and it follows the main account's next change", Values(KIDS) == "True/ita" && RecordOf(KIDS) == "True/ita", Values(KIDS));
    world.Configs[OWN].PlayDefaultAudioTrack = true;
    world.Configs[OWN].AudioLanguagePreference = "ita";
    Run();
    world.Configs[MAIN].AudioLanguagePreference = null;
    Run();
    Ok("a profile from before 1.0.5 with its own choice follows once it matches the main account", Values(OWN) == "True/null" && RecordOf(OWN) == "True/null", Values(OWN));
}

Console.WriteLine();
Console.WriteLine("── One failure doesn't stop the run ────────────────────────────");
{
    world.Configs[MAIN].AudioLanguagePreference = "swe";
    world.FailFor = FRESH;
    log.Entries.Clear();
    var given = Run();
    world.FailFor = Guid.Empty;
    Ok("a write that throws is logged as a warning (no exception escapes), the rest carry on", given >= 1 && Values(KIDS) == "True/swe"
        && log.Entries.Any(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning && e.Text.Contains(FRESH.ToString())), string.Join(" | ", log.Entries.Select(e => e.Text)));
    Ok("  its record isn't moved", RecordOf(FRESH) == "True/null", RecordOf(FRESH));
    Run();
    Ok("  and the next run gives it the values", Values(FRESH) == "True/swe");
}

Console.WriteLine();
Console.WriteLine("── Each record is saved straight after its write ──────────");
{
    string kidsRecordWhenFreshWritten = null;
    world.OnWrite = id => { if (id == FRESH) kidsRecordWhenFreshWritten = RecordOf(KIDS); };
    world.Configs[MAIN].AudioLanguagePreference = "pol";
    Run();
    world.OnWrite = null;
    Ok("when the next profile is written, the one before already has its record", kidsRecordWhenFreshWritten == "True/pol", kidsRecordWhenFreshWritten);
}

Console.WriteLine();
Console.WriteLine("── A profile changed during the sync is left alone ────────");
{
    var reads = 0;
    world.BeforeRead = id => { if (id == KIDS && ++reads == 2) world.Configs[KIDS].AudioLanguagePreference = "kor"; };
    world.Configs[MAIN].AudioLanguagePreference = "nld";
    log.Entries.Clear();
    var writesBefore = world.Writes.Count;
    Run();
    world.BeforeRead = null;
    Ok("Kids picked Korean between the decision and the write: it isn't written, its record stays", Values(KIDS) == "True/kor" && RecordOf(KIDS) == "True/pol"
        && !world.Writes.Skip(writesBefore).Any(w => w.Id == KIDS), Values(KIDS) + " " + RecordOf(KIDS));
    Ok("  logged by id", log.Entries.Any(e => e.Text.Contains(KIDS.ToString()) && e.Text.Contains("changed during the sync")));
    Ok("  the others still follow", Values(FRESH) == "True/nld");
    Ok("  and next time Kids is its own choice", Run() == 0 && Values(KIDS) == "True/kor");
    world.Configs[KIDS].AudioLanguagePreference = "nld";
    Run();
}

Console.WriteLine();
Console.WriteLine("── Overlapping runs, failures, and stopping ───────────");
{
    // A run held inside a write: a second run meanwhile is skipped (-1).
    using var inWrite = new System.Threading.ManualResetEventSlim();
    using var release = new System.Threading.ManualResetEventSlim();
    world.OnWrite = id => { if (id == KIDS) { inWrite.Set(); release.Wait(5000); } };
    world.Configs[MAIN].AudioLanguagePreference = "por";
    var first = Task.Run(Run);
    inWrite.Wait(5000);
    var second = Run();
    release.Set();
    var firstGiven = first.GetAwaiter().GetResult();
    world.OnWrite = null;
    Ok("a run while another is going is skipped (-1), and the first finishes", second == -1 && firstGiven >= 1, second + " " + firstGiven);

    // An exception out of a run: RunAsync throws, and the gate is free again after it.
    world.Configs[MAIN].AudioLanguagePreference = "fin";
    var throwing = new ListLogger { ThrowOnInformation = true };
    var threw = false;
    try { ((Task<int>)sync.GetMethod("RunAsync", Any).Invoke(null, new object[] { users, throwing, default(System.Threading.CancellationToken) })).GetAwaiter().GetResult(); }
    catch (InvalidOperationException) { threw = true; }
    Ok("a run that throws gives the exception back", threw);
    Ok("  and the next run isn't skipped: the gate was released", Run() == 0);

    // The service: its tick swallows a failure and logs it.
    var serviceLog = new ListLogger<AudioSettingsSyncService> { ThrowOnInformation = true };
    var service = new AudioSettingsSyncService(users, serviceLog);
    var trigger = typeof(AudioSettingsSyncService).GetMethod("Trigger", Any);
    world.Configs[MAIN].AudioLanguagePreference = "hun";
    var tick = (Task)trigger.Invoke(service, null);
    var tickFailed = false;
    try { tick.GetAwaiter().GetResult(); } catch { tickFailed = true; }
    Ok("the service's tick swallows a failure and logs it as an error", !tickFailed && tick.IsCompletedSuccessfully
        && serviceLog.Entries.Any(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Error), string.Join(" | ", serviceLog.Entries.Select(e => e.Text)));
    service.Dispose();
    Run();

    // Stopping: the run going is cancelled between profiles and waited for.
    var stopLog = new ListLogger<AudioSettingsSyncService>();
    var stopping = new AudioSettingsSyncService(users, stopLog);
    inWrite.Reset();
    release.Reset();
    world.OnWrite = id => { if (id == KIDS) { inWrite.Set(); release.Wait(5000); } };
    world.Configs[MAIN].AudioLanguagePreference = "ces";
    var running = (Task)trigger.Invoke(stopping, null);
    inWrite.Wait(5000);
    var stop = stopping.StopAsync(default);
    Ok("  StopAsync waits while the write is going", !stop.IsCompleted);
    release.Set();
    stop.GetAwaiter().GetResult();
    world.OnWrite = null;
    Ok("stopping waits for the run going, which stops before the next profile", running.IsCompleted && Values(KIDS) == "True/ces" && Values(FRESH) != "True/ces",
        Values(KIDS) + " " + Values(FRESH));
    Ok("  and a stopped service starts no new run", ((Task)trigger.Invoke(stopping, null)).IsCompleted && Values(FRESH) != "True/ces");
    stopping.Dispose();
    Run();
    Ok("  the next run (after a restart) brings the rest", Values(FRESH) == "True/ces");
}

Console.WriteLine();
Console.WriteLine("── A new profile starts with the main account's values ─────────");
{
    var master = Conf(false, "eng");
    master.SubtitleLanguagePreference = "eng";
    var made = (UserConfiguration)sync.GetMethod("NewProfileConfiguration", Any).Invoke(null, new object[] { master });
    Ok("both audio values are the main account's", !made.PlayDefaultAudioTrack && made.AudioLanguagePreference == "eng");
    Ok("  with the subtitle preferences as before, and no local password", made.SubtitleLanguagePreference == "eng" && made.SubtitleMode == master.SubtitleMode && !made.EnableLocalPassword);
    var record = (GivenAudioSettings)sync.GetMethod("ToRecord", Any).Invoke(null, new[] { sync.GetMethod("Of", Any, null, new[] { typeof(UserConfiguration) }, null).Invoke(null, new object[] { made }) });
    Ok("  recorded as given", !record.PlayDefaultAudioTrack && record.AudioLanguagePreference == "eng");
    var src = File.ReadAllText(Path.Combine(RepoRoot(), "Controllers", "ProfilesController.cs"));
    Ok("Homestead's create uses it and records it on the new row", src.Contains("Auth.AudioSettingsSync.NewProfileConfiguration(masterConfig)")
        && src.Contains("LastGivenAudio = givenAudio"));
    world.Configs[OTHER].PlayDefaultAudioTrack = false;   // the neighbour turns the switch off, keeping French
    Run();
    var rowsBefore = config.Mappings.Count;
    var pc = new Jellyfin.Plugin.Homestead.Controllers.ProfilesController(users, World.Create<MediaBrowser.Controller.Session.ISessionManager>(world),
        World.Create<MediaBrowser.Controller.Devices.IDeviceManager>(world), World.Create<ILibraryManager>(world),
        World.Create<MediaBrowser.Common.Net.INetworkManager>(world), Microsoft.Extensions.Logging.Abstractions.NullLogger<Jellyfin.Plugin.Homestead.Controllers.ProfilesController>.Instance);
    var http = new Microsoft.AspNetCore.Http.DefaultHttpContext
    {
        User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
            new[] { new System.Security.Claims.Claim("Jellyfin-UserId", OTHER.ToString()) }, "test")),
    };
    http.Connection.RemoteIpAddress = System.Net.IPAddress.Parse("203.0.113.7");
    http.Request.Headers["Authorization"] = "MediaBrowser Client=\"Homestead\", Device=\"phone\", DeviceId=\"phone-1\", Version=\"1.0\", Token=\"t\"";
    pc.ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext { HttpContext = http };
    var created = pc.CreateProfile(new Jellyfin.Plugin.Homestead.Models.CreateProfileRequest { ProfileName = "newkid", AvatarColor = "#00A4DC" }).GetAwaiter().GetResult();
    var createdStatus = (created.Result as Microsoft.AspNetCore.Mvc.ObjectResult)?.StatusCode ?? (created.Result == null ? 200 : -1);
    var newRow = config.Mappings.FirstOrDefault(m => m.ProfileName == "newkid");
    Ok("CreateProfile, driven end to end, makes the profile (setup)", createdStatus == 200 && newRow != null && config.Mappings.Count == rowsBefore + 1,
        createdStatus + " " + (created.Result as Microsoft.AspNetCore.Mvc.ObjectResult)?.Value);
    if (newRow != null)
    {
        Ok("  its account has the main account's two values (false, fre)", Values(newRow.ProfileUserId) == "False/fre", Values(newRow.ProfileUserId));
        Ok("  recorded on its row as given", RecordOf(newRow.ProfileUserId) == "False/fre", RecordOf(newRow.ProfileUserId));
        var writes = world.Writes.Count;
        Run();
        Ok("  and the next sync finds it in step: nothing written", !world.Writes.Skip(writes).Any(w => w.Id == newRow.ProfileUserId));
    }
    var copy = new ProfileMapping { LastGivenAudio = Given(false, "eng") }.CopyForReading();
    Ok("the record is copied for reading, not shared", copy.LastGivenAudio != null && copy.LastGivenAudio.AudioLanguagePreference == "eng");
}

Console.WriteLine();
Console.WriteLine("── When it runs ────────────────────────────────────────────────");
{
    var service = asm.GetType("Jellyfin.Plugin.Homestead.Auth.AudioSettingsSyncService", true);
    Ok("a minute after start, then every 5 minutes", (TimeSpan)service.GetField("StartDelay", Any).GetValue(null) == TimeSpan.FromMinutes(1)
        && (TimeSpan)service.GetField("Interval", Any).GetValue(null) == TimeSpan.FromMinutes(5));
    var registrator = File.ReadAllText(Path.Combine(RepoRoot(), "Configuration", "PluginServiceRegistrator.cs"));
    Ok("  registered as a hosted service", registrator.Contains("AddHostedService<AudioSettingsSyncService>()"));
}

Console.WriteLine();
Console.WriteLine("  " + pass + " passed, " + fails.Count + " failed");
return fails.Count == 0 ? 0 : 1;

static string RepoRoot()
{
    var d = new DirectoryInfo(AppContext.BaseDirectory);
    while (d != null && !File.Exists(Path.Combine(d.FullName, "Jellyfin.Plugin.Homestead.csproj"))) d = d.Parent;
    return d?.FullName ?? throw new InvalidOperationException("no repository root");
}

/// <summary>A modelled Jellyfin user manager: users, their configurations, and every configuration written.</summary>
public class World
{
    public Dictionary<Guid, User> Users = new();
    public Dictionary<Guid, UserConfiguration> Configs = new();
    public List<(Guid Id, UserConfiguration Config)> Writes = new();
    public Guid FailFor;
    public Action<Guid> BeforeRead;
    public Action<Guid> OnWrite;

    public void Add(Guid id, string name, UserConfiguration config)
    {
        var u = (User)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(User));
        typeof(User).GetProperty("Username").SetValue(u, name);
        typeof(User).GetProperty("Id").SetValue(u, id);
        Users[id] = u;
        Configs[id] = config;
    }

    public static UserConfiguration Clone(UserConfiguration c) => JsonSerializer.Deserialize<UserConfiguration>(JsonSerializer.Serialize(c));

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
            case "GetUserDto":
            {
                var u = (User)args[0];
                W.BeforeRead?.Invoke(u.Id);
                if (!W.Configs.ContainsKey(u.Id)) W.Configs[u.Id] = new UserConfiguration();
                return new UserDto
                {
                    Id = u.Id,
                    Name = u.Username,
                    Configuration = World.Clone(W.Configs[u.Id]),
                    Policy = new MediaBrowser.Model.Users.UserPolicy { AuthenticationProviderId = u.AuthenticationProviderId ?? "x", PasswordResetProviderId = "x" },
                };
            }
            case "CreateUserAsync":
            {
                var nu = new User((string)args[0], "Jellyfin.Server.Implementations.Users.DefaultAuthenticationProvider", "x");
                W.Users[nu.Id] = nu;
                W.Configs[nu.Id] = new UserConfiguration();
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
            case "UpdateConfigurationAsync":
            {
                var target = (Guid)args[0];
                W.OnWrite?.Invoke(target);
                if (target == W.FailFor) return Task.FromException(new InvalidOperationException("database is locked"));
                var written = World.Clone((UserConfiguration)args[1]);
                W.Writes.Add((target, written));
                W.Configs[target] = World.Clone(written);
                return Task.CompletedTask;
            }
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

public class ListLogger : Microsoft.Extensions.Logging.ILogger
{
    public List<(Microsoft.Extensions.Logging.LogLevel Level, string Text)> Entries = new();
    /// <summary>Throws from every Information line: a failure outside the per-profile catch.</summary>
    public bool ThrowOnInformation;
    public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel level) => true;
    public void Log<TState>(Microsoft.Extensions.Logging.LogLevel level, Microsoft.Extensions.Logging.EventId id, TState state, Exception error, Func<TState, Exception, string> formatter)
    {
        lock (Entries) Entries.Add((level, formatter(state, error)));
        if (ThrowOnInformation && level == Microsoft.Extensions.Logging.LogLevel.Information) throw new InvalidOperationException("log sink failed");
    }
}

public class ListLogger<T> : ListLogger, Microsoft.Extensions.Logging.ILogger<T>
{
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
