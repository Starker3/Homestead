using System.Linq;
using System;
using System.Reflection;

// Locate the repository root by walking up from this binary until the plugin's project
// file appears. This was a hardcoded absolute path, so these harnesses could only run on
// one machine — they failed on the first CI run.
static string RepoRoot()
{
    var d = new System.IO.DirectoryInfo(AppContext.BaseDirectory);
    while (d != null && !System.IO.File.Exists(System.IO.Path.Combine(d.FullName, "Jellyfin.Plugin.Homestead.csproj")))
        d = d.Parent;
    if (d == null) throw new InvalidOperationException("Could not find the repository root.");
    return d.FullName;
}
static string RepoPath(params string[] parts)
{
    var all = new System.Collections.Generic.List<string> { RepoRoot() };
    all.AddRange(parts);
    return System.IO.Path.Combine(all.ToArray());
}

// Exercises the pure decision helpers against the compiled plugin:
//   - the cross-account (Homestead) switch matrix         — issue #13
//   - switcher-preference resolution and migration      — issues #8 / #14

// Which build of the plugin to load. This harness's own output sits in
// bin/Release/<tfm>/, so its folder name IS the framework the csproj resolved — there is
// no second place to keep in step, and it cannot say net9.0 while the <Reference> that
// compiled it pointed at net10.0. tests/run.sh cs10 runs the whole set against net10.0.
var tfm = new System.IO.DirectoryInfo(AppContext.BaseDirectory.TrimEnd(
    System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar)).Name;

var asm = Assembly.LoadFrom(RepoPath("bin", "Release", tfm, "Jellyfin.Plugin.Homestead.dll"));
var baseType = asm.GetType("Jellyfin.Plugin.Homestead.Controllers.ProfilesBaseController", true);
var mappingType = asm.GetType("Jellyfin.Plugin.Homestead.Configuration.ProfileMapping", true);

const BindingFlags Flags = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
var canSkip = baseType.GetMethod("CanSkipPin", Flags)
    ?? throw new Exception("CanSkipPin not found");

object MakeMapping(bool hasPin, bool ownLanBypass)
{
    var m = Activator.CreateInstance(mappingType);
    mappingType.GetProperty("PinHash").SetValue(m, hasPin ? "pbkdf2.sha256$150000$c2FsdA==$aGFzaA==" : null);
    mappingType.GetProperty("BypassPinOnLocalNetwork").SetValue(m, ownLanBypass);
    return m;
}

object MakePrefMapping(bool? ask)
{
    var m = Activator.CreateInstance(mappingType);
    mappingType.GetProperty("AskOnStartup").SetValue(m, ask);
    return m;
}

// 1.1.19: only "Who's Watching? on start" is left. The switcher location and
// Bonfire's 1.3.1 "switcher mode" are gone; an account's own choice beats the default.
var askOf = asm.GetType("Jellyfin.Plugin.Homestead.Configuration.StartupPrompt", true).GetMethod("AskOnStartup", Flags)
    ?? throw new Exception("StartupPrompt.AskOnStartup not found");
bool Ask(object mapping, bool defaultAsk = true) => (bool)askOf.Invoke(null, new object[] { mapping, defaultAsk });

bool Skip(object mapping, bool isLocal, bool allowed = true)
    => (bool)canSkip.Invoke(null, new object[] { mapping, isLocal, allowed });

int pass = 0, fail = 0;
void Check(string name, object actual, object expected)
{
    if (Equals(actual, expected)) { pass++; Console.WriteLine($"  PASS  {name}"); }
    else { fail++; Console.WriteLine($"  FAIL  {name} — expected {expected}, got {actual}"); }
}

// There is no cross-household entry, so there is no LAN-consent matrix. What there is is a profile's own
// "skip the PIN on the home network" setting.
Console.WriteLine("PIN skip on the home network (own household only)");
Console.WriteLine("--------------------------------------------------");

foreach (var ownBypass in new[] { false, true })
foreach (var isLocal in new[] { false, true })
{
    var m = MakeMapping(hasPin: true, ownLanBypass: ownBypass);
    var label = $"ownBypass={ownBypass,-5} local={isLocal,-5}";
    Check($"{label} -> skipPin", Skip(m, isLocal), ownBypass && isLocal);
}
Check("null mapping -> skipPin", Skip(null, true), false);
// With the server setting off, nothing skips a PIN, whatever the profile's flag.
foreach (var ownBypass in new[] { false, true })
foreach (var isLocal in new[] { false, true })
    Check($"setting off, ownBypass={ownBypass} local={isLocal} -> never skips",
        Skip(MakeMapping(hasPin: true, ownLanBypass: ownBypass), isLocal, allowed: false), false);

