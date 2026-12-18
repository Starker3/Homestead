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
// Homestead: skipping a PIN on the local network is an administrator-only server setting,
// off by default.
//
// "Local" is Jellyfin's IsInLocalNetwork(RemoteIpAddress). Behind a reverse proxy on the LAN
// with no Known proxies set, every outside request looks local, so a household's own
// "Bypass PIN on local network" could skip its PIN for anyone on the internet. This drives the
// real routes (list, switch, verify-pin, admin/settings) with a modelled Jellyfin whose
// IsInLocalNetwork says "local" for everyone.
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

var tempDir = Path.Combine(Path.GetTempPath(), "homestead-pinlength-" + Guid.NewGuid().ToString("N"));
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


// A household whose KIDS profile has a PIN and its own bypass flag set.
var ADMIN = Guid.NewGuid(); world.Add(ADMIN, "Admin"); world.Admins.Add(ADMIN);
var MAIN = Guid.NewGuid(); world.Add(MAIN, "Bard");
var KIDS = Guid.NewGuid(); world.Add(KIDS, "Bard_kids");
var mainRow = Map(MAIN, MAIN, pin: "5678");
var kidsRow = Map(KIDS, MAIN, pin: "2222");
mapType.GetProperty("BypassPinOnLocalNetwork").SetValue(kidsRow, true);
mapType.GetProperty("BypassPinOnLocalNetwork").SetValue(mainRow, true);
var allow = cfgType.GetProperty("AllowLanPinBypass");

void ResetPinBudgets()
{
    var budget = asm.GetType("Jellyfin.Plugin.Homestead.Controllers.PinBudget", true);
    foreach (var id in world.Users.Keys) budget.GetMethod("End", Any).Invoke(null, new object[] { id });
    var rl = asm.GetType("Jellyfin.Plugin.Homestead.Controllers.RateLimiter", true);
    foreach (var f in rl.GetFields(Any).Where(f => f.FieldType == rl))
    {
        var limiter = f.GetValue(null);
        foreach (var id in world.Users.Keys)
            foreach (var key in new[] { id.ToString("N"), "203.0.113.7_" + id, "master-pin:" + id.ToString("N") })
                limiter?.GetType().GetMethod("Reset")?.Invoke(limiter, new object[] { key });
    }
}

// The /list answer: (requiresPin, effective bypass, allowed) per profile id.
Dictionary<Guid, (bool requires, bool bypass, bool allowed)> GetList(Guid caller)
{
    var route = ctrlType.GetMethod("GetProfiles");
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
    http.Connection.RemoteIpAddress = System.Net.IPAddress.Parse("203.0.113.7");
    c.ControllerContext = new ControllerContext { HttpContext = http };
    var res = route.Invoke(c, null);
    var value = res.GetType().GetProperty("Value").GetValue(res) as System.Collections.IEnumerable;
    if (value == null) value = (res.GetType().GetProperty("Result").GetValue(res) as ObjectResult)?.Value as System.Collections.IEnumerable;
    var d = new Dictionary<Guid, (bool, bool, bool)>();
    if (value == null) return d;
    foreach (var e in value)
    {
        var t = e.GetType();
        object P(string n) => t.GetProperty(n)?.GetValue(e);
        d[(Guid)P("ProfileUserId")] = ((bool)P("RequiresPin"), (bool)P("BypassPinOnLocalNetwork"), (bool)P("LanPinBypassAllowed"));
    }
    return d;
}

Console.WriteLine();
Console.WriteLine("── Off by default ──────────────────────────────────────────────");
{
    var fresh = Activator.CreateInstance(cfgType);
    Ok("a new configuration has AllowLanPinBypass false", (bool)allow.GetValue(fresh) == false);
    // A file written before that setting existed has no element for it: XmlSerializer leaves the initialiser.
    var ser = new System.Xml.Serialization.XmlSerializer(cfgType);
    var oldXml = "<?xml version=\"1.0\"?><PluginConfiguration xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\"><MaxProfilesPerUser>5</MaxProfilesPerUser><RequireMasterPinForCreation>true</RequireMasterPinForCreation></PluginConfiguration>";
    var loaded = ser.Deserialize(new StringReader(oldXml));
    Ok("an existing XML file without the element loads as false", (bool)allow.GetValue(loaded) == false);
    var onXml = oldXml.Replace("</PluginConfiguration>", "<AllowLanPinBypass>true</AllowLanPinBypass></PluginConfiguration>");
    Ok("and one that says true loads as true", (bool)allow.GetValue(ser.Deserialize(new StringReader(onXml))) == true);
    Ok("the harness's configuration starts off", (bool)allow.GetValue(config) == false);
}

