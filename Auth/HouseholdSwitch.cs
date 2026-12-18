using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.Homestead.Configuration;
using Jellyfin.Plugin.Homestead.Controllers;
using Jellyfin.Plugin.Homestead.Models;
using MediaBrowser.Model.Session;

namespace Jellyfin.Plugin.Homestead.Auth
{
    /// <summary>
    /// Where a switch request stands. "Expired" isn't one of these:
    /// it's worked out from the time (<see cref="HouseholdSwitch.StateName"/>), so nothing has to
    /// run when a request runs out.
    /// </summary>
    internal enum HouseholdSwitchState
    {
        Sent,
        WaitingForPin,
        Approved,
        Switched,
        Declined,
    }

    /// <summary>
    /// What a request in <see cref="HouseholdSwitchStore"/> is for (1.0.5): TV switch
    /// to the main account, or held play, where a TV on Who's Watching waits for its own
    /// profile's PIN before it plays what a phone sent it.
    /// </summary>
    internal enum HouseholdRequestKind
    {
        Switch,
        HeldPlay,
    }

    /// <summary>
    /// The PIN a held play waits for: the household PIN (the main account's), a
    /// household profile's own PIN, or one only the TV can check (a device PIN, a profile lock).
    /// </summary>
    internal enum HeldPlayPinKind
    {
        Household,
        Profile,
        TVOnly,
    }

    /// <summary>What a change to a switch request came to.</summary>
    internal enum HouseholdSwitchOutcome
    {
        Done,
        NotFound,
        Expired,
        WrongState,
    }

    /// <summary>
    /// One switch request, as an immutable snapshot: <see cref="HouseholdSwitchStore"/> replaces
    /// it whole on every change, so a route holding one never sees it change underneath it.
    /// </summary>
    /// <param name="Id">The request id, in the <c>SendString</c> texts.</param>
    /// <param name="SessionId">The TV's Jellyfin session when it was asked: where step 6 goes.</param>
    /// <param name="DeviceId">The TV's device id: the only device steps 3, 4 and 7 are taken from.</param>
    /// <param name="TvUserId">The profile the TV was on when it was asked.</param>
    /// <param name="TargetProfileId">The profile it's asked to switch to: the main account.</param>
    /// <param name="TargetProfileName">That profile's name, for the TV's prompt.</param>
    /// <param name="CreatedBy">The main account that asked.</param>
    /// <param name="ExpiresAt">60 seconds after it was asked (UTC).</param>
    /// <param name="State">Where it stands.</param>
    /// <param name="Redeemed">The phone's approval has been used.</param>
    /// <param name="Kind">A switch or a held play. For a held play the TV's profile, the
    /// target and the creator are all the held play's profile, and the name is that profile's.</param>
    /// <param name="PinKind">A held play's PIN kind; null for a switch.</param>
    internal sealed record HouseholdSwitchRequest(
        Guid Id,
        string SessionId,
        string DeviceId,
        Guid TvUserId,
        Guid TargetProfileId,
        string TargetProfileName,
        Guid CreatedBy,
        DateTime ExpiresAt,
        HouseholdSwitchState State,
        bool Redeemed,
        HouseholdRequestKind Kind = HouseholdRequestKind.Switch,
        HeldPlayPinKind? PinKind = null);

    /// <summary>
    /// The rules for switching a household TV to the main account's profile,
    /// as pure functions so <c>tests/cs/householdswitch</c> drives them directly
    /// and <c>HouseholdRemoteController</c> can't disagree with them.
    /// <para>
    /// The TV acts only on what Homestead confirms. The <c>SendString</c> texts carry nothing but a
    /// request id, and anyone who can send commands to the TV (Jellyfin lets the same user's other
    /// devices) can send the same text; a made-up id finds nothing, and a made-up approval can't be
    /// redeemed, because the TV reads (step 3) and redeems (step 7) through Homestead, from its own
    /// device and profile.
    /// </para>
    /// </summary>
    internal static class HouseholdSwitch
    {
        internal const string SwitchMessagePrefix = "starkfin:switch-profile:v1:";
        internal const string ApprovedMessagePrefix = "starkfin:switch-approved:v1:";

