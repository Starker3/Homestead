using System;
using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Data.Queries;
using MediaBrowser.Controller.Devices;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Homestead.Auth
{
    /// <summary>
    /// Signs one account out everywhere: every access token, and every device row left behind
    ///.
    /// <para>
    /// <c>ISessionManager.RevokeUserTokens</c> logs out each of the account's device rows, which
    /// deletes them. Any row still there afterwards (one added while the revoke ran) is deleted
    /// as well, so no token of the account survives.
    /// </para>
    /// </summary>
    internal static class AccountSignOut
    {
        /// <summary>Returns how many device rows were left over and deleted by hand.</summary>
        public static async Task<int> EverywhereAsync(
            ISessionManager sessions,
            IDeviceManager? devices,
            Guid userId,
            ILogger logger)
        {
            ArgumentNullException.ThrowIfNull(sessions);
            if (userId == Guid.Empty) return 0;

            // An empty "current token" matches no row, so every token is revoked.
            await sessions.RevokeUserTokens(userId, string.Empty).ConfigureAwait(false);

            var leftover = 0;
            if (devices != null)
            {
                var rows = devices.GetDevices(new DeviceQuery { UserId = userId })?.Items?.ToList();
                foreach (var row in rows ?? new System.Collections.Generic.List<Jellyfin.Database.Implementations.Entities.Security.Device>())
                {
                    await devices.DeleteDevice(row).ConfigureAwait(false);
                    leftover++;
                }
            }

            if (leftover > 0)
            {
                logger.LogWarning(
                    "Homestead: {Count} device row(s) of account {UserId} were still there after its tokens were revoked; deleted.",
                    leftover,
                    userId);
            }

            return leftover;
        }
    }
}
