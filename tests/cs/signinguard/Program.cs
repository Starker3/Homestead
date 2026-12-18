using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Authentication;
using MediaBrowser.Controller.Devices;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Users;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

// ─────────────────────────────────────────────────────────────────────────────
// Homestead, sign-in guard: a household profile account never signs in on its own.
//
// Owner rule: a profile is only ever opened on a device where its main account signed in
// with its password, through /plugins/homestead/switch. The staging probe found two other
// ways in: a profile's own session reset its password to empty and then signed in by name
// anywhere, and a profile's session approved a Quick Connect code for a new device.
//
// This runs the real HouseholdSignInGuard (the MVC action filter) against Jellyfin's
// routes, modelled here by classes with Jellyfin 12.4's full type names and action names
// (checked against the v12.4 source: Jellyfin.Api/Controllers/UserController.cs and
// QuickConnectController.cs). For each route: a profile account is refused before the
// action runs, with no token and a warning that names the account and no secret; a main
// account and an ordinary user pass through untouched. Then the checks after the action
// (a session that slipped through is signed out), the registration in MVC, the start-up
// route check, and /switch, which must keep working because it never asks a provider.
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
const BindingFlags Any = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

var guardType = asm.GetType("Jellyfin.Plugin.Homestead.Auth.HouseholdSignInGuard");
Ok("the guard exists (Jellyfin.Plugin.Homestead.Auth.HouseholdSignInGuard)", guardType != null);
if (guardType == null) { Console.WriteLine("0 passed, 1 failed"); return 1; }
Ok("it is an MVC action filter", typeof(IAsyncActionFilter).IsAssignableFrom(guardType));

var ctrlType = asm.GetType("Jellyfin.Plugin.Homestead.Controllers.ProfilesController", true);
var pluginType = asm.GetType("Jellyfin.Plugin.Homestead.Plugin", true);
var cfgType = asm.GetType("Jellyfin.Plugin.Homestead.Configuration.PluginConfiguration", true);
var mapType = asm.GetType("Jellyfin.Plugin.Homestead.Configuration.ProfileMapping", true);
var hasher = asm.GetType("Jellyfin.Plugin.Homestead.Auth.PinHasher", true);

