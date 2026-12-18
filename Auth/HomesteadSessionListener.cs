using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Homestead.Auth
{
    /// <summary>
    /// Re-applies a profile's main-account limits whenever a profile session starts.
    ///
    /// <para>Devices that open profiles are recorded by /list and /switch
    /// (<c>RecordDeviceActivity</c>), which every such device calls with the main account's
    /// token. This listener only does the policy sync, which also defeats the
    /// <c>LogSessionActivity</c> write-back race described on <see cref="SyncProfilePolicy"/>.</para>
    ///
    /// <para><b>Why <see cref="ISessionManager.SessionStarted"/>.</b> It is the narrowest
    /// event that means "somebody signed in here": one per sign-in, rather than
    /// <c>SessionActivity</c>, which fires on every request.</para>
    /// </summary>
    public class HomesteadSessionListener : IHostedService
    {
        private readonly ISessionManager _sessionManager;
        private readonly ILogger<HomesteadSessionListener> _logger;

        /// <param name="services">
        /// Asked for the user and library managers only when a profile signs in, rather than
        /// injected with them, so nothing about building this listener can fail the server's
        /// start.
        /// </param>
        public HomesteadSessionListener(
            ISessionManager sessionManager,
            ILogger<HomesteadSessionListener> logger,
            IServiceProvider? services = null)
        {
            _sessionManager = sessionManager;
            _logger = logger;
            _services = services;
        }

        private readonly IServiceProvider? _services;

        public Task StartAsync(CancellationToken cancellationToken)
        {
            _sessionManager.SessionStarted += OnSessionStarted;

            _logger.LogInformation(
                "Homestead: re-applying main-account limits whenever a profile session starts.");

            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            _sessionManager.SessionStarted -= OnSessionStarted;
            return Task.CompletedTask;
        }

        private void OnSessionStarted(object? sender, SessionEventArgs e)
        {
            // Nothing here may be allowed to escape. This runs on Jellyfin's own event
            // dispatch, not on a request, so an exception is not ours to lose politely —
            // Android TV's LeanbackChannelWorker is the standing example of what an escaped
            // exception on a background path does to an application, and that one only had
            // to brick a launcher row.
            try
            {
                var session = e?.SessionInfo;
                if (session == null) return;

                SyncProfilePolicy(session.UserId);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Homestead: could not handle a session start.");
            }
        }

        /// <summary>
        /// How long after a sign-in the policy is applied a second time. See
        /// <see cref="SyncProfilePolicy"/>.
        /// </summary>
        private static readonly TimeSpan SecondPass = TimeSpan.FromSeconds(5);

        /// <summary>
        /// Applies a sub-profile's master policy when it signs in anywhere. Until this, only
        /// the web switch did it, so a profile used only on a television never heard about a
        /// library taken from its master or a lowered rating. See <see cref="ProfilePolicySync"/>.
        ///
        /// <para><b>Why twice.</b> The event is raised from inside
        /// <c>SessionManager.LogSessionActivity</c>, which, straight after, saves the
        /// <c>User</c> it was handed — read before this sign-in, so before anything we write —
        /// and Jellyfin's <c>UpdateUserAsync</c> writes that object's permissions and
        /// preferences back whole (verified in release-10.11.z
        /// Jellyfin.Server.Implementations/Users/UserManager.cs). A policy written in that
        /// window is reverted. The event is queued on the thread pool, so which comes first is
        /// a race. The first pass covers the requests the television makes straight away; the
        /// second runs after that save has happened, and is a no-op when nothing was reverted
        /// (ProfilePolicySync leaves an account that is already right alone). After that save
        /// the activity date is fresh, and Jellyfin does not save the user again for a minute.</para>
        ///
        /// <para>A web switch applies the policy itself before the session exists, and then
        /// lands here as well. The runs are serialized and the repeats write nothing.</para>
        /// </summary>
        private void SyncProfilePolicy(Guid userId)
        {
            if (userId == Guid.Empty) return;

            // A snapshot, taken under ConfigLock, for the same reason as OnSessionStarted:
            // walking the live list while a save replaces it can throw.
            var config = Controllers.ProfilesBaseController.ReadConfigSnapshot();
            var isSubProfile = config?.Mappings?.Any(m => m.ProfileUserId == userId && m.MasterUserId != userId) == true;
            if (!isSubProfile)
            {
                // Every account on the server signs in here; nothing to do for them, and
                // nothing about who they are or which device they used belongs in the log.
                _logger.LogDebug("Homestead: a session started for an account that is not a profile.");
                return;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    var userManager = _services?.GetService(typeof(MediaBrowser.Controller.Library.IUserManager))
                        as MediaBrowser.Controller.Library.IUserManager;
                    var libraryManager = _services?.GetService(typeof(MediaBrowser.Controller.Library.ILibraryManager))
                        as MediaBrowser.Controller.Library.ILibraryManager;
                    if (userManager == null || libraryManager == null) return;

                    await ProfilePolicySync.ApplyAsync(userManager, libraryManager, _logger, userId).ConfigureAwait(false);
                    await Task.Delay(SecondPass).ConfigureAwait(false);
                    await ProfilePolicySync.ApplyAsync(userManager, libraryManager, _logger, userId).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogError(
                        ex,
                        "Homestead: could not apply the main account's limits to profile {ProfileId} "
                        + "after it signed in. They are applied again the next time it is opened.",
                        userId);
                }
            });
        }
    }
}
