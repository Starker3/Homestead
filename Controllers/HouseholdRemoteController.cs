using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Queries;
using Jellyfin.Plugin.Homestead.Auth;
using Jellyfin.Plugin.Homestead.Models;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Devices;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Session;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.Logging;
using User = Jellyfin.Database.Implementations.Entities.User;

namespace Jellyfin.Plugin.Homestead.Controllers
{
    /// <summary>
    /// The household remote: a household's main account lists and
    /// controls the TVs signed in to its own profiles (and its own), without Jellyfin's "Allow
    /// remote control of other users", which reaches every user's devices on the server (owner
    /// decision C2). The rules are in <see cref="HouseholdRemote"/>.
    /// <list type="bullet">
    /// <item><description>Only a household's main account: a profile's token is refused with
    /// <c>main-account-required</c> (main-account rule), and its app keeps Jellyfin's own <c>/Sessions</c>
    /// routes for its own TVs.</description></item>
    /// <item><description>Every request reads the live session list and a configuration snapshot.
    /// Nothing is cached, so a session that ended or changed user, or a profile that was moved,
    /// deleted or retired, is refused at once.</description></item>
    /// <item><description>A session outside the household answers exactly as one that doesn't
    /// exist (404), so these routes can't confirm another household's session ids.</description></item>
    /// <item><description>A Play of anything the TV's profile can't see is refused
    /// (<c>profile-limits</c>); the TV never gets the id.</description></item>
    /// </list>
    /// </summary>
    [Route("plugins/homestead")]
    public class HouseholdRemoteController : ProfilesBaseController
    {
        public HouseholdRemoteController(
            IUserManager userManager,
            ISessionManager sessionManager,
            IDeviceManager deviceManager,
            ILibraryManager libraryManager,
            INetworkManager networkManager,
            ILogger<HouseholdRemoteController> logger)
            : base(userManager, sessionManager, deviceManager, libraryManager, networkManager, logger)
        {
        }

        /// <summary>
        /// The relays send with no controlling session, and set <c>ControllingUserId</c> to the
        /// caller themselves.
        /// <para>
        /// Jellyfin 12.4's <c>SessionManager.AssertCanControl</c> lets a controlling session send
        /// to another user's session only when its user has "Allow remote control of other users"
        /// (it throws <c>SecurityException</c> otherwise), so sending from the main account's own
        /// (phone) session, as Jellyfin's <c>/Sessions</c> routes do, would fail on every profile's
        /// TV unless the main account had exactly the permission decision C2 keeps off. With no
        /// controlling session Jellyfin makes no check of its own: <see cref="BeginRelay"/> (the
        /// household, and the target session as it is now) is the check. It is stricter than
        /// Jellyfin's, which would also let anyone control a session with no user and count a
        /// session's "additional users". It also means the relay never calls
        /// <c>LogSessionActivity</c>, so it makes or changes no session of the caller's and never
        /// writes the caller's account back (see <c>HomesteadSessionListener</c>).
        /// </para>
        /// </summary>
        private const string? NoControllingSession = null;

