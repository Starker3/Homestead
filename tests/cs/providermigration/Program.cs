using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Authentication;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging.Abstractions;

// ─────────────────────────────────────────────────────────────────────────────
// Homestead, no-PIN-sign-in rule: the "TVs & Apps" PIN sign-in is gone, and so is anything it left
// behind in Jellyfin's user table.
//
//   1. UpstreamProviderMigration resets every account bound to upstream Bonfire's removed provider
//      to Jellyfin's default provider, leaves its password hash alone, logs it, and leaves
//      every other account untouched. With nothing bound (our case) it does nothing.
//   2. The plugin no longer contains an authentication provider, the three settings, or
//      anything that edits /Users/Public, so a hidden profile never appears on a sign-in
//      screen.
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

var mig = asm.GetType("Jellyfin.Plugin.Homestead.Auth.UpstreamProviderMigration", true);
var run = mig.GetMethod("RunAsync", Any);
var resolve = mig.GetMethod("ResolveDefaultProviderId", Any);
var upstreamId = (string)mig.GetField("UpstreamProviderId", Any).GetValue(null);
var fallbackId = (string)mig.GetField("DefaultProviderIdFallback", Any).GetValue(null);

const string DefaultId = "Jellyfin.Server.Implementations.Users.DefaultAuthenticationProvider";
const string LdapId = "Jellyfin.Plugin.LDAP_Auth.LdapAuthenticationProviderPlugin";
const string ResetId = "Jellyfin.Server.Implementations.Users.DefaultPasswordResetProvider";

Console.WriteLine();
Console.WriteLine("── The migration exists and names the right provider ───────────");
Ok("UpstreamProviderMigration.RunAsync exists", run != null);
Ok("it targets upstream's provider id", upstreamId == "Jellyfin.Profiles.Auth.BonfirePinAuthenticationProvider");
Ok("its fallback is Jellyfin's default provider", fallbackId == DefaultId);

User MakeUser(string name, string provider, string hash)
{
    var u = new User(name, provider, ResetId);
    u.Password = hash;
    return u;
}

async Task<int> Run(FakeUsers users, IUserManager proxy, string target = DefaultId, Func<string, string> hash = null,
    Microsoft.Extensions.Logging.ILogger logger = null)
{
    var t = (Task<int>)run.Invoke(null, new object[] { proxy, target, logger ?? NullLogger.Instance, hash });
    return await t;
}

Console.WriteLine();
Console.WriteLine("── An upstream-Bonfire-bound account is reset; others are left alone ─────");
{
    var bound = MakeUser("bard", upstreamId, "$PBKDF2$main-hash");
    var boundProfile = MakeUser("bard_kids", upstreamId.ToUpperInvariant(), "$PBKDF2$kids-hash");
    var normal = MakeUser("guest", DefaultId, "$PBKDF2$guest-hash");
    var ldap = MakeUser("ldapuser", LdapId, null);
    var users = FakeUsers.Create(new[] { bound, boundProfile, normal, ldap }, out var proxy);

    var changed = await Run(users, proxy);
    Ok("two accounts changed", changed == 2, changed.ToString());
    Ok("the main account is back on Jellyfin's default provider", bound.AuthenticationProviderId == DefaultId);
    Ok("so is the profile (id matched case-insensitively)", boundProfile.AuthenticationProviderId == DefaultId);
    Ok("the main account's password hash is untouched", bound.Password == "$PBKDF2$main-hash");
    Ok("the profile's password hash is untouched", boundProfile.Password == "$PBKDF2$kids-hash");
    Ok("each change was written through UpdateUserAsync",
       users.Updated.Count == 2 && users.Updated.Contains(bound.Id) && users.Updated.Contains(boundProfile.Id));
    Ok("the default-provider account was not written", !users.Updated.Contains(normal.Id) && normal.AuthenticationProviderId == DefaultId);
    Ok("the LDAP account was not written", !users.Updated.Contains(ldap.Id) && ldap.AuthenticationProviderId == LdapId);

    var again = await Run(users, proxy);
    Ok("a second start-up changes nothing", again == 0 && users.Updated.Count == 2);
}