        /// <summary>
        /// The Jellyfin general command the two texts travel as: <c>SendString</c>, which neither TV
        /// app acted on before 1.0.4, so an older app ignores it (the phone's 15 s timeout covers
        /// that). Checked on staging first (plan Task 1, ruling SW9).
        /// </summary>
        internal const GeneralCommandType RelayCommandType = GeneralCommandType.SendString;

        /// <summary><c>SendString</c>'s own argument name.</summary>
        internal const string RelayArgument = "String";

        internal const string NoBodyMessage = "A switch needs a body.";
        internal const string NotAProfileIdMessage = "That isn't a profile id.";
        internal const string OwnProfileOnlyMessage = "A TV can only be switched to your own profile.";
        internal const string AlreadyOnProfileMessage = "That TV is already on your profile.";
        internal const string NotFoundMessage = "That switch request isn't available.";
        internal const string ExpiredMessage = "That switch request has run out. Ask again.";
        internal const string UnknownStateMessage = "That state can't be reported.";
        internal const string StateRefusedMessage = "That switch request can't change to that now.";
        internal const string NotWaitingForPinMessage = "The TV isn't asking for a PIN.";
        internal const string NoHouseholdPinMessage = "There's no household PIN to check. Enter it on the TV.";
        internal const string RedeemRefusedMessage = "That approval can't be used.";

        // Held plays (1.0.5).
        internal const string NoHeldPlayBodyMessage = "A held play needs a body.";
        internal const string UnknownPinKindMessage = "That isn't a PIN kind.";
        internal const string NoOwnPinMessage = "That profile has no PIN of its own.";
        internal const string NotInHouseholdMessage = "That account isn't in a household.";
        internal const string NoHeldPlayMessage = "There's no held play on that TV.";
        internal const string TvOnlyPinMessage = "That PIN is typed on the TV.";
        internal const string NoProfilePinMessage = "There's no profile PIN to check. Enter it on the TV.";

        private static readonly HeldPlayPinKind[] PinKinds = { HeldPlayPinKind.Household, HeldPlayPinKind.Profile, HeldPlayPinKind.TVOnly };

        /// <summary>What a TV may report (step 4). <c>Sent</c> and <c>Approved</c> are Homestead's to set.</summary>
        private static readonly HouseholdSwitchState[] Reportable =
        {
            HouseholdSwitchState.WaitingForPin,
            HouseholdSwitchState.Switched,
            HouseholdSwitchState.Declined,
        };

        /// <summary>32 lower-case hex digits, as Jellyfin writes ids.</summary>
        internal static string RequestIdText(Guid id) => id.ToString("N");

        internal static string SwitchMessage(Guid id) => SwitchMessagePrefix + RequestIdText(id);

        internal static string ApprovedMessage(Guid id) => ApprovedMessagePrefix + RequestIdText(id);

        /// <summary>Steps 2 and 6: the text as <see cref="RelayCommandType"/>, with the main account in control.</summary>
        internal static GeneralCommand Relay(string text, Guid controllingUserId)
            => new(new Dictionary<string, string> { [RelayArgument] = text })
            {
                Name = RelayCommandType,
                ControllingUserId = controllingUserId,
            };

        /// <summary>A request id from a route: any form <c>Guid.TryParse</c> takes, never the empty id.</summary>
        internal static bool TryParseRequestId(string? value, out Guid id)
            => Guid.TryParse(value, out id) && id != Guid.Empty;

        /// <summary>Step 1's body: null when it may be asked. The target is always the caller itself in this version.</summary>
        internal static string? CheckRequest(RemoteSwitchRequest? request, Guid callerId)
        {
            if (request == null) return NoBodyMessage;
            if (!Guid.TryParse(request.ProfileId, out var profileId) || profileId == Guid.Empty) return NotAProfileIdMessage;
            return profileId == callerId ? null : OwnProfileOnlyMessage;
        }

        /// <summary>
        /// A state a TV reports, matched by name only, ignoring case and spaces around it. Never by
        /// number (<c>Enum.TryParse</c> would take "3" as <c>Switched</c>), and never <c>Sent</c> or
        /// <c>Approved</c>.
        /// </summary>
        internal static HouseholdSwitchState? ParseReported(string? value)
        {
            var wanted = value?.Trim();
            foreach (var state in Reportable)
            {
                if (string.Equals(state.ToString(), wanted, StringComparison.OrdinalIgnoreCase)) return state;
            }

            return null;
        }