        /// <summary>The household's TVs that take remote control, active in the last <paramref name="activeWithinSeconds"/>.</summary>
        [HttpGet("remote/sessions")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
        public ActionResult<IEnumerable<HouseholdRemoteSession>> GetHouseholdSessions([FromQuery] int? activeWithinSeconds)
        {
            var callerIdVal = GetCurrentUserId();
            if (callerIdVal == null) return Unauthorized();
            var callerId = callerIdVal.Value;

            var key = callerId.ToString("N");
            if (!RateLimiter.RemoteReads.TryBegin(key))
            {
                return TooManyAttempts(RateLimiter.RemoteReads, key, "Too many TV list reads.");
            }

            var members = HouseholdMembers(callerId, out var refusal);
            if (members == null) return refusal!;

            var window = HouseholdRemote.ClampWindow(activeWithinSeconds);
            var now = DateTime.UtcNow;
            var sessions = (_sessionManager.Sessions ?? Enumerable.Empty<SessionInfo>())
                .Where(s => HouseholdRemote.IsControllable(s.UserId, s.SupportsRemoteControl, members)
                    && HouseholdRemote.IsRecent(s.LastActivityDate, now, window))
                .Select(HouseholdRemoteSession.From)
                .ToList();

            return Ok(sessions);
        }

        /// <summary>Jellyfin's <c>POST /Sessions/{sessionId}/Playing</c>, relayed to a TV of the caller's household.</summary>
        [HttpPost("remote/sessions/{sessionId}/play")]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
        [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
        public async Task<ActionResult> RelayPlay([FromRoute] string sessionId, [FromBody] RemotePlayRequest request)
        {
            var callerIdVal = GetCurrentUserId();
            if (callerIdVal == null) return Unauthorized();
            var callerId = callerIdVal.Value;

            var relay = BeginRelay(callerId, sessionId);
            if (relay.Refusal != null) return relay.Refusal;
            var target = relay.Target!;
            var targetUser = relay.TargetUser!;

            var check = HouseholdRemote.CheckPlay(request);
            if (check.Error != null) return BadRequest(check.Error);

            // What the TV may play is its own profile's business: anything it can't see is
            // refused here, so the TV never even gets the id. GetItemById with a user applies
            // Jellyfin's own visibility rules (libraries, rating, tags).
            foreach (var itemId in check.ItemIds)
            {
                if (_libraryManager.GetItemById<BaseItem>(itemId, targetUser) == null)
                {
                    _logger.LogInformation(
                        "Homestead: refused a Play from {Caller} on session {Session}: item {Item} isn't available to {User}.",
                        callerId, target.Id, itemId, targetUser.Id);
                    return Refuse(HouseholdRemote.ProfileLimitsMessage, HouseholdRemote.ProfileLimitsCode);
                }
            }

            var command = new PlayRequest
            {
                ItemIds = check.ItemIds,
                PlayCommand = check.Command,
                StartPositionTicks = request.StartPositionTicks,
                MediaSourceId = request.MediaSourceId,
                AudioStreamIndex = request.AudioStreamIndex,
                SubtitleStreamIndex = request.SubtitleStreamIndex,
                StartIndex = request.StartIndex,
                ControllingUserId = callerId,
            };

            var failed = await SendToTvAsync(
                () => _sessionManager.SendPlayCommand(NoControllingSession, target.Id, command, CancellationToken.None),
                target,
                isPlay: true).ConfigureAwait(false);
            if (failed != null) return failed;

            _logger.LogInformation(
                "Homestead: {Caller} played {Count} item(s) on session {Session} of {User}.",
                callerId, check.ItemIds.Length, target.Id, target.UserId);
            return NoContent();
        }

        /// <summary>Jellyfin's <c>POST /Sessions/{sessionId}/Playing/{command}</c>, relayed.</summary>
        [HttpPost("remote/sessions/{sessionId}/playstate")]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
        [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
        public async Task<ActionResult> RelayPlaystate([FromRoute] string sessionId, [FromBody] RemotePlaystateRequest request)
        {
            var callerIdVal = GetCurrentUserId();
            if (callerIdVal == null) return Unauthorized();
            var callerId = callerIdVal.Value;

            var relay = BeginRelay(callerId, sessionId);
            if (relay.Refusal != null) return relay.Refusal;
            var target = relay.Target!;

            var check = HouseholdRemote.CheckPlaystate(request);
            if (check.Error != null) return BadRequest(check.Error);

            var command = new PlaystateRequest
            {
                Command = check.Command,
                SeekPositionTicks = check.SeekPositionTicks,
                ControllingUserId = callerId.ToString("N"),
            };

            var failed = await SendToTvAsync(
                () => _sessionManager.SendPlaystateCommand(NoControllingSession, target.Id, command, CancellationToken.None),
                target,
                isPlay: false).ConfigureAwait(false);
            return failed ?? NoContent();
        }

        /// <summary>Jellyfin's <c>POST /Sessions/{sessionId}/Command</c>, relayed: tracks, volume and quality only.</summary>
        [HttpPost("remote/sessions/{sessionId}/command")]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
        [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
        public async Task<ActionResult> RelayCommand([FromRoute] string sessionId, [FromBody] RemoteGeneralCommandRequest request)
        {
            var callerIdVal = GetCurrentUserId();
            if (callerIdVal == null) return Unauthorized();
            var callerId = callerIdVal.Value;

            var relay = BeginRelay(callerId, sessionId);
            if (relay.Refusal != null) return relay.Refusal;
            var target = relay.Target!;

            var check = HouseholdRemote.CheckGeneralCommand(request);
            if (check.Error != null) return BadRequest(check.Error);

            var command = new GeneralCommand(new Dictionary<string, string>(check.Arguments))
            {
                Name = check.Name,
                ControllingUserId = callerId,
            };

            var failed = await SendToTvAsync(
                () => _sessionManager.SendGeneralCommand(NoControllingSession, target.Id, command, CancellationToken.None),
                target,
                isPlay: false).ConfigureAwait(false);
            return failed ?? NoContent();
        }

        // ── Switching a TV to the caller's profile ───────
        // The rules are in HouseholdSwitch, the requests in HouseholdSwitchStore. Steps 1 and 5 are
        // the main account's (the main-account rule, as every route above); steps 3, 4 and 7 come from the TV,
        // which is on a profile, so they check the TV's device and profile instead (SW1, SW2).

        /// <summary>
        /// Step 1: asks one of the household's TVs to switch to the caller's own profile, after a
        /// Play was refused there (<c>profile-limits</c>). Play's checks (<see cref="BeginRelay"/>:
        /// the command limit, the household, the session as it is now), then step 2: the TV gets
        /// <c>starkfin:switch-profile:v1:&lt;RequestId&gt;</c> as <see cref="HouseholdSwitch.RelayCommandType"/>,
        /// with no controlling session, as a Play.
        /// </summary>
        [HttpPost("remote/sessions/{sessionId}/switch")]
        [ProducesResponseType(StatusCodes.Status202Accepted)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        [ProducesResponseType(StatusCodes.Status409Conflict)]
        [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
        [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
        public async Task<ActionResult> RequestSwitch([FromRoute] string sessionId, [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] RemoteSwitchRequest? request)
        {
            var callerIdVal = GetCurrentUserId();
            if (callerIdVal == null) return Unauthorized();
            var callerId = callerIdVal.Value;

            var relay = BeginRelay(callerId, sessionId);
            if (relay.Refusal != null) return relay.Refusal;
            var target = relay.Target!;

            var error = HouseholdSwitch.CheckRequest(request, callerId);
            if (error != null) return BadRequest(error);

            // Nothing to switch (SW3): and a Play there can't have been refused for the profile's limits.
            if (target.UserId == callerId) return Conflict(HouseholdSwitch.AlreadyOnProfileMessage);

            // The TV is known by its device from here on (SW1, SW4); without one it can't be checked.
            if (string.IsNullOrEmpty(target.DeviceId)) return NotFound(HouseholdRemote.NoSuchTvMessage);

            var store = HouseholdSwitchStore.Shared;
            var targetName = _userManager.GetUserById(callerId)?.Username ?? string.Empty;
            var opened = store.Open(target.Id, target.DeviceId, target.UserId, callerId, targetName, callerId);

            var failed = await SendToTvAsync(
                () => _sessionManager.SendGeneralCommand(
                    NoControllingSession, target.Id, HouseholdSwitch.Relay(HouseholdSwitch.SwitchMessage(opened.Id), callerId), CancellationToken.None),
                target,
                isPlay: false).ConfigureAwait(false);
            if (failed != null)
            {
                // No TV is waiting on it (SW5).
                store.Forget(opened.Id);
                return failed;
            }

            _logger.LogInformation(
                "Homestead: {Caller} asked session {Session} of {User} to switch to the caller's profile (request {Request}).",
                callerId, target.Id, target.UserId, opened.Id);
            return Accepted(new HouseholdSwitchCreated
            {
                RequestId = HouseholdSwitch.RequestIdText(opened.Id),
                ExpiresAt = opened.ExpiresAt,
            });
        }

        /// <summary>
        /// Step 3: the TV confirms a request before acting on it, and the phone follows it. Only the
        /// account that asked, or the TV it's for (<see cref="HouseholdSwitch.CanRead"/>); anyone else
        /// gets the same 404 as an id that doesn't exist. Counted with the TV list's reads (SW10).
        /// A held play answers in H2's shape, to its profile, that profile's main account or the TV.
        /// </summary>
        [HttpGet("remote/switch/{requestId}")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
        public ActionResult<HouseholdSwitchView> GetSwitchRequest([FromRoute] string requestId)
        {
            var callerIdVal = GetCurrentUserId();
            if (callerIdVal == null) return Unauthorized();
            var callerId = callerIdVal.Value;

            var key = callerId.ToString("N");
            if (!RateLimiter.RemoteReads.TryBegin(key))
            {
                return TooManyAttempts(RateLimiter.RemoteReads, key, "Too many switch request reads.");
            }

            var store = HouseholdSwitchStore.Shared;
            var found = FindSwitch(requestId, store);
            if (found != null && found.Kind == HouseholdRequestKind.HeldPlay)
            {
                // a held play answers in H2's shape, to the profile, its main account and the TV.
                var config = ReadConfigSnapshot();
                if (!HouseholdSwitch.CanSeeHeldPlay(found, callerId, config?.Mappings, config?.RetiredProfileUserIds)
                    && !HouseholdSwitch.IsTvCaller(found, callerId, GetAuthorizationParameter("DeviceId"), acceptTarget: true))
                {
                    return SwitchNotFound(found, callerId);
                }

                return Ok(HouseholdSwitch.HeldPlayView(
                    found, store.Now, HouseholdSwitch.PinKindFor(found, callerId, config?.Mappings, config?.RetiredProfileUserIds)));
            }

            if (found == null || !HouseholdSwitch.CanRead(found, callerId, GetAuthorizationParameter("DeviceId")))
            {
                return SwitchNotFound(found, callerId);
            }

            return Ok(HouseholdSwitch.View(found, store.Now));
        }

        /// <summary>
        /// Step 4: the TV says where it is. Only from the TV (its device, on the profile it was on;
        /// <c>Switched</c> also on the profile it switched to), and only the changes SW7 allows.
        /// </summary>
        [HttpPost("remote/switch/{requestId}/state")]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        [ProducesResponseType(StatusCodes.Status409Conflict)]
        [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
        public ActionResult ReportSwitchState([FromRoute] string requestId, [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] RemoteSwitchStateRequest? request)
        {
            var callerIdVal = GetCurrentUserId();
            if (callerIdVal == null) return Unauthorized();
            var callerId = callerIdVal.Value;

            var key = callerId.ToString("N");
            if (!RateLimiter.RemoteCommands.TryBegin(key))
            {
                return TooManyAttempts(RateLimiter.RemoteCommands, key, "Too many remote commands.");
            }

            var reported = HouseholdSwitch.ParseReported(request?.State);
            var store = HouseholdSwitchStore.Shared;
            var found = FindSwitch(requestId, store);
            if (found == null || !HouseholdSwitch.IsTvCaller(
                    found, callerId, GetAuthorizationParameter("DeviceId"), acceptTarget: reported == HouseholdSwitchState.Switched))
            {
                return SwitchNotFound(found, callerId);
            }

            if (reported is not HouseholdSwitchState state) return BadRequest(HouseholdSwitch.UnknownStateMessage);

            var outcome = store.Report(found.Id, state);
            if (outcome == HouseholdSwitchOutcome.Done)
            {
                _logger.LogInformation("Homestead: switch request {Request} is {State}.", found.Id, state);
            }

            return SwitchAnswer(outcome, HouseholdSwitch.StateRefusedMessage);
        }

        /// <summary>
        /// Step 5: the household PIN (the main account's own, SW8) typed on the phone, while the TV
        /// waits for one. Counted exactly as <c>POST verify-pin</c> counts a guess at that PIN, and
        /// only once the request is waiting, so a PIN sent early or late is never checked. When it's
        /// right, step 6: the TV gets <c>starkfin:switch-approved:v1:&lt;RequestId&gt;</c>. A held
        /// play's id goes to <see cref="SubmitHeldPlayPinAsync"/> instead, before the
        /// main-account check: its profile may type it too.
        /// </summary>
        [HttpPost("remote/switch/{requestId}/pin")]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        [ProducesResponseType(StatusCodes.Status409Conflict)]
        [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
        [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
        public async Task<ActionResult> SubmitSwitchPin([FromRoute] string requestId, [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] RemoteSwitchPinRequest? request)
        {
            var callerIdVal = GetCurrentUserId();
            if (callerIdVal == null) return Unauthorized();
            var callerId = callerIdVal.Value;

            var key = callerId.ToString("N");
            if (!RateLimiter.RemoteCommands.TryBegin(key))
            {
                return TooManyAttempts(RateLimiter.RemoteCommands, key, "Too many remote commands.");
            }

            // The id first: a malformed, unknown or forgotten id is the same 404
            // for everyone, a profile's phone included, so a late PIN isn't told "main account only".
            var store = HouseholdSwitchStore.Shared;
            var found = FindSwitch(requestId, store);
            if (found == null) return SwitchNotFound(found, callerId);
            if (found.Kind == HouseholdRequestKind.HeldPlay)
            {
                return await SubmitHeldPlayPinAsync(found, callerId, request?.Pin).ConfigureAwait(false);
            }

            // A switch request is the main account's that asked: anyone else, a profile included, gets the
            // same 404. Worked out with the household rule directly: HouseholdMembers' refusal would also
            // set the refusal header.
            var snapshot = ReadConfigSnapshot();
            var members = snapshot == null ? null : HouseholdRemote.Members(snapshot.Mappings, snapshot.RetiredProfileUserIds, callerId);
            if (members == null || found.CreatedBy != callerId) return SwitchNotFound(found, callerId);

            var ready = store.CanTakePin(found.Id);
            if (ready != HouseholdSwitchOutcome.Done) return SwitchAnswer(ready, HouseholdSwitch.NotWaitingForPinMessage);

            var config = Plugin.Instance?.Configuration;
            if (config == null) return BadRequest("Plugin configuration missing.");

            // The main account's own row, as verify-pin finds it for the main account's id. No PIN,
            // nothing to check, and nothing is approved without one (SW8).
            var mainRow = config.Mappings.FirstOrDefault(m => m.ProfileUserId == callerId);
            if (mainRow == null || string.IsNullOrEmpty(mainRow.PinHash)) return Conflict(HouseholdSwitch.NoHouseholdPinMessage);

            // No PIN typed is no guess: it's refused before it uses any of the allowance.
            if (string.IsNullOrEmpty(request?.Pin)) return BadRequest("Invalid PIN.");

            // verify-pin's key and allowance, so a guess here and a guess there are one count.
            var ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "127.0.0.1";
            var pinKey = $"{ip}_{callerId}";
            var limited = BeginPinAttempt(pinKey, callerId);
            if (limited != null) return limited;

            if (!VerifyPinAndUpgrade(request?.Pin, mainRow, config))
            {
                LogWrongPin(callerId, "remote switch approval");
                return BadRequest("Invalid PIN.");
            }

            EndPinAttempt(pinKey, callerId);

            // Checked again: the TV may have switched or cancelled while the PIN was checked.
            var approved = store.Approve(found.Id);
            if (approved != HouseholdSwitchOutcome.Done) return SwitchAnswer(approved, HouseholdSwitch.NotWaitingForPinMessage);

            _logger.LogInformation("Homestead: {Caller} approved switch request {Request} with the household PIN.", callerId, found.Id);

            // The approval stands whatever happens to the message (SW5): the TV can still redeem it.
            // The TV's live session is found by its device and profile, not by the session id kept at
            // step 1: a TV that reconnected has a new session id and should still get the approval.
            var target = (_sessionManager.Sessions ?? Enumerable.Empty<SessionInfo>())
                .FirstOrDefault(s => string.Equals(s.DeviceId, found.DeviceId, StringComparison.Ordinal)
                    && s.UserId == found.TvUserId);
            if (target == null)
            {
                return NotFound(HouseholdRemote.NoSuchTvMessage);
            }

            var failed = await SendToTvAsync(
                () => _sessionManager.SendGeneralCommand(
                    NoControllingSession, target.Id, HouseholdSwitch.Relay(HouseholdSwitch.ApprovedMessage(found.Id), callerId), CancellationToken.None),
                target,
                isPlay: false).ConfigureAwait(false);
            return failed ?? NoContent();
        }

        /// <summary>
        /// Step 7: the TV uses the phone's approval, once, in time, from its own device on the profile
        /// it was on. Only after a 204 here does the TV skip its own PIN prompt.
        /// </summary>
        [HttpPost("remote/switch/{requestId}/redeem")]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        [ProducesResponseType(StatusCodes.Status409Conflict)]
        [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
        public ActionResult RedeemSwitchApproval([FromRoute] string requestId)
        {
            var callerIdVal = GetCurrentUserId();
            if (callerIdVal == null) return Unauthorized();
            var callerId = callerIdVal.Value;

            var key = callerId.ToString("N");
            if (!RateLimiter.RemoteCommands.TryBegin(key))
            {
                return TooManyAttempts(RateLimiter.RemoteCommands, key, "Too many remote commands.");
            }

            var store = HouseholdSwitchStore.Shared;
            var found = FindSwitch(requestId, store);
            if (found == null || !HouseholdSwitch.IsTvCaller(found, callerId, GetAuthorizationParameter("DeviceId"), acceptTarget: false))
            {
                return SwitchNotFound(found, callerId);
            }

            var outcome = store.Redeem(found.Id);
            if (outcome == HouseholdSwitchOutcome.Done)
            {
                _logger.LogInformation("Homestead: switch request {Request}'s approval was used by its TV.", found.Id);
            }

            return SwitchAnswer(outcome, HouseholdSwitch.RedeemRefusedMessage);
        }

        // ── Held plays: the PIN on the phone ──────────────
        // A phone's Play reached a TV on Who's Watching whose profile needs a PIN. The TV opens a
        // A held play: the phone finds it, follows it (above) and may type the PIN (H4,
        // SubmitSwitchPin); the TV redeems and reports through TV switch's routes. The rules are in
        // HouseholdSwitch, the requests in HouseholdSwitchStore beside the switch requests.

        /// <summary>
        /// the TV says its held play waits for a PIN of <c>PinKind</c>. The profile is the
        /// caller (the TV's token); the device is the one in its <c>Authorization</c> header, where
        /// the caller must have a live session. Replaces any request the TV had.
        /// </summary>
        [HttpPost("remote/held-play")]
        [ProducesResponseType(StatusCodes.Status201Created)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
        public ActionResult OpenHeldPlay([FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] RemoteHeldPlayRequest? request)
        {
            var callerIdVal = GetCurrentUserId();
            if (callerIdVal == null) return Unauthorized();
            var callerId = callerIdVal.Value;

            var key = callerId.ToString("N");
            if (!RateLimiter.RemoteCommands.TryBegin(key))
            {
                return TooManyAttempts(RateLimiter.RemoteCommands, key, "Too many remote commands.");
            }

            var config = ReadConfigSnapshot();
            if (config == null) return BadRequest("Plugin configuration missing.");

            var (error, kind) = HouseholdSwitch.CheckHeldPlay(request, config.Mappings, config.RetiredProfileUserIds, callerId);
            if (error != null) return BadRequest(error);

            // The device is the one the caller's token belongs to: Jellyfin takes a
            // header's DeviceId as given, so a header naming another device of the same profile is
            // refused like a device without a session. The TV's own live session there is where the
            // approval goes.
            var deviceId = TokenDeviceId();
            var headerDeviceId = GetAuthorizationParameter("DeviceId");
            if (!string.IsNullOrEmpty(headerDeviceId) && !string.Equals(headerDeviceId, deviceId, StringComparison.Ordinal))
            {
                _logger.LogWarning("Homestead: refused a held play from {User}: its header names another device than its token's.", callerId);
                deviceId = null;
            }

            var session = string.IsNullOrEmpty(deviceId)
                ? null
                : (_sessionManager.Sessions ?? Enumerable.Empty<SessionInfo>())
                    .Where(s => s.UserId == callerId && string.Equals(s.DeviceId, deviceId, StringComparison.Ordinal))
                    .OrderByDescending(s => s.LastActivityDate)
                    .FirstOrDefault();
            if (session == null) return NotFound(HouseholdRemote.NoSuchTvMessage);

            // A profile by its Homestead name; a main account (or anyone else) by its user name.
            var profileRow = config.Mappings.FirstOrDefault(m => m.ProfileUserId == callerId && IsProfileRow(m));
            var name = !string.IsNullOrWhiteSpace(profileRow?.ProfileName)
                ? profileRow!.ProfileName
                : _userManager.GetUserById(callerId)?.Username ?? string.Empty;

            var opened = HouseholdSwitchStore.Shared.OpenHeldPlay(session.Id, deviceId!, callerId, name, kind);
            _logger.LogInformation(
                "Homestead: {User} on session {Session} holds a play for a {Kind} PIN (held play {Request}).",
                callerId, session.Id, kind, opened.Id);
            return StatusCode(StatusCodes.Status201Created, new HouseholdSwitchCreated
            {
                RequestId = HouseholdSwitch.RequestIdText(opened.Id),
                ExpiresAt = opened.ExpiresAt,
            });
        }

        /// <summary>
        /// the phone asks, after a Play, whether that TV holds it for a PIN. Only the held
        /// play's profile or its household main account, only a held play still waiting, for
        /// the session's device and the session's current user; everything else is the same
        /// 404. Counted with the remote reads.
        /// </summary>
        [HttpGet("remote/sessions/{sessionId}/held-play")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
        public ActionResult<HouseholdHeldPlayView> GetHeldPlay([FromRoute] string sessionId)
        {
            var callerIdVal = GetCurrentUserId();
            if (callerIdVal == null) return Unauthorized();
            var callerId = callerIdVal.Value;

            var key = callerId.ToString("N");
            if (!RateLimiter.RemoteReads.TryBegin(key))
            {
                return TooManyAttempts(RateLimiter.RemoteReads, key, "Too many held play reads.");
            }

            var session = string.IsNullOrEmpty(sessionId)
                ? null
                : (_sessionManager.Sessions ?? Enumerable.Empty<SessionInfo>())
                    .FirstOrDefault(s => string.Equals(s.Id, sessionId, StringComparison.Ordinal));
            var store = HouseholdSwitchStore.Shared;
            var found = session == null ? null : store.FindByDevice(session.DeviceId);
            if (session == null || found == null || found.TvUserId != session.UserId || !HouseholdSwitch.IsWaitingHeldPlay(found, store.Now))
            {
                return NotFound(HouseholdSwitch.NoHeldPlayMessage);
            }

            var config = ReadConfigSnapshot();
            if (!HouseholdSwitch.CanSeeHeldPlay(found, callerId, config?.Mappings, config?.RetiredProfileUserIds))
            {
                _logger.LogWarning(
                    "Homestead: refused {Caller} on held play {Request}: not its profile or that profile's main account.",
                    callerId, found.Id);
                return NotFound(HouseholdSwitch.NoHeldPlayMessage);
            }

            return Ok(HouseholdSwitch.HeldPlayView(
                found, store.Now, HouseholdSwitch.PinKindFor(found, callerId, config?.Mappings, config?.RetiredProfileUserIds)));
        }

        /// <summary>
        /// H4 for a held play: its profile or that profile's main account types the PIN the
        /// TV waits for. <c>TVOnly</c> never; <c>Household</c> is the main account's PIN and
        /// <c>Profile</c> the profile's own, each counted exactly as <c>POST verify-pin</c> counts
        /// a guess at that PIN, and only while the held play waits. Right: <c>Approved</c>, and the
        /// TV gets TV switch's approval text.
        /// </summary>
        private async Task<ActionResult> SubmitHeldPlayPinAsync(HouseholdSwitchRequest found, Guid callerId, string? pin)
        {
            var snapshot = ReadConfigSnapshot();
            if (!HouseholdSwitch.CanSeeHeldPlay(found, callerId, snapshot?.Mappings, snapshot?.RetiredProfileUserIds))
            {
                return SwitchNotFound(found, callerId);
            }

            // A household PIN is the main account's to type: to anyone else the held
            // play reads TVOnly, and is answered as one.
            var shown = HouseholdSwitch.PinKindFor(found, callerId, snapshot?.Mappings, snapshot?.RetiredProfileUserIds);
            if (shown is not HeldPlayPinKind kind || kind == HeldPlayPinKind.TVOnly) return Conflict(HouseholdSwitch.TvOnlyPinMessage);

            var store = HouseholdSwitchStore.Shared;
            var ready = store.CanTakePin(found.Id);
            if (ready != HouseholdSwitchOutcome.Done) return SwitchAnswer(ready, HouseholdSwitch.NotWaitingForPinMessage);

            var config = Plugin.Instance?.Configuration;
            if (config == null) return BadRequest("Plugin configuration missing.");

            // Whose PIN, and whose counts: the main account's for Household (the profile's main, or
            // the held play's own account when that is the main), the profile's for Profile.
            Guid pinOwner;
            Configuration.ProfileMapping? pinRow;
            if (kind == HeldPlayPinKind.Household)
            {
                pinOwner = HouseholdSwitch.HouseholdPinOwner(found, snapshot?.Mappings, snapshot?.RetiredProfileUserIds);
                pinRow = config.Mappings.FirstOrDefault(m => m.ProfileUserId == pinOwner && !IsProfileRow(m));
                if (pinRow == null || string.IsNullOrEmpty(pinRow.PinHash)) return Conflict(HouseholdSwitch.NoHouseholdPinMessage);
            }
            else
            {
                pinOwner = found.TvUserId;
                pinRow = config.Mappings.FirstOrDefault(m => m.ProfileUserId == pinOwner && HouseholdRemote.HasOwnPin(m));
                if (pinRow == null) return Conflict(HouseholdSwitch.NoProfilePinMessage);
            }

            // No PIN typed is no guess.
            if (string.IsNullOrEmpty(pin)) return BadRequest("Invalid PIN.");

            // verify-pin's key and allowance for that PIN, so a guess here and a guess there are one count.
            var ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "127.0.0.1";
            var pinKey = $"{ip}_{pinOwner}";
            var limited = BeginPinAttempt(pinKey, pinOwner);
            if (limited != null) return limited;

            if (!VerifyPinAndUpgrade(pin, pinRow, config))
            {
                LogWrongPin(pinOwner, "held play approval");
                return BadRequest("Invalid PIN.");
            }

            EndPinAttempt(pinKey, pinOwner);

            // Checked again: the TV may have played or cancelled while the PIN was checked.
            var approved = store.Approve(found.Id);
            if (approved != HouseholdSwitchOutcome.Done) return SwitchAnswer(approved, HouseholdSwitch.NotWaitingForPinMessage);

            _logger.LogInformation("Homestead: {Caller} approved held play {Request} with the {Kind} PIN.", callerId, found.Id, kind);

            // As for the TV switch: the approval stands; it goes to the TV's live session by device and profile.
            var target = (_sessionManager.Sessions ?? Enumerable.Empty<SessionInfo>())
                .FirstOrDefault(s => string.Equals(s.DeviceId, found.DeviceId, StringComparison.Ordinal)
                    && s.UserId == found.TvUserId);
            if (target == null) return NotFound(HouseholdRemote.NoSuchTvMessage);

            var failed = await SendToTvAsync(
                () => _sessionManager.SendGeneralCommand(
                    NoControllingSession, target.Id, HouseholdSwitch.Relay(HouseholdSwitch.ApprovedMessage(found.Id), callerId), CancellationToken.None),
                target,
                isPlay: false).ConfigureAwait(false);
            return failed ?? NoContent();
        }

        private static HouseholdSwitchRequest? FindSwitch(string? requestId, HouseholdSwitchStore store)
            => HouseholdSwitch.TryParseRequestId(requestId, out var id) ? store.Find(id) : null;

        /// <summary>
        /// The one 404 for a request that doesn't exist and one that isn't the caller's, so the
        /// routes can't confirm another TV's request ids. A call on a real request by someone it
        /// isn't for is logged (SW11).
        /// </summary>
        private ActionResult SwitchNotFound(HouseholdSwitchRequest? found, Guid callerId)
        {
            if (found != null)
            {
                _logger.LogWarning(
                    "Homestead: refused {Caller} on switch request {Request}: not its TV or an account it is for.",
                    callerId, found.Id);
            }

            return NotFound(HouseholdSwitch.NotFoundMessage);
        }

        private ActionResult SwitchAnswer(HouseholdSwitchOutcome outcome, string wrongState) => outcome switch
        {
            HouseholdSwitchOutcome.Done => NoContent(),
            HouseholdSwitchOutcome.NotFound => NotFound(HouseholdSwitch.NotFoundMessage),
            HouseholdSwitchOutcome.Expired => Conflict(HouseholdSwitch.ExpiredMessage),
            _ => Conflict(wrongState),
        };

        /// <summary>
        /// Jellyfin's send, with its failures answered in Homestead's words: null when it was sent,
        /// otherwise what to return. Nothing Jellyfin says reaches the caller or the log; its
        /// "not allowed to play media" names the TV's user, so the log gets ids and the exception's
        /// type only.
        /// <list type="bullet">
        /// <item><description><c>ResourceNotFoundException</c>: the session ended between
        /// <see cref="BeginRelay"/> and Jellyfin's own lookup (H7's last window). The same 404 as a
        /// session that never existed.</description></item>
        /// <item><description>A Play Jellyfin refuses because the TV's user may not play media at
        /// all (<see cref="IsPlayAccessRefusal"/>): <c>profile-limits</c>, as for an item the
        /// profile can't see.</description></item>
        /// <item><description>Anything else, which in practice is the TV's socket failing: 503 with
        /// <see cref="TvUnreachableMessage"/>.</description></item>
        /// </list>
        /// The non-async sends (playstate, general) throw before returning a task, so the call
        /// itself is inside the <c>try</c>.
        /// </summary>
        private async Task<ActionResult?> SendToTvAsync(Func<Task> send, SessionInfo target, bool isPlay)
        {
            try
            {
                await send().ConfigureAwait(false);
                return null;
            }
            catch (ResourceNotFoundException)
            {
                return NotFound(HouseholdRemote.NoSuchTvMessage);
            }
            catch (ArgumentException ex) when (isPlay && IsPlayAccessRefusal(ex))
            {
                _logger.LogInformation(
                    "Homestead: Jellyfin refused a relayed Play on session {Session}: {User} may not play media.",
                    target.Id, target.UserId);
                return Refuse(HouseholdRemote.ProfileLimitsMessage, HouseholdRemote.ProfileLimitsCode);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    "Homestead: a relayed command to session {Session} of {User} failed ({Error}).",
                    target.Id, target.UserId, ex.GetType().FullName);
                return StatusCode(StatusCodes.Status503ServiceUnavailable, TvUnreachableMessage);
            }
        }

        /// <summary>The 503 body when Jellyfin couldn't deliver a relayed command.</summary>
        internal const string TvUnreachableMessage = "The TV didn't get that. Try again.";

        /// <summary>
        /// Exactly what Jellyfin 12.4's <c>SessionManager.SendPlayCommand</c> throws when the TV's
        /// user may not play an item (<c>GetPlayAccess</c>): a plain <c>ArgumentException</c>, no
        /// parameter name, "{user} is not allowed to play media." Not a subclass, and not any other
        /// argument error, which would be a Homestead or Jellyfin bug and not the profile's limits.
        /// </summary>
        internal static bool IsPlayAccessRefusal(ArgumentException ex)
            => ex.GetType() == typeof(ArgumentException)
                && ex.ParamName == null
                && ex.Message.EndsWith(" is not allowed to play media.", StringComparison.Ordinal);

        /// <summary>The caller's household, or null and the 403 to return (a profile, or a retired account).</summary>
        private HashSet<Guid>? HouseholdMembers(Guid callerId, out ActionResult? refusal)
        {
            var config = ReadConfigSnapshot();
            if (config == null)
            {
                refusal = BadRequest("Plugin configuration missing.");
                return null;
            }

            var members = HouseholdRemote.Members(config.Mappings, config.RetiredProfileUserIds, callerId);
            if (members == null)
            {
                // Debug only: a profile's phone asks every ten minutes, and that isn't suspicious.
                _logger.LogDebug("Homestead: the household remote refused {Caller}: not a household's main account.", callerId);
                refusal = Refuse(HouseholdRemote.MainOnlyMessage, MainAccountRequiredCode);
                return null;
            }

            refusal = null;
            return members;
        }

        private sealed class Relay
        {
            public ActionResult? Refusal { get; init; }

            public SessionInfo? Target { get; init; }

            public User? TargetUser { get; init; }
        }

        /// <summary>
        /// Everything a relay checks before its body: the limit, the household, and the target
        /// session as it is right now.
        /// </summary>
        private Relay BeginRelay(Guid callerId, string? sessionId)
        {
            var key = callerId.ToString("N");
            if (!RateLimiter.RemoteCommands.TryBegin(key))
            {
                return new Relay { Refusal = TooManyAttempts(RateLimiter.RemoteCommands, key, "Too many remote commands.") };
            }

            var members = HouseholdMembers(callerId, out var refusal);
            if (members == null) return new Relay { Refusal = refusal };

            // The session as it is now, from the live list: not as the caller's TV list showed it.
            var target = string.IsNullOrEmpty(sessionId)
                ? null
                : (_sessionManager.Sessions ?? Enumerable.Empty<SessionInfo>())
                    .FirstOrDefault(s => string.Equals(s.Id, sessionId, StringComparison.Ordinal));

            if (target == null || !HouseholdRemote.IsControllable(target.UserId, target.SupportsRemoteControl, members))
            {
                if (target != null && target.UserId != Guid.Empty && !members.Contains(target.UserId))
                {
                    _logger.LogWarning(
                        "Homestead: refused a remote command from {Caller} to session {Session} of {User}: not a TV of the caller's household.",
                        callerId, target.Id, target.UserId);
                }

                // The same answer whether the session doesn't exist or isn't the caller's to control.
                return new Relay { Refusal = NotFound(HouseholdRemote.NoSuchTvMessage) };
            }

            var targetUser = _userManager.GetUserById(target.UserId);
            if (targetUser == null) return new Relay { Refusal = NotFound(HouseholdRemote.NoSuchTvMessage) };

            return new Relay { Target = target, TargetUser = targetUser };
        }
    }
}