Console.WriteLine();
Console.WriteLine("── Off: the profile's own flag has no effect ───────────────────");
{
    allow.SetValue(config, false);
    ResetPinBudgets();
    var l = GetList(MAIN);
    Ok("/list: the PIN is required on a 'local' request", l[KIDS].requires && l[MAIN].requires);
    Ok("/list: the effective BypassPinOnLocalNetwork is false (the stored flag is true)",
       !l[KIDS].bypass && !l[MAIN].bypass && (bool)mapType.GetProperty("BypassPinOnLocalNetwork").GetValue(kidsRow));
    Ok("/list: LanPinBypassAllowed is false", !l[KIDS].allowed && !l[MAIN].allowed);
    var r = Call("SwitchProfile", MAIN, new() { ["ProfileId"] = KIDS });
    Ok("/switch without a PIN is refused", r.status != 200, r.status + " " + r.message);
    r = Call("SwitchProfile", MAIN, new() { ["ProfileId"] = KIDS, ["Pin"] = "2222" });
    Ok("/switch with the PIN still works", r.status == 200, r.status + " " + r.message);
    r = Call("VerifyPin", MAIN, new() { ["ProfileId"] = KIDS });
    Ok("/verify-pin without a PIN is refused", r.status != 200, r.status + " " + r.message);
    r = Call("VerifyPin", MAIN, new() { ["ProfileId"] = KIDS, ["Pin"] = "2222" });
    Ok("/verify-pin with the PIN works", r.status == 200, r.status + " " + r.message);
    var u = Call("UpdateProfile", MAIN, new() { ["ProfileId"] = KIDS, ["ProfileName"] = "kids", ["BypassPinOnLocalNetwork"] = (bool?)true, ["MasterPin"] = "5678" });
    Ok("/update accepts the flag while the setting is off", u.status == 200, u.status + " " + u.message);
    Ok("and it is stored", (bool)mapType.GetProperty("BypassPinOnLocalNetwork").GetValue(kidsRow));
}

Console.WriteLine();
Console.WriteLine("── On: behaviour is as before ──────────────────────────────────");
{
    allow.SetValue(config, true);
    ResetPinBudgets();
    var l = GetList(MAIN);
    Ok("/list: no PIN is required on a local request", !l[KIDS].requires && !l[MAIN].requires);
    Ok("/list: the effective flag is the stored one (true)", l[KIDS].bypass && l[MAIN].bypass);
    Ok("/list: LanPinBypassAllowed is true", l[KIDS].allowed);
    var r = Call("SwitchProfile", MAIN, new() { ["ProfileId"] = KIDS });
    Ok("/switch without a PIN works", r.status == 200, r.status + " " + r.message);
    r = Call("VerifyPin", MAIN, new() { ["ProfileId"] = KIDS });
    Ok("/verify-pin without a PIN works", r.status == 200, r.status + " " + r.message);

    mapType.GetProperty("BypassPinOnLocalNetwork").SetValue(kidsRow, false);
    l = GetList(MAIN);
    Ok("a profile without its own flag still needs its PIN", l[KIDS].requires && !l[KIDS].bypass);
    r = Call("SwitchProfile", MAIN, new() { ["ProfileId"] = KIDS });
    Ok("and /switch without a PIN is refused", r.status != 200, r.status + " " + r.message);
    mapType.GetProperty("BypassPinOnLocalNetwork").SetValue(kidsRow, true);

    // 1.1.19: the household prompt (Add profile, Manage Profiles) sends
    // household: true and is checked against the main account's own PIN with no bypass, under the
    // household PIN's allowance; opening a profile keeps the bypass (above).
    ResetPinBudgets();
    r = Call("VerifyPin", MAIN, new() { ["ProfileId"] = MAIN, ["Pin"] = "0000" });
    Ok("the main account's own tile, no flag: the bypass still opens it", r.status == 200, r.status + " " + r.message);
    r = Call("VerifyPin", MAIN, new() { ["ProfileId"] = MAIN, ["Pin"] = "0000", ["Household"] = (bool?)true });
    Ok("household: true with a wrong PIN, bypass on: 400 \"That isn't the household PIN.\"",
       r.status == 400 && (r.message ?? "").Contains("household PIN"), r.status + " " + r.message);
    r = Call("VerifyPin", MAIN, new() { ["ProfileId"] = MAIN, ["Household"] = (bool?)true });
    Ok("  and with no PIN at all", r.status == 400, r.status + " " + r.message);
    r = Call("VerifyPin", MAIN, new() { ["ProfileId"] = MAIN, ["Pin"] = "5678", ["Household"] = (bool?)true });
    Ok("  the right PIN: 200", r.status == 200, r.status + " " + r.message);
    r = Call("VerifyPin", MAIN, new() { ["ProfileId"] = KIDS, ["Household"] = (bool?)true });
    Ok("household: true is only about the main account's own PIN: a profile still opens with its bypass", r.status == 200, r.status + " " + r.message);
    r = Call("VerifyPin", KIDS, new() { ["ProfileId"] = KIDS, ["Pin"] = "0000", ["Household"] = (bool?)true });
    Ok("  and a profile's own token gets nothing from it (its own PIN, its own bypass)", r.status == 200, r.status + " " + r.message);
    ResetPinBudgets();
    var codes = Enumerable.Range(0, 12).Select(_ => Call("VerifyPin", MAIN, new() { ["ProfileId"] = MAIN, ["Pin"] = "0000", ["Household"] = (bool?)true }).status).ToList();
    Ok("  wrong household PINs run into the household PIN's allowance (429)", codes.Contains(429), string.Join(",", codes));
    ResetPinBudgets();

    world.Local = false;
    ResetPinBudgets();
    l = GetList(MAIN);
    Ok("not local: the PIN is required even with the setting on", l[KIDS].requires);
    r = Call("SwitchProfile", MAIN, new() { ["ProfileId"] = KIDS });
    Ok("not local: /switch without a PIN is refused", r.status != 200, r.status + " " + r.message);
    world.Local = true;
}

