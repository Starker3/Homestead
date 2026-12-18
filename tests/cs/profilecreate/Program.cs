using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging.Abstractions;

// ─────────────────────────────────────────────────────────────────────────────
// Homestead, random-password rule: a profile can never exist without a strong random password.
//
// Upstream set the profile's password through a reflection shim that logged and carried on
// when the method was missing, so a hidden account could be left with no password, and
// Jellyfin's default provider accepts any password for such an account. The Homestead
// creates the account through ProfileAccountProvisioner, which:
//
//   - sets the password with the public IUserManager.ChangePassword(Guid, string);
//   - reads the account back and refuses one with no stored hash;
//   - deletes the half-created account on ANY failure after creation;
//   - commits the mapping row only after everything else succeeded.
//
// A DispatchProxy stands in for Jellyfin's user manager, so each failure can be forced.
// ─────────────────────────────────────────────────────────────────────────────

const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic
                       | BindingFlags.Instance | BindingFlags.Static;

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
        d = Path.GetDirectoryName(d);
    return d ?? throw new Exception("could not find the repository root");
}

var root = RepoRoot();
var tfm = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(
    Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)).Name;
var asm = Assembly.LoadFrom(Path.Combine(root, "bin", "Release", tfm, "Jellyfin.Plugin.Homestead.dll"));

var provisioner = asm.GetType("Jellyfin.Plugin.Homestead.Controllers.ProfileAccountProvisioner", true);
var create = provisioner.GetMethod("CreateAsync", Any);

Console.WriteLine();
Console.WriteLine("── The provisioner exists ──────────────────────────────────────");
Ok("ProfileAccountProvisioner.CreateAsync exists", create != null);

var afterCommitLog = new List<string>();
async Task<(object result, FakeUsers users, int configured, int committed)> Run(
    string mode, bool configureThrows = false, bool commitThrows = false, string password = "a1b2c3",
    int afterCommitFailures = 0)
{
    afterCommitLog.Clear();
    var failuresLeft = afterCommitFailures;
    var users = FakeUsers.Create(mode, out var proxy);
    int configured = 0, committed = 0;
    Func<User, Task> configure = u =>
    {
        configured++;
        if (configureThrows) throw new InvalidOperationException("policy write failed");
        return Task.CompletedTask;
    };
    Action<User> commit = u =>
    {
        if (commitThrows) throw new IOException("config save failed");
        committed++;
        afterCommitLog.Add("commit");
    };
    Func<User, Task> afterCommit = u =>
    {
        afterCommitLog.Add("signed-out:" + u.Id);
        if (failuresLeft-- > 0) throw new InvalidOperationException("revoke failed");
        return Task.CompletedTask;
    };
    var task = (Task)create.Invoke(null, new object[]
    {
        proxy, "bard_kids", password, configure, commit, NullLogger.Instance, afterCommit
    });
    await task;
    var result = task.GetType().GetProperty("Result").GetValue(task);
    return (result, users, configured, committed);
}

bool Succeeded(object r) => (bool)r.GetType().GetProperty("Succeeded").GetValue(r);
string Error(object r) => (string)r.GetType().GetProperty("Error").GetValue(r);
bool RollbackFailed(object r) => (bool)r.GetType().GetProperty("RollbackFailed").GetValue(r);

Console.WriteLine();
Console.WriteLine("── Success: the password is set and the mapping committed ───────");
{
    var (r, u, conf, com) = await Run("ok");
    Ok("succeeds", Succeeded(r), Error(r));
    Ok("the password went through the public ChangePassword(Guid, string)", u.Calls.Contains("ChangePassword(Guid,String)"));
    Ok("the account exists with a stored password hash", u.Users.Count == 1 && !string.IsNullOrEmpty(u.Users.Values.Single().Password));
    Ok("policy was applied once", conf == 1);
    Ok("the mapping was committed once", com == 1);
    Ok("nothing was deleted", !u.Calls.Contains("DeleteUserAsync"));
    var created = u.CreatedNames.SingleOrDefault() ?? "";
    Ok("the account is created under a random temporary name, not the real one",
       created.StartsWith("homestead_tmp_", StringComparison.Ordinal) && created.Length == "homestead_tmp_".Length + 32 && created != "bard_kids", created);
    int iPw = u.Calls.IndexOf("ChangePassword(Guid,String)"), iRename = u.Calls.IndexOf("RenameUser");
    Ok("it gets its real name only after the password is set and read back", iPw >= 0 && iRename > iPw,
       string.Join(" ", u.Calls));
    Ok("and ends up with the real name", u.Users.Values.Single().Username == "bard_kids");
    var (r2, u2, _, _) = await Run("ok");
    Ok("two creations never share a temporary name", u2.CreatedNames.Single() != created);
}