Console.WriteLine();
Console.WriteLine("Who's Watching? on start (1.1.19: the only switcher preference left)");
Console.WriteLine("-------------------------------------------------------------------");
{
    Check("no mapping -> the default", Ask(null, true), true);
    Check("no mapping -> the administrator's default", Ask(null, false), false);
    Check("unchosen -> the administrator's default", Ask(MakePrefMapping(null), false), false);
    Check("own choice beats the default (on)", Ask(MakePrefMapping(true), false), true);
    Check("own choice beats the default (off)", Ask(MakePrefMapping(false), true), false);
    Check("SwitcherLocations and SwitcherModes are gone",
        asm.GetType("Jellyfin.Plugin.Homestead.Configuration.SwitcherLocations") == null
        && asm.GetType("Jellyfin.Plugin.Homestead.Configuration.SwitcherModes") == null, true);
    Check("a profile row has no switcher location or mode",
        mappingType.GetProperty("SwitcherLocation") == null && mappingType.GetProperty("SwitcherMode") == null, true);
    Check("the settings have no default switcher location",
        asm.GetType("Jellyfin.Plugin.Homestead.Configuration.PluginConfiguration", true).GetProperty("DefaultSwitcherLocation") == null, true);
}

Console.WriteLine();
Console.WriteLine("Image format gate (DecodeImageDataUrl)");
Console.WriteLine("--------------------------------------");
{
    // Non-public instance method, and the controller cannot be constructed here, so it is
    // invoked against an uninitialised instance — it touches only its arguments and _logger.
    var ctrlType = asm.GetType("Jellyfin.Plugin.Homestead.Controllers.ProfilesController", true);
    var instance = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(ctrlType);

    // The reject paths log, and _logger is null on an uninitialised object — a readonly
    // field, so it has to be set through reflection.
    baseType.GetField("_logger", BindingFlags.Instance | BindingFlags.NonPublic)!
        .SetValue(instance, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);

    var decode = baseType.GetMethod("DecodeImageDataUrl",
        BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

    string? ExtensionFor(string dataUrl)
    {
        var r = decode.Invoke(instance, new object[] { dataUrl, "test" });
        if (r == null) return null;
        var ty = r.GetType();
        // Nullable<ValueTuple>: unwrap, then read Item2.
        var inner = ty.GetProperty("Value")?.GetValue(r) ?? r;
        return (string)inner.GetType().GetField("Item2").GetValue(inner);
    }

    // Each format's own file signature: since 1.1.0 the bytes must be
    // what the header says.
    string B64(params byte[] b) => Convert.ToBase64String(b);
    var pngSig = B64(0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A);
    Check("png accepted", ExtensionFor("data:image/png;base64," + pngSig), ".png");
    Check("jpeg accepted", ExtensionFor("data:image/jpeg;base64," + B64(0xFF, 0xD8, 0xFF, 0xE0)), ".jpg");
    Check("webp accepted", ExtensionFor("data:image/webp;base64," + B64(System.Text.Encoding.ASCII.GetBytes("RIFF\0\0\0\0WEBP"))), ".webp");
    Check("gif accepted", ExtensionFor("data:image/gif;base64," + B64(System.Text.Encoding.ASCII.GetBytes("GIF89a"))), ".gif");
    Check("png header, other bytes REJECTED", ExtensionFor("data:image/png;base64,AA=="), null);

    // The point of the gate: an unknown type must be refused, not silently stored as .jpg
    // and then served back as image/jpeg from our own origin.
    Check("svg REJECTED", ExtensionFor("data:image/svg+xml;base64,AA=="), null);
    Check("svg (unencoded) REJECTED", ExtensionFor("data:image/svg+xml,<svg onload=alert(1)>"), null);
    Check("unknown type REJECTED", ExtensionFor("data:image/x-icon;base64,AA=="), null);
    Check("not a data url REJECTED", ExtensionFor("https://example.com/a.png"), null);
    Check("bad base64 REJECTED", ExtensionFor("data:image/png;base64,!!!not-base64!!!"), null);
}

// ── The rate limit says how long the wait actually is ───────────────────────
//
// Every 429 used to end "please try again in 15 minutes". Fifteen is the width of the
// window, not the wait: the limiter slides, freeing a slot when its oldest counted
// attempt ages out, so somebody who mistyped a PIN five times over a quarter of an hour
// is usually about a minute from another go. The old number was not a safe over-estimate
// either — it was a different quantity that happened to be printed where a wait belonged.
Console.WriteLine();
Console.WriteLine("Rate limit: the wait quoted is the wait enforced");
{
    var rlType = asm.GetType("Jellyfin.Plugin.Homestead.Controllers.RateLimiter", true);
    const BindingFlags Any = BindingFlags.Static | BindingFlags.Instance
                           | BindingFlags.NonPublic | BindingFlags.Public;

    var ctor = rlType.GetConstructor(Any, null, new[] { typeof(int), typeof(int) }, null);
    var isLimited = rlType.GetMethod("IsRateLimited", Any);
    var record = rlType.GetMethod("RecordFailure", Any);
    var retryAfter = rlType.GetMethod("RetryAfter", Any);
    var describe = rlType.GetMethod("DescribeWait", Any);

    if (ctor == null || retryAfter == null || describe == null)
    {
        fail++;
        Console.WriteLine("  FAIL  RateLimiter.RetryAfter/DescribeWait do not exist");
    }
    else
    {
        // 3 attempts per 15 minutes, so the third failure is the one that locks.
        var limiter = ctor.Invoke(new object[] { 3, 15 });

        Check("not limited before the threshold", (bool)isLimited.Invoke(limiter, new object[] { "ip" }), false);
        Check("and nothing to wait for", (TimeSpan)retryAfter.Invoke(limiter, new object[] { "ip" }), TimeSpan.Zero);

        for (var i = 0; i < 3; i++) record.Invoke(limiter, new object[] { "ip" });

        Check("limited at the threshold", (bool)isLimited.Invoke(limiter, new object[] { "ip" }), true);

        var wait = (TimeSpan)retryAfter.Invoke(limiter, new object[] { "ip" });
        // All three attempts were a moment ago, so the wait is the full window minus
        // that moment — just under fifteen minutes, and never more.
        Check("the wait is inside the window", wait > TimeSpan.FromMinutes(14) && wait <= TimeSpan.FromMinutes(15), true);

        // The point of the whole change: the number is derived, not the constant 15.
        Check("the wait is not simply the window", wait != TimeSpan.FromMinutes(15), true);

        Check("an unknown caller waits for nothing",
            (TimeSpan)retryAfter.Invoke(limiter, new object[] { "someone-else" }), TimeSpan.Zero);

        // How it reads. "in 0 minutes" was the failure mode worth naming.
        Check("under a minute reads in seconds",
            (string)describe.Invoke(null, new object[] { TimeSpan.FromSeconds(40) }), "in 40 seconds");
        Check("a whole minute reads as one",
            (string)describe.Invoke(null, new object[] { TimeSpan.FromSeconds(60) }), "in a minute");
        Check("minutes round up rather than down",
            (string)describe.Invoke(null, new object[] { TimeSpan.FromSeconds(61) }), "in 2 minutes");
        Check("nothing left to wait is never \"0 minutes\"",
            (string)describe.Invoke(null, new object[] { TimeSpan.Zero }), "in a moment");
    }
}

// ── A configuration import must not be able to wipe the server ──────────────
//
// PluginConfiguration initialises every list it owns to an empty list. So a body that
// fails to bind does not arrive as null and does not throw: it arrives as a pristine
// default, and an import that writes it field by field would replace every profile,
// device and Homestead with nothing while reporting success. A camelCase file, a
// truncated download, or an object from any other tool would all do it.
//
// The endpoint therefore reads properties off the JSON explicitly and case-insensitively,
// so "the file did not contain this" is distinguishable from "the file contained an
// empty list". These assertions are on that distinction.
Console.WriteLine();
Console.WriteLine("Configuration import: absence is not emptiness");
{
    const BindingFlags Any = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    var tryProp = baseType.GetMethod("TryProperty", Any);
    // 1.1.21: Read has an overload that also says where reading failed; this is the plain one.
    var read = baseType.GetMethods(Any).FirstOrDefault(m => m.Name == "Read" && m.GetParameters().Length == 1);

    if (tryProp == null || read == null)
    {
        fail++;
        Console.WriteLine("  FAIL  TryProperty/Read do not exist — an import can still wipe the configuration");
    }
    else
    {
        object[] Args(string json, string name)
        {
            var doc = System.Text.Json.JsonDocument.Parse(json);
            return new object[] { doc.RootElement, name, null };
        }

        bool Has(string json, string name)
        {
            var args = Args(json, name);
            return (bool)tryProp.Invoke(null, args);
        }

        Check("a present property is found",
            Has("{\"Mappings\":[]}", "Mappings"), true);
        Check("an absent property is not invented",
            Has("{\"Mappings\":[]}", "KnownDevices"), false);

        // An export that round-trips through another tool arrives camelCased, and binding
        // by exact case would call it an empty configuration.
        Check("camelCase is matched",
            Has("{\"mappings\":[]}", "Mappings"), true);
        Check("SCREAMING case is matched",
            Has("{\"MAPPINGS\":[]}", "Mappings"), true);

        // An empty list is present. That is a real instruction — "this household has no
        // profiles" — and must not be confused with the file not mentioning them.
        Check("an empty list still counts as present",
            Has("{\"Mappings\":[]}", "Mappings"), true);

        Check("a non-object body has no properties",
            Has("[1,2,3]", "Mappings"), false);
        Check("a string body has no properties",
            Has("\"nonsense\"", "Mappings"), false);

        // Read<T> must swallow malformed input rather than throwing out of the endpoint.
        var cfgType = asm.GetType("Jellyfin.Plugin.Homestead.Configuration.PluginConfiguration", true);
        var readCfg = read.MakeGenericMethod(cfgType);
        var good = System.Text.Json.JsonDocument.Parse("{\"MaxProfilesPerUser\":9}").RootElement;
        var parsed = readCfg.Invoke(null, new object[] { good });
        Check("a well-formed configuration reads back",
            parsed == null ? -1 : (int)cfgType.GetProperty("MaxProfilesPerUser").GetValue(parsed), 9);

        var wrong = System.Text.Json.JsonDocument.Parse("{\"MaxProfilesPerUser\":\"not a number\"}").RootElement;
        object bad = "threw";
        try { bad = readCfg.Invoke(null, new object[] { wrong }); }
        catch (TargetInvocationException) { bad = "threw"; }
        Check("a malformed value returns null instead of throwing", bad, null);
    }
}


Console.WriteLine();
Console.WriteLine("── One rule for /switch, /verify-pin and /list (Homestead) ─");

// EvaluateSwitch places the target in the caller's own household, or not (401).
var evalSwitch = baseType.GetMethod("EvaluateSwitch", Flags);
Check("there is one rule for /switch, /verify-pin and /list", evalSwitch != null, true);

if (evalSwitch != null)
{
    var mine = Guid.NewGuid();
    var theirs = Guid.NewGuid();
    var stranger = Guid.NewGuid();
    var myKid = Guid.NewGuid();
    var theirKid = Guid.NewGuid();
    var strangersKid = Guid.NewGuid();

    object Row(Guid profile, Guid master)
    {
        var m = Activator.CreateInstance(mappingType);
        mappingType.GetProperty("ProfileUserId").SetValue(m, profile);
        mappingType.GetProperty("MasterUserId").SetValue(m, master);
        return m;
    }

    var listType = typeof(System.Collections.Generic.List<>).MakeGenericType(mappingType);
    var rows = (System.Collections.IList)Activator.CreateInstance(listType);
    foreach (var (p, m) in new[] { (mine, mine), (theirs, theirs), (myKid, mine), (theirKid, theirs), (strangersKid, stranger) })
        rows.Add(Row(p, m));
    string Outcome(Guid target)
    {
        var r = evalSwitch.Invoke(null, new object[] { rows, mine, target });
        var ty = r.GetType();
        return (bool)ty.GetProperty("Unauthorized").GetValue(r) ? "unauthorized" : "own";
    }

    Check("my own profile", Outcome(myKid), "own");
    Check("my own account", Outcome(mine), "own");
    Check("a household an old link named: refused as any other (1.1.6)", Outcome(theirs), "unauthorized");
    Check("  and its profile", Outcome(theirKid), "unauthorized");
    Check("there is no link input any more", evalSwitch.GetParameters().Length, 3);
    Check("a household I am not linked to", Outcome(strangersKid), "unauthorized");
    Check("an id nobody knows", Outcome(Guid.NewGuid()), "unauthorized");
}

var controllerSrc = System.IO.File.ReadAllText(RepoPath("Controllers", "ProfilesController.cs"))
    .Replace("\r\n", "\n");
// Homestead: /switch and /verify-pin go through EvaluateCallerSwitch,
// which refuses sub-profile callers and cross-household targets and otherwise returns
// EvaluateSwitch's answer unchanged.
var homesteadBaseSrc = System.IO.File.ReadAllText(RepoPath("Controllers", "ProfilesBaseController.cs")).Replace("\r\n", "\n");
Check("EvaluateCallerSwitch defers to it",
    homesteadBaseSrc.Contains("return EvaluateSwitch(mappings, callerId, targetId);"), true);
Check("/switch uses it",
    controllerSrc.Contains("var rules = EvaluateCallerSwitch(config.Mappings, currentUserId, request.ProfileId);")
    && controllerSrc.Contains("return Unauthorized(\"Unauthorized profile switch attempt.\");"), true);
Check("/verify-pin uses it",
    controllerSrc.Contains("return Unauthorized(\"Unauthorized profile PIN verification.\");")
    && System.Text.RegularExpressions.Regex.Matches(controllerSrc, @"EvaluateCallerSwitch\(").Count >= 3, true);
Check("/list drops what /switch would refuse, and marks what it cannot open",
    controllerSrc.Contains(".Where(x => !x.Rules.Unauthorized)")
    && controllerSrc.Contains("CanOpen = x.Rules.Forbidden == null,"), true);
Check("/list sends a profile's restrictions to its own master only",
    controllerSrc.Contains("EnabledFolders = ownerView ? (m.EnabledFolders ?? new List<Guid>()) : new List<Guid>(),"), true);
Check("1.1.19: /list sends no device allowlist", controllerSrc.Contains("AllowedDeviceIds"), false);

Console.WriteLine();
Console.WriteLine("── No links between households ──────────────────────────────");

// No household link code is made or kept.
Check("no Homestead code is made any more", controllerSrc.Contains("GenerateSecureCode") || homesteadBaseSrc.Contains("GenerateSecureCode"), false);
// 1.1.19: and the refusing routes are removed too.
Check("no links/ routes are left", controllerSrc.Contains("\"links/"), false);


Console.WriteLine();
Console.WriteLine("── A limit holds under parallel requests ───────────────────────");

// Checking and then recording left the whole PIN verification in between, so a burst of
// parallel requests all passed the check before any failure was counted.
var limiterType = asm.GetType("Jellyfin.Plugin.Homestead.Controllers.RateLimiter", true);
var tryBegin = limiterType.GetMethod("TryBegin", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
Check("attempts can be counted and checked in one step", tryBegin != null, true);
if (tryBegin != null)
{
    var ctor = limiterType.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).First();
    var limiter = ctor.Invoke(new object[] { 5, 15 });
    var admitted = 0;
    System.Threading.Tasks.Parallel.For(0, 64, _ =>
    {
        if ((bool)tryBegin.Invoke(limiter, new object[] { "one-key" })) System.Threading.Interlocked.Increment(ref admitted);
    });
    Check("64 parallel attempts against a limit of five admit five", admitted, 5);
}

Console.WriteLine();
Console.WriteLine("── What a profile is called ────────────────────────────────────");

// Nothing checked the name: null threw a 500, empty created an account called
// "master_", and a character Jellyfin refuses in a username failed as a 500 with no text.
var validateName = baseType.GetMethod("ValidateProfileName", Flags);
Check("names are validated", validateName != null, true);
if (validateName != null)
{
    bool Accepts(string n) => validateName.Invoke(null, new object[] { n }) == null;
    Check("an ordinary name", Accepts("Kids"), true);
    Check("with a space and an apostrophe", Accepts("Mum's TV"), true);
    Check("in another script", Accepts("Élodie"), true);
    Check("no name", Accepts(null), false);
    Check("only spaces", Accepts("   "), false);
    Check("markup", Accepts("<b>kids</b>"), false);
    Check("a slash", Accepts("kids/tv"), false);
    Check("thirty-three characters", Accepts(new string('a', 33)), false);
}

var validPin = baseType.GetMethod("IsValidPin", Flags);
Check("PINs are validated in one place", validPin != null, true);
if (validPin != null)
{
    Check("four ASCII digits", (bool)validPin.Invoke(null, new object[] { "0123" }), true);
    // char.IsDigit says yes to these, and no television remote can type them.
    Check("Arabic-Indic digits", (bool)validPin.Invoke(null, new object[] { "٠١٢٣" }), false);
    Check("nine digits", (bool)validPin.Invoke(null, new object[] { "123456789" }), false);
}

Console.WriteLine();
Console.WriteLine("── Pictures from outside the server ────────────────────────────");

// /list never shows another household, so every picture listed is the caller's own
// household's and needs no filter.
Check("/list never lists another household's pictures",
    asm.GetType("Jellyfin.Plugin.Homestead.Controllers.ProfilesController", true).GetMethod("ImageForViewer", Flags) == null
    && controllerSrc.Contains("var linkedId = masterUserId;") && !controllerSrc.Contains("GetLinkedMasterUserIds"), true);

Console.WriteLine();
Console.WriteLine("── Smaller things ──────────────────────────────────────────────");

Check("the sessions page survives a duplicated mapping",
    controllerSrc.Contains(".GroupBy(m => m.ProfileUserId)\n                .ToDictionary(g => g.Key, g => g.First());"), true);
Check("profile creation is one at a time, so the limit holds",
    controllerSrc.Contains("await CreateGate.WaitAsync().ConfigureAwait(false);"), true);
Check("every master-PIN check on an edit is limited",
    !controllerSrc.Contains("VerifyPinAndUpgrade(request.MasterPin"), true);


Console.WriteLine();
Console.WriteLine("── Picture quality ─────────────────────────────────────────────");

// The byte limit a saved picture must fit in follows the administrator's setting, and the
// avatar list tells the browser what size to render at. Standard is what every picture was
// before the setting existed, so an upgrade changes nothing until somebody chooses.
var iqType = asm.GetType("Jellyfin.Plugin.Homestead.Configuration.ImageQualities");
Check("there are picture quality tiers", iqType != null, true);
if (iqType != null)
{
    var forTier = iqType.GetMethod("For", Flags);
    var normalizeTier = iqType.GetMethod("Normalize", Flags);
    int Bytes(string q) { var s = forTier.Invoke(null, new object[] { q }); return (int)s.GetType().GetProperty("MaxBytes").GetValue(s); }
    int Size(string q) { var s = forTier.Invoke(null, new object[] { q }); return (int)s.GetType().GetProperty("MasterSize").GetValue(s); }

    Check("standard is the 512-pixel, 2 MB picture of every earlier release", (Size("standard"), Bytes("standard")), (512, 2 * 1024 * 1024));
    Check("high is 1024 pixels, 4 MB", (Size("high"), Bytes("high")), (1024, 4 * 1024 * 1024));
    Check("maximum is 2048 pixels, 8 MB", (Size("maximum"), Bytes("maximum")), (2048, 8 * 1024 * 1024));
    Check("an unknown name is standard", normalizeTier.Invoke(null, new object[] { "ultra" }), "standard");
    Check("so is none", normalizeTier.Invoke(null, new object[] { null }), "standard");

    var cfgType2 = asm.GetType("Jellyfin.Plugin.Homestead.Configuration.PluginConfiguration", true);
    var cfg2 = Activator.CreateInstance(cfgType2);
    Check("a new or upgraded server starts on standard", cfgType2.GetProperty("ProfileImageQuality").GetValue(cfg2), "standard");
}

var baseSrc = System.IO.File.ReadAllText(RepoPath("Controllers", "ProfilesBaseController.cs"));
Check("the save limit is the setting's, not a constant",
    baseSrc.Contains("=> ImageQualities.For(Plugin.Instance?.Configuration?.ProfileImageQuality).MaxBytes;"), true);
Check("the avatar list tells the browser what to render", controllerSrc.Contains("Image = DescribeImageSpec(config),"), true);
Check("an unknown tier is refused when an administrator saves it",
    controllerSrc.Contains("if (request.ProfileImageQuality != null && !ImageQualities.IsKnown(request.ProfileImageQuality))"), true);
Check("and an import carries it", controllerSrc.Contains("config.ProfileImageQuality = ImageQualities.Normalize(incoming.ProfileImageQuality);"), true);

Console.WriteLine();
Console.WriteLine($"{pass} passed, {fail} failed");
return fail == 0 ? 0 : 1;
