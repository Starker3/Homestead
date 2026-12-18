using System;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Homestead.Auth
{
    /// <summary>
    /// Runs <see cref="AudioSettingsSync"/> a minute after Homestead starts (Jellyfin's users are
    /// loaded by then) and every five minutes after that.
    /// Jellyfin 12.4 raises no user-updated event for a configuration change (plan Task 1), so a
    /// timer is the only way a main account's change reaches its profiles: within five minutes.
    /// <para>
    /// the run going is kept, and stopping cancels it between profiles and waits
    /// for it (at most <see cref="StopWait"/>), so no write is left half done as Jellyfin shuts down.
    /// </para>
    /// </summary>
    public sealed class AudioSettingsSyncService : IHostedService, IDisposable
    {
        internal static readonly TimeSpan StartDelay = TimeSpan.FromMinutes(1);
        internal static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);
        internal static readonly TimeSpan StopWait = TimeSpan.FromSeconds(10);

        private readonly IUserManager _userManager;
        private readonly ILogger<AudioSettingsSyncService> _logger;
        private readonly CancellationTokenSource _stopping = new();
        private readonly object AudioSyncRunLock = new();
        private Timer? _timer;
        private Task _running = Task.CompletedTask;

        public AudioSettingsSyncService(IUserManager userManager, ILogger<AudioSettingsSyncService> logger)
        {
            _userManager = userManager;
            _logger = logger;
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            _timer = new Timer(_ => Trigger(), null, StartDelay, Interval);
            _logger.LogInformation("Homestead: profiles follow their main account's audio settings, checked every 5 minutes.");
            return Task.CompletedTask;
        }

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            _timer?.Change(Timeout.Infinite, Timeout.Infinite);
            _stopping.Cancel();
            Task running;
            lock (AudioSyncRunLock)
            {
                running = _running;
            }

            await Task.WhenAny(running, Task.Delay(StopWait, cancellationToken)).ConfigureAwait(false);
        }

        public void Dispose()
        {
            _timer?.Dispose();
            _stopping.Dispose();
        }

        /// <summary>The timer's tick: starts a run unless one is going (the sync's own gate also skips overlaps).</summary>
        internal Task Trigger()
        {
            lock (AudioSyncRunLock)
            {
                if (_running.IsCompleted && !_stopping.IsCancellationRequested) _running = Task.Run(RunOnceAsync);
                return _running;
            }
        }

        /// <summary>Nothing may escape a timer callback: a failure is logged and the next run tries again.</summary>
        private async Task RunOnceAsync()
        {
            try
            {
                await AudioSettingsSync.RunAsync(_userManager, _logger, _stopping.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Homestead: the audio settings sync failed.");
            }
        }
    }
}
