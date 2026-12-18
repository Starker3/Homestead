using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Plugin.Homestead.Auth;
using Jellyfin.Plugin.Homestead.Configuration;
using Jellyfin.Plugin.Homestead.Models;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Devices;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.Logging;

using MediaBrowser.Model.Cryptography;

namespace Jellyfin.Plugin.Homestead.Controllers
{
    /// <summary>
    /// Homestead 1.1.2: a forgotten household PIN is reset with the household's
    /// main account's password, typed now, rather than by the server's administrator.
    /// </summary>
    [Route("plugins/homestead")]
    public class HouseholdPinController : ProfilesBaseController
    {
        internal const string RefusalCode = "pin-reset-not-allowed";
        internal const string NotAllowedMessage = "Only the household's main account or a Full profile can reset the household PIN.";
        internal const string ManagedMessage = "The household PIN can't be reset from a session for changing a profile's settings.";
        internal const string WrongPasswordMessage = "That isn't the main account's password.";

        public HouseholdPinController(
            IUserManager userManager,
            ISessionManager sessionManager,
            IDeviceManager deviceManager,
            ILibraryManager libraryManager,
            INetworkManager networkManager,
            ILogger<HouseholdPinController> logger)
            : base(userManager, sessionManager, deviceManager, libraryManager, networkManager, logger)
        {
        }

        private string? CallerToken()
        {
            var token = User?.FindFirst("Jellyfin-Token")?.Value;
            return string.IsNullOrEmpty(token) ? GetAuthorizationParameter("Token") : token;
        }

        /// <summary>
        /// The household main account of <paramref name="caller"/> when it may reset the PIN: the
        /// main account itself, or a Full profile; never a Restricted profile or a managed
        /// session. Null with <paramref name="refusal"/> otherwise.
        /// </summary>
        private Guid? MainFor(Guid caller, PluginConfiguration config, out ActionResult? refusal)
        {
            refusal = null;
            if (ManagedSessions.Peek(CallerToken()) != null)
            {
                refusal = Refuse(ManagedMessage, RefusalCode);
                return null;
            }

            lock (ConfigLock)
            {
                var rows = config.Mappings ?? new List<ProfileMapping>();
                var retired = config.RetiredProfileUserIds ?? new List<Guid>();
                var callerMain = HouseholdSwitch.MainOf(rows, retired, caller);
                if (callerMain is Guid main)
                {
                    if (rows.Where(m => m.ProfileUserId == caller).Any(m => ProfileTypes.Of(m) == ProfileTypes.Restricted))
                    {
                        refusal = Refuse(NotAllowedMessage, RefusalCode);
                        return null;
                    }

                    return main;
                }

                if (HouseholdSwitch.IsHouseholdMember(rows, retired, caller)) return caller;
            }

            refusal = Refuse(NotAllowedMessage, RefusalCode);
            return null;
        }

        /// <summary>Jellyfin's built-in sign-in provider: the password hash is in the user's row.</summary>
        internal const string DefaultProviderId = "Jellyfin.Server.Implementations.Users.DefaultAuthenticationProvider";

        /// <summary>
        /// Whether <paramref name="password"/> is <paramref name="user"/>'s. For an account of Jellyfin's own provider, the stored hash is checked with Jellyfin's
        /// own <see cref="ICryptoProvider"/>, as its provider does, without signing in: a wrong
        /// password then never counts toward Jellyfin's lockout, which turns the main account (and
        /// so every profile) off. Homestead's own limit counts the tries (5 in 15 minutes per
        /// household). An account of another provider (LDAP and the like) keeps its password
        /// there, so it is still checked by Jellyfin's sign-in, as before.
        /// </summary>
        private async Task<bool> PasswordIsRight(Jellyfin.Database.Implementations.Entities.User user, string password)
        {
            var crypto = HttpContext?.RequestServices?.GetService(typeof(ICryptoProvider)) as ICryptoProvider;
            if (string.Equals(user.AuthenticationProviderId, DefaultProviderId, StringComparison.Ordinal)
                && !string.IsNullOrEmpty(user.Password) && crypto != null)
            {
                try
                {
                    return crypto.Verify(PasswordHash.Parse(user.Password), password);
                }
                catch (Exception)
                {
                    return false;
                }
            }

            var address = HttpContext?.Connection?.RemoteIpAddress?.ToString() ?? string.Empty;
            try
            {
                var authed = await _userManager.AuthenticateUser(user.Username, password, address, false).ConfigureAwait(false);
                return authed != null && authed.Id == user.Id;
            }
            catch (Exception)
            {
                // Jellyfin throws for a wrong password, a turned-off account, remote access
                // refused or a parental schedule: all are "no" here.
                return false;
            }
        }