Console.WriteLine();
Console.WriteLine("── M4: an account moved with no password gets a random one ─────");
{
    // on Jellyfin's default provider an account with no password
    // opens with an empty one, so the move gives it a random password in the same write.
    var bare = MakeUser("bard_tv", upstreamId, null);
    var empty = MakeUser("bard_old", upstreamId, "");
    var users = FakeUsers.Create(new[] { bare, empty }, out var proxy);
    var log = new ListLogger();
    var changed = await Run(users, proxy, hash: p => "$HASHED$" + p, logger: log);
    Ok("both accounts moved", changed == 2, changed.ToString());
    var w1 = users.Writes.FirstOrDefault(w => w.Id == bare.Id);
    Ok("the new password was in the same write as the provider change (one UpdateUserAsync, no ChangePassword)",
       w1.Provider == DefaultId && w1.Password != null && w1.Password.StartsWith("$HASHED$") && users.PasswordChanges.Count == 0,
       w1.Provider + " " + w1.Password);
    var pw = w1.Password?.Substring("$HASHED$".Length) ?? "";
    Ok("a 256-bit random password", pw.Length == 64 && pw.All(Uri.IsHexDigit), pw.Length.ToString());
    Ok("an empty-string password is treated the same", users.Writes.Any(w => w.Id == empty.Id && w.Password != null && w.Password.StartsWith("$HASHED$")));
    Ok("different for each account", users.Writes.Select(w => w.Password).Distinct().Count() == 2);
    Ok("the log says so, and never holds the password",
       log.Lines.Any(l => l.Contains("given a random password")) && !log.Lines.Any(l => l.Contains(pw)), string.Join(" | ", log.Lines));
}
{
    // No crypto provider to hash with: moved, then the password set through ChangePassword.
    var bare = MakeUser("bard_tv", upstreamId, null);
    var users = FakeUsers.Create(new[] { bare }, out var proxy);
    var changed = await Run(users, proxy);
    Ok("without a hasher it is moved and then given a password through ChangePassword",
       changed == 1 && users.PasswordChanges.Count == 1 && users.PasswordChanges[0].Id == bare.Id && users.PasswordChanges[0].Password.Length == 64,
       changed + " " + users.PasswordChanges.Count);
}
{
    // ChangePassword fails: it goes back on the removed provider rather than stay on the
    // default one with no password.
    var bare = MakeUser("bard_tv", upstreamId, null);
    var users = FakeUsers.Create(new[] { bare }, out var proxy);
    users.PasswordThrows = true;
    Exception thrown = null; int changed = -1;
    try { changed = await Run(users, proxy); } catch (Exception ex) { thrown = ex; }
    Ok("a failed ChangePassword does not throw and counts nothing", thrown == null && changed == 0, thrown?.Message);
    Ok("the account was written back onto the removed provider, as it was",
       users.Writes.Last().Provider == upstreamId && string.IsNullOrEmpty(users.Writes.Last().Password),
       users.Writes.Last().Provider);
}
{
    var withPw = MakeUser("bard", upstreamId, "$PBKDF2$main-hash");
    var users = FakeUsers.Create(new[] { withPw }, out var proxy);
    await Run(users, proxy, hash: p => "$HASHED$" + p);
    Ok("an account that has a password keeps it exactly", withPw.Password == "$PBKDF2$main-hash" && users.PasswordChanges.Count == 0);
}

Console.WriteLine();
Console.WriteLine("── Never used (our server): it does nothing ─────────────────────");
{
    var users = FakeUsers.Create(new[]
    {
        MakeUser("owner", DefaultId, "$h1"),
        MakeUser("owner_kids", DefaultId, "$h2"),
    }, out var proxy);
    var changed = await Run(users, proxy);
    Ok("no account changed", changed == 0);
    Ok("nothing was written", users.Updated.Count == 0);
}

