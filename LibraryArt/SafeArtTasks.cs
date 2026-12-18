using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Homestead.LibraryArt
{
    /// <summary>
    /// after each library scan, every library's safe picture for every level in use
    /// is checked and remade only when missing, older than 7 days, or its source title no
    /// longer qualifies; a text tile used for want of a title is tried again (owner, Q5/Q-C).
    /// </summary>
    public sealed class SafeArtPostScanTask : ILibraryPostScanTask
    {
        private readonly SafeArtHost _host;
        private readonly ILogger<SafeArtPostScanTask> _logger;

        public SafeArtPostScanTask(SafeArtHost host, ILogger<SafeArtPostScanTask> logger)
        {
            _host = host;
            _logger = logger;
        }

        public Task Run(IProgress<double> progress, CancellationToken cancellationToken)
        {
            if (!SafeArtHost.Enabled) return Task.CompletedTask;
            return Task.Run(
                () =>
                {
                    var made = _host.Service.Refresh(false, cancellationToken, null, afterScan: true);
                    if (made > 0) _logger.LogInformation("Homestead: made {Count} safe library picture(s) after the scan.", made);
                    progress.Report(100);
                },
                cancellationToken);
        }
    }

    /// <summary>the weekly refresh, which an administrator can also run from Scheduled Tasks.</summary>
    public sealed class SafeArtWeeklyTask : IScheduledTask
    {
        private readonly SafeArtHost _host;
        private readonly ILogger<SafeArtWeeklyTask> _logger;

        public SafeArtWeeklyTask(SafeArtHost host, ILogger<SafeArtWeeklyTask> logger)
        {
            _host = host;
            _logger = logger;
        }

        public string Name => "Homestead: safe library pictures";

        public string Key => "HomesteadSafeLibraryArt";

        public string Description => "Remakes the library pictures shown to age-limited profiles when they are older than 7 days or no longer suitable.";

        public string Category => "Homestead";

        public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
        {
            if (!SafeArtHost.Enabled) return Task.CompletedTask;
            return Task.Run(
                () =>
                {
                    var made = _host.Service.Refresh(false, cancellationToken, null, afterScan: true);
                    _logger.LogInformation("Homestead: safe library pictures checked; {Count} made.", made);
                    progress.Report(100);
                },
                cancellationToken);
        }

        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
            => new[] { new TaskTriggerInfo { Type = TaskTriggerInfoType.WeeklyTrigger, DayOfWeek = DayOfWeek.Sunday, TimeOfDayTicks = TimeSpan.FromHours(4).Ticks } };
    }
}
