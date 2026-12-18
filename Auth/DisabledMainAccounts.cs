using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Events;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Homestead.Configuration;
using Jellyfin.Plugin.Homestead.Controllers;
using MediaBrowser.Controller.Devices;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Homestead.Auth
{
    /// <summary>
    /// A main account turned off in Dashboard &gt; Users turns its household off with it
    ///.
    /// <para>
    /// Jellyfin refuses a turned-off account's own tokens, but a profile is a separate account,
    /// so its sessions, Quick Connect approvals, <c>me/picture</c> and held play went on working.
    /// Three parts close that:
    /// </para>
    /// <list type="bullet">
    /// <item><description><see cref="DisabledMainAccounts"/>: which main accounts are turned off,
    /// read at start-up and kept current from Jellyfin's <c>OnUserUpdated</c>, which
    /// <c>UpdatePolicyAsync</c> raises.</description></item>
    /// <item><description><see cref="DisabledMainAccountWatcher"/>: when a main account is turned
    /// off, every one of its profiles is signed out everywhere.</description></item>
    /// <item><description><see cref="DisabledMainAccountFilter"/>: a global MVC filter that
    /// refuses any request made with a profile's token while its main account is off, in case
    /// a token outlived the sign-out.</description></item>
    /// </list>
    /// </summary>
    internal static class DisabledMainAccounts
    {
        /// <summary>The answer to a profile whose main account is turned off: Jellyfin's own words for a turned-off account.</summary>
        internal const string Refusal = "User account has been disabled.";

        /// <summary>The refusal code, in <c>X-Homestead-Refusal</c>.</summary>
        internal const string RefusalCode = "main-account-disabled";

        private static readonly ConcurrentDictionary<Guid, byte> Off = new();

        /// <summary>True when <paramref name="mainId"/> is known to be turned off.</summary>
        internal static bool IsOff(Guid mainId) => mainId != Guid.Empty && Off.ContainsKey(mainId);

        /// <summary>True when no main account is turned off: the common case, one lookup.</summary>
        internal static bool NoneOff => Off.IsEmpty;

        /// <summary>Records <paramref name="mainId"/> as on or off. True when that changed it to off.</summary>
        internal static bool Note(Guid mainId, bool off)
        {
            if (mainId == Guid.Empty) return false;
            if (off) return Off.TryAdd(mainId, 0);
            Off.TryRemove(mainId, out _);
            return false;
        }

        /// <summary>Forgets every record. For harnesses.</summary>
        internal static void Clear() => Off.Clear();

        /// <summary>
        /// The main account of <paramref name="userId"/> when that is a household profile (not a
        /// main account's own row), or <see cref="Guid.Empty"/>.
        /// </summary>
        internal static Guid MainOf(IEnumerable<ProfileMapping>? mappings, Guid userId)
        {
            if (mappings == null || userId == Guid.Empty) return Guid.Empty;
            foreach (var m in mappings)
            {
                if (m != null && m.ProfileUserId == userId && m.MasterUserId != Guid.Empty && m.MasterUserId != userId)
                {
                    return m.MasterUserId;
                }
            }

            return Guid.Empty;
        }

        /// <summary>True when <paramref name="userId"/> is a profile whose main account is turned off.</summary>
        internal static bool IsProfileOfOffMain(IEnumerable<ProfileMapping>? mappings, Guid userId)
            => !NoneOff && IsOff(MainOf(mappings, userId));

        /// <summary>The household's profiles of <paramref name="mainId"/> (never the main account itself).</summary>
        internal static List<Guid> ProfilesOf(IEnumerable<ProfileMapping>? mappings, Guid mainId)
            => (mappings ?? Enumerable.Empty<ProfileMapping>())
                .Where(m => m != null && m.MasterUserId == mainId && m.ProfileUserId != mainId && m.ProfileUserId != Guid.Empty)
                .Select(m => m.ProfileUserId)
                .Distinct()
                .ToList();

        /// <summary>Whether <paramref name="user"/> is turned off, by its policy.</summary>
        internal static bool IsTurnedOff(IUserManager users, User? user)
        {
            if (user == null) return false;
            try
            {
                return users.GetUserDto(user, string.Empty).Policy?.IsDisabled == true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>Reads every main account's state, at start-up.</summary>
        internal static void Load(IUserManager users, IEnumerable<ProfileMapping>? mappings)
        {
            Off.Clear();
            var mains = (mappings ?? Enumerable.Empty<ProfileMapping>())
                .Where(m => m != null && m.MasterUserId != Guid.Empty && m.MasterUserId != m.ProfileUserId)
                .Select(m => m.MasterUserId)
                .Distinct();
            foreach (var main in mains)
            {
                User? user = null;
                try
                {
                    user = users.GetUserById(main);
                }
                catch
                {
                    // A main that can't be read is not "off": this only ever removes access.
                }

                if (IsTurnedOff(users, user)) Off.TryAdd(main, 0);
            }
        }

        /// <summary>
        /// Handles one changed account: records whether it is off and, when a main account has
        /// just been turned off, signs each of its profiles out everywhere. Returns the profiles
        /// signed out.
        /// </summary>
        internal static async Task<List<Guid>> OnAccountChangedAsync(
            IUserManager users,
            ISessionManager sessions,
            IDeviceManager? devices,
            IEnumerable<ProfileMapping>? mappings,
            User? changed,
            ILogger logger)
        {
            var signedOut = new List<Guid>();
            if (changed == null) return signedOut;

            var profiles = ProfilesOf(mappings, changed.Id);
            if (profiles.Count == 0)
            {
                // Not a main account (or one with no profiles): nothing of ours depends on it.
                Note(changed.Id, false);
                return signedOut;
            }

            var off = IsTurnedOff(users, changed);
            if (!Note(changed.Id, off)) return signedOut;

            logger.LogWarning(
                "Homestead: main account {MainId} was turned off; signing out its {Count} profile(s) everywhere.",
                changed.Id,
                profiles.Count);
            foreach (var profile in profiles)
            {
                try
                {
                    await AccountSignOut.EverywhereAsync(sessions, devices, profile, logger).ConfigureAwait(false);
                    signedOut.Add(profile);
                }
                catch (Exception ex)
                {
                    logger.LogError(
                        ex,
                        "Homestead: could not sign out profile {ProfileId} of a turned-off main account. Its requests are still refused.",
                        profile);
                }
            }

            return signedOut;
        }
    }

    /// <summary>Keeps <see cref="DisabledMainAccounts"/> current and signs profiles out.</summary>
    public sealed class DisabledMainAccountWatcher : IHostedService
    {
        private readonly IUserManager _users;
        private readonly ISessionManager _sessions;
        private readonly IDeviceManager _devices;
        private readonly ILogger<DisabledMainAccountWatcher> _logger;

        public DisabledMainAccountWatcher(
            IUserManager users,
            ISessionManager sessions,
            IDeviceManager devices,
            ILogger<DisabledMainAccountWatcher> logger)
        {
            _users = users;
            _sessions = sessions;
            _devices = devices;
            _logger = logger;
        }

        /// <inheritdoc />
        public Task StartAsync(CancellationToken cancellationToken)
        {
            _users.OnUserUpdated += OnUserUpdated;
            try
            {
                DisabledMainAccounts.Load(_users, ProfilesBaseController.ReadConfigSnapshot()?.Mappings);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Homestead: could not read which main accounts are turned off.");
            }

            return Task.CompletedTask;
        }

        /// <inheritdoc />
        public Task StopAsync(CancellationToken cancellationToken)
        {
            _users.OnUserUpdated -= OnUserUpdated;
            return Task.CompletedTask;
        }

        private void OnUserUpdated(object? sender, GenericEventArgs<User> e)
        {
            var changed = e?.Argument;
            if (changed == null) return;

            // Raised on Jellyfin's own thread, after its save. Nothing may escape.
            _ = Task.Run(async () =>
            {
                try
                {
                    await DisabledMainAccounts.OnAccountChangedAsync(
                        _users,
                        _sessions,
                        _devices,
                        ProfilesBaseController.ReadConfigSnapshot()?.Mappings,
                        changed,
                        _logger).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Homestead: could not handle a changed account.");
                }
            });
        }
    }

    /// <summary>
    /// Refuses every request made with a household profile's token while its main account is
    /// turned off, on Jellyfin's routes and Homestead's alike, with Jellyfin's own answer
    /// to a turned-off account (403).
    /// </summary>
    public sealed class DisabledMainAccountFilter : IAsyncActionFilter
    {
        private readonly ILogger<DisabledMainAccountFilter> _logger;

        public DisabledMainAccountFilter(ILogger<DisabledMainAccountFilter> logger)
        {
            _logger = logger;
        }

        /// <inheritdoc />
        public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
        {
            if (!DisabledMainAccounts.NoneOff)
            {
                var value = context.HttpContext.User?.FindFirst("Jellyfin-UserId")?.Value;
                if (Guid.TryParse(value, out var caller)
                    && DisabledMainAccounts.IsProfileOfOffMain(ProfilesBaseController.ReadConfigSnapshot()?.Mappings, caller))
                {
                    _logger.LogWarning(
                        "Homestead: refused a request from profile {ProfileId}: its main account is turned off.",
                        caller);
                    context.HttpContext.Response.Headers["X-Homestead-Refusal"] = DisabledMainAccounts.RefusalCode;
                    context.Result = new ObjectResult(DisabledMainAccounts.Refusal) { StatusCode = StatusCodes.Status403Forbidden };
                    return;
                }
            }

            await next().ConfigureAwait(false);
        }
    }
}
