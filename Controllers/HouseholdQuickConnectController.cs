using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Plugin.Homestead.Auth;
using Jellyfin.Plugin.Homestead.Configuration;
using Jellyfin.Plugin.Homestead.Models;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Devices;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.QuickConnect;
using MediaBrowser.Controller.Session;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Homestead.Controllers
{
    /// <summary>
    /// Quick Connect for a household (owner, 7 Dec; Homestead 1.1.0).
    /// <para>
    /// A household's main account, or one of its <b>Full</b> profiles, approves the code
    /// another device shows, for its own account, with the household PIN. Jellyfin's own
    /// <c>/QuickConnect/Authorize</c> stays refused for every profile, so for a profile
    /// this is the only way, and a Quick Connect sign-in that opens a profile is let through
    /// only once per approval made here (<see cref="QuickConnectAllowances"/>), within
    /// Jellyfin's ten minutes, on a device the profile is allowed on.
    /// </para>
    /// </summary>
    [Route("plugins/homestead")]
    public class HouseholdQuickConnectController : ProfilesBaseController
    {
        internal const string RestrictedProfileCode = "restricted-profile";
        internal const string RestrictedProfileMessage = "A Restricted profile can't approve Quick Connect. Ask someone with a Full profile.";
        internal const string NotInHouseholdMessage = "Only a household's main account or its Full profiles approve Quick Connect here.";
        internal const string NoCodeMessage = "No code was sent.";
        internal const string BadCodeMessage = "That code isn't valid or has expired.";
        internal const string NoHouseholdPinMessage = "There's no household PIN to check. Set one first.";

        private readonly IQuickConnect _quickConnect;

        public HouseholdQuickConnectController(
            IUserManager userManager,
            ISessionManager sessionManager,
            IDeviceManager deviceManager,
            ILibraryManager libraryManager,
            INetworkManager networkManager,
            IQuickConnect quickConnect,
            ILogger<HouseholdQuickConnectController> logger)
            : base(userManager, sessionManager, deviceManager, libraryManager, networkManager, logger)
        {
            _quickConnect = quickConnect;
        }

        /// <summary>
        /// Approves <c>Code</c> for the caller's own account, after the household PIN.
        /// 204 on success; 400 for no code or one Jellyfin doesn't know (or has expired);
        /// 401 without a session; 403 <c>not-in-household</c> or <c>restricted-profile</c>;
        /// the household PIN's usual answers (400, 429); 409 when the household has no PIN;
        /// 429 after 10 approvals in 10 minutes.
        /// </summary>
        [HttpPost("quickconnect/authorize")]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        [ProducesResponseType(StatusCodes.Status409Conflict)]
        [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
        public async Task<ActionResult> AuthorizeQuickConnect([FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] QuickConnectAuthorizeRequest? request)
        {
            var callerVal = GetCurrentUserId();
            if (callerVal == null) return Unauthorized();
            var caller = callerVal.Value;

            var config = Plugin.Instance?.Configuration;
            if (config == null) return BadRequest("Plugin configuration missing.");

            Guid mainId;
            bool isProfile;
            lock (ConfigLock)
            {
                var rows = config.Mappings ?? new List<ProfileMapping>();
                var retired = config.RetiredProfileUserIds ?? new List<Guid>();
                var main = HouseholdSwitch.MainOf(rows, retired, caller);
                isProfile = main != null;
                // 1.1.5 an account in no household that isn't an administrator is the
                // main account of a household of one, as for me/picture: once it has set a household
                // PIN (through /update, which makes its row), Quick Connect works for it.
                if (!isProfile && !HouseholdSwitch.IsHouseholdMember(rows, retired, caller) && !IsHouseholdOfOne(config, caller))
                {
                    return Refuse(NotInHouseholdMessage, ProfilesController.NotInHouseholdCode);
                }

                if (isProfile && rows.Where(m => m.ProfileUserId == caller).Any(m => ProfileTypes.Of(m) != ProfileTypes.Full))
                {
                    _logger.LogWarning("Homestead: refused a Quick Connect approval from Restricted profile {UserId}.", caller);
                    return Refuse(RestrictedProfileMessage, RestrictedProfileCode);
                }

                mainId = main ?? caller;

                // a turned-off main account turns its profiles off.
                if (isProfile && DisabledMainAccounts.IsOff(mainId))
                {
                    _logger.LogWarning("Homestead: refused a Quick Connect approval from profile {UserId}: its main account is turned off.", caller);
                    return Refuse(DisabledMainAccounts.Refusal, DisabledMainAccounts.RefusalCode);
                }
            }

            var key = "quickconnect_" + caller.ToString("N");
            if (!RateLimiter.QuickConnect.TryBegin(key))
            {
                return TooManyAttempts(RateLimiter.QuickConnect, key, "Too many Quick Connect approvals.");
            }

            var code = request?.Code?.Trim();
            if (string.IsNullOrEmpty(code)) return BadRequest(NoCodeMessage);

            ProfileMapping? mainRow;
            lock (ConfigLock)
            {
                var all = config.Mappings ?? new List<ProfileMapping>();
                mainRow = all.FirstOrDefault(m => m.ProfileUserId == mainId && m.MasterUserId == mainId)
                    ?? all.FirstOrDefault(m => m.ProfileUserId == mainId);
            }

            if (mainRow == null || string.IsNullOrEmpty(mainRow.PinHash))
            {
                return StatusCode(StatusCodes.Status409Conflict, NoHouseholdPinMessage);
            }

            // The household PIN, with the same allowance and answers as every other door to it.
            if (!VerifyMasterPinLimited(request!.HouseholdPin, mainRow, config, out var pinRefusal))
            {
                return pinRefusal!;
            }

            bool approved;
            try
            {
                approved = await _quickConnect.AuthorizeRequest(caller, code).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is ResourceNotFoundException || ex is ArgumentException
                || ex is InvalidOperationException || ex.GetType().Name == "AuthenticationException")
            {
                _logger.LogInformation("Homestead: Quick Connect refused a code from {UserId}: {Reason}", caller, ex.GetType().Name);
                return BadRequest(BadCodeMessage);
            }

            if (!approved) return BadRequest(BadCodeMessage);

            // A profile's new device may now finish its sign-in, once (the sign-in guard checks this).
            if (isProfile) QuickConnectAllowances.Grant(caller, DateTime.UtcNow);
            _logger.LogInformation("Homestead: {UserId} approved a Quick Connect code with the household PIN.", caller);
            return NoContent();
        }
    }
}