        /// <summary>Whether the caller may reset the household PIN, and whose password it takes.</summary>
        [HttpGet("household-pin/reset")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        public ActionResult<object> GetHouseholdPinReset()
        {
            var callerVal = GetCurrentUserId();
            if (callerVal == null) return Unauthorized();
            var config = Plugin.Instance?.Configuration;
            if (config == null) return BadRequest("Plugin configuration missing.");
            var main = MainFor(callerVal.Value, config, out _);
            var user = main is Guid m ? _userManager.GetUserById(m) : null;
            return Ok(new HouseholdPinResetState { Available = user != null, MainAccountName = user?.Username });
        }

        /// <summary>
        /// Sets a new household PIN when the main account's password is right. 1.1.10: the
        /// password is checked against the account's stored hash (<see cref="PasswordIsRight"/>),
        /// so a wrong one never counts toward Jellyfin's sign-in lockout; every attempt is counted
        /// here (5 in 15 minutes per household) and logged.
        /// </summary>
        [HttpPost("household-pin/reset")]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
        public async Task<ActionResult> ResetHouseholdPin([FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] HouseholdPinResetRequest? request)
        {
            var callerVal = GetCurrentUserId();
            if (callerVal == null) return Unauthorized();
            var caller = callerVal.Value;
            var config = Plugin.Instance?.Configuration;
            if (config == null) return BadRequest("Plugin configuration missing.");

            var mainVal = MainFor(caller, config, out var refusal);
            if (mainVal == null) return refusal!;
            var mainId = mainVal.Value;

            if (DisabledMainAccounts.IsOff(mainId))
            {
                return Refuse(DisabledMainAccounts.Refusal, DisabledMainAccounts.RefusalCode);
            }

            var newPin = request?.NewPin?.Trim() ?? string.Empty;
            if (!IsValidPin(newPin)) return BadRequest(PinLengthMessage);
            if (string.IsNullOrEmpty(request?.Password)) return BadRequest(WrongPasswordMessage);

            var key = "household-pin-reset_" + mainId.ToString("N");
            if (!RateLimiter.HouseholdPinReset.TryBegin(key))
            {
                _logger.LogWarning("Homestead: too many household PIN resets for {MainId}; refused.", mainId);
                return TooManyAttempts(RateLimiter.HouseholdPinReset, key, "Too many attempts.");
            }

            var mainUser = _userManager.GetUserById(mainId);
            if (mainUser == null) return NotFound("The household's main account wasn't found.");

            var right = await PasswordIsRight(mainUser, request!.Password!).ConfigureAwait(false);

            if (!right)
            {
                _logger.LogWarning("Homestead: a household PIN reset for {MainId} was refused: wrong password (by {Caller}).", mainId, caller);
                return BadRequest(WrongPasswordMessage);
            }

            lock (ConfigLock)
            {
                var rows = config.Mappings.Where(m => m.ProfileUserId == mainId && m.MasterUserId == mainId).ToList();
                if (rows.Count == 0)
                {
                    var row = new ProfileMapping { ProfileUserId = mainId, MasterUserId = mainId, ProfileName = mainUser.Username };
                    config.Mappings.Add(row);
                    rows.Add(row);
                }

                foreach (var row in rows) row.PinHash = HashPin(newPin);
                Plugin.Instance?.SaveConfiguration();
            }

            RateLimiter.HouseholdPinReset.Reset(key);
            // the new PIN starts with clean counters. The owner reset it and
            // was told "Too many wrong PINs" at once: the per-address PIN limit (RateLimiter.Pin,
            // "{address}_{main}", which /verify-pin and /switch count) was still full.
            RateLimiter.Pin.ResetAccount(mainId);
            PinBudget.End(mainId);
            // every profile's household-PIN count for this household starts
            // again (VerifyMasterPinLimited counts a profile's guesses on main + profile).
            PinBudget.EndHousehold(mainId);
            _logger.LogInformation("Homestead: the household PIN of {MainId} was reset with the main account's password (by {Caller}).", mainId, caller);
            return NoContent();
        }
    }
}
