using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Queries;
using Jellyfin.Plugin.Homestead.Configuration;
using Jellyfin.Plugin.Homestead.Controllers;
using MediaBrowser.Controller.Devices;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Homestead.Auth
{
    /// <summary>
    /// "Change Kids' settings" (Homestead 1.1.1): short-lived sessions as a
    /// Restricted profile, opened by its household's main account or a Full profile with the
    /// household PIN, in which <see cref="RestrictedProfileGuard"/> lets the profile change what
    /// any ordinary account can.
    /// <para>
    /// The record is in memory only and keyed by the SHA-256 of the token, never the token. A
    /// session is managed only while its record is: it ends after <see cref="IdleLimit"/> unused,
    /// after <see cref="Lifetime"/> in any case, on <c>manage/end</c>, when its profile leaves the
    /// household or stops being Restricted, and at start-up (every device Homestead opened one on
    /// is signed out, since the records did not survive). Ending signs the token out in Jellyfin,
    /// so a token whose record is gone is never left as an ordinary, unrestricted-looking session:
    /// without its record it is just the profile again, Restricted.
    /// </para>
    /// </summary>
    internal static class ManagedSessions
    {
        /// <summary>The device id every managed session is opened on starts with this.</summary>
        internal const string DeviceIdPrefix = "homestead-manage-";

        /// <summary>A managed session unused this long ends.</summary>
        internal static readonly TimeSpan IdleLimit = TimeSpan.FromMinutes(15);

        /// <summary>A managed session ends this long after it opened, used or not.</summary>
        internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(60);

        internal sealed class Entry
        {
            public Guid ProfileId { get; init; }

            public Guid MainId { get; init; }

            public string DeviceId { get; init; } = string.Empty;

            public DateTime Started { get; init; }

            public DateTime LastUsed { get; set; }

            /// <summary>
            /// 1.1.11: the hash of the session that opened this one (the main account's, or a
            /// Full profile's). Done goes back to it, so its web lock goes then (see MainSessionLocks).
            /// </summary>
            public string? ReturnTokenKey { get; init; }
        }

        private static readonly ConcurrentDictionary<string, Entry> Open = new(StringComparer.Ordinal);

        internal static string Key(string token)
            => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

        internal static string NewDeviceId()
            => DeviceIdPrefix + Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();

        internal static void Add(string token, Entry entry) => Open[Key(token)] = entry;

        internal static int Count => Open.Count;

        internal static void Clear() => Open.Clear();

        internal static bool IsExpired(Entry e, DateTime now) => now - e.LastUsed > IdleLimit || now - e.Started > Lifetime;

        /// <summary>
        /// The managed record of <paramref name="token"/> for <paramref name="caller"/>, used now, or
        /// null. An expired record, or one for another account, is removed and returned in
        /// <paramref name="ended"/> so the caller can sign it out.
        /// </summary>
        internal static Entry? Use(string? token, Guid caller, DateTime now, out Entry? ended)
        {
            ended = null;
            if (string.IsNullOrEmpty(token) || !Open.TryGetValue(Key(token), out var e)) return null;
            if (e.ProfileId != caller || IsExpired(e, now))
            {
                if (Open.TryRemove(Key(token), out var gone)) ended = gone;
                return null;
            }

            e.LastUsed = now;
            return e;
        }

        /// <summary>Marks a still-live managed session as used now (a read). Expired ones are left to the sweeper.</summary>
        internal static void Touch(string? token, DateTime now)
        {
            if (!string.IsNullOrEmpty(token) && Open.TryGetValue(Key(token), out var e) && !IsExpired(e, now)) e.LastUsed = now;
        }

        /// <summary>The record of <paramref name="token"/> without using it, or null.</summary>
        internal static Entry? Peek(string? token)
            => !string.IsNullOrEmpty(token) && Open.TryGetValue(Key(token), out var e) ? e : null;

        internal static Entry? Remove(string? token)
            => !string.IsNullOrEmpty(token) && Open.TryRemove(Key(token), out var e) ? e : null;

        /// <summary>
        /// Removes and returns every record that has expired, or whose profile is no longer a
        /// Restricted profile of the household it was opened for.
        /// </summary>
        internal static List<Entry> Sweep(DateTime now, IReadOnlyList<ProfileMapping>? rows)
        {
            var gone = new List<Entry>();
            foreach (var (key, e) in Open.ToArray())
            {
                var row = rows?.FirstOrDefault(m => m.ProfileUserId == e.ProfileId && m.MasterUserId != e.ProfileId);
                var stillRestricted = row != null && row.MasterUserId == e.MainId && ProfileTypes.Of(row) == ProfileTypes.Restricted
                                      && !DisabledMainAccounts.IsOff(e.MainId);
                if ((IsExpired(e, now) || !stillRestricted) && Open.TryRemove(key, out var removed))
                {
                    gone.Add(removed);
                }
            }

            return gone;
        }

        /// <summary>Signs out every device row a managed session was opened on. Never throws.</summary>
        internal static async Task<int> SignOutAsync(ISessionManager sessions, IDeviceManager? devices, IEnumerable<string> deviceIds, ILogger logger)
        {
            var ended = 0;
            if (devices == null) return 0;
            foreach (var deviceId in deviceIds.Where(d => !string.IsNullOrEmpty(d)).Distinct())
            {
                try
                {
                    var rows = devices.GetDevices(new DeviceQuery { DeviceId = deviceId })?.Items;
                    foreach (var row in rows ?? Array.Empty<Jellyfin.Database.Implementations.Entities.Security.Device>())
                    {
                        if (row.DeviceId == null || !row.DeviceId.StartsWith(DeviceIdPrefix, StringComparison.Ordinal)) continue;
                        await sessions.Logout(row.AccessToken).ConfigureAwait(false);
                        ended++;
                    }
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Homestead: could not sign out a managed session.");
                }
            }

            return ended;
        }

        /// <summary>The device ids of every managed session Jellyfin still has, from its device table.</summary>
        internal static List<string> LeftoverDevices(IDeviceManager devices)
            => (devices.GetDevices(new DeviceQuery())?.Items ?? Array.Empty<Jellyfin.Database.Implementations.Entities.Security.Device>())
                .Select(d => d.DeviceId)
                .Where(id => id != null && id.StartsWith(DeviceIdPrefix, StringComparison.Ordinal))
                .Distinct()
                .ToList()!;
    }

    /// <summary>
    /// Ends managed sessions: those left from before a restart at start-up, then every minute
    /// those that expired or whose profile changed.
    /// </summary>
    public sealed class ManagedSessionSweeper : IHostedService, IDisposable
    {
        private readonly ISessionManager _sessions;
        private readonly IDeviceManager _devices;
        private readonly ILogger<ManagedSessionSweeper> _logger;
        private Timer? _timer;

        public ManagedSessionSweeper(ISessionManager sessions, IDeviceManager devices, ILogger<ManagedSessionSweeper> logger)
        {
            _sessions = sessions;
            _devices = devices;
            _logger = logger;
        }

        /// <inheritdoc />
        public Task StartAsync(CancellationToken cancellationToken)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    var left = ManagedSessions.LeftoverDevices(_devices);
                    var ended = await ManagedSessions.SignOutAsync(_sessions, _devices, left, _logger).ConfigureAwait(false);
                    if (ended > 0)
                    {
                        _logger.LogInformation("Homestead: signed out {Count} managed session(s) left from before the restart.", ended);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Homestead: could not look for managed sessions left from before the restart.");
                }
            });
            _timer = new Timer(_ => Tick(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
            return Task.CompletedTask;
        }

        private void Tick()
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    var gone = ManagedSessions.Sweep(DateTime.UtcNow, ProfilesBaseController.ReadConfigSnapshot()?.Mappings);
                    if (gone.Count == 0) return;
                    await ManagedSessions.SignOutAsync(_sessions, _devices, gone.Select(g => g.DeviceId), _logger).ConfigureAwait(false);
                    _logger.LogInformation("Homestead: ended {Count} managed session(s) (unused, too old, or the profile changed).", gone.Count);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Homestead: could not end expired managed sessions.");
                }
            });
        }

        /// <inheritdoc />
        public Task StopAsync(CancellationToken cancellationToken)
        {
            _timer?.Change(Timeout.Infinite, 0);
            return Task.CompletedTask;
        }

        /// <inheritdoc />
        public void Dispose() => _timer?.Dispose();
    }
}