var tempDir = Path.Combine(Path.GetTempPath(), "homestead-signinguard-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(tempDir);
var plugin = Activator.CreateInstance(pluginType, new StubPaths(tempDir), new StubXml());
var config = pluginType.GetProperty("Configuration").GetValue(plugin);
var mappings = (IList)cfgType.GetProperty("Mappings").GetValue(config);

void Map(Guid profile, Guid master, string pin = null)
{
    var m = Activator.CreateInstance(mapType);
    mapType.GetProperty("ProfileUserId").SetValue(m, profile);
    mapType.GetProperty("MasterUserId").SetValue(m, master);
    mapType.GetProperty("ProfileName").SetValue(m, "p");
    if (pin != null) mapType.GetProperty("PinHash").SetValue(m, hasher.GetMethod("Hash").Invoke(null, new object[] { pin }));
    mappings.Add(m);
}

var world = new World();
var users = World.Create<IUserManager>(world);
var sessions = World.Create<ISessionManager>(world);

// The household, an ordinary user with no household, and an administrator.
var MAIN = Guid.NewGuid(); world.Add(MAIN, "Bard");
var KIDS = Guid.NewGuid(); world.Add(KIDS, "Bard_kids");
var TEEN = Guid.NewGuid(); world.Add(TEEN, "Bard_teen");
var SOLO = Guid.NewGuid(); world.Add(SOLO, "Solo");
var ADMIN = Guid.NewGuid(); world.Add(ADMIN, "Admin");
Map(MAIN, MAIN, pin: "1111");
Map(KIDS, MAIN, pin: "2222");
Map(TEEN, MAIN);

const string SECRET_PW = "hunter2-do-not-log";

var log = new CapturingLog();
IAsyncActionFilter NewGuard()
{
    var logger = Activator.CreateInstance(typeof(CapturingLogger<>).MakeGenericType(guardType), log);
    return (IAsyncActionFilter)Activator.CreateInstance(guardType, users, sessions, new StubPaths(tempDir), logger);
}

ControllerActionDescriptor Action(Type controller, string action) => new ControllerActionDescriptor
{
    ControllerTypeInfo = controller.GetTypeInfo(),
    ControllerName = controller.Name.Replace("Controller", ""),
    ActionName = action,
    MethodInfo = controller.GetMethods().FirstOrDefault(m => m.Name == action),
};

ClaimsPrincipal As(Guid? user, bool admin = false)
{
    if (user == null) return new ClaimsPrincipal(new ClaimsIdentity());
    var claims = new List<Claim>
    {
        new Claim("Jellyfin-UserId", user.Value.ToString("N")),
        new Claim(ClaimTypes.Role, admin ? "Administrator" : "User"),
    };
    return new ClaimsPrincipal(new ClaimsIdentity(claims, "Custom"));
}

// Outcome of one request through the guard.
//   ran:       the Jellyfin action was reached
//   status:    the answer's status (an exception maps the way Jellyfin's middleware maps it)
//   value:     the answer's body
//   thrown:    the exception's type, if the guard threw
(bool ran, int status, object value, string thrown) Run(
    Type controller, string action, ClaimsPrincipal who, Dictionary<string, object> args, object actionReturns = null,
    Exception actionThrows = null)
{
    var http = new DefaultHttpContext { User = who };
    var ad = Action(controller, action);
    var actx = new ActionContext(http, new RouteData(), ad);
    var filters = new List<IFilterMetadata>();
    var exec = new ActionExecutingContext(actx, filters, args ?? new Dictionary<string, object>(), controller: null);
    bool ran = false;
    ActionExecutedContext done = null;
    ActionExecutionDelegate next = () =>
    {
        ran = true;
        done = new ActionExecutedContext(actx, filters, controller: null);
        if (actionThrows != null) done.Exception = actionThrows;
        else done.Result = actionReturns is IActionResult r ? r : new ObjectResult(actionReturns) { StatusCode = 200 };
        return Task.FromResult(done);
    };
    try
    {
        NewGuard().OnActionExecutionAsync(exec, next).GetAwaiter().GetResult();
    }
    catch (AuthenticationException ex) { return (ran, 401, ex.Message, ex.GetType().Name); }
    catch (ResourceNotFoundException ex) { return (ran, 404, ex.Message, ex.GetType().Name); }
    catch (Exception ex) { return (ran, 500, ex.Message, ex.GetType().Name); }

    var result = exec.Result ?? done?.Result;
    if (done?.Exception != null && exec.Result == null) return (ran, -2, done.Exception.Message, null);
    return result switch
    {
        ObjectResult o => (ran, o.StatusCode ?? 200, o.Value, null),
        StatusCodeResult s => (ran, s.StatusCode, null, null),
        _ => (ran, -1, result?.GetType().Name, null),
    };
}

AuthenticationResult Session(Guid user, string token) => new AuthenticationResult
{
    User = new UserDto { Id = user, Name = world.Users[user].Username },
    AccessToken = token,
};

Type U = typeof(Jellyfin.Api.Controllers.UserController);
Type Q = typeof(Jellyfin.Api.Controllers.QuickConnectController);
Dictionary<string, object> ByName(string name, string pw) =>
    new() { ["request"] = new Jellyfin.Api.Models.UserDtos.AuthenticateUserByName { Username = name, Pw = pw } };

bool Leaks(string secret) => log.Lines.Any(l => l.Contains(secret));
string LastWarning() => log.Lines.LastOrDefault(l => l.StartsWith("Warning")) ?? "";

Console.WriteLine();
Console.WriteLine("── Which routes are guarded ────────────────────────────────────");
{
    var classify = guardType.GetMethod("Classify", Any);
    string C(Type t, string a) => classify.Invoke(null, new object[] { Action(t, a) }).ToString();
    Ok("POST /Users/AuthenticateByName", C(U, "AuthenticateUserByName") == "SignInByName");
    Ok("POST /Users/{userId}/Authenticate (obsolete, still served)", C(U, "AuthenticateUser") == "SignInById");
    Ok("POST /Users/AuthenticateWithQuickConnect", C(U, "AuthenticateWithQuickConnect") == "QuickConnectSignIn");
    Ok("POST /QuickConnect/Authorize", C(Q, "AuthorizeQuickConnect") == "QuickConnectAuthorize");
    Ok("POST /Users/Password", C(U, "UpdateUserPassword") == "Password");
    Ok("POST /Users/{userId}/Password", C(U, "UpdateUserPasswordLegacy") == "Password");
    Ok("POST /Users/ForgotPassword", C(U, "ForgotPassword") == "ForgotPassword");
    Ok("POST /Users/ForgotPassword/Pin", C(U, "ForgotPasswordPin") == "ForgotPasswordPin");
    Ok("GET /Users/Me is not touched", C(U, "GetCurrentUser") == "None");
    Ok("POST /plugins/homestead/switch is not touched", C(ctrlType, "SwitchProfile") == "None");
    Ok("a look-alike controller in another namespace is not touched",
       C(typeof(Elsewhere.UserController), "AuthenticateUserByName") == "None");
}

Console.WriteLine();
Console.WriteLine("── Sign in by name: refused for a profile, whatever the password ──");
foreach (var (label, name, pw) in new[] {
    ("its random password unknown, a guess", "Bard_kids", SECRET_PW),
    ("an empty password (after a reset)", "Bard_kids", ""),
    ("no password at all", "Bard_kids", (string)null),
    ("the name in capitals", "BARD_KIDS", SECRET_PW),
    ("a profile without a PIN", "Bard_teen", "") })
{
    log.Lines.Clear();
    var r = Run(U, "AuthenticateUserByName", As(null), ByName(name, pw));
    Ok(label + ": refused as Jellyfin refuses a wrong password (401)", r.status == 401 && r.thrown == "AuthenticationException", r.status + " " + r.thrown);
    Ok(label + ": Jellyfin's sign-in never ran, so no session or token exists", !r.ran);
    var id = name.Equals("Bard_teen", StringComparison.OrdinalIgnoreCase) ? TEEN : KIDS;
    Ok(label + ": a warning names the account by id", LastWarning().Contains(id.ToString()), LastWarning());
    Ok(label + ": and logs no password", !Leaks(SECRET_PW));
}
{
    var r = Run(U, "AuthenticateUserByName", As(null), ByName("Bard", SECRET_PW), Session(MAIN, "tok-main"));
    Ok("the main account signs in as before", r.ran && r.status == 200 && r.value is AuthenticationResult a && a.AccessToken == "tok-main", r.status + "");
    r = Run(U, "AuthenticateUserByName", As(null), ByName("Solo", SECRET_PW), Session(SOLO, "tok-solo"));
    Ok("an ordinary user with no household signs in as before", r.ran && r.status == 200 && r.value is AuthenticationResult, r.status + "");
    r = Run(U, "AuthenticateUserByName", As(null), ByName("nobody", "x"), actionThrows: new AuthenticationException("Invalid username or password entered."));
    Ok("an unknown name reaches Jellyfin, which refuses it itself", r.ran && r.status == -2, r.status + "");
    r = Run(U, "AuthenticateUserByName", As(null), ByName("Bard", "wrong"), actionThrows: new AuthenticationException("Invalid username or password entered."));
    Ok("the main account's wrong password is Jellyfin's refusal, untouched", r.ran && r.status == -2, r.status + "");
    Ok("no session was signed out along the way", world.LoggedOut.Count == 0, string.Join(",", world.LoggedOut));
}

Console.WriteLine();
Console.WriteLine("── …and after the fact, if the name could not be read ──────────");
{
    world.LoggedOut.Clear();
    // No request body the guard can read (a renamed DTO, say): Jellyfin runs and makes a
    // session; the check on the answer still catches a profile and signs it out.
    var r = Run(U, "AuthenticateUserByName", As(null), new Dictionary<string, object>(), Session(KIDS, "tok-kids-1"));
    Ok("a profile session that got made anyway is refused (401)", r.status == 401 && r.thrown == "AuthenticationException", r.status + " " + r.thrown);
    Ok("and signed out at once", world.LoggedOut.Contains("tok-kids-1"), string.Join(",", world.LoggedOut));
    Ok("and the answer carries no token", !(r.value is AuthenticationResult));
    Ok("and the token is not logged", !Leaks("tok-kids-1"));
    world.LoggedOut.Clear();
    r = Run(U, "AuthenticateUserByName", As(null), new Dictionary<string, object>(), Session(MAIN, "tok-main-2"));
    Ok("a main-account session is left alone", r.status == 200 && world.LoggedOut.Count == 0);
}

Console.WriteLine();
Console.WriteLine("── Sign in by id (obsolete route) ──────────────────────────────");
{
    var r = Run(U, "AuthenticateUser", As(null), new() { ["userId"] = KIDS, ["pw"] = "" });
    Ok("a profile: 401, Jellyfin's sign-in never ran", r.status == 401 && !r.ran, r.status + "");
    r = Run(U, "AuthenticateUser", As(null), new() { ["userId"] = MAIN, ["pw"] = "x" }, Session(MAIN, "tok-m"));
    Ok("the main account: passes", r.ran && r.status == 200, r.status + "");
}

Console.WriteLine();
Console.WriteLine("── Quick Connect: approving a code ─────────────────────────────");
{
    var code = new Dictionary<string, object> { ["code"] = "123456" };
    Dictionary<string, object> For(Guid u) => new() { ["code"] = "123456", ["userId"] = u };

    log.Lines.Clear();
    var r = Run(Q, "AuthorizeQuickConnect", As(KIDS), code, true);
    Ok("a profile's session approving a code for itself: 403", r.status == 403 && !r.ran, r.status + "");
    Ok("a warning names the profile", LastWarning().Contains(KIDS.ToString()), LastWarning());
    r = Run(Q, "AuthorizeQuickConnect", As(KIDS), For(KIDS), true);
    Ok("…and with its own id given: 403", r.status == 403 && !r.ran, r.status + "");
    r = Run(Q, "AuthorizeQuickConnect", As(KIDS), For(MAIN), true);
    Ok("a profile's session approving a code for its main account: 403", r.status == 403 && !r.ran, r.status + "");
    r = Run(Q, "AuthorizeQuickConnect", As(MAIN), For(KIDS), true);
    Ok("the main account approving a code for a profile: 403", r.status == 403 && !r.ran, r.status + "");
    r = Run(Q, "AuthorizeQuickConnect", As(ADMIN, admin: true), For(KIDS), true);
    Ok("even an administrator approving a code for a profile: 403", r.status == 403 && !r.ran, r.status + "");
    r = Run(Q, "AuthorizeQuickConnect", As(MAIN), code, true);
    Ok("the main account approving a code for itself: passes", r.ran && r.status == 200, r.status + "");
    r = Run(Q, "AuthorizeQuickConnect", As(SOLO), code, true);
    Ok("an ordinary user approving a code for itself: passes", r.ran && r.status == 200, r.status + "");
    r = Run(Q, "AuthorizeQuickConnect", As(ADMIN, admin: true), For(SOLO), true);
    Ok("an administrator approving a code for an ordinary user: passes", r.ran && r.status == 200, r.status + "");
}

Console.WriteLine();
Console.WriteLine("── Quick Connect: signing in with an approved secret ───────────");
{
    world.LoggedOut.Clear();
    var secret = new Dictionary<string, object> { ["request"] = new Jellyfin.Api.Models.UserDtos.QuickConnectDto { Secret = "S" } };
    // Jellyfin mints the session when the code is approved; a code approved for a profile
    // before this build is still waiting for the new device to collect it.
    var r = Run(U, "AuthenticateWithQuickConnect", As(null), secret, Session(KIDS, "tok-qc-kids"));
    Ok("a secret approved for a profile: refused (401)", r.status == 401 && r.thrown == "AuthenticationException", r.status + " " + r.thrown);
    Ok("its session is signed out", world.LoggedOut.Contains("tok-qc-kids"), string.Join(",", world.LoggedOut));
    Ok("and the new device gets no token", !(r.value is AuthenticationResult));
    world.LoggedOut.Clear();
    r = Run(U, "AuthenticateWithQuickConnect", As(null), secret, Session(SOLO, "tok-qc-solo"));
    Ok("a secret approved for an ordinary user: passes with its token",
       r.status == 200 && r.value is AuthenticationResult a && a.AccessToken == "tok-qc-solo", r.status + "");
    r = Run(U, "AuthenticateWithQuickConnect", As(null), secret, Session(MAIN, "tok-qc-main"));
    Ok("a secret approved for the main account: passes", r.status == 200 && r.value is AuthenticationResult);
    Ok("nothing else was signed out", world.LoggedOut.Count == 0, string.Join(",", world.LoggedOut));
}

Console.WriteLine();
Console.WriteLine("── Passwords ───────────────────────────────────────────────────");
{
    var reset = new Jellyfin.Api.Models.UserDtos.UpdateUserPassword { ResetPassword = true };
    var change = new Jellyfin.Api.Models.UserDtos.UpdateUserPassword { CurrentPw = SECRET_PW, NewPw = SECRET_PW + "2" };

    log.Lines.Clear();
    var r = Run(U, "UpdateUserPassword", As(KIDS), new() { ["request"] = reset });
    Ok("a profile resetting its own password (the probe's hole): 403", r.status == 403 && !r.ran, r.status + "");
    Ok("with Jellyfin's own refusal text", r.value as string == "User is not allowed to update the password.", r.value as string);
    Ok("a warning names the profile and no password",
       LastWarning().Contains(KIDS.ToString()) && !Leaks(SECRET_PW), LastWarning());
    r = Run(U, "UpdateUserPassword", As(KIDS), new() { ["userId"] = KIDS, ["request"] = reset });
    Ok("…with its own id given: 403", r.status == 403 && !r.ran, r.status + "");
    r = Run(U, "UpdateUserPassword", As(KIDS), new() { ["request"] = change });
    Ok("a profile changing its own password: 403", r.status == 403 && !r.ran, r.status + "");
    Ok("still no password in the log", !Leaks(SECRET_PW));
    r = Run(U, "UpdateUserPasswordLegacy", As(KIDS), new() { ["userId"] = KIDS, ["request"] = reset });
    Ok("POST /Users/{id}/Password, a profile resetting itself: 403", r.status == 403 && !r.ran, r.status + "");
    r = Run(U, "UpdateUserPassword", As(MAIN), new() { ["userId"] = KIDS, ["request"] = reset });
    Ok("the main account (not an administrator) resetting a profile: 403", r.status == 403 && !r.ran, r.status + "");
    r = Run(U, "UpdateUserPassword", As(KIDS, admin: true), new() { ["request"] = reset });
    Ok("a profile account that somehow is an administrator, resetting itself: 403", r.status == 403 && !r.ran, r.status + "");
    // Round 2 (coordinator's ruling): administrators are refused too.
    r = Run(U, "UpdateUserPassword", As(ADMIN, admin: true), new() { ["userId"] = KIDS, ["request"] = reset }, new NoContentResult());
    Ok("an administrator resetting a profile's password: 403", r.status == 403 && !r.ran, r.status + "");
    r = Run(U, "UpdateUserPassword", As(ADMIN, admin: true), new() { ["userId"] = KIDS, ["request"] = change }, new NoContentResult());
    Ok("an administrator setting a profile's password: 403", r.status == 403 && !r.ran, r.status + "");
    r = Run(U, "UpdateUserPasswordLegacy", As(ADMIN, admin: true), new() { ["userId"] = KIDS, ["request"] = change }, new NoContentResult());
    Ok("an administrator through the old route: 403", r.status == 403 && !r.ran, r.status + "");
    r = Run(U, "UpdateUserPassword", As(null, admin: true), new() { ["userId"] = KIDS, ["request"] = reset }, new NoContentResult());
    Ok("an API key (administrator, no user) resetting a profile: 403", r.status == 403 && !r.ran, r.status + "");
    r = Run(U, "UpdateUserPassword", As(ADMIN, admin: true), new() { ["userId"] = SOLO, ["request"] = reset }, new NoContentResult());
    Ok("an administrator resetting an ordinary user's password: passes", r.ran && r.status == 204, r.status + "");
    r = Run(U, "UpdateUserPassword", As(KIDS), new() { ["userId"] = Guid.Empty, ["request"] = reset });
    Ok("a profile with userId=00000000-…: falls back to itself, 403", r.status == 403 && !r.ran, r.status + "");
    r = Run(U, "UpdateUserPassword", As(MAIN), new() { ["request"] = change }, new NoContentResult());
    Ok("the main account changing its own password: passes", r.ran && r.status == 204, r.status + "");
    r = Run(U, "UpdateUserPassword", As(SOLO), new() { ["request"] = reset }, new NoContentResult());
    Ok("an ordinary user resetting its own password: passes (no change for non-households)", r.ran && r.status == 204, r.status + "");
}

Console.WriteLine();
Console.WriteLine("── Forgot password ─────────────────────────────────────────────");
{
    Dictionary<string, object> Forgot(string n) => new() { ["forgotPasswordRequest"] = new Jellyfin.Api.Models.UserDtos.ForgotPasswordDto { EnteredUsername = n } };
    // Round 2: exactly what Jellyfin answers for any name, without starting a reset.
    ForgotPasswordResult Expected(string n) => new ForgotPasswordResult
    {
        Action = ForgotPasswordAction.PinCode,
        PinFile = Path.Combine(tempDir, "passwordreset") + n.ToUpperInvariant().GetMD5().ToString("N", System.Globalization.CultureInfo.InvariantCulture) + ".json",
    };
    bool Uniform(object v, string n) => v is ForgotPasswordResult f
        && f.Action == ForgotPasswordAction.PinCode
        && f.PinFile == Expected(n).PinFile
        && f.PinExpirationDate is DateTime d && Math.Abs((d - DateTime.UtcNow.AddMinutes(30)).TotalSeconds) < 60;
    var r = Run(U, "ForgotPassword", As(null), Forgot("Bard_kids"), new ForgotPasswordResult());
    Ok("starting a reset for a profile: Jellyfin never runs, so no PIN file is written", !r.ran);
    Ok("and the answer is Jellyfin's own for any name: 200, PinCode, its PIN-file path, 30 minutes",
       r.status == 200 && Uniform(r.value, "Bard_kids"), r.status + " " + (r.value as ForgotPasswordResult)?.PinFile);
    r = Run(U, "ForgotPassword", As(null), Forgot("bard_KIDS"), new ForgotPasswordResult());
    Ok("…whatever the capitals (the path follows the name as typed, as Jellyfin's does)", !r.ran && r.status == 200 && Uniform(r.value, "bard_KIDS"), r.status + "");
    r = Run(U, "ForgotPassword", As(null), Forgot("Bard"), new ForgotPasswordResult());
    Ok("starting a reset for the main account: passes", r.ran && r.status == 200, r.status + "");
    r = Run(U, "ForgotPassword", As(null), Forgot("nobody"), new ForgotPasswordResult());
    Ok("an unknown name: passes to Jellyfin", r.ran && r.status == 200, r.status + "");
    r = Run(U, "ForgotPassword", As(null), Forgot(null), new ForgotPasswordResult());
    Ok("no name at all: Jellyfin's to answer", r.ran && r.status == 200, r.status + "");
    r = Run(U, "ForgotPassword", As(null), new Dictionary<string, object> { ["forgotPasswordRequest"] = new Elsewhere.RenamedForgotPasswordDto { Name = "Bard_kids" } }, new ForgotPasswordResult());
    Ok("a request body without the field it reads (Jellyfin changed): refused (fails closed)", r.status == 403 && !r.ran, r.status + "");

    // A PIN made before this build can still be redeemed. Jellyfin then sets the account's
    // password to the PIN; the guard gives a profile a new random one straight away.
    world.PasswordChanges.Clear();
    var pinArgs = new Dictionary<string, object> { ["forgotPasswordPinRequest"] = new Jellyfin.Api.Models.UserDtos.ForgotPasswordPinDto { Pin = "AB-CD-EF-01" } };
    r = Run(U, "ForgotPasswordPin", As(null), pinArgs, new PinRedeemResult { Success = true, UsersReset = new[] { "Bard_kids" } });
    Ok("redeeming an old PIN that reset a profile: Jellyfin's \"no such PIN\" (404)", r.status == 404 && r.thrown == "ResourceNotFoundException", r.status + " " + r.thrown);
    Ok("the profile got a new random password at once",
       world.PasswordChanges.Count == 1 && world.PasswordChanges[0].Id == KIDS && world.PasswordChanges[0].Password.Length == 64,
       string.Join(",", world.PasswordChanges.Select(p => p.Id + ":" + p.Password.Length)));
    Ok("and it is not the PIN", world.PasswordChanges.All(p => p.Password != "AB-CD-EF-01" && p.Password != "ABCDEF01"));
    Ok("and the new password is not logged", world.PasswordChanges.All(p => !Leaks(p.Password)));
    world.PasswordChanges.Clear();
    r = Run(U, "ForgotPasswordPin", As(null), pinArgs, new PinRedeemResult { Success = true, UsersReset = new[] { "Bard_kids", "Solo" } });
    Ok("a PIN that reset a profile and an ordinary user: the user's reset stands",
       r.status == 200 && r.value is PinRedeemResult p1 && p1.UsersReset.SequenceEqual(new[] { "Solo" }), r.status + "");
    Ok("only the profile was re-locked", world.PasswordChanges.Count == 1 && world.PasswordChanges[0].Id == KIDS);
    world.PasswordChanges.Clear();
    r = Run(U, "ForgotPasswordPin", As(null), pinArgs, new PinRedeemResult { Success = true, UsersReset = new[] { "Solo" } });
    Ok("a PIN for an ordinary user: untouched", r.status == 200 && r.value is PinRedeemResult p2 && p2.UsersReset.Length == 1 && world.PasswordChanges.Count == 0);
}

Console.WriteLine();
Console.WriteLine("── A server with no households sees no change at all ───────────");
{
    var saved = mappings.Cast<object>().ToList();
    mappings.Clear();
    var r = Run(U, "AuthenticateUserByName", As(null), ByName("Bard_kids", ""), Session(KIDS, "tok-k"));
    Ok("sign-in by name: passes", r.ran && r.status == 200);
    r = Run(U, "UpdateUserPassword", As(KIDS), new() { ["request"] = new Jellyfin.Api.Models.UserDtos.UpdateUserPassword { ResetPassword = true } }, new NoContentResult());
    Ok("passwords: pass", r.ran && r.status == 204);
    r = Run(Q, "AuthorizeQuickConnect", As(KIDS), new() { ["code"] = "1" }, true);
    Ok("Quick Connect: passes", r.ran && r.status == 200);
    foreach (var m in saved) mappings.Add(m);
}

Console.WriteLine();
Console.WriteLine("── H1: an account still being created never signs in ───────────");
{
    // Jellyfin saves a new account with no password before
    // Homestead can set one, and any signed-in account can list it. So its temporary name is
    // refused on every door, before and after Jellyfin runs, with households or without (the
    // first profile is made before any mapping exists).
    const string TMPNAME = "homestead_tmp_0123456789abcdef0123456789abcdef";
    var TMP = Guid.NewGuid(); world.Add(TMP, TMPNAME);
    var saved = mappings.Cast<object>().ToList();
    mappings.Clear();
    world.LoggedOut.Clear();
    var r = Run(U, "AuthenticateUserByName", As(null), ByName(TMPNAME, ""), Session(TMP, "tok-tmp"));
    Ok("by name, empty password: 401 and Jellyfin never ran", r.status == 401 && !r.ran, r.status + " " + r.ran);
    r = Run(U, "AuthenticateUserByName", As(null), ByName(TMPNAME.ToUpperInvariant(), "x"), Session(TMP, "tok-tmp"));
    Ok("by name in capitals: 401", r.status == 401 && !r.ran, r.status + "");
    r = Run(U, "AuthenticateUserByName", As(null), ByName("  " + TMPNAME, ""), Session(TMP, "tok-tmp"));
    Ok("by name with leading spaces: 401", r.status == 401 && !r.ran, r.status + "");
    r = Run(U, "AuthenticateUserByName", As(null), new Dictionary<string, object>(), Session(TMP, "tok-tmp-after"));
    Ok("a name the guard could not read: the session made is refused (401)", r.status == 401 && r.ran, r.status + "");
    Ok("and signed out at once", world.LoggedOut.Contains("tok-tmp-after"), string.Join(",", world.LoggedOut));
    r = Run(U, "AuthenticateUser", As(null), new() { ["userId"] = TMP, ["pw"] = "" }, Session(TMP, "tok-tmp-id"));
    Ok("by id: 401 and Jellyfin never ran", r.status == 401 && !r.ran, r.status + "");
    world.LoggedOut.Clear();
    var secret = new Dictionary<string, object> { ["request"] = new Jellyfin.Api.Models.UserDtos.QuickConnectDto { Secret = "S" } };
    r = Run(U, "AuthenticateWithQuickConnect", As(null), secret, Session(TMP, "tok-tmp-qc"));
    Ok("a Quick Connect secret for it: 401, signed out", r.status == 401 && world.LoggedOut.Contains("tok-tmp-qc"), r.status + "");
    r = Run(Q, "AuthorizeQuickConnect", As(ADMIN, admin: true), new() { ["code"] = "1", ["userId"] = TMP }, true);
    Ok("an administrator approving a code for it: 403", r.status == 403 && !r.ran, r.status + "");
    r = Run(Q, "AuthorizeQuickConnect", As(TMP), new() { ["code"] = "1" }, true);
    Ok("its own token approving a code: 403", r.status == 403 && !r.ran, r.status + "");
    r = Run(U, "UpdateUserPassword", As(TMP), new() { ["request"] = new Jellyfin.Api.Models.UserDtos.UpdateUserPassword { NewPw = "x" } }, new NoContentResult());
    Ok("setting its password: 403", r.status == 403 && !r.ran, r.status + "");
    r = Run(U, "ForgotPassword", As(null), new() { ["forgotPasswordRequest"] = new Jellyfin.Api.Models.UserDtos.ForgotPasswordDto { EnteredUsername = TMPNAME } }, new ForgotPasswordResult());
    Ok("forgot password: no reset started, the uniform answer", !r.ran && r.status == 200 && r.value is ForgotPasswordResult, r.status + "");
    world.PasswordChanges.Clear();
    r = Run(U, "ForgotPasswordPin", As(null), new() { ["forgotPasswordPinRequest"] = new Jellyfin.Api.Models.UserDtos.ForgotPasswordPinDto { Pin = "1" } },
        new PinRedeemResult { Success = true, UsersReset = new[] { TMPNAME } });
    Ok("an old reset PIN that reset it: re-locked, 404", r.status == 404 && world.PasswordChanges.Any(p => p.Id == TMP), r.status + "");
    var near = Guid.NewGuid(); world.Add(near, "homestead_tmpfriend");
    r = Run(U, "AuthenticateUserByName", As(null), ByName("homestead_tmpfriend", "x"), Session(near, "tok-near"));
    Ok("a name that only looks similar signs in as before", r.ran && r.status == 200, r.status + "");
    r = Run(U, "AuthenticateUserByName", As(null), ByName("Solo", "x"), Session(SOLO, "tok-solo-h1"));
    Ok("an ordinary user on a server with no households: unchanged", r.ran && r.status == 200, r.status + "");
    foreach (var m in saved) mappings.Add(m);
    world.Users.Remove(TMP);
    world.Users.Remove(near);
    world.LoggedOut.Clear();
    world.PasswordChanges.Clear();
}

Console.WriteLine();
Console.WriteLine("── The rule as a pure function (Refuses) ───────────────────────");
{
    var refuses = guardType.GetMethod("Refuses", Any);
    var routeType = guardType.GetNestedType("Route", Any);
    var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(mapType));
    foreach (var x in mappings) list.Add(x);
    var none = new HashSet<Guid>();
    bool R(string route, Guid caller, bool admin, Guid target)
        => (bool)refuses.Invoke(null, new object[] { Enum.Parse(routeType, route), list, none, caller, target });
    Ok("sign-in: a profile is refused, the main account and a stranger are not",
       R("SignInByName", Guid.Empty, false, KIDS) && !R("SignInByName", Guid.Empty, false, MAIN) && !R("SignInByName", Guid.Empty, false, SOLO));
    Ok("an account whose own row names itself is a main account", !R("SignInById", Guid.Empty, false, MAIN));
    Ok("Quick Connect approval: a profile as caller or as target is refused",
       R("QuickConnectAuthorize", KIDS, false, MAIN) && R("QuickConnectAuthorize", MAIN, false, KIDS) && R("QuickConnectAuthorize", ADMIN, true, TEEN));
    Ok("passwords: nobody may touch a profile's through Jellyfin's routes, administrators included",
       R("Password", KIDS, false, KIDS) && R("Password", MAIN, false, KIDS) && R("Password", ADMIN, true, KIDS));
    Ok("passwords: an ordinary user's are untouched", !R("Password", SOLO, false, SOLO) && !R("Password", ADMIN, true, SOLO));
    var RETIRED = Guid.NewGuid();
    bool RR(string route, Guid caller, Guid target)
        => (bool)refuses.Invoke(null, new object[] { Enum.Parse(routeType, route), list, new HashSet<Guid> { RETIRED }, caller, target });
    Ok("a retired profile (no row left) is still refused everywhere",
       RR("SignInByName", Guid.Empty, RETIRED) && RR("Password", ADMIN, RETIRED) && RR("QuickConnectAuthorize", RETIRED, RETIRED) && RR("ForgotPassword", Guid.Empty, RETIRED));
    Ok("no route, no refusal", !R("None", KIDS, false, KIDS));
}