        /// <summary>
        /// The caller is the TV the request is for (SW1): its device id is the request's, compared
        /// exactly, and it's signed in as the profile it was on when asked, or, where
        /// <paramref name="acceptTarget"/> (reporting <c>Switched</c>, reading), as the profile it was
        /// asked to switch to.
        /// </summary>
        internal static bool IsTvCaller(HouseholdSwitchRequest request, Guid callerId, string? callerDeviceId, bool acceptTarget)
            => !string.IsNullOrEmpty(callerDeviceId)
                && string.Equals(callerDeviceId, request.DeviceId, StringComparison.Ordinal)
                && (callerId == request.TvUserId || (acceptTarget && callerId == request.TargetProfileId));

        /// <summary>Step 3: the account that asked (from any of its devices), or the TV.</summary>
        internal static bool CanRead(HouseholdSwitchRequest request, Guid callerId, string? callerDeviceId)
            => callerId == request.CreatedBy || IsTvCaller(request, callerId, callerDeviceId, acceptTarget: true);

        internal static bool IsFinal(HouseholdSwitchState state)
            => state is HouseholdSwitchState.Switched or HouseholdSwitchState.Declined;

        internal static bool IsExpired(HouseholdSwitchRequest request, DateTime now) => now >= request.ExpiresAt;

        /// <summary>The state step 3 shows: a finished request as it finished, anything else <c>Expired</c> once it has run out.</summary>
        internal static string StateName(HouseholdSwitchRequest request, DateTime now)
            => !IsFinal(request.State) && IsExpired(request, now) ? "Expired" : request.State.ToString();

        internal static HouseholdSwitchView View(HouseholdSwitchRequest request, DateTime now) => new()
        {
            State = StateName(request, now),
            TargetProfileId = request.TargetProfileId.ToString("N"),
            TargetProfileName = request.TargetProfileName,
            DeviceId = request.DeviceId,
            ExpiresAt = request.ExpiresAt,
        };

        /// <summary>
        /// Step 4 (SW7). A finished request stays finished (the same state again is a harmless
        /// repeat); otherwise nothing changes once it has run out, except <c>Switched</c> from <c>WaitingForPin</c> or <c>Approved</c> (SW6). <c>WaitingForPin</c> only from
        /// <c>Sent</c> (or again); <c>Switched</c> and <c>Declined</c> from any open state.
        /// </summary>
        internal static (HouseholdSwitchOutcome Outcome, HouseholdSwitchRequest Next) AfterReport(
            HouseholdSwitchRequest request, HouseholdSwitchState reported, DateTime now)
        {
            if (IsFinal(request.State))
            {
                return (request.State == reported ? HouseholdSwitchOutcome.Done : HouseholdSwitchOutcome.WrongState, request);
            }

            if (IsExpired(request, now))
            {
                // A TV that was waiting for a PIN, or had redeemed, may finish its switch just after
                // the 60 s (SW6): that one report is still taken. Anything else has run out.
                return reported == HouseholdSwitchState.Switched
                    && request.State is HouseholdSwitchState.WaitingForPin or HouseholdSwitchState.Approved
                    ? (HouseholdSwitchOutcome.Done, request with { State = HouseholdSwitchState.Switched })
                    : (HouseholdSwitchOutcome.Expired, request);
            }

            return reported switch
            {
                HouseholdSwitchState.WaitingForPin when request.State is HouseholdSwitchState.Sent or HouseholdSwitchState.WaitingForPin
                    => (HouseholdSwitchOutcome.Done, request with { State = HouseholdSwitchState.WaitingForPin }),
                HouseholdSwitchState.Switched or HouseholdSwitchState.Declined
                    => (HouseholdSwitchOutcome.Done, request with { State = reported }),
                _ => (HouseholdSwitchOutcome.WrongState, request),
            };
        }

        /// <summary>Step 5, before the PIN is checked: only while the TV waits for one, and in time. Changes nothing.</summary>
        internal static (HouseholdSwitchOutcome Outcome, HouseholdSwitchRequest Next) PinCheck(HouseholdSwitchRequest request, DateTime now)
        {
            if (IsFinal(request.State)) return (HouseholdSwitchOutcome.WrongState, request);
            if (IsExpired(request, now)) return (HouseholdSwitchOutcome.Expired, request);
            return request.State == HouseholdSwitchState.WaitingForPin
                ? (HouseholdSwitchOutcome.Done, request)
                : (HouseholdSwitchOutcome.WrongState, request);
        }