Console.WriteLine();
Console.WriteLine("── Only an administrator can change it ─────────────────────────");
{
    allow.SetValue(config, false);
    var r = Call("UpdateAdminSettings", MAIN, new() { ["AllowLanPinBypass"] = (bool?)true });
    Ok("a household's main account is refused (1.1.10: 403)", r.status == 403, r.status + " " + r.message);
    r = Call("UpdateAdminSettings", KIDS, new() { ["AllowLanPinBypass"] = (bool?)true });
    Ok("a profile is refused (1.1.10: 403)", r.status == 403, r.status + " " + r.message);
    Ok("the setting is still off", (bool)allow.GetValue(config) == false);
    r = Call("UpdateAdminSettings", ADMIN, new() { ["AllowLanPinBypass"] = (bool?)true });
    Ok("an administrator can turn it on", r.status == 200 && (bool)allow.GetValue(config), r.status + " " + r.message);
    r = Call("UpdateAdminSettings", ADMIN, new() { ["DefaultAskOnStartup"] = (bool?)true });
    Ok("saving other settings leaves it alone (null = unchanged)", (bool)allow.GetValue(config));
    r = Call("UpdateAdminSettings", ADMIN, new() { ["AllowLanPinBypass"] = (bool?)false });
    Ok("and an administrator can turn it off again", r.status == 200 && !(bool)allow.GetValue(config), r.status + " " + r.message);

    var src = File.ReadAllText(Path.Combine(RepoRoot(), "Controllers", "ProfilesController.cs"));
    Ok("no other route writes the setting",
       System.Text.RegularExpressions.Regex.Matches(src, @"\.AllowLanPinBypass\s*=").Count == 1);
    var imp = src.Contains("incoming.AllowLanPinBypass");
    Ok("a configuration import does not carry it in", !imp);
}

Console.WriteLine();
Console.WriteLine("── Every use of the bypass goes through the setting ────────────");
{
    var src = File.ReadAllText(Path.Combine(RepoRoot(), "Controllers", "ProfilesController.cs"));
    var uses = System.Text.RegularExpressions.Regex.Matches(src, @"CanSkipPin\(([^;]*)\)").Cast<System.Text.RegularExpressions.Match>().ToList();
    Ok("CanSkipPin is called (" + uses.Count + " places)", uses.Count >= 4);
    Ok("and every call passes LanBypassAllowed(config)", uses.All(m => m.Value.Contains("LanBypassAllowed(config)")));
    Ok("no response reads the stored flag directly",
       !System.Text.RegularExpressions.Regex.IsMatch(src, @"BypassPinOnLocalNetwork = (m|linkedMapping)[?.]"));
}

Console.WriteLine();
Console.WriteLine("── The household web UI ────────────────────────────────────────");
{
    var js = File.ReadAllText(Path.Combine(RepoRoot(), "Web", "profiles.js"));
    Ok("both forms disable the bypass box while the server setting is off",
       js.Contains("id=\"create-local-bypass-checkbox\" ${this.lanPinBypassAllowed ? '' : 'disabled'}")
       && js.Contains("${profile.lanPinBypassAllowed ? '' : 'disabled'}"));
    Ok("a disabled box sends nothing (the stored flag is not overwritten)",
       System.Text.RegularExpressions.Regex.Matches(js, @"bypassCb\.disabled \? undefined").Count == 2);
    Ok("the one-line reason is in English", js.Contains("The server owner hasn't allowed this."));
    var missing = Directory.GetFiles(Path.Combine(RepoRoot(), "Web", "i18n"), "*.json")
        .Where(f => !File.ReadAllText(f).Contains("profileForm.bypassPinOffHint")).ToList();
    Ok("and in every translation", missing.Count == 0, string.Join(", ", missing));
    var dash = File.ReadAllText(Path.Combine(RepoRoot(), "Web", "profilesDashboard.html"));
    Ok("the admin page has the setting with its warning",
       dash.Contains("id=\"allowLanPinBypass\"") && dash.Contains("Only turn this on if Jellyfin's Known proxies is set for your reverse proxy; otherwise people outside your home count as local."));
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
    public bool Local = true;
    public List<string> Created = new();
    public List<Guid> Deleted = new();
    public HashSet<Guid> Admins = new();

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

        if (m.Name == "IsInLocalNetwork") return W.Local;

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