Console.WriteLine();
Console.WriteLine("── Registered with MVC, and checked at start-up ────────────────");
{
    var services = new ServiceCollection();
    services.AddOptions();
    var registrator = (IPluginServiceRegistrator)Activator.CreateInstance(asm.GetType("Jellyfin.Plugin.Homestead.PluginServiceRegistrator", true));
    registrator.RegisterServices(services, null);
    var mvc = services.BuildServiceProvider().GetRequiredService<IOptions<MvcOptions>>().Value;
    var entry = mvc.Filters.OfType<TypeFilterAttribute>().FirstOrDefault(f => f.ImplementationType == guardType);
    Ok("PluginServiceRegistrator adds the guard to MVC's global filters", entry != null,
       string.Join(",", mvc.Filters.Select(f => f.GetType().Name)));
    var isIn = guardType.GetMethod("IsRegisteredIn", Any);
    Ok("and the start-up check finds it there", (bool)isIn.Invoke(null, new object[] { mvc }));
    Ok("an MVC without it is reported as such", !(bool)isIn.Invoke(null, new object[] { new MvcOptions() }));

    var check = guardType.GetMethod("CheckJellyfinRoutes", Any);
    var api = typeof(Jellyfin.Api.Controllers.UserController).Assembly;
    IReadOnlyList<string> Check(Assembly a, MvcOptions o, ILogger l = null)
        => (IReadOnlyList<string>)check.Invoke(null, new object[] { a, o, l ?? NullLogger.Instance });
    log.Lines.Clear();
    var missing = Check(api, mvc, new CapturingLogger<object>(log));
    Ok("with the filter in MVC and every Jellyfin 12.4 route, parameter and field present, nothing is missing", missing.Count == 0, string.Join(", ", missing));
    Ok("and start-up logs that the guard is active", log.Lines.Any(l => l.StartsWith("Information") && l.Contains("guard is active")));
    Ok("an action with an overload (QuickConnectController.AuthorizeQuickConnect here) doesn't throw or count as missing",
       api.GetType("Jellyfin.Api.Controllers.QuickConnectController").GetMethods().Count(m => m.Name == "AuthorizeQuickConnect") == 2 && missing.Count == 0);
    log.Lines.Clear();
    missing = Check(null, mvc, new CapturingLogger<object>(log));
    Ok("without Jellyfin.Api the check says so, as critical",
       missing.Any(m => m.Contains("Jellyfin.Api")) && log.Lines.Any(l => l.StartsWith("Critical")), string.Join(", ", missing));
    missing = Check(api, new MvcOptions());
    Ok("a filter missing from MVC (never registered, or replaced) is reported", missing.Any(m => m.Contains("filter itself")), string.Join(", ", missing));

    // A Jellyfin whose parameters were renamed and whose request body lost its field.
    var changed = ChangedJellyfin.Build();
    missing = Check(changed, mvc);
    Ok("a renamed parameter is reported (UpdateUserPassword(userId))", missing.Contains("UpdateUserPassword(userId)"), string.Join(", ", missing));
    Ok("a request body without the field read is reported (AuthenticateUserByName(request.Username))",
       missing.Contains("AuthenticateUserByName(request.Username)"), string.Join(", ", missing));
    Ok("a missing action is reported", missing.Any(m => m.EndsWith(".ForgotPasswordPin")), string.Join(", ", missing));
}