Console.WriteLine();
Console.WriteLine("── H1: once the mapping is saved, the new account is signed out everywhere ──");
{
    var (r, u, conf, com) = await Run("ok");
    var id = u.Users.Keys.Single();
    Ok("succeeds", Succeeded(r), Error(r));
    Ok("the sign-out ran once, for the new account, after the mapping was committed",
       afterCommitLog.SequenceEqual(new[] { "commit", "signed-out:" + id }), string.Join(" ", afterCommitLog));
    (r, u, conf, com) = await Run("ok", afterCommitFailures: 1);
    Ok("a sign-out that fails once is tried again", afterCommitLog.Count(x => x.StartsWith("signed-out")) == 2 && Succeeded(r),
       string.Join(" ", afterCommitLog));
    (r, u, conf, com) = await Run("ok", afterCommitFailures: 5);
    Ok("one that keeps failing is logged, and the saved profile stands", Succeeded(r) && u.Users.Count == 1 && com == 1,
       string.Join(" ", afterCommitLog));
    (r, u, conf, com) = await Run("password-throws");
    Ok("a creation that fails never reaches the sign-out (there is no profile)", !afterCommitLog.Any(x => x.StartsWith("signed-out")));
    var isTemp = provisioner.GetMethod("IsTempName", Any);
    Ok("IsTempName: the prefix in any case", (bool)isTemp.Invoke(null, new object[] { "HOMESTEAD_TMP_abc" })
       && (bool)isTemp.Invoke(null, new object[] { "homestead_tmp_abc" }));
    Ok("IsTempName: not a real name", !(bool)isTemp.Invoke(null, new object[] { "bard_kids" })
       && !(bool)isTemp.Invoke(null, new object[] { null }) && !(bool)isTemp.Invoke(null, new object[] { "homestead_tmpx" }));
    var src = File.ReadAllText(Path.Combine(root, "Controllers", "ProfilesController.cs"));
    Ok("the controller signs the new account out through AccountSignOut.EverywhereAsync",
       src.Contains("targetUser => Auth.AccountSignOut.EverywhereAsync(_sessionManager, _deviceManager, targetUser.Id, _logger)"));
    var signOut = asm.GetType("Jellyfin.Plugin.Homestead.Auth.AccountSignOut", true).GetMethod("EverywhereAsync", Any);
    var rec = new List<string>();
    var someone = Guid.NewGuid();
    var sess = Recorder.Make<MediaBrowser.Controller.Session.ISessionManager>(rec, someone);
    var devs = Recorder.Make<MediaBrowser.Controller.Devices.IDeviceManager>(rec, someone);
    var left = await (Task<int>)signOut.Invoke(null, new object[] { sess, devs, someone, NullLogger.Instance });
    Ok("AccountSignOut revokes every token of the account (no current token is kept)",
       rec.Contains("RevokeUserTokens:" + someone + ":"), string.Join(" ", rec));
    Ok("and deletes a device row still there afterwards", left == 1 && rec.Contains("DeleteDevice:leftover-device"), string.Join(" ", rec));
}

Console.WriteLine();
Console.WriteLine("── ChangePassword throws: no user, no mapping, an error ─────────");
{
    var (r, u, conf, com) = await Run("password-throws");
    Ok("fails", !Succeeded(r));
    Ok("with an error for the caller", !string.IsNullOrEmpty(Error(r)));
    Ok("the half-created account was deleted", u.Calls.Contains("DeleteUserAsync"));
    Ok("no account is left", u.Users.Count == 0);
    Ok("policy was never applied", conf == 0);
    Ok("no mapping was committed", com == 0);
}

Console.WriteLine();
Console.WriteLine("── ChangePassword 'succeeds' but stores nothing: fails closed ────");
{
    var (r, u, conf, com) = await Run("password-noop");
    Ok("fails", !Succeeded(r));
    Ok("the account was deleted", u.Users.Count == 0 && u.Calls.Contains("DeleteUserAsync"));
    Ok("no mapping was committed", com == 0);
}