Console.WriteLine();
Console.WriteLine("── Failures never stop start-up, and never leave a half-write ───");
{
    var bound = MakeUser("bard", upstreamId, "$h");
    var users = FakeUsers.Create(new[] { bound }, out var proxy);
    users.UpdateThrows = true;
    int changed = -1; Exception thrown = null;
    try { changed = await Run(users, proxy); } catch (Exception ex) { thrown = ex; }
    Ok("an UpdateUserAsync failure does not throw", thrown == null, thrown?.Message);
    Ok("and counts nothing as changed", changed == 0);
    Ok("and the in-memory entity is restored", bound.AuthenticationProviderId == upstreamId);
}
{
    var users = FakeUsers.Create(Array.Empty<User>(), out var proxy);
    users.ListThrows = true;
    int changed = -1; Exception thrown = null;
    try { changed = await Run(users, proxy); } catch (Exception ex) { thrown = ex; }
    Ok("a GetUsers failure does not throw", thrown == null, thrown?.Message);
}
{
    var bound = MakeUser("bard", upstreamId, "$h");
    var users = FakeUsers.Create(new[] { bound }, out var proxy);
    var c1 = await Run(users, proxy, "");
    var c2 = await Run(users, proxy, upstreamId);
    Ok("an empty target id is never written", c1 == 0 && users.Updated.Count == 0);
    Ok("nor is upstream Bonfire's own id", c2 == 0 && bound.AuthenticationProviderId == upstreamId);
}

Console.WriteLine();
Console.WriteLine("── The default provider id comes from the running server ───────");
{
    var fromServer = (string)resolve.Invoke(null, new object[]
    {
        new IAuthenticationProvider[] { new InvalidAuthProvider(), new Some.Namespace.DefaultAuthenticationProvider() }
    });
    Ok("the registered DefaultAuthenticationProvider's full name is used",
       fromServer == "Some.Namespace.DefaultAuthenticationProvider", fromServer);
    var none = (string)resolve.Invoke(null, new object[] { new IAuthenticationProvider[] { new InvalidAuthProvider() } });
    Ok("with none registered, the fallback is used", none == DefaultId, none);
    var nul = (string)resolve.Invoke(null, new object[] { null });
    Ok("with no list at all, the fallback is used", nul == DefaultId, nul);
}

