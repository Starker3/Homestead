using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Homestead.Configuration;
using Jellyfin.Plugin.Homestead.Controllers;
using MediaBrowser.Controller.Devices;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Homestead.Auth
{
    /// <summary>
    /// Homestead 1.1.11 (the owner's option a): the web main-account lock.
    /// <para>
    /// The web keeps the main account's session in the browser while a profile is in use, so Who's
    /// Watching can switch as the Starkfin apps do. A child at that browser could copy it out of
    /// the browser's storage and be the main account. So when the main account opens a profile from
    /// a web session, the server locks that token: it may list profiles, switch (with a PIN where
    /// one is set), check a PIN, lock itself, reset the household PIN with the main account's
    /// password and sign out; everything else, Jellyfin's routes and Homestead's, is refused
    /// (<see cref="MainSessionLockFilter"/>). The household PIN typed on Who's Watching
    /// (<c>verify-pin</c> for the main account) unlocks it for <see cref="UnlockedFor"/> of use.
    /// </para>
    /// <para>
    /// <b>Web.</b> A token is lockable unless the app it was made in (recorded when it was made) is
    /// one of the Starkfin apps in <see cref="StarkfinAppClients"/>, which keep the main session in
    /// the device's own store.
    /// </para>
    /// <para>
    /// Records are keyed by the token's SHA-256 (never the token), kept in
    /// <see cref="PluginConfiguration.LockedMainSessions"/> so a restart doesn't unlock, and
    /// mirrored here for the filter. The unlocked window is in memory only: a restart locks again.
    /// </para>
    /// </summary>
    internal static class MainSessionLocks
    {
        internal const string RefusalCode = "main-session-locked";
        internal const string RefusalMessage = "This browser's main account is locked while a profile is in use. Type the household PIN on Who's Watching to unlock it.";

        /// <summary>How long a token stays unlocked after the household PIN (1.1.14: from the PIN, not extended by use).</summary>
        internal static readonly TimeSpan UnlockedFor = TimeSpan.FromMinutes(10);

        private static readonly ConcurrentDictionary<string, LockedMainSession> Locked = new(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, DateTime> UnlockedUntil = new(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, string> Clients = new(StringComparer.Ordinal);
        private static int _loaded;

        internal static string Key(string token) => ManagedSessions.Key(token);

        /// <summary>
        /// 1.1.16: the Starkfin apps that keep the main session in the device's own store, by their
        /// exact client name (any case). Not "Starkfin Web" (litefin in a browser) or "Starkfin
        /// Desktop" (devtools on): they are web.
        /// </summary>
        internal static readonly HashSet<string> StarkfinAppClients = new(StringComparer.OrdinalIgnoreCase)
        {
            "Starkfin tvOS", "Starkfin iOS", "Starkfin iPadOS",
            "Starkfin Tizen", "Starkfin webOS",
            "Starkfin Android TV", "Starkfin Android",
        };

        /// <summary>Whether a client is one of the Starkfin apps, which are never locked.</summary>
        internal static bool IsStarkfinClient(string? client)
            => !string.IsNullOrEmpty(client) && StarkfinAppClients.Contains(client);

        /// <summary>Reads the records from the configuration, once (or again, after <see cref="Clear"/>).</summary>
        internal static void Load(PluginConfiguration? config)
        {
            Locked.Clear();
            foreach (var r in config?.LockedMainSessions ?? new List<LockedMainSession>())
            {
                if (r != null && !string.IsNullOrEmpty(r.TokenHash)) Locked[r.TokenHash] = r.Copy();
            }

            Clients.Clear();
            foreach (var c in config?.MainSessionClients ?? new List<MainSessionClient>())
            {
                if (c != null && !string.IsNullOrEmpty(c.TokenHash)) Clients.TryAdd(c.TokenHash, c.Client ?? string.Empty);
            }

            _loaded = 1;
        }

        private static void EnsureLoaded()
        {
            if (Interlocked.CompareExchange(ref _loaded, 1, 0) == 0) Load(Plugin.Instance?.Configuration);
        }

        /// <summary>Forgets everything in memory. For harnesses and a reload.</summary>
        internal static void Clear()
        {
            Locked.Clear();
            UnlockedUntil.Clear();
            Clients.Clear();
            _loaded = 1;
        }

        /// <summary>
        /// 1.1.14 (code review of 1.1.13): records the app <paramref name="token"/> was made for, once,
        /// when it is made (a sign-in, or <c>/switch</c> to the main account). A later call for the
        /// same token changes nothing: the exemption must not follow later requests, whose
        /// <c>Client</c> (and Jellyfin's device row, which follows it) anyone can set. Lock held by the
        /// caller, who saves. True when it was recorded now.
        /// </summary>
        internal static bool RecordClient(PluginConfiguration config, string? token, string? client, DateTime now)
        {
            if (string.IsNullOrEmpty(token)) return false;
            EnsureLoaded();
            var key = Key(token);
            if (!Clients.TryAdd(key, client ?? string.Empty)) return false;
            config.MainSessionClients ??= new List<MainSessionClient>();
            if (config.MainSessionClients.Any(c => c != null && c.TokenHash == key)) return false;
            config.MainSessionClients.Add(new MainSessionClient { TokenHash = key, Client = client ?? string.Empty, RecordedAt = now });
            return true;
        }

        /// <summary>The app <paramref name="token"/> was made for, or null when it wasn't recorded (counts as web).</summary>
        internal static string? RecordedClient(string? token)
        {
            if (string.IsNullOrEmpty(token)) return null;
            EnsureLoaded();
            return Clients.TryGetValue(Key(token), out var client) ? client : null;
        }

        /// <summary>
        /// At start-up: records the app of every token Jellyfin has that isn't recorded yet, from its
        /// device row, so tokens made before 1.1.14 keep the app they were made in. Lock held by the
        /// caller, who saves. How many were recorded.
        /// </summary>
        internal static int SeedClients(PluginConfiguration config, IDeviceManager? devices)
        {
            if (devices == null) return 0;
            var n = 0;
            var now = DateTime.UtcNow;
            foreach (var d in devices.GetDevices(new Jellyfin.Data.Queries.DeviceQuery())?.Items ?? Array.Empty<Jellyfin.Database.Implementations.Entities.Security.Device>())
            {
                if (d == null || string.IsNullOrEmpty(d.AccessToken)) continue;
                if (RecordClient(config, d.AccessToken, d.AppName, now)) n++;
            }

            return n;
        }

        /// <summary>Drops the app records of tokens Jellyfin no longer has. Lock held by the caller, who saves.</summary>
        internal static int SweepClients(PluginConfiguration config, IDeviceManager? devices)
        {
            if (devices == null || config.MainSessionClients == null || config.MainSessionClients.Count == 0) return 0;
            var live = (devices.GetDevices(new Jellyfin.Data.Queries.DeviceQuery())?.Items ?? Array.Empty<Jellyfin.Database.Implementations.Entities.Security.Device>())
                .Where(d => d != null && !string.IsNullOrEmpty(d.AccessToken))
                .Select(d => Key(d.AccessToken))
                .ToHashSet(StringComparer.Ordinal);
            var gone = config.MainSessionClients.Where(c => c == null || !live.Contains(c.TokenHash)).ToList();
            foreach (var c in gone)
            {
                if (c != null) Clients.TryRemove(c.TokenHash, out _);
                config.MainSessionClients.Remove(c!);
            }

            return gone.Count;
        }

        /// <summary>Whether <paramref name="token"/> is locked at <paramref name="now"/> (not in an unlocked window).</summary>
        internal static bool IsLocked(string? token, DateTime now)
        {
            if (string.IsNullOrEmpty(token)) return false;
            EnsureLoaded();
            if (Locked.IsEmpty) return false;
            var key = Key(token);
            if (!Locked.ContainsKey(key)) return false;
            return !(UnlockedUntil.TryGetValue(key, out var until) && until > now);
        }

        /// <summary>Whether <paramref name="token"/> has a lock record at all (locked or in its window).</summary>
        internal static bool HasRecord(string? token)
        {
            if (string.IsNullOrEmpty(token)) return false;
            EnsureLoaded();
            return Locked.ContainsKey(Key(token));
        }

        /// <summary>
        /// Locks <paramref name="token"/>, the main account <paramref name="mainId"/>'s on
        /// <paramref name="deviceId"/>, and ends any unlocked window. Called with the configuration
        /// lock held; the caller saves. True when a record was added.
        /// </summary>
        internal static bool Lock(PluginConfiguration config, string token, Guid mainId, string? deviceId, DateTime now)
        {
            if (string.IsNullOrEmpty(token) || mainId == Guid.Empty) return false;
            EnsureLoaded();
            var key = Key(token);
            UnlockedUntil.TryRemove(key, out _);
            if (Locked.ContainsKey(key)) return false;
            var record = new LockedMainSession { TokenHash = key, MainUserId = mainId, DeviceId = deviceId ?? string.Empty, LockedAt = now };
            config.LockedMainSessions ??= new List<LockedMainSession>();
            config.LockedMainSessions.RemoveAll(r => r == null || r.TokenHash == key);
            config.LockedMainSessions.Add(record);
            Locked[key] = record.Copy();
            return true;
        }

        /// <summary>1.1.15: <see cref="Unlock"/> by a token's hash (Done, for the session that opened a managed one).</summary>
        internal static bool UnlockKey(string? key, DateTime now)
        {
            if (string.IsNullOrEmpty(key)) return false;
            EnsureLoaded();
            if (!Locked.ContainsKey(key)) return false;
            UnlockedUntil[key] = now + UnlockedFor;
            return true;
        }

        /// <summary>Opens the unlocked window for a locked <paramref name="token"/>. True when it has a record.</summary>
        internal static bool Unlock(string? token, DateTime now)
        {
            if (!HasRecord(token)) return false;
            UnlockedUntil[Key(token!)] = now + UnlockedFor;
            return true;
        }


        /// <summary>Removes <paramref name="token"/>'s record. Called with the configuration lock held; the caller saves. True when one went.</summary>
        internal static bool Remove(PluginConfiguration config, string? token)
        {
            if (string.IsNullOrEmpty(token)) return false;
            EnsureLoaded();
            var key = Key(token);
            UnlockedUntil.TryRemove(key, out _);
            var removed = Locked.TryRemove(key, out _);
            removed |= (config.LockedMainSessions?.RemoveAll(r => r == null || r.TokenHash == key) ?? 0) > 0;
            return removed;
        }

        /// <summary>Removes the records of <paramref name="mainId"/> on <paramref name="deviceId"/>. Lock held; the caller saves. How many went.</summary>
        internal static int RemoveFor(PluginConfiguration config, Guid mainId, string? deviceId)
        {
            if (mainId == Guid.Empty || string.IsNullOrEmpty(deviceId)) return 0;
            EnsureLoaded();
            var gone = (config.LockedMainSessions ?? new List<LockedMainSession>())
                .Where(r => r != null && r.MainUserId == mainId && string.Equals(r.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
                .Select(r => r.TokenHash)
                .ToList();
            foreach (var key in gone)
            {
                Locked.TryRemove(key, out _);
                UnlockedUntil.TryRemove(key, out _);
            }

            config.LockedMainSessions?.RemoveAll(r => r != null && gone.Contains(r.TokenHash));
            return gone.Count;
        }

        /// <summary>
        /// Drops the records whose session Jellyfin no longer has: no device row for that main
        /// account on that device (its token was signed out or ended). Lock held by the caller, who
        /// saves. Returns how many went.
        /// </summary>
        internal static int Sweep(PluginConfiguration config, IDeviceManager? devices)
        {
            if (devices == null || config.LockedMainSessions == null || config.LockedMainSessions.Count == 0) return 0;
            var gone = new List<string>();
            foreach (var r in config.LockedMainSessions.ToList())
            {
                if (r == null || string.IsNullOrEmpty(r.TokenHash)) continue;
                var alive = !string.IsNullOrEmpty(r.DeviceId)
                    && (devices.GetDevices(new Jellyfin.Data.Queries.DeviceQuery { UserId = r.MainUserId, DeviceId = r.DeviceId })?.Items?.Count ?? 0) > 0;
                if (!alive) gone.Add(r.TokenHash);
            }

            foreach (var key in gone)
            {
                Locked.TryRemove(key, out _);
                UnlockedUntil.TryRemove(key, out _);
            }

            config.LockedMainSessions.RemoveAll(r => r == null || gone.Contains(r.TokenHash));
            return gone.Count;
        }
    }

    /// <summary>
    /// 1.1.11: refuses a locked main-account token everywhere but the few things Who's Watching
    /// needs (<see cref="MainSessionLocks"/>), with 403 <c>main-session-locked</c>. A sign-out with
    /// the locked token goes through, and its record goes with it.
    /// </summary>
    public sealed class MainSessionLockFilter : IAsyncActionFilter
    {
        private static readonly HashSet<string> Allowed = new(StringComparer.Ordinal)
        {
            "Jellyfin.Plugin.Homestead.Controllers.ProfilesController.GetProfiles",
            "Jellyfin.Plugin.Homestead.Controllers.ProfilesController.SwitchProfile",
            "Jellyfin.Plugin.Homestead.Controllers.ProfilesController.VerifyPin",
            "Jellyfin.Plugin.Homestead.Controllers.ProfilesController.LockMainSession",
            "Jellyfin.Plugin.Homestead.Controllers.HouseholdPinController.GetHouseholdPinReset",
            "Jellyfin.Plugin.Homestead.Controllers.HouseholdPinController.ResetHouseholdPin",
            SignOut,
        };

        private const string SignOut = "Jellyfin.Api.Controllers.SessionController.ReportSessionEnded";

        /// <summary>
        /// 1.1.14 (code review of 1.1.13): routes that make a new session or key, refused to a token
        /// with a lock record even while the household PIN has it unlocked: an unlocked window is for
        /// Manage Profiles, not for minting a session that outlives it.
        /// </summary>
        private static readonly HashSet<string> Minting = new(StringComparer.Ordinal)
        {
            "Jellyfin.Api.Controllers.QuickConnectController.AuthorizeQuickConnect",
            "Jellyfin.Api.Controllers.ApiKeyController.CreateKey",
            "Jellyfin.Plugin.Homestead.Controllers.HouseholdQuickConnectController.AuthorizeQuickConnect",
        };

        private readonly ILogger<MainSessionLockFilter> _logger;

        public MainSessionLockFilter(ILogger<MainSessionLockFilter> logger)
        {
            _logger = logger;
        }

        /// <inheritdoc />
        public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
        {
            var token = context.HttpContext.User?.FindFirst("Jellyfin-Token")?.Value;
            if (string.IsNullOrEmpty(token) || !MainSessionLocks.HasRecord(token)
                || context.ActionDescriptor.EndpointMetadata?.OfType<IAllowAnonymous>().Any() == true)
            {
                await next().ConfigureAwait(false);
                return;
            }

            var descriptor = context.ActionDescriptor as ControllerActionDescriptor;
            var name = (descriptor?.ControllerTypeInfo?.FullName ?? string.Empty) + "." + (descriptor?.ActionName ?? string.Empty);
            var now = DateTime.UtcNow;
            if (Minting.Contains(name) || (!Allowed.Contains(name) && MainSessionLocks.IsLocked(token, now)))
            {
                _logger.LogWarning("Homestead: refused {Action} with a locked main-account session (a profile is in use in that browser).", name);
                context.HttpContext.Response.Headers["X-Homestead-Refusal"] = MainSessionLocks.RefusalCode;
                context.Result = new ObjectResult(MainSessionLocks.RefusalMessage) { StatusCode = StatusCodes.Status403Forbidden };
                return;
            }

            var executed = await next().ConfigureAwait(false);

            // The main account signed out with it: the token is gone, and so is its record.
            if (name == SignOut && executed.Exception == null)
            {
                var config = Plugin.Instance?.Configuration;
                if (config != null)
                {
                    lock (ProfilesBaseController.ConfigLock)
                    {
                        if (MainSessionLocks.Remove(config, token)) Plugin.Instance?.SaveConfiguration();
                    }
                }
            }
        }
    }

    /// <summary>
    /// 1.1.11: reads the lock records at start-up, and every 10 minutes drops those whose session
    /// Jellyfin no longer has (signed out, or ended by another sign-in on that device).
    /// </summary>
    public sealed class MainSessionLockSweeper : IHostedService, IDisposable
    {
        private readonly IDeviceManager _devices;
        private readonly ILogger<MainSessionLockSweeper> _logger;
        private Timer? _timer;

        public MainSessionLockSweeper(IDeviceManager devices, ILogger<MainSessionLockSweeper> logger)
        {
            _devices = devices;
            _logger = logger;
        }

        /// <inheritdoc />
        public Task StartAsync(CancellationToken cancellationToken)
        {
            try
            {
                MainSessionLocks.Load(Plugin.Instance?.Configuration);
                // 1.1.14: tokens made before this version keep the app they were made in.
                var config = Plugin.Instance?.Configuration;
                if (config != null)
                {
                    lock (ProfilesBaseController.ConfigLock)
                    {
                        if (MainSessionLocks.SeedClients(config, _devices) > 0) Plugin.Instance?.SaveConfiguration();
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Homestead: could not read the locked main-account sessions.");
            }

            _timer = new Timer(_ => Run(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(10));
            return Task.CompletedTask;
        }

        private void Run()
        {
            try
            {
                var config = Plugin.Instance?.Configuration;
                if (config == null) return;
                lock (ProfilesBaseController.ConfigLock)
                {
                    var changed = MainSessionLocks.Sweep(config, _devices) > 0;
                    changed |= MainSessionLocks.SweepClients(config, _devices) > 0;
                    if (changed) Plugin.Instance?.SaveConfiguration();
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Homestead: the sweep of locked main-account sessions didn't finish.");
            }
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