Console.WriteLine();
Console.WriteLine("── A failure after the password (policy, mapping save) also rolls back ──");
{
    var (r, u, conf, com) = await Run("ok", configureThrows: true);
    Ok("policy failure: fails", !Succeeded(r));
    Ok("policy failure: no account is left", u.Users.Count == 0);
    Ok("policy failure: no mapping", com == 0);
}
{
    var (r, u, conf, com) = await Run("ok", commitThrows: true);
    Ok("mapping save failure: fails", !Succeeded(r));
    Ok("mapping save failure: no account is left", u.Users.Count == 0);
}

Console.WriteLine();
Console.WriteLine("── The rename to the real name fails: rolled back too ──────────");
{
    var (r, u, conf, com) = await Run("rename-throws");
    Ok("fails", !Succeeded(r));
    Ok("no account is left", u.Users.Count == 0);
    Ok("no mapping was committed", com == 0);
}

Console.WriteLine();
Console.WriteLine("── Delete fails too: the account is turned off, and it says so ──");
{
    var (r, u, conf, com) = await Run("password-throws+delete-throws");
    Ok("fails", !Succeeded(r));
    Ok("reports that the rollback failed", RollbackFailed(r));
    Ok("the leftover account was disabled and hidden", u.DisabledIds.Count == 1);
    Ok("the message says it was turned off", Error(r).Contains("turned off and hidden"), Error(r));
    Ok("no mapping was committed", com == 0);
}

Console.WriteLine();
Console.WriteLine("── Delete and turning off both fail: the message says so ──");
{
    var (r, u, conf, com) = await Run("password-throws+delete-throws+disable-throws");
    Ok("fails", !Succeeded(r));
    Ok("reports that the rollback failed", RollbackFailed(r));
    Ok("the message does not claim it was turned off",
       !Error(r).Contains("turned off and hidden") && Error(r).Contains("could not be deleted or turned off"), Error(r));
    Ok("it names the leftover account's id for the log", r.GetType().GetProperty("LeftoverId").GetValue(r) is Guid);
    Ok("no mapping was committed", com == 0);
}

Console.WriteLine();
Console.WriteLine("── An empty password is refused before any account exists ───────");
{
    var (r, u, conf, com) = await Run("ok", password: "");
    Ok("fails", !Succeeded(r));
    Ok("no account was created", !u.Calls.Contains("CreateUserAsync") && u.Users.Count == 0);
}

Console.WriteLine();
Console.WriteLine("── The generated password is strong ─────────────────────────────");
{
    var ctl = asm.GetType("Jellyfin.Plugin.Homestead.Controllers.ProfilesController", true);
    var gen = ctl.GetMethod("NewProfilePassword", Any);
    Ok("ProfilesController.NewProfilePassword exists", gen != null);
    if (gen != null)
    {
        var a = (string)gen.Invoke(null, null);
        var b = (string)gen.Invoke(null, null);
        Ok("64 hex characters (256 bits)", a.Length == 64 && a.All(Uri.IsHexDigit), a.Length.ToString());
        Ok("different every time", a != b);
    }
}

Console.WriteLine();
Console.WriteLine("── Wiring: the controller uses it, and the shim is gone ─────────");
{
    var src = File.ReadAllText(Path.Combine(root, "Controllers", "ProfilesController.cs"));
    var baseSrc = File.ReadAllText(Path.Combine(root, "Controllers", "ProfilesBaseController.cs"));
    Ok("CreateProfileCore creates accounts through ProfileAccountProvisioner.CreateAsync",
       src.Contains("ProfileAccountProvisioner.CreateAsync("));
    Ok("the controller never calls CreateUserAsync directly",
       !src.Contains("_userManager.CreateUserAsync("));
    Ok("ChangePasswordCompat is gone", !src.Contains("ChangePasswordCompat") && !baseSrc.Contains("ChangePasswordCompat"));
    Ok("no reflection lookup of GetUsers/Users/ChangePassword remains",
       !baseSrc.Contains("GetMethod(\"GetUsers\"") && !baseSrc.Contains("GetProperty(\"Users\"")
       && !baseSrc.Contains("GetMethod(\"ChangePassword\""));
}

Console.WriteLine();
if (fails.Count > 0)
{
    foreach (var f in fails) Console.WriteLine("   - " + f);
    Console.WriteLine($"{pass} passed, {fails.Count} failed");
    return 1;
}
Console.WriteLine($"{pass} passed, 0 failed");
return 0;