Console.WriteLine();
Console.WriteLine("── TVs & Apps is gone from the plugin ───────────────────────────");
{
    Type[] types;
    try { types = asm.GetTypes(); }
    catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(t => t != null).ToArray(); }

    Ok("no type in the plugin implements IAuthenticationProvider",
       !types.Any(t => t.GetInterfaces().Any(i => i.FullName == typeof(IAuthenticationProvider).FullName)));
    foreach (var gone in new[] { "BonfirePinAuthenticationProvider", "PublicUserInjector", "ProfileNameRewriter",
                                 "QuickConnectGate", "SavedSignInLock", "RequestDevice" })
    {
        Ok(gone + " is gone", !types.Any(t => t.Name == gone));
    }

    var cfg = asm.GetType("Jellyfin.Plugin.Homestead.Configuration.PluginConfiguration", true);
    foreach (var setting in new[] { "EnableClientPinLogin", "EnableClientProfileList", "SkipQuickConnectOnKnownDevices", "QuickConnectSharedDeviceNames" })
    {
        Ok("the " + setting + " setting is gone", cfg.GetProperty(setting) == null);
    }

    var src = string.Join("\n", Directory.GetFiles(root, "*.cs", SearchOption.AllDirectories)
        .Where(f => !f.Contains(Path.DirectorySeparatorChar + "tests" + Path.DirectorySeparatorChar)
                 && !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar)
                 && !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar))
        .Select(File.ReadAllText));
    var codeOnly = string.Join("\n", src.Split('\n').Where(l => !l.TrimStart().StartsWith("//") && !l.TrimStart().StartsWith("///")));
    Ok("nothing registers an IAuthenticationProvider", !codeOnly.Contains("<IAuthenticationProvider,"));
    Ok("no plugin code matches /Users/Public (hidden profiles stay off sign-in screens)",
       !codeOnly.Contains("/Users/Public"));
    Ok("no plugin code writes AuthenticationProviderId except the migration",
       codeOnly.Split('\n').Where(l => l.Contains("AuthenticationProviderId =")).All(l => l.Contains("defaultProviderId") || l.Contains("previous")));

    var boot = File.ReadAllText(Path.Combine(root, "Injection", "ProfilesBootstrapTask.cs"));
    Ok("the bootstrap runs the migration at start-up", boot.Contains("MigrateOffUpstreamProvider();")
       && boot.Contains("UpstreamProviderMigration.RunAsync("));
    Ok("and no longer reconciles accounts onto a PIN provider", !boot.Contains("ReconcileAuthProviders"));

    var policy = File.ReadAllText(Path.Combine(root, "Controllers", "ProfilesBaseController.cs"));
    Ok("profiles are still forced hidden by the policy copy", policy.Contains("IsHidden = true"));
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

public class ListLogger : Microsoft.Extensions.Logging.ILogger
{
    public List<string> Lines = new();
    public IDisposable BeginScope<TState>(TState state) => null;
    public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
    public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
        => Lines.Add(formatter(state, exception));
}

public class FakeUsers : DispatchProxy
{
    public List<User> All = new();
    public List<Guid> Updated = new();
    public List<(Guid Id, string Provider, string Password)> Writes = new();
    public List<(Guid Id, string Password)> PasswordChanges = new();
    public bool UpdateThrows;
    public bool ListThrows;
    public bool PasswordThrows;

    public static FakeUsers Create(IEnumerable<User> users, out IUserManager proxy)
    {
        proxy = Create<IUserManager, FakeUsers>();
        var self = (FakeUsers)(object)proxy;
        self.All = users.ToList();
        return self;
    }

    protected override object Invoke(MethodInfo m, object[] args)
    {
        switch (m.Name)
        {
            case "GetUsers":
                if (ListThrows) throw new InvalidOperationException("user table unreadable");
                return All.AsEnumerable();
            case "UpdateUserAsync":
                if (UpdateThrows) return Task.FromException(new InvalidOperationException("db locked"));
                Updated.Add(((User)args[0]).Id);
                Writes.Add((((User)args[0]).Id, ((User)args[0]).AuthenticationProviderId, ((User)args[0]).Password));
                return Task.CompletedTask;
            case "ChangePassword":
                if (PasswordThrows) return Task.FromException(new InvalidOperationException("password store failed"));
                PasswordChanges.Add(((Guid)args[0], (string)args[1]));
                return Task.CompletedTask;
            default:
                throw new NotSupportedException("the migration called IUserManager." + m.Name + ", which this harness does not model");
        }
    }
}

sealed class InvalidAuthProvider : IAuthenticationProvider
{
    public string Name => "InvalidAuthProvider";
    public bool IsEnabled => true;
    public Task<ProviderAuthenticationResult> Authenticate(string username, string password) => throw new NotSupportedException();
    public Task ChangePassword(User user, string newPassword) => Task.CompletedTask;
}

namespace Some.Namespace
{
    sealed class DefaultAuthenticationProvider : IAuthenticationProvider
    {
        public string Name => "Default";
        public bool IsEnabled => true;
        public Task<ProviderAuthenticationResult> Authenticate(string username, string password) => throw new NotSupportedException();
        public Task ChangePassword(User user, string newPassword) => Task.CompletedTask;
    }
}