        /// <summary>Step 5, the PIN right: <c>WaitingForPin</c> → <c>Approved</c>, checked again (the TV may have moved on meanwhile).</summary>
        internal static (HouseholdSwitchOutcome Outcome, HouseholdSwitchRequest Next) AfterApproval(HouseholdSwitchRequest request, DateTime now)
        {
            var (outcome, _) = PinCheck(request, now);
            return outcome == HouseholdSwitchOutcome.Done
                ? (HouseholdSwitchOutcome.Done, request with { State = HouseholdSwitchState.Approved })
                : (outcome, request);
        }

        /// <summary>Step 7: only <c>Approved</c>, only once, only in time.</summary>
        internal static (HouseholdSwitchOutcome Outcome, HouseholdSwitchRequest Next) AfterRedeem(HouseholdSwitchRequest request, DateTime now)
        {
            if (IsFinal(request.State)) return (HouseholdSwitchOutcome.WrongState, request);
            if (IsExpired(request, now)) return (HouseholdSwitchOutcome.Expired, request);
            return request.State == HouseholdSwitchState.Approved && !request.Redeemed
                ? (HouseholdSwitchOutcome.Done, request with { Redeemed = true })
                : (HouseholdSwitchOutcome.WrongState, request);
        }

        // ── Held plays (1.0.5) ─────────────────────────────────────────────

        /// <summary>H1's <c>PinKind</c>, by name only, ignoring case and spaces around it: never by number.</summary>
        internal static HeldPlayPinKind? ParsePinKind(string? value)
        {
            var wanted = value?.Trim();
            foreach (var kind in PinKinds)
            {
                if (string.Equals(kind.ToString(), wanted, StringComparison.OrdinalIgnoreCase)) return kind;
            }

            return null;
        }

        /// <summary>
        /// The household main account of <paramref name="userId"/> when it's a household profile:
        /// every one of its rows is a profile row naming the same main account, it isn't retired,
        /// and neither is that main account. Null for a main account, an account with no row, a
        /// profile two mains claim, or a retired one. Worked out from the configuration as it is.
        /// </summary>
        internal static Guid? MainOf(IEnumerable<ProfileMapping>? mappings, IEnumerable<Guid>? retired, Guid userId)
        {
            if (userId == Guid.Empty) return null;
            var rows = (mappings ?? Enumerable.Empty<ProfileMapping>()).Where(m => m != null && m.ProfileUserId == userId).ToList();
            if (rows.Count == 0 || !rows.All(ProfilesBaseController.IsProfileRow)) return null;
            var mains = rows.Select(m => m.MasterUserId).Distinct().ToList();
            if (mains.Count != 1) return null;
            var retiredIds = new HashSet<Guid>(retired ?? Enumerable.Empty<Guid>());
            return retiredIds.Contains(userId) || retiredIds.Contains(mains[0]) ? null : mains[0];
        }

        /// <summary>
        /// H1's <c>Household</c> rule: a household profile (<see cref="MainOf"/>), or a main
        /// account that isn't retired and has its own row or a profile.
        /// </summary>
        internal static bool IsHouseholdMember(IEnumerable<ProfileMapping>? mappings, IEnumerable<Guid>? retired, Guid userId)
        {
            if (userId == Guid.Empty) return false;
            var rows = (mappings ?? Enumerable.Empty<ProfileMapping>()).Where(m => m != null).ToList();
            if (MainOf(rows, retired, userId) != null) return true;
            if (ProfilesBaseController.IsSubProfileCaller(rows, userId)) return false;
            var retiredIds = new HashSet<Guid>(retired ?? Enumerable.Empty<Guid>());
            if (retiredIds.Contains(userId)) return false;
            return rows.Any(m => m.ProfileUserId == userId && m.MasterUserId == userId)
                || rows.Any(m => m.MasterUserId == userId && ProfilesBaseController.IsProfileRow(m) && !retiredIds.Contains(m.ProfileUserId));
        }