Console.WriteLine();
Console.WriteLine("── Which rows make a profile, at the door ─────────────────");
{
    var saved = mappings.Cast<object>().ToList();
    // A duplicate self-row for Bard_kids, placed first.
    mappings.Clear();
    Map(KIDS, KIDS);
    foreach (var m in saved) mappings.Add(m);
    var r = Run(U, "AuthenticateUserByName", As(null), ByName("Bard_kids", ""));
    Ok("a profile with a duplicate self-row before its real row: still refused (401)", r.status == 401 && !r.ran, r.status + "");
    // The main account's own row with an empty main id (older data).
    mappings.Clear();
    Map(MAIN, Guid.Empty);
    Map(KIDS, MAIN);
    r = Run(U, "AuthenticateUserByName", As(null), ByName("Bard", SECRET_PW), Session(MAIN, "tok-main-e"));
    Ok("a main whose own row has an empty main id still signs in", r.ran && r.status == 200, r.status + "");
    r = Run(U, "UpdateUserPassword", As(MAIN), new() { ["request"] = new Jellyfin.Api.Models.UserDtos.UpdateUserPassword { NewPw = "x" } }, new NoContentResult());
    Ok("and changes its own password", r.ran && r.status == 204, r.status + "");
    r = Run(U, "AuthenticateUserByName", As(null), ByName("Bard_kids", ""));
    Ok("while its profile is still refused", r.status == 401 && !r.ran, r.status + "");
    mappings.Clear();
    foreach (var m in saved) mappings.Add(m);

    // A retired profile: its row is gone, the id is on the retired list.
    var retiredList = (List<Guid>)cfgType.GetProperty("RetiredProfileUserIds").GetValue(config);
    var OLDKID = Guid.NewGuid(); world.Add(OLDKID, "Bard_oldkid");
    retiredList.Add(OLDKID);
    r = Run(U, "AuthenticateUserByName", As(null), ByName("Bard_oldkid", ""));
    Ok("a retired profile with no row: sign-in refused (401)", r.status == 401 && !r.ran, r.status + "");
    r = Run(U, "UpdateUserPassword", As(OLDKID), new() { ["request"] = new Jellyfin.Api.Models.UserDtos.UpdateUserPassword { ResetPassword = true } });
    Ok("a retired profile resetting its own password: 403", r.status == 403 && !r.ran, r.status + "");
    var savedRows = mappings.Cast<object>().ToList();
    mappings.Clear();
    r = Run(U, "AuthenticateUserByName", As(null), ByName("Bard_oldkid", ""));
    Ok("…even with no household rows left at all", r.status == 401 && !r.ran, r.status + "");
    foreach (var m in savedRows) mappings.Add(m);
    retiredList.Remove(OLDKID);
}

