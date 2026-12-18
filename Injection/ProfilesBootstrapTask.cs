using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Homestead.Configuration;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Hosting;
using System.Linq;
using MediaBrowser.Controller.Library;
using Jellyfin.Plugin.Homestead.Auth;
using Jellyfin.Plugin.Homestead.Controllers;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Homestead
{
    /// <summary>
    /// Runs once every time the Jellyfin server starts via the IHostedService lifecycle.
    ///
    /// Ensures that the Profiles client script tag is present in Jellyfin's index.html
    /// so the profile gate and switch button load automatically for all users without
    /// any manual post-installation steps.
    ///
    /// The patch is idempotent — if the tag is already present the file is left untouched.
    /// Because Jellyfin replaces index.html when the web client is updated, running
    /// this check on every startup keeps the injection self-healing.
    ///
    /// If the file cannot be written (admin-locked directory, insufficient permissions)
    /// a clear, platform-specific warning is written to the Jellyfin log with
    /// copy-pasteable fix commands for Docker, Linux, and Windows.
    /// </summary>
    public class ProfilesBootstrapTask : IHostedService
    {
        // The script fragments and the injection logic now live in WebInjection, shared
        // with the middleware that serves index.html straight from the request pipeline.
        // These forwarders keep the rest of this file — and the dashboard status it feeds —
        // reading exactly as before.
        internal static string ScriptVersion => WebInjection.ScriptVersion;


        /// <summary>
        /// The OS account the Jellyfin process is running under.
        ///
        /// Permission instructions otherwise have to guess: on Windows, Jellyfin may run as a
        /// service (NT AUTHORITY\NetworkService) or as the logged-in user (tray/desktop mode),
        /// and on Linux the service account is conventionally "jellyfin" but frequently is not.
        /// Guessing forces a blunderbuss grant to every local user; knowing the account lets the
        /// dashboard emit one exact command that grants access to precisely that account.
        /// </summary>
        internal static string? RunningAccount
        {
            get
            {
                try
                {
                    if (OperatingSystem.IsWindows())
                    {
                        var name = System.Security.Principal.WindowsIdentity.GetCurrent()?.Name;
                        if (!string.IsNullOrWhiteSpace(name)) return name;
                    }
                    var user = Environment.UserName;
                    return string.IsNullOrWhiteSpace(user) ? null : user;
                }
                catch
                {
                    // Identity lookup is best-effort — the UI falls back to generic guidance.
                    return null;
                }
            }
        }

        // Shared with the middleware — see WebInjection for what these contain and why.
        private const string BodyMarker = WebInjection.BodyMarker;
        private const string HeadMarker = WebInjection.HeadMarker;

        // Exposed so the dashboard page JS can check whether setup is complete.
        internal static bool InjectionSucceeded { get; private set; }
        internal static bool IsVersionStale { get; private set; }
        internal static string? IndexPath { get; private set; }

        /// <summary>
        /// Other jellyfin-web index.html files found on this system, beyond the one being
        /// patched. Normally empty; anything here is a candidate for what is really being
        /// served.
        /// </summary>
        internal static List<string> OtherIndexPaths { get; private set; } = new();

        /// <summary>
        /// Human-readable reason the last injection attempt could not complete, or null when
        /// everything is fine. Surfaced on the dashboard so the banner can say what is actually
        /// wrong instead of listing every possible fix.
        /// </summary>
        internal static string? LastFailureReason { get; private set; }

        // These flags used to be computed exactly once, during StartAsync. That made the
        // dashboard banner a snapshot of server-boot state: a user could run the documented
        // chmod/icacls command, reload the page, and still see the failure warning, because
        // nothing re-read index.html until the next full Jellyfin restart. The static
        // self-reference lets the admin endpoints re-evaluate (and retry) on demand.
        /// <summary>
        /// True when this copy of the plugin was loaded after Jellyfin had already started,
        /// which is what happens when a plugin is installed or updated on a running server.
        /// <para>
        /// Jellyfin calls <c>RegisterServices</c> on every plugin during host startup, and
        /// that is the only place the pipeline hook can be added — an
        /// <see cref="Microsoft.AspNetCore.Hosting.IStartupFilter"/> registered later has
        /// nothing left to filter. So an assembly that is answering requests while its own
        /// <see cref="ProfilesIndexMiddleware.IsRegistered"/> is still false was loaded too
        /// late, and its middleware will not serve anything until the server restarts.
        /// </para>
        /// <para>
        /// Issue #25: this state looked exactly like a permissions failure. The old build's
        /// middleware is usually still in the pipeline, so the switcher keeps working while
        /// the settings page reports that injection failed and tells the administrator to
        /// chmod a file that has nothing to do with it. The fix is a restart, and only a
        /// real one — Jellyfin's own Restart button does not restart the process on most
        /// container images.
        /// </para>
        /// </summary>
        internal static bool RestartRequired => !ProfilesIndexMiddleware.IsRegistered;

        /// <summary>
        /// The version of this plugin that is <b>running</b>, and the newest version present
        /// on disk. They differ exactly when Homestead has been installed or updated on a
        /// server that has not restarted since.
        /// <para>
        /// Issue #25: the dashboard said a restart was required and left it there. An
        /// administrator who has already restarted — or who restarted the wrong thing, which
        /// on Docker is Jellyfin's own Restart button on most images — has no way to tell a
        /// stale message from a real one. Two version numbers are checkable: if the running
        /// version is already the newest installed, the message is wrong and the reader can
        /// see that for themselves.
        /// </para>
        /// <para>
        /// Read off the folder names, because that is where the answer is. Jellyfin installs
        /// each version into its own <c>{Name}_{Version}</c> directory and loads exactly one
        /// of them; the rest sit there until it restarts. The prefix is taken from the folder
        /// this assembly was loaded from rather than hardcoded — the same reasoning as
        /// CleanupOldDlls, where a hardcoded "Homestead" would never have matched.
        /// </para>
        /// </summary>
        internal static (string Running, string? NewestInstalled) FindInstalledVersions()
        {
            var running = System.Reflection.CustomAttributeExtensions
                .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(
                    typeof(ProfilesBootstrapTask).Assembly)
                ?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(running))
            {
                var plus = running.IndexOf('+');
                if (plus > 0) running = running.Substring(0, plus);
            }
            else
            {
                running = typeof(ProfilesBootstrapTask).Assembly.GetName().Version?.ToString();
            }
            running ??= "unknown";

            var dir = Path.GetDirectoryName(typeof(ProfilesBootstrapTask).Assembly.Location);
            return (running, NewestVersionBeside(dir));
        }

        /// <summary>
        /// The highest version among the sibling plugin folders of <paramref name="ownDirectory"/>,
        /// or null when there is nothing to compare against — which includes being loaded from
        /// somewhere that is not a plugin folder at all, such as a test harness or a
        /// single-file publish. That is not an error.
        /// <para>
        /// Takes the directory rather than reading its own assembly location, so it can be
        /// driven against a directory laid out on purpose. The interesting cases here — a
        /// folder that is not ours, a version suffix that will not parse, several versions
        /// side by side — never occur in the one directory the harness happens to run from.
        /// </para>
        /// </summary>
        internal static string? NewestVersionBeside(string? ownDirectory)
        {
            try
            {
                if (string.IsNullOrEmpty(ownDirectory) || !Directory.Exists(ownDirectory)) return null;

                var here = new DirectoryInfo(ownDirectory);
                var parent = here.Parent;
                var underscore = here.Name.LastIndexOf('_');
                if (parent == null || underscore <= 0) return null;

                // "Homestead_" — taken from the folder we are in rather than hardcoded, the
                // same reasoning as CleanupOldDlls: a literal "Homestead" would stop matching
                // the day the plugin is renamed, and stop matching silently.
                var prefix = here.Name.Substring(0, underscore + 1);

                Version? newest = null;
                foreach (var sibling in parent.GetDirectories(prefix + "*"))
                {
                    var suffix = sibling.Name.Substring(prefix.Length);
                    if (Version.TryParse(suffix, out var v) && (newest == null || v > newest))
                        newest = v;
                }

                return newest?.ToString();
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// True when a newer version than the running one is sitting on disk waiting for a
        /// restart. Null when the versions cannot be compared, which is not the same as false.
        /// </summary>
        internal static bool? NewerVersionInstalled()
        {
            var (running, newest) = FindInstalledVersions();
            if (newest == null) return null;

            // The running version may carry a pre-release label ("1.5.6-beta") while the
            // folder name never does, so compare on the numeric part only.
            var dash = running.IndexOf('-');
            var numeric = dash > 0 ? running.Substring(0, dash) : running;
            if (!Version.TryParse(numeric, out var mine) || !Version.TryParse(newest, out var theirs))
                return null;

            return theirs > mine;
        }

        private static ProfilesBootstrapTask? _current;
        private static readonly object PatchLock = new();

        private readonly IApplicationPaths _appPaths;
        private readonly ILogger<ProfilesBootstrapTask> _logger;

        private readonly IUserManager _userManager;
        private readonly IServiceProvider _services;

        public ProfilesBootstrapTask(
            IApplicationPaths appPaths,
            IUserManager userManager,
            IServiceProvider services,
            ILogger<ProfilesBootstrapTask> logger)
        {
            _appPaths = appPaths;
            _userManager = userManager;
            _services = services;
            _logger = logger;
            _current = this;
        }

        // ── Bonfire PIN provider migration ──────────────────────────────────────────────
        //
        // Any account Bonfire bound to its own PIN provider is put back on Jellyfin's default
        // provider at start-up. See Auth/UpstreamProviderMigration.cs.
        private void MigrateOffUpstreamProvider()
        {
            string defaultProviderId;
            try
            {
                var providers = _services.GetService(typeof(IEnumerable<MediaBrowser.Controller.Authentication.IAuthenticationProvider>))
                    as IEnumerable<MediaBrowser.Controller.Authentication.IAuthenticationProvider>;
                defaultProviderId = UpstreamProviderMigration.ResolveDefaultProviderId(providers);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Homestead: could not list authentication providers; using the default provider's usual id.");
                defaultProviderId = UpstreamProviderMigration.DefaultProviderIdFallback;
            }

            try
            {
                // an account moved with no password gets a random
                // one, hashed by Jellyfin's own crypto provider so it lands in the same write.
                var crypto = _services.GetService(typeof(MediaBrowser.Model.Cryptography.ICryptoProvider))
                    as MediaBrowser.Model.Cryptography.ICryptoProvider;
                Func<string, string>? hash = crypto == null ? null : p => crypto.CreatePasswordHash(p).ToString();
                UpstreamProviderMigration.RunAsync(_userManager, defaultProviderId, _logger, hash).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                // Must not stop start-up.
                _logger.LogError(ex, "Homestead: the Homestead PIN provider migration failed.");
            }
        }

        // ── 1.1.10: http(s) picture links from earlier versions go ─────
        private void DropRemotePictureLinksOnce()
        {
            try
            {
                lock (ProfilesBaseController.ConfigLock)
                {
                    var config = Plugin.Instance?.Configuration;
                    var n = config == null ? 0 : ProfilesBaseController.DropRemotePictureLinks(config);
                    if (n > 0)
                    {
                        Plugin.Instance?.SaveConfiguration();
                        _logger.LogInformation("Homestead: {Count} profile picture link(s) to other sites removed; pictures are uploads or built-in avatars now.", n);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Homestead: could not remove the profile picture links to other sites.");
            }
        }

        // ── Picture keys ──────────────────────────────────────
        //
        // Rows saved before 1.1.0 have no picture key, so their pictures would not be served.
        // Each gets one at start-up, and its stored picture address is rewritten to carry it.
        private void GivePictureKeys()
        {
            try
            {
                lock (ProfilesBaseController.ConfigLock)
                {
                    var config = Plugin.Instance?.Configuration;
                    if (config != null && PictureKeys.EnsureAll(config))
                    {
                        Plugin.Instance?.SaveConfiguration();
                        _logger.LogInformation("Homestead: gave the household rows their picture keys.");
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Homestead: could not give the household rows their picture keys.");
            }
        }

        // ── One picture everywhere (1.1.1) ─────────────────────────────────────
        //
        // A profile that chose a built-in avatar before 1.1.1 has it only in Homestead. It
        // becomes the account's Jellyfin picture too, under the apps' rule (only replacing no
        // picture or another built-in one). After that, every save keeps them in step.
        private void SyncJellyfinPictures()
        {
            try
            {
                var rows = ProfilesBaseController.ReadConfigSnapshot()?.Mappings;
                if (rows == null || rows.Count == 0) return;
                var changed = JellyfinPictureSync.SyncAllAsync(
                    _userManager,
                    ProfilesBaseController.JellyfinUserFolder,
                    rows,
                    ProfilesBaseController.StoredPictureBytes,
                    _logger).GetAwaiter().GetResult();
                if (changed > 0)
                {
                    _logger.LogInformation("Homestead: {Count} account(s) now have their built-in avatar as their Jellyfin picture.", changed);
                }

                // The synced choice the apps read, where it is missing (seeded, stamped "0", so
                // a device's real choice always wins).
                var seeded = AvatarKeySync.SeedAll(
                    _services.GetService(typeof(MediaBrowser.Controller.IDisplayPreferencesManager)) as MediaBrowser.Controller.IDisplayPreferencesManager,
                    _userManager,
                    rows,
                    ProfilesBaseController.StoredPictureBytes,
                    _logger);
                if (seeded > 0)
                {
                    _logger.LogInformation("Homestead: {Count} account(s) given their avatar choice for the apps.", seeded);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Homestead: could not bring Jellyfin pictures in step with Homestead's.");
            }
        }

        // ── 1.1.18: a built-in cartoon's colour is Homestead's (lead, 12 Dec) ───────────────
        //
        // Profiles saved before 1.1.18 can carry another colour round their cartoon: an older
        // swatch, or an app's older tint. Once per start, every row whose stored picture is a
        // cartoon gets the catalogue's colour and loses the cut-out flag (cartoons are opaque);
        // letters and uploads stay. A second start changes nothing.
        private void CorrectCartoonColors()
        {
            try
            {
                lock (ProfilesBaseController.ConfigLock)
                {
                    var config = Plugin.Instance?.Configuration;
                    if (config?.Mappings == null) return;
                    var n = CartoonColors.CorrectAll(config.Mappings, ProfilesBaseController.StoredPictureBytes);
                    if (n > 0)
                    {
                        Plugin.Instance?.SaveConfiguration();
                        _logger.LogInformation("Homestead: {Count} profile(s) given their built-in avatar's own colour.", n);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Homestead: could not correct the built-in avatars' colours.");
            }
        }

        // ── Household sign-in guard (Homestead) ─────────────────
        //
        // One row per profile id (a duplicate must never turn a profile into a main), the
        // hook that turns off profiles retired by a configuration save, and the check that
        // the guard is really in MVC and still matches this Jellyfin.
        private void StartHouseholdGuard()
        {
            try
            {
                lock (ProfilesBaseController.ConfigLock)
                {
                    var config = Plugin.Instance?.Configuration;
                    if (config?.Mappings != null)
                    {
                        var removed = ProfileRetirement.Deduplicate(config.Mappings);
                        if (removed.Count > 0)
                        {
                            foreach (var row in removed)
                            {
                                _logger.LogWarning(
                                    "Homestead: removed a duplicate household row for account {UserId} (main {MasterUserId}).",
                                    row.ProfileUserId,
                                    row.MasterUserId);
                            }

                            Plugin.Instance?.SaveConfiguration();
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Homestead: could not check the household rows for duplicates.");
            }

            var sessions = _services.GetService(typeof(MediaBrowser.Controller.Session.ISessionManager))
                as MediaBrowser.Controller.Session.ISessionManager;
            if (sessions != null)
            {
                var users = _userManager;
                var logger = _logger;
                ProfileRetirement.Enforcer = ids => ProfileRetirement.EnforceAsync(users, sessions, ids, logger);
            }

            // Jellyfin's own plugin-configuration save is ignored, and said so.
            var saveLogger = _logger;
            Plugin.IgnoredSaveLogger = () => saveLogger.LogWarning(
                "Homestead: a configuration save through Jellyfin's plugin route (POST /Plugins/{{id}}/Configuration) was ignored. Homestead's settings are changed on its own settings page (admin/settings), profiles through Homestead, and whole configurations by import.");

            Microsoft.AspNetCore.Mvc.MvcOptions? mvc = null;
            try
            {
                mvc = (_services.GetService(typeof(Microsoft.Extensions.Options.IOptions<Microsoft.AspNetCore.Mvc.MvcOptions>))
                    as Microsoft.Extensions.Options.IOptions<Microsoft.AspNetCore.Mvc.MvcOptions>)?.Value;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Homestead: could not read MVC's options to check the sign-in guard.");
            }

            HouseholdSignInGuard.CheckJellyfinRoutes(HouseholdSignInGuard.FindJellyfinApi(), mvc, _logger);

            // 1.1.1: the changes a Restricted profile may make on Jellyfin's routes are
            // named by controller and action. A name Jellyfin no longer has is refused for them,
            // which would stop playback reporting, so it is reported here.
            // the folder kinds whose pictures are taken off for accounts with
            // content restrictions are Jellyfin 12.4's names; one this Jellyfin lacks is reported.
            var missingKinds = RestrictedArtworkFilter.MissingKinds();
            if (missingKinds.Count == 0)
            {
                _logger.LogInformation("Homestead: folder pictures are hidden from accounts with content restrictions ({Count} folder kinds).", RestrictedArtworkFilter.FolderKinds.Count);
            }
            else
            {
                _logger.LogCritical("Homestead: this Jellyfin has no item kind {Kinds}; folder pictures of that kind may reach accounts with content restrictions. Update Homestead.", string.Join(", ", missingKinds));
            }

            // safe library pictures are handed out (hs- tags) only when
            // Jellyfin's image routes are where SafeArtImageFilter answers them; otherwise
            // restricted accounts keep today's blank library tile.
            var artProblem = LibraryArt.SafeArtImageFilter.CheckImageRoutes()
                ?? (mvc?.Filters.Any(f => f is Microsoft.AspNetCore.Mvc.TypeFilterAttribute t && t.ImplementationType == typeof(LibraryArt.SafeArtImageFilter)) == true
                    ? null : "its image filter isn't registered with MVC");
            LibraryArt.SafeArtHost.Enabled = artProblem == null;
            LibraryArt.SafeArtHost.DisabledReason = artProblem;
            if (artProblem == null)
            {
                _logger.LogInformation("Homestead: age-limited profiles see safe library pictures.");
            }
            else
            {
                _logger.LogWarning("Homestead: safe library pictures are off ({Reason}); age-limited profiles see blank library tiles. Update Homestead.", artProblem);
            }

            var missingWrites = RestrictedProfileGuard.MissingCoreWrites(HouseholdSignInGuard.FindJellyfinApi());
            if (missingWrites.Count == 0)
            {
                _logger.LogInformation("Homestead: Restricted profiles use only what's allowed (changes allowed on {Count} of Jellyfin's controllers).", RestrictedProfileGuard.CoreWrites.Count);
            }
            else
            {
                _logger.LogCritical(
                    "Homestead: Jellyfin no longer has {Missing}; Restricted profiles are refused them. Do not use this build with this Jellyfin.",
                    string.Join(", ", missingWrites));
            }
        }

        /// <inheritdoc />
        public Task StartAsync(CancellationToken cancellationToken)
        {
            CleanupOldDlls();

            _ = Plugin.Instance?.Configuration;
            if (Plugin.RestoredFrom != null)
            {
                if (Plugin.Restored)
                    _logger.LogWarning("Homestead: the configuration file would not read, so the last copy that saved cleanly was restored. The unreadable file is kept at {Path}.", Plugin.RestoredFrom);
                else
                    _logger.LogError("Homestead: the configuration file would not read and there was no earlier copy to restore, so Homestead started empty. The unreadable file is kept at {Path}.", Plugin.RestoredFrom);
            }

            MigrateOffUpstreamProvider();
            GivePictureKeys();
            DropRemotePictureLinksOnce();
            SyncJellyfinPictures();
            CorrectCartoonColors();
            StartHouseholdGuard();
            lock (PatchLock)
            {
                TryPatchIndex();
            }
            return Task.CompletedTask;
        }

        /// <summary>
        /// Re-reads index.html and recomputes the status flags without writing anything.
        /// Called when the dashboard loads so the banner always reflects the file as it is
        /// right now, not as it was when the server booted.
        /// </summary>
        internal static void RefreshInjectionStatus()
        {
            // Loaded after startup: nothing this copy reports about the pipeline can be
            // true yet, and the flags below would otherwise keep whatever they happened to
            // hold — for a fresh assembly, the `false` a static bool starts life with.
            // That false is what raised a permissions warning on servers whose only
            // problem was a pending restart.
            if (RestartRequired)
            {
                InjectionSucceeded = false;
                IsVersionStale = false;

                // Named versions rather than "a restart is required" on its own (issue #25).
                // An administrator who has already restarted, or who pressed Jellyfin's own
                // Restart button on a Docker image where it does not restart the process,
                // could not tell a stale message from a live one. "Running 1.5.3, 1.5.4 is
                // installed" is checkable against what they just did.
                var (running, newest) = FindInstalledVersions();
                var versions = newest != null && newest != running
                    ? $"Running {running}. Version {newest} is installed and starts once the "
                      + "server process restarts. "
                    : $"Running {running}. ";

                LastFailureReason =
                    versions
                    + "Homestead has been installed or updated since Jellyfin started, so this "
                    + "version is not serving the client script yet. Restart Jellyfin to "
                    + "finish. On Docker restart the container — Jellyfin's own Restart "
                    + "button does not restart the process on most images.";
                return;
            }

            var self = _current;
            if (self == null) return;

            lock (PatchLock)
            {
                try
                {
                    // index.html is never written (the script is only ever
                    // served live), so reading it says nothing about whether the switcher will
                    // load. What matters is whether the pipeline hook is live.
                    IndexPath = IndexPath ?? self.FindIndexHtml();

                    // Not IsRegistered: PluginServiceRegistrator sets that unconditionally,
                    // so it is true wherever the plugin runs at all and says nothing about
                    // whether the hook reached the pipeline. Reporting it as success meant a
                    // green "installed and up to date" banner on a server where no script was
                    // reaching the page. The honest signal is a request actually handled —
                    // and anyone reading this page has already loaded the web client, so one
                    // has been.
                    var seen = ProfilesIndexMiddleware.HasSeenIndexRequest;
                    var lastError = ProfilesIndexMiddleware.LastError;

                    InjectionSucceeded = seen && lastError == null;
                    IsVersionStale = false;
                    LastFailureReason = InjectionSucceeded
                        ? null
                        : seen
                            ? "Homestead is in the request pipeline but could not add its script "
                              + "to the last page it served: " + lastError
                            : "Homestead has not handled a request for Jellyfin's web page, so "
                              + "nothing is adding the client script. Restart Jellyfin; on Docker, "
                              + "restart the container.";
                }
                catch (Exception ex)
                {
                    self._logger.LogDebug(ex, "Homestead: Could not refresh injection status.");
                    LastFailureReason = "Could not read index.html to check status: " + ex.Message;
                }
            }
        }

        /// <summary>
        /// Re-runs the full injection. Lets an administrator apply a permission fix and click
        /// "Retry" on the dashboard instead of having to restart the whole Jellyfin server.
        /// Returns true when the client script is present afterwards.
        /// </summary>
        internal static bool RunInjectionNow()
        {
            var self = _current;
            if (self == null) return InjectionSucceeded;

            lock (PatchLock)
            {
                // Re-resolve from scratch: the previous run may have cached a path from a
                // location that has since changed (e.g. a Jellyfin web-client update).
                IndexPath = null;
                self.TryPatchIndex();
            }

            RefreshInjectionStatus();
            return InjectionSucceeded;
        }

        /// <inheritdoc />
        public Task StopAsync(CancellationToken cancellationToken)
            => Task.CompletedTask;

        /// <summary>
        /// Removes the ".old" DLLs Jellyfin leaves behind when it cannot delete an in-use
        /// assembly during a plugin update (common on Windows, where the file stays locked
        /// until the process exits).
        /// </summary>
        private void CleanupOldDlls()
        {
            // Derive the directory from this assembly rather than guessing a name under
            // PluginsPath: Jellyfin names plugin folders "{Name}_{Version}", so a hardcoded
            // "Homestead" never matches and the cleanup silently does nothing.
            string? pluginDir;
            try
            {
                pluginDir = Path.GetDirectoryName(typeof(ProfilesBootstrapTask).Assembly.Location);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Homestead: Could not resolve the plugin directory for cleanup.");
                return;
            }

            if (string.IsNullOrEmpty(pluginDir) || !Directory.Exists(pluginDir))
            {
                _logger.LogDebug("Homestead: Plugin directory '{Dir}' unavailable; skipping .old cleanup.", pluginDir);
                return;
            }

            try
            {
                foreach (var file in Directory.GetFiles(pluginDir, "*.old"))
                {
                    try
                    {
                        File.Delete(file);
                        _logger.LogDebug("Homestead: Removed stale plugin file {File}.", file);
                    }
                    catch (Exception ex)
                    {
                        // Still locked by another process — it will be retried next startup.
                        _logger.LogDebug(ex, "Homestead: Could not delete stale file {File}.", file);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Homestead: Failed to enumerate stale plugin files in {Dir}.", pluginDir);
            }
        }

        /// <summary>
        /// 1.1.19: the client script is only ever served live, so index.html is never
        /// written. Takes back out any tags an older build or mode put there.
        /// </summary>
        private void TryPatchIndex() => TryUnpatchIndex();

        /// <summary>
        /// Cleans index.html once the middleware has proved it is in the pipeline.
        ///
        /// <para>
        /// Called by <see cref="ProfilesIndexMiddleware"/> the first time it handles a
        /// request. That is the only moment we know the hook is genuinely live — being
        /// registered in DI does not mean the pipeline ever applies it — and it is
        /// therefore the only safe moment to remove tags that are currently the thing
        /// making the switcher work.
        /// </para>
        /// </summary>
        internal static void CleanIndexOnceMiddlewareIsLive()
        {
            if (System.Threading.Interlocked.Exchange(ref _cleanedForMiddleware, 1) != 0)
            {
                return;
            }

            var self = _current;
            if (self == null) return;

            // Off the request thread: this reads and rewrites a file, and the browser is
            // waiting on the response that triggered it.
            System.Threading.Tasks.Task.Run(() =>
            {
                lock (PatchLock)
                {
                    try
                    {
                        self.TryUnpatchIndex();
                    }
                    catch (Exception ex)
                    {
                        self._logger.LogDebug(ex, "Homestead: deferred index cleanup failed.");
                    }
                }
            });
        }

        private static int _cleanedForMiddleware;

        /// <summary>
        /// Takes the script tags back out of index.html, restoring the file to how Jellyfin
        /// shipped it (tags written by a build before 1.1.19, or by its file modes).
        /// <para>
        /// Failing here is harmless. The tags stay where they are, the middleware sees a
        /// document that is already injected and steps aside, and the switcher loads from
        /// the file exactly as it did before.
        /// </para>
        /// </summary>
        private void TryUnpatchIndex()
        {
            IndexPath = FindIndexHtml();
            // Not IsRegistered — RegisterServices sets that unconditionally, so it is true
            // wherever the plugin loads and says nothing about whether the hook reached the
            // pipeline. This is the same dishonest signal RefreshInjectionStatus stopped
            // using in 1.4.8; it was left behind here. At startup nothing has been served
            // yet, so this is false until the dashboard recomputes — which it always does
            // before reading it.
            InjectionSucceeded = ProfilesIndexMiddleware.HasSeenIndexRequest
                && ProfilesIndexMiddleware.LastError == null;
            IsVersionStale = false;
            LastFailureReason = null;

            if (IndexPath is null)
            {
                return;
            }

            // Registration proves nothing: IsRegistered is set unconditionally by
            // RegisterServices, so it is always true here. What has to be true before the
            // tags come out is that the middleware has actually handled a request — and at
            // startup nothing has. So the file stays patched until the middleware itself
            // says otherwise, via CleanIndexOnceMiddlewareIsLive below.
            //
            // Leaving it patched costs nothing in the meantime: the middleware sees the
            // tags already present and steps aside.
            if (!ProfilesIndexMiddleware.HasSeenIndexRequest)
            {
                _logger.LogDebug(
                    "Homestead: middleware-only injection, but no page request has reached "
                    + "the hook yet. Leaving {Path} as it is until one does.", IndexPath);
                return;
            }

            try
            {
                var html = File.ReadAllText(IndexPath);
                if (!WebInjection.Remove(html, out var cleaned))
                {
                    return;
                }

                WriteFileAtomic(IndexPath, cleaned);
                _logger.LogInformation(
                    "Homestead: Removed the client script tags from {Path}. index.html is "
                    + "now served from the request pipeline instead.", IndexPath);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex,
                    "Homestead: Could not clean {Path}. Harmless — the middleware will "
                    + "see the existing tags and step aside.", IndexPath);
            }
        }

        /// <summary>
        /// Writes via a temp file in the same directory then replaces the original, so a
        /// crash or a full disk mid-write cannot leave Jellyfin with a truncated index.html
        /// (which would break the entire web client, not just this plugin).
        ///
        /// Falls back to a direct write if the atomic replace isn't permitted — some
        /// container mounts allow writing a file but not creating siblings.
        /// </summary>
        private void WriteFileAtomic(string path, string contents)
        {
            try
            {
                if (File.Exists(path))
                {
                    var attr = File.GetAttributes(path);
                    if (attr.HasFlag(FileAttributes.ReadOnly))
                    {
                        File.SetAttributes(path, attr & ~FileAttributes.ReadOnly);
                    }
                }
            }
            catch (Exception ex)
            {
                // Not fatal: the write below may still succeed, and if it doesn't the caller
                // reports the real permission error.
                _logger.LogDebug(ex, "Homestead: Could not clear the read-only attribute on {Path}.", path);
            }

            // NOTE: the temp file is created alongside index.html, so this path needs write
            // permission on the *directory*, not just the file. The documented fix commands
            // only grant permission on index.html itself, so on most Linux/Docker installs the
            // atomic path fails and the in-place fallback below is what actually runs.
            var tempPath = path + ".homestead.tmp";
            try
            {
                File.WriteAllText(tempPath, contents);
                File.Move(tempPath, path, overwrite: true);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                _logger.LogDebug(ex,
                    "Homestead: Atomic replace unavailable for {Path}; writing in place.", path);
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { /* best effort */ }
                File.WriteAllText(path, contents);
            }
        }

        // ── Path discovery ───────────────────────────────────────────────────────

        /// <summary>
        /// A key that is the same for two paths pointing at the same file.
        ///
        /// The Linux packages ship several of the candidate directories as symlinks to one
        /// another, so comparing normalised path strings would report a duplicate copy of
        /// jellyfin-web on a perfectly ordinary install and send the administrator looking
        /// for a bind mount that does not exist.
        /// </summary>
        private static string FileIdentity(string path)
        {
            try
            {
                // The link is usually on the directory (/usr/lib/jellyfin/web →
                // /usr/share/jellyfin/web), not on index.html, so resolve both.
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir))
                {
                    var dirTarget = Directory.ResolveLinkTarget(dir, returnFinalTarget: true);
                    if (dirTarget != null) path = Path.Combine(dirTarget.FullName, Path.GetFileName(path));
                }

                var fileTarget = File.ResolveLinkTarget(path, returnFinalTarget: true);
                if (fileTarget != null) return fileTarget.FullName;
            }
            catch
            {
                // Not a link, or the target cannot be read — the path itself will do.
            }
            return path;
        }

        /// <summary>
        /// Searches all locations Jellyfin is known to place its web client on every
        /// supported platform (Windows installer, Linux packages, Docker images,
        /// portable/Scoop). Returns the full path to index.html or <c>null</c>.
        /// </summary>
        private string? FindIndexHtml()
        {
            var candidates = new List<string?>();

            // ── 1. Jellyfin's own reported WebPath (highest confidence) ──────────
            //    IApplicationPaths.WebPath is set by Jellyfin at startup from its
            //    own config, so this is correct on any properly configured install.
            candidates.Add(_appPaths.WebPath);

            // ── 2. Relative to the running executable ────────────────────────────
            //    Works for Windows portable, Scoop, and some Docker images where
            //    jellyfin-web is placed next to / near the server binary.
            var baseDir = AppContext.BaseDirectory;
            candidates.Add(Path.Combine(baseDir, "jellyfin-web"));
            candidates.Add(Path.Combine(baseDir, "..", "jellyfin-web"));
            candidates.Add(Path.Combine(baseDir, "..", "..", "jellyfin-web"));

            // ── 3. Windows — standard installer path ─────────────────────────────
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                candidates.Add(Path.Combine(pf, "Jellyfin", "Server", "jellyfin-web"));
                candidates.Add(Path.Combine(pf, "Jellyfin", "jellyfin-web"));
            }

            // ── 4. Linux — package manager installs (apt/rpm/AUR) ───────────────
            candidates.Add("/usr/share/jellyfin/web");
            candidates.Add("/usr/lib/jellyfin/web");
            candidates.Add("/usr/local/share/jellyfin/web");
            candidates.Add("/opt/jellyfin/web");

            // ── 5. Docker — common image layouts ────────────────────────────────
            candidates.Add("/jellyfin/jellyfin-web");
            candidates.Add("/jellyfin/web");
            candidates.Add("/app/jellyfin-web");
            candidates.Add("/config/jellyfin-web");
            candidates.Add("/data/jellyfin-web");

            // Every match is collected, not just the first. A second copy of jellyfin-web
            // is the likeliest explanation for a tag that writes cleanly and then is not
            // there when the browser loads the page (issue #17), and the administrator
            // cannot check for one they were never told about.
            var found = new List<string>();
            var identities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var dir in candidates)
            {
                if (string.IsNullOrWhiteSpace(dir)) continue;

                try
                {
                    var fullDir = Path.GetFullPath(dir);
                    var candidate = Path.Combine(fullDir, "index.html");
                    if (File.Exists(candidate) && identities.Add(FileIdentity(candidate)))
                    {
                        found.Add(candidate);
                    }
                }
                catch (Exception ex)
                {
                    // Path may be syntactically invalid on this OS — skip it.
                    _logger.LogDebug(ex, "Homestead: Candidate path '{Dir}' is invalid or inaccessible.", dir);
                }
            }

            if (found.Count == 0) return null;

            OtherIndexPaths = found.Skip(1).ToList();
            if (OtherIndexPaths.Count > 0)
            {
                _logger.LogWarning(
                    "Homestead: More than one jellyfin-web index.html exists on this system. " +
                    "Patching {Path}; also found {Others}. If the switcher does not appear, Jellyfin " +
                    "is serving one of the others.",
                    found[0], string.Join(", ", OtherIndexPaths));
            }
            else
            {
                _logger.LogDebug("Homestead: Found index.html at {Path}.", found[0]);
            }

            return found[0];
        }
    }
}