        /// <summary>H1's <c>Profile</c> rule: a household profile with a PIN of its own on any of its rows.</summary>
        internal static bool HasOwnProfilePin(IEnumerable<ProfileMapping>? mappings, IEnumerable<Guid>? retired, Guid userId)
        {
            var rows = (mappings ?? Enumerable.Empty<ProfileMapping>()).Where(m => m != null).ToList();
            return MainOf(rows, retired, userId) != null
                && rows.Any(m => m.ProfileUserId == userId && HouseholdRemote.HasOwnPin(m));
        }

        /// <summary>
        /// H1's body for the caller <paramref name="userId"/>: the kind, or the 400's text.
        /// </summary>
        internal static (string? Error, HeldPlayPinKind Kind) CheckHeldPlay(
            RemoteHeldPlayRequest? request, IEnumerable<ProfileMapping>? mappings, IEnumerable<Guid>? retired, Guid userId)
        {
            if (request == null) return (NoHeldPlayBodyMessage, default);
            if (ParsePinKind(request.PinKind) is not HeldPlayPinKind kind) return (UnknownPinKindMessage, default);
            return kind switch
            {
                HeldPlayPinKind.Profile when !HasOwnProfilePin(mappings, retired, userId) => (NoOwnPinMessage, kind),
                HeldPlayPinKind.Household when !IsHouseholdMember(mappings, retired, userId) => (NotInHouseholdMessage, kind),
                _ => (null, kind),
            };
        }

        /// <summary>
        /// Who reads a held play and types its PIN: the held play's profile
        /// itself, from any device, or that profile's household main account as the configuration
        /// is now. A profile with its own PIN is included: its PIN is what the phone types.
        /// </summary>
        internal static bool CanSeeHeldPlay(HouseholdSwitchRequest request, Guid callerId, IEnumerable<ProfileMapping>? mappings, IEnumerable<Guid>? retired)
            => request.Kind == HouseholdRequestKind.HeldPlay && callerId != Guid.Empty
                && (callerId == request.TvUserId || MainOf(mappings, retired, request.TvUserId) == callerId);

        /// <summary>H2 shows only a held play still waiting: <c>WaitingForPin</c> or <c>Approved</c>, in time.</summary>
        internal static bool IsWaitingHeldPlay(HouseholdSwitchRequest request, DateTime now)
            => request.Kind == HouseholdRequestKind.HeldPlay && !IsExpired(request, now)
                && request.State is HouseholdSwitchState.WaitingForPin or HouseholdSwitchState.Approved;

        /// <summary>
        /// The account whose PIN a <c>Household</c> held play waits for: the profile's household main
        /// account, or the held play's own account when that is the main.
        /// </summary>
        internal static Guid HouseholdPinOwner(HouseholdSwitchRequest request, IEnumerable<ProfileMapping>? mappings, IEnumerable<Guid>? retired)
            => MainOf(mappings, retired, request.TvUserId) ?? request.TvUserId;

        /// <summary>
        /// The PIN kind <paramref name="callerId"/> is shown and may answer: a
        /// household PIN is the main account's to type, so to anyone else (the profile's own phone) a
        /// <c>Household</c> held play is <c>TVOnly</c>, and the phone says to type it on the TV. As
        /// verify-pin's main-account rule: a profile's token never spends guesses at the main account's PIN.
        /// </summary>
        internal static HeldPlayPinKind? PinKindFor(HouseholdSwitchRequest request, Guid callerId, IEnumerable<ProfileMapping>? mappings, IEnumerable<Guid>? retired)
            => request.PinKind == HeldPlayPinKind.Household && callerId != HouseholdPinOwner(request, mappings, retired)
                ? HeldPlayPinKind.TVOnly
                : request.PinKind;

        /// <summary>H2's answer, and H3's for a held play, with the PIN kind as the caller is shown it (<see cref="PinKindFor"/>).</summary>
        internal static HouseholdHeldPlayView HeldPlayView(HouseholdSwitchRequest request, DateTime now, HeldPlayPinKind? shownKind) => new()
        {
            RequestId = RequestIdText(request.Id),
            State = StateName(request, now),
            ProfileId = request.TvUserId.ToString("N"),
            ProfileName = request.TargetProfileName,
            PinKind = (shownKind ?? request.PinKind)?.ToString() ?? string.Empty,
            ExpiresAt = request.ExpiresAt,
        };
    }
}