// A user manager whose password and delete steps can be made to fail.
public class FakeUsers : DispatchProxy
{
    public Dictionary<Guid, User> Users { get; } = new();
    public List<string> Calls { get; } = new();
    public List<Guid> DisabledIds { get; } = new();
    public List<string> CreatedNames { get; } = new();
    private string _mode;

    public static FakeUsers Create(string mode, out IUserManager proxy)
    {
        proxy = Create<IUserManager, FakeUsers>();
        var self = (FakeUsers)(object)proxy;
        self._mode = mode;
        return self;
    }

    protected override object Invoke(MethodInfo m, object[] args)
    {
        var sig = m.Name;
        if (m.Name == "ChangePassword")
            sig += "(" + string.Join(",", m.GetParameters().Select(p => p.ParameterType.Name)) + ")";
        Calls.Add(sig);

        switch (m.Name)
        {
            case "CreateUserAsync":
            {
                CreatedNames.Add((string)args[0]);
                var u = new User((string)args[0],
                    "Jellyfin.Server.Implementations.Users.DefaultAuthenticationProvider",
                    "Jellyfin.Server.Implementations.Users.DefaultPasswordResetProvider");
                Users[u.Id] = u;
                return Task.FromResult(u);
            }
            case "ChangePassword":
            {
                if (_mode.StartsWith("password-throws", StringComparison.Ordinal))
                    return Task.FromException(new MissingMethodException("ChangePassword"));
                if (_mode == "password-noop") return Task.CompletedTask;
                var id = (Guid)args[0];
                Users[id].Password = "$PBKDF2-SHA512$iterations=210000$" + ((string)args[1]).Length;
                return Task.CompletedTask;
            }
            case "RenameUser":
            {
                if (_mode.Contains("rename-throws"))
                    return Task.FromException(new ArgumentException("A user with the name already exists."));
                Users[(Guid)args[0]].Username = (string)args[2];
                return Task.CompletedTask;
            }
            case "GetUserById":
                return Users.TryGetValue((Guid)args[0], out var found) ? found : null;
            case "DeleteUserAsync":
                if (_mode.Contains("delete-throws"))
                    return Task.FromException(new InvalidOperationException("delete failed"));
                Users.Remove((Guid)args[0]);
                return Task.CompletedTask;
            case "GetUserDto":
                return new MediaBrowser.Model.Dto.UserDto { Policy = new MediaBrowser.Model.Users.UserPolicy() };
            case "UpdatePolicyAsync":
            {
                if (_mode.Contains("disable-throws"))
                    return Task.FromException(new InvalidOperationException("db locked"));
                var p = (MediaBrowser.Model.Users.UserPolicy)args[1];
                if (p.IsDisabled && p.IsHidden) DisabledIds.Add((Guid)args[0]);
                return Task.CompletedTask;
            }
            default:
                throw new NotSupportedException("the provisioner called IUserManager." + m.Name + ", which this harness does not model");
        }
    }
}

// Records the session and device calls AccountSignOut makes. One device row of the account is
// still there after the revoke, as if added while it ran.
public class Recorder : DispatchProxy
{
    public List<string> Log;
    public Guid User;

    public static T Make<T>(List<string> log, Guid user) where T : class
    {
        var p = Create<T, Recorder>();
        ((Recorder)(object)p).Log = log;
        ((Recorder)(object)p).User = user;
        return p;
    }

    protected override object Invoke(MethodInfo m, object[] args)
    {
        switch (m.Name)
        {
            case "RevokeUserTokens":
                Log.Add("RevokeUserTokens:" + args[0] + ":" + args[1]);
                return Task.CompletedTask;
            case "GetDevices":
            {
                var q = (Jellyfin.Data.Queries.DeviceQuery)args[0];
                var rows = new List<Jellyfin.Database.Implementations.Entities.Security.Device>();
                if (q.UserId == User)
                    rows.Add(new Jellyfin.Database.Implementations.Entities.Security.Device(User, "app", "1", "tv", "leftover-device"));
                return new MediaBrowser.Model.Querying.QueryResult<Jellyfin.Database.Implementations.Entities.Security.Device>(rows);
            }
            case "DeleteDevice":
                Log.Add("DeleteDevice:" + ((Jellyfin.Database.Implementations.Entities.Security.Device)args[0]).DeviceId);
                return Task.CompletedTask;
            default:
                throw new NotSupportedException(m.Name);
        }
    }
}