Console.WriteLine();
Console.WriteLine("── /switch still works, and never asks a provider ──────────────");
{
    world.Calls.Clear();
    var r = Switch(MAIN, KIDS, "2222");
    Ok("the main account opens a profile with its PIN: 200", r.status == 200, r.status + " " + r.message);
    Ok("the session is the profile's", r.token == "minted-for-" + KIDS.ToString("N"), r.token);
    Ok("it was made with AuthenticateDirect", world.Calls.Contains("AuthenticateDirect"), string.Join(",", world.Calls));
    Ok("no authentication provider was asked (AuthenticateNewSession / AuthenticateUser never ran)",
       !world.Calls.Contains("AuthenticateNewSession") && !world.Calls.Contains("AuthenticateUser"), string.Join(",", world.Calls));
    r = Switch(MAIN, TEEN, null);
    Ok("a profile without a PIN: 200", r.status == 200, r.status + " " + r.message);
    r = Switch(KIDS, KIDS, "2222");
    Ok("a profile reopening itself with its PIN (the lock): 200", r.status == 200, r.status + " " + r.message);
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

(int status, string message, string token) Switch(Guid caller, Guid target, string pin)
{
    var rl = asm.GetType("Jellyfin.Plugin.Homestead.Controllers.RateLimiter", true);
    foreach (var f in rl.GetFields(Any).Where(f => f.FieldType == rl))
    {
        var limiter = f.GetValue(null);
        foreach (var key in new[] { target.ToString("N"), "203.0.113.7_" + target })
            limiter?.GetType().GetMethod("Reset")?.Invoke(limiter, new object[] { key });
    }

    var ctor = ctrlType.GetConstructors().First();
    var c = (ControllerBase)ctor.Invoke(ctor.GetParameters().Select(p =>
        p.ParameterType == typeof(IUserManager) ? users
        : p.ParameterType == typeof(ISessionManager) ? sessions
        : p.ParameterType == typeof(IDeviceManager) ? World.Create<IDeviceManager>(world)
        : p.ParameterType == typeof(ILibraryManager) ? World.Create<ILibraryManager>(world)
        : p.ParameterType == typeof(INetworkManager) ? World.Create<INetworkManager>(world)
        : p.ParameterType.Name.StartsWith("ILogger") ? Activator.CreateInstance(typeof(NullLogger<>).MakeGenericType(ctrlType))
        : (object)null).ToArray());
    var http = new DefaultHttpContext { User = As(caller) };
    http.Connection.RemoteIpAddress = System.Net.IPAddress.Parse("203.0.113.7");
    http.Request.Headers["Authorization"] = "MediaBrowser Client=\"Homestead\", Device=\"Apple TV\", DeviceId=\"atv-1\", Version=\"1.0\", Token=\"t\"";
    c.ControllerContext = new ControllerContext { HttpContext = http };
    var route = ctrlType.GetMethod("SwitchProfile");
    var req = Activator.CreateInstance(route.GetParameters()[0].ParameterType);
    req.GetType().GetProperty("ProfileId").SetValue(req, target);
    req.GetType().GetProperty("Pin").SetValue(req, pin);
    var task = (Task)route.Invoke(c, new[] { req });
    task.GetAwaiter().GetResult();
    var result = task.GetType().GetProperty("Result").GetValue(task);
    var inner = result?.GetType().GetProperty("Result")?.GetValue(result) ?? result;
    if (inner is ObjectResult o)
    {
        var token = o.Value?.GetType().GetProperty("ActiveProfileToken")?.GetValue(o.Value) as string;
        return (o.StatusCode ?? 200, o.Value as string, token);
    }
    return (inner is StatusCodeResult s ? s.StatusCode : -1, inner?.GetType().Name, null);
}

// ── A modelled Jellyfin ──────────────────────────────────────────────────────

public class World
{
    public Dictionary<Guid, User> Users = new();
    public List<string> LoggedOut = new();
    public List<(Guid Id, string Password)> PasswordChanges = new();
    public List<string> Calls = new();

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
        W.Calls.Add(m.Name);
        switch (m.Name)
        {
            case "GetUserById":
                return W.Users.TryGetValue((Guid)args[0], out var u) ? u : null;
            case "GetUserByName":
                // Jellyfin matches names without regard to case.
                return W.Users.Values.FirstOrDefault(x => string.Equals(x.Username, (string)args[0], StringComparison.OrdinalIgnoreCase));
            case "GetUsers":
                return W.Users.Values.ToList();
            case "ChangePassword":
                W.PasswordChanges.Add(((Guid)args[0], (string)args[1]));
                return Task.CompletedTask;
            case "Logout" when args.Length == 1 && args[0] is string token:
                W.LoggedOut.Add(token);
                return Task.CompletedTask;
            case "GetUserDto":
                var user = (User)args[0];
                return new UserDto
                {
                    Id = user.Id,
                    Name = user.Username,
                    Policy = new UserPolicy { AuthenticationProviderId = user.AuthenticationProviderId, PasswordResetProviderId = "x" },
                    Configuration = new UserConfiguration(),
                };
            case "AuthenticateDirect":
            {
                var req = (AuthenticationRequest)args[0];
                return Task.FromResult(new AuthenticationResult { AccessToken = "minted-for-" + req.UserId.ToString("N") });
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

public class CapturingLog
{
    public List<string> Lines = new();
}

public class CapturingLogger<T> : ILogger<T>
{
    private readonly CapturingLog _log;
    public CapturingLogger(CapturingLog log) { _log = log; }
    public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
        => _log.Lines.Add(logLevel + ": " + formatter(state, exception) + (exception == null ? "" : " | " + exception.Message));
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

// Jellyfin 12.4's controllers and request bodies, by their real full names, member names
// and parameter names (Jellyfin.Api is not on NuGet; checked against the v12.4 source).
namespace Jellyfin.Api.Controllers
{
    using Jellyfin.Api.Models.UserDtos;

    public class UserController
    {
        public void AuthenticateUserByName(AuthenticateUserByName request) { }
        public void AuthenticateUser(Guid userId, string pw) { }
        public void AuthenticateWithQuickConnect(QuickConnectDto request) { }
        public void UpdateUserPassword(Guid? userId, UpdateUserPassword request) { }
        public void UpdateUserPasswordLegacy(Guid userId, UpdateUserPassword request) { }
        public void ForgotPassword(ForgotPasswordDto forgotPasswordRequest) { }
        public void ForgotPasswordPin(ForgotPasswordPinDto forgotPasswordPinRequest) { }
        public void GetCurrentUser() { }
    }

    public class QuickConnectController
    {
        public void AuthorizeQuickConnect(string code, Guid? userId = null) { }

        // Not in 12.4: an overload, to show the start-up check copes with one.
        public void AuthorizeQuickConnect(string code) { }
    }
}

namespace Jellyfin.Api.Models.UserDtos
{
    public class AuthenticateUserByName { public string Username { get; set; } public string Pw { get; set; } }
    public class QuickConnectDto { public string Secret { get; set; } }
    public class UpdateUserPassword { public string CurrentPw { get; set; } public string NewPw { get; set; } public bool ResetPassword { get; set; } }
    public class ForgotPasswordDto { public string EnteredUsername { get; set; } }
    public class ForgotPasswordPinDto { public string Pin { get; set; } }
}

namespace Elsewhere
{
    public class UserController
    {
        public void AuthenticateUserByName() { }
    }

    public class RenamedForgotPasswordDto { public string Name { get; set; } }
}

/// <summary>
/// A "later Jellyfin", built at run time: UpdateUserPassword's parameter renamed, the
/// sign-in request without a Username, and ForgotPasswordPin gone.
/// </summary>
static class ChangedJellyfin
{
    public static Assembly Build()
    {
        var ab = System.Reflection.Emit.AssemblyBuilder.DefineDynamicAssembly(
            new AssemblyName("Jellyfin.Api.Changed"), System.Reflection.Emit.AssemblyBuilderAccess.Run);
        var mb = ab.DefineDynamicModule("m");
        var user = mb.DefineType("Jellyfin.Api.Controllers.UserController", TypeAttributes.Public);
        void Method(System.Reflection.Emit.TypeBuilder t, string name, params (Type type, string name)[] ps)
        {
            var m = t.DefineMethod(name, MethodAttributes.Public, typeof(void), ps.Select(p => p.type).ToArray());
            for (int i = 0; i < ps.Length; i++) m.DefineParameter(i + 1, ParameterAttributes.None, ps[i].name);
            m.GetILGenerator().Emit(System.Reflection.Emit.OpCodes.Ret);
        }
        Method(user, "AuthenticateUserByName", (typeof(object), "request"));
        Method(user, "AuthenticateUser", (typeof(Guid), "userId"), (typeof(string), "pw"));
        Method(user, "AuthenticateWithQuickConnect", (typeof(object), "request"));
        Method(user, "UpdateUserPassword", (typeof(Guid?), "id"), (typeof(object), "request"));
        Method(user, "UpdateUserPasswordLegacy", (typeof(Guid), "userId"), (typeof(object), "request"));
        Method(user, "ForgotPassword", (typeof(Jellyfin.Api.Models.UserDtos.ForgotPasswordDto), "forgotPasswordRequest"));
        user.CreateType();
        var qc = mb.DefineType("Jellyfin.Api.Controllers.QuickConnectController", TypeAttributes.Public);
        Method(qc, "AuthorizeQuickConnect", (typeof(string), "code"), (typeof(Guid?), "userId"));
        qc.CreateType();
        return ab;
    }
}
