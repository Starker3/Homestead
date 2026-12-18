using System;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Homestead.Controllers;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Homestead.Auth
{
    /// <summary>
    /// 1.1.7 once at start-up, the plugin items no browser of a household has
    /// seen for 90 days are removed from the households' lists, as each report also does.
    /// 1.1.9: items a server before 1.1.7 stored have no LastSeen; they are stamped with the
    /// start-up time and kept, never removed for it (1.1.8 removed them all on its first start).
    /// Never throws.
    /// </summary>
    public sealed class LearntMenuItemPrune : IHostedService
    {
        private readonly ILogger<LearntMenuItemPrune> _logger;

        public LearntMenuItemPrune(ILogger<LearntMenuItemPrune> logger)
        {
            _logger = logger;
        }

        /// <inheritdoc />
        public Task StartAsync(CancellationToken cancellationToken)
        {
            try
            {
                var config = Plugin.Instance?.Configuration;
                if (config == null) return Task.CompletedTask;
                int removed, stamped;
                lock (ProfilesBaseController.ConfigLock)
                {
                    var now = DateTime.UtcNow;
                    stamped = HouseholdManageController.StampUnseenLearntMenuItems(config, now);
                    removed = HouseholdManageController.PruneLearntMenuItems(config, now);
                    if (removed > 0 || stamped > 0) Plugin.Instance?.SaveConfiguration();
                }

                if (stamped > 0)
                    _logger.LogInformation("Homestead: {Count} extra menu item(s) stored before 1.1.7 kept, counted as seen now.", stamped);

                if (removed > 0)
                    _logger.LogInformation("Homestead: {Count} extra menu item(s) not seen for {Days} days removed from the households' lists.", removed, HouseholdManageController.MenuItemsKeptDays);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Homestead: the clean-up of old extra menu items didn't finish.");
            }

            return Task.CompletedTask;
        }

        /// <inheritdoc />
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
