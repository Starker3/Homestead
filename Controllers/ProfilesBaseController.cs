using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Jellyfin.Plugin.Homestead.Configuration;
using Jellyfin.Plugin.Homestead.Models;
using MediaBrowser.Controller.Devices;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Common.Net;
using MediaBrowser.Model.Users;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

using Jellyfin.Plugin.Homestead.Auth;
using AccessSchedule = Jellyfin.Database.Implementations.Entities.AccessSchedule;

namespace Jellyfin.Plugin.Homestead.Controllers
{
    /// <summary>
    /// Shared base controller that provides all helper methods, static caches,
    /// and dependency injection common to every Profiles sub-controller.
    ///
    /// Controllers are transient in ASP.NET Core, but static fields live for the
    /// entire app lifetime, making them suitable for one-time caches (JS content,
    /// audit-log file path) that we don't want to resolve on every request.
    /// </summary>
    [ApiController]
    // Jellyfin's default authorization policy on every Homestead
    // route. A plain [Authorize] is that policy (Jellyfin sets it as the default): a signed-in
    // account or an API key, not turned off, allowed in from where it is. Each route still
    // checks who the caller is (GetCurrentUserId) and returns 401 without one.
    //
    // Only the routes a browser or TV must reach without a sign-in carry [AllowAnonymous]:
    // profiles.js and i18n (loaded before sign-in), image and avatars/{id} (an <img> sends
    // no Authorization header; image needs its picture key), and panic and panic-state (the emergency disable must work when the
    // interface is broken). The plugin catalogue and the docs site are served by GitHub
    // Pages, not by the plugin.
    [Microsoft.AspNetCore.Authorization.Authorize]
    public abstract class ProfilesBaseController : ControllerBase
    {
        // ── One-time static caches ──────────────────────────────────────────────────
        internal static string? CachedProfilesJs;
        internal static readonly object JsCacheLock = new();

        internal static string? AuditLogPath;
        internal static readonly object AuditLogLock = new();

        /// <summary>
        /// The one lock guarding every read-modify-write of the plugin configuration.
        /// <para>
        /// Twenty-six sites used to do <c>var config = Plugin.Instance?.Configuration;</c>
        /// and then locked that instance. That is not mutual exclusion. When an administrator
        /// saves the settings page Jellyfin calls <c>BasePlugin&lt;T&gt;.UpdateConfiguration</c>,
        /// which assigns a <em>new</em> configuration instance — so every monitor already held
        /// on the old object is guarding something nothing else will ever lock, while every
        /// request arriving afterwards locks the new one. Two writers get inside at once, and
        /// whatever the first one wrote goes away with the object it wrote to. The symptom is
        /// a profile, device or group that was saved and simply is not there.
        /// </para>
        /// <para>
        /// A static field, because controllers are transient: an instance field would hand
        /// every request its own private lock, which is the same bug wearing a different hat.
        /// Proven, and guarded against coming back, by <c>tests/cs/configlock</c> — it calls
        /// the real <c>UpdateConfiguration</c> to show the instance is replaced, then walks two
        /// threads through the old pattern and catches both inside the critical section.
        /// </para>
        /// </summary>
        internal static readonly object ConfigLock = new();

        /// <summary>
        /// The configuration as it stands, copied under <see cref="ConfigLock"/> so it can be
        /// read without holding it. See <see cref="PluginConfiguration.SnapshotForReading"/>.
        /// <para>
        /// The lock is held for the copy and nothing else. The provider calls this from inside
        /// Jellyfin's own per-user sign-in lock, so nothing may run under ConfigLock here that
        /// could wait on Jellyfin; a list copy cannot.
        /// </para>
        /// </summary>
        internal static PluginConfiguration? ReadConfigSnapshot()
        {
            lock (ConfigLock)
            {
                return Plugin.Instance?.Configuration?.SnapshotForReading();
            }
        }

        /// <summary>
        /// True when <paramref name="mapping"/> is a sub-profile whose main account is turned
        /// off in Dashboard -> Users.
        /// </summary>
        internal static bool MainAccountDisabled(IUserManager users, ProfileMapping? mapping)
        {
            // A master's own row, or none, is the account itself: its own IsDisabled is the
            // check, and the callers make it. Turning a main account off never touched its
            // profiles' accounts, which were checked alone, so they stayed enterable by PIN
            // and by the switcher (R-1135). A master that can't be found is not "disabled":
            // this only ever removes access, it does not invent a refusal.
            if (mapping == null || mapping.MasterUserId == mapping.ProfileUserId) return false;
            var master = users.GetUserById(mapping.MasterUserId);
            return master != null && users.GetUserDto(master, string.Empty).Policy?.IsDisabled == true;
        }

        /// <summary>
        /// Should a switch to <paramref name="targetUserId"/> rewrite that account's policy
        /// from its master's? True only for a genuine sub-profile.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Issue #27. The switch path inherits streaming limits, tag filters and the enabled
        /// library list from a profile's master account, which is right for a sub-profile and
        /// catastrophic for anything else. It was gated only on
        /// <c>targetUser.Id != callerMasterUserId</c>, so a Homestead switch into somebody
        /// else's *main* account ran it too — and there, with no mapping, the code took the
        /// target to be its own master.
        /// </para>
        /// <para>
        /// What that did to a real account, permanently, on every switch: a main user
        /// normally has <c>EnableAllFolders = true</c> and an EMPTY <c>EnabledFolders</c>,
        /// because Jellyfin stores "all" as the flag rather than as a list. The legacy branch
        /// read that empty list as the authoritative set, intersected it with itself, then
        /// wrote <c>EnableAllFolders = false</c> with an empty list and every folder blocked.
        /// The reporter's words: "that user's library access is cleared", and a prompt to ask
        /// the administrator to create a library. It also set <c>IsAdministrator = false</c>
        /// and <c>IsHidden = true</c>, so a switch into an admin quietly demoted them.
        /// </para>
        /// <para>
        /// Their sub-profiles went with it: each one intersects its own list against the
        /// master's accessible folders, and the master now had none.
        /// </para>
        /// <para>
        /// A master's own self-mapping is excluded as well as a missing one. Both mean the
        /// target is a real Jellyfin account that owns its policy, with nothing above it to
        /// inherit from.
        /// </para>
        /// </remarks>
        internal static bool ShouldInheritMasterPolicy(
            ProfileMapping? mapping, Guid targetUserId, Guid callerMasterUserId)
        {
            // No mapping: a main Jellyfin account reached through a Homestead link.
            if (mapping == null) return false;

            // A master's self-mapping. It is its own master, so there is nothing to inherit.
            if (mapping.ProfileUserId == mapping.MasterUserId) return false;

            // Switching back to the caller's own master account.
            if (targetUserId == callerMasterUserId) return false;

            return true;
        }

        // ── DI fields (set by derived constructors) ─────────────────────────────────
        protected readonly IUserManager _userManager;
        protected readonly ISessionManager _sessionManager;
        protected readonly IDeviceManager _deviceManager;
        protected readonly ILibraryManager _libraryManager;
        protected readonly INetworkManager _networkManager;
        protected readonly ILogger _logger;

        protected ProfilesBaseController(
            IUserManager userManager,
            ISessionManager sessionManager,
            IDeviceManager deviceManager,
            ILibraryManager libraryManager,
            INetworkManager networkManager,
            ILogger logger)
        {
            _userManager = userManager;
            _sessionManager = sessionManager;
            _deviceManager = deviceManager;
            _libraryManager = libraryManager;
            _networkManager = networkManager;
            _logger = logger;
        }

        // ── Auth helpers ────────────────────────────────────────────────────────────

        protected Guid? GetCurrentUserId()
        {
            var claim = User?.FindFirst("Jellyfin-UserId")
                        ?? User?.FindFirst(ClaimTypes.NameIdentifier);
            if (claim == null)
            {
                _logger.LogWarning("Homestead: User ID claim not found in User principal.");
                return null;
            }
            if (!Guid.TryParse(claim.Value, out var userId))
            {
                _logger.LogWarning("Homestead: Failed to parse User ID claim '{Value}' as Guid.", claim.Value);
                return null;
            }
            // A Jellyfin API key has no user: its Jellyfin-UserId claim is the empty GUID.
            // Treat it as "no user", like an anonymous caller, so a route answers 401 instead
            // of passing the empty id to IUserManager.GetUserById, which throws.
            if (userId == Guid.Empty) return null;
            return userId;
        }

        protected string? GetAuthorizationParameter(string name)
            => ParseAuthorizationParameter(
                   Request.Headers["Authorization"].FirstOrDefault(),
                   Request.Headers["X-Emby-Authorization"].FirstOrDefault(),
                   name);

        /// <summary>
        /// Reads one parameter out of a MediaBrowser authorization header, the way Jellyfin's
        /// own <c>AuthorizationContext.GetParts</c> reads it.
        /// <para>
        /// This used to read <c>Authorization</c> only, split on every comma, and return the
        /// value verbatim. All three were wrong, and the device restriction is the feature
        /// that paid for it, because <see cref="GetAuthorizationParameter"/> is what supplies
        /// the DeviceId the restriction is checked against — and a DeviceId that fails to
        /// parse is indistinguishable from a device that is not on the whitelist. The result
        /// was a profile restricted to a device that then could not be reached from any
        /// device at all.
        /// </para>
        /// <para>Three fixes, each one a client that really sends what it describes:</para>
        /// <list type="number">
        /// <item><description><c>X-Emby-Authorization</c> is still sent instead of
        /// <c>Authorization</c> by a number of clients, and Jellyfin itself accepts either
        /// (<c>GetAuthorizationDictionary</c> falls back to it). Reading only the one header
        /// meant every parameter came back null for those clients — so the switch was refused
        /// and nothing was ever recorded in the device picker for them.</description></item>
        /// <item><description>Commas inside a quoted value are part of the value. The device
        /// name is user-settable and travels unencoded from the browser
        /// (<c>apiClient.setRequestHeaders</c> interpolates <c>_deviceName</c> raw), so
        /// "Living Room, TV" split the header mid-value and shifted every parameter after it
        /// out of alignment.</description></item>
        /// <item><description>Values are URL-encoded by some clients; Jellyfin decodes them.
        /// Not decoding meant the same physical device could be recorded under two spellings,
        /// and names displayed as "Xbox%20One" in the picker.</description></item>
        /// </list>
        /// <para>Static and header-string-based so a harness can drive it without a request.</para>
        /// </summary>
        internal static string? ParseAuthorizationParameter(
            string? authorizationHeader, string? embyAuthorizationHeader, string name)
        {
            var header = !string.IsNullOrEmpty(authorizationHeader)
                ? authorizationHeader
                : embyAuthorizationHeader;
            if (string.IsNullOrEmpty(header)) return null;

            // Strip the scheme prefix (e.g. "MediaBrowser ") so the first token parses as
            // "Client=\"...\"" rather than "MediaBrowser Client=\"...\"".
            const string scheme = "MediaBrowser ";
            if (header.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
                header = header.Substring(scheme.Length);

            // Quote-aware scan. `inQuotes` flips on every quote character, so a comma seen
            // while inside a value is kept rather than treated as a separator.
            var key = string.Empty;
            var start = 0;
            var inQuotes = false;
            string? found = null;

            void Consider(string k, string v)
            {
                if (found == null && string.Equals(k.Trim(), name, StringComparison.OrdinalIgnoreCase))
                {
                    found = WebUtility.UrlDecode(v.Trim().Trim('"'));
                }
            }

            int i;
            for (i = 0; i < header.Length; i++)
            {
                var c = header[i];
                if (c == '"')
                {
                    inQuotes = !inQuotes;
                }
                else if (!inQuotes && c == '=' && key.Length == 0)
                {
                    key = header.Substring(start, i - start);
                    start = i + 1;
                }
                else if (!inQuotes && c == ',')
                {
                    if (key.Length > 0) Consider(key, header.Substring(start, i - start));
                    key = string.Empty;
                    start = i + 1;
                }
            }

            if (key.Length > 0) Consider(key, header.Substring(start, i - start));

            return found;
        }

        // ── PIN hashing ─────────────────────────────────────────────────────────────
        // The primitives moved to Auth/PinHasher.cs when the authentication provider
        // needed them too — a provider is not a controller, and the alternative was a
        // second implementation of a security primitive. These stay as thin wrappers so
        // every existing call site reads the same and the harnesses still find them.

        protected string HashPin(string? pin) => PinHasher.Hash(pin);

        /// <summary>True when the stored hash still uses the legacy format and should be upgraded.</summary>
        protected static bool IsLegacyPinHash(string? storedHash) => PinHasher.IsLegacy(storedHash);

        /// <summary>
        /// Constant-time comparison of a candidate PIN against a stored hash of either format.
        /// Returns false for an empty stored hash — "no PIN set" is handled by the callers.
        /// </summary>
        protected bool VerifyPinHash(string? pin, string? storedHash)
        {
            var result = PinHasher.Verify(pin, storedHash);
            if (result == PinHasher.PinResult.MalformedHash)
            {
                _logger.LogWarning("Homestead: Stored PIN hash is malformed; refusing to verify.");
            }

            return result == PinHasher.PinResult.Match;
        }

        protected bool VerifyPinAndUpgrade(string? pin, ProfileMapping mapping, PluginConfiguration config)
        {
            if (!VerifyPinHash(pin, mapping.PinHash)) return false;

            if (IsLegacyPinHash(mapping.PinHash))
            {
                lock (ConfigLock)
                {
                    // Re-check inside the lock — a concurrent request may have upgraded it.
                    if (IsLegacyPinHash(mapping.PinHash))
                    {
                        mapping.PinHash = HashPin(pin);
                        Plugin.Instance?.SaveConfiguration();
                        _logger.LogInformation(
                            "Homestead: Upgraded legacy PIN hash for profile {Id} to PBKDF2.",
                            mapping.ProfileUserId);
                    }
                }
            }

            return true;
        }

        // ── Who may open what (Homestead) ──────────────────────
        // Pure functions, so the rules can be exercised directly. /switch, /verify-pin and
        // /list all ask them, so they cannot disagree.
        //
        // Every target outside the caller's own household is refused.

        /// <summary>What <see cref="EvaluateSwitch"/> or <see cref="EvaluateCallerSwitch"/> decided.</summary>
        internal sealed class SwitchRules
        {
            /// <summary>The target is not in the caller's household (1.1.6: links are gone, so any other household).</summary>
            public bool Unauthorized { get; init; }

            /// <summary>The target's own mapping row, if it has one.</summary>
            public ProfileMapping? Target { get; init; }

            /// <summary>Refused outright as 403, with this message.</summary>
            public string? Forbidden { get; init; }

            /// <summary>The <see cref="RefusalHeader"/> value sent with <see cref="Forbidden"/>.</summary>
            public string? ForbiddenCode { get; init; }
        }

        /// <summary>Sent with every Homestead 403 so a client can tell the cases apart.</summary>
        internal const string RefusalHeader = "X-Homestead-Refusal";

        /// <summary>The caller is a sub-profile asking for something only the main account may do.</summary>
        internal const string MainAccountRequiredCode = "main-account-required";

        /// <summary>
        /// The target is in another household. No longer sent from 1.1.6 (a target outside the
        /// caller's household is 401); kept so its documented meaning has a name.
        /// </summary>
        internal const string OtherHouseholdCode = "other-household";

        internal const string MainAccountRequiredMessage =
            "Only the main account can open profiles. Sign in to the main account with its password.";

        /// <summary>
        /// True when <paramref name="row"/> makes its account a sub-profile: its main account is
        /// someone else. A main account's own row (MasterUserId == itself) is not, and neither
        /// is a row with no main at all (an empty MasterUserId, from older data), which must
        /// never lock a main account out (profile retirement).
        /// </summary>
        /// <summary>
        /// The menu item keys a form sent (1.1.2), kept tidy: trimmed, printable, at
        /// most 200 characters each and 50 in all, no repeats. They are only ever compared, by
        /// the web, with keys it made itself.
        /// </summary>
        internal static List<string> CleanMenuItemKeys(IEnumerable<string?>? keys)
            => (keys ?? Enumerable.Empty<string?>())
                .Select(k => (k ?? string.Empty).Trim())
                .Where(k => k.Length > 0 && k.Length <= 200 && k.All(c => !char.IsControl(c)))
                .Distinct(StringComparer.Ordinal)
                .Take(50)
                .ToList();

        internal static bool IsProfileRow(ProfileMapping? row)
            => row != null && row.MasterUserId != Guid.Empty && row.MasterUserId != row.ProfileUserId;

        /// <summary>
        /// True when <paramref name="userId"/> is already a household's main account: it has at
        /// least one profile that isn't retired. A row of its own alone (which /list, a picture
        /// or the preferences can make) doesn't count.
        /// </summary>
        internal static bool IsHouseholdMain(PluginConfiguration? config, Guid userId)
        {
            if (config == null || userId == Guid.Empty) return false;
            var retired = new HashSet<Guid>(config.RetiredProfileUserIds ?? new List<Guid>());
            return (config.Mappings ?? new List<ProfileMapping>())
                .Any(m => IsProfileRow(m) && m.MasterUserId == userId && !retired.Contains(m.ProfileUserId));
        }

        /// <summary>Refusal code for an administrator outside a household asking to add a profile (1.1.1.1).</summary>
        internal const string AdminNotHouseholdCode = "administrator-not-household";

        /// <summary>
        /// 1.1.12: a wrong household PIN, in the words the web and the apps use. It was "Invalid
        /// Master PIN code."; the Starkfin apps reword a body containing "master pin" and show any
        /// other sentence as it is, so they show this one as it is.
        /// </summary>
        internal const string WrongHouseholdPinMessage = "That isn't the household PIN.";

        /// <summary>1.1.12: the household's main account is the only one that may do this.</summary>
        internal const string MainAccountOnlyMessage = "Only the household's main account can manage profiles.";

        /// <summary>Its message.</summary>
        internal const string AdminNotHouseholdMessage =
            "Administrator accounts can't have profiles. Sign in with the account that will be the household's main account.";

        /// <summary>
        /// The owner's rule (the apps already keep it): an administrator account can't add
        /// profiles or become a household's main account, unless it already is one.
        /// </summary>
        protected bool IsAdministratorOutsideHousehold(PluginConfiguration? config, Guid userId)
        {
            if (IsHouseholdMain(config, userId)) return false;
            var user = _userManager.GetUserById(userId);
            return user != null && IsAdministratorAccount(user);
        }

        /// <summary>
        /// An account in no household that may start one (1.1.2.4; shared with the household routes in 1.1.5): no row names it a
        /// profile, it isn't retired, Jellyfin knows it, and it isn't an administrator.
        /// </summary>
        internal bool IsHouseholdOfOne(PluginConfiguration config, Guid callerId)
        {
            if (callerId == Guid.Empty) return false;
            var rows = config.Mappings ?? new List<ProfileMapping>();
            if (IsSubProfileCaller(rows, callerId)) return false;
            if ((config.RetiredProfileUserIds ?? new List<Guid>()).Contains(callerId)) return false;
            var user = _userManager.GetUserById(callerId);
            return user != null && !IsAdministratorAccount(user);
        }

        /// <summary>
        /// True when <paramref name="callerId"/> is a sub-profile: <em>any</em> of its mapping
        /// rows names another main account (<see cref="IsProfileRow"/>). Decided over all rows,
        /// so a duplicated row can't turn a profile into a main account by coming first. An
        /// account with no row at all is a main account.
        /// </summary>
        internal static bool IsSubProfileCaller(IEnumerable<ProfileMapping> mappings, Guid callerId)
            => callerId != Guid.Empty && mappings.Any(m => m.ProfileUserId == callerId && IsProfileRow(m));

        /// <summary>
        /// Where <paramref name="targetId"/> sits relative to <paramref name="callerMasterUserId"/>'s
        /// household: its own (allowed, subject to PIN and device checks), or not
        /// (<see cref="SwitchRules.Unauthorized"/>: 401). Any other household is refused (the
        /// apps read the 401 with /list, which tells "not yours" from "signed out").
        /// </summary>
        internal static SwitchRules EvaluateSwitch(
            IReadOnlyList<ProfileMapping> mappings,
            Guid callerMasterUserId,
            Guid targetId)
        {
            var target = mappings.FirstOrDefault(m => m.ProfileUserId == targetId);

            if (targetId == callerMasterUserId
                || (target != null && target.MasterUserId == callerMasterUserId))
            {
                return new SwitchRules { Target = target };
            }

            return new SwitchRules { Target = target, Unauthorized = true };
        }

        /// <summary>
        /// The main-account rule for /switch and /verify-pin, decided in one place.
        /// <list type="bullet">
        /// <item><description>A sub-profile may reopen only itself (its own PIN still applies).
        /// Any other target is refused with <see cref="MainAccountRequiredCode"/>, so a profile
        /// token can never reach its main account or a sibling.</description></item>
        /// <item><description>A main account may open its own household. A target in any other
        /// household is <see cref="SwitchRules.Unauthorized"/> (401; 1.1.6: no longer 403
        /// <see cref="OtherHouseholdCode"/> for a linked one).</description></item>
        /// </list>
        /// </summary>
        internal static SwitchRules EvaluateCallerSwitch(
            IReadOnlyList<ProfileMapping> mappings,
            Guid callerId,
            Guid targetId)
        {
            var target = mappings.FirstOrDefault(m => m.ProfileUserId == targetId);

            if (IsSubProfileCaller(mappings, callerId))
            {
                return targetId == callerId
                    ? new SwitchRules { Target = target }
                    : new SwitchRules
                    {
                        Forbidden = MainAccountRequiredMessage,
                        ForbiddenCode = MainAccountRequiredCode,
                        Target = target,
                    };
            }

            return EvaluateSwitch(mappings, callerId, targetId);
        }

        /// <summary>
        /// The early main-account rule check in /switch and /verify-pin, before any device or PIN check:
        /// true when a sub-profile is asking for anything but itself.
        /// </summary>
        internal static bool IsRefusedProfileCaller(ProfileMapping? callerRow, Guid callerId, Guid targetId)
            => IsProfileRow(callerRow) && targetId != callerId;

        /// <summary>403 with <see cref="RefusalHeader"/> set to <paramref name="code"/>.</summary>
        protected ActionResult Refuse(string message, string code)
        {
            Response.Headers[RefusalHeader] = code;
            return StatusCode(StatusCodes.Status403Forbidden, message);
        }

        /// <summary>
        /// Null for a main account; otherwise the 403 to return. For routes that act on the
        /// household (devices) rather than on the caller itself.
        /// </summary>
        protected ActionResult? RequireMainAccount(PluginConfiguration config, Guid callerId)
        {
            List<ProfileMapping> rows;
            lock (ConfigLock) { rows = config.Mappings.ToList(); }
            return IsSubProfileCaller(rows, callerId) ? Refuse(MainAccountRequiredMessage, MainAccountRequiredCode) : null;
        }

        /// <summary>
        /// Whether a PIN prompt can be skipped: only the target's own
        /// <see cref="ProfileMapping.BypassPinOnLocalNetwork"/>, only on the local network, and
        /// only while an administrator has turned on <see cref="PluginConfiguration.AllowLanPinBypass"/>
        /// (local-network bypass setting: off by default, so a proxy that makes every request look local cannot skip a PIN).
        /// </summary>
        protected internal static bool CanSkipPin(ProfileMapping? mapping, bool isLocal, bool lanBypassAllowed)
            => lanBypassAllowed && mapping != null && mapping.BypassPinOnLocalNetwork && isLocal;

        /// <summary>The local-network bypass server setting.</summary>
        protected internal static bool LanBypassAllowed(PluginConfiguration? config)
            => config != null && config.AllowLanPinBypass;

        /// <summary>The value a client is shown for a profile's bypass flag: stored flag AND the server setting.</summary>
        protected internal static bool EffectiveBypass(ProfileMapping? mapping, PluginConfiguration? config)
            => LanBypassAllowed(config) && mapping != null && mapping.BypassPinOnLocalNetwork;

        /// <summary>
        /// Returns null when the caller is a Jellyfin administrator, or the ActionResult to
        /// return when they are not. <paramref name="action"/> completes the sentence
        /// "Only administrators can …".
        /// </summary>
        protected ActionResult? RequireAdministrator(string action)
        {
            var currentUserIdVal = GetCurrentUserId();
            if (currentUserIdVal == null) return Unauthorized();

            var caller = _userManager.GetUserById(currentUserIdVal.Value);
            if (caller == null) return Unauthorized();

            var callerDto = _userManager.GetUserDto(caller, string.Empty);
            // 1.1.10: 403, not 401: the caller is signed in, and a 401 reads
            // to a client as a session that has expired.
            if (!callerDto.Policy.IsAdministrator)
                return StatusCode(StatusCodes.Status403Forbidden, $"Only administrators can {action}.");

            return null;
        }

        /// <summary>
        /// <see cref="RequireAdministrator"/>, except that a request made with a Jellyfin API
        /// key is accepted too (Homestead). Only for read-only routes:
        /// Home Assistant reads the profile list with an API key, which has no user.
        /// <para>
        /// Jellyfin's <c>CustomAuthenticationHandler</c> writes the claim
        /// <c>Jellyfin-IsApiKey</c> on every authenticated request ("True" only when the
        /// token is a row of the API keys table, "False" otherwise), and only the handler
        /// writes it. Jellyfin reads it the same way (<c>ClaimsPrincipalExtensions.GetIsApiKey</c>:
        /// claim type compared case-insensitively, value parsed as a bool).
        /// </para>
        /// </summary>
        protected ActionResult? RequireAdministratorOrApiKey(string action)
            => IsApiKeyRequest(User) ? null : RequireAdministrator(action);

        /// <summary>True when Jellyfin authenticated the request with an API key.</summary>
        internal static bool IsApiKeyRequest(System.Security.Claims.ClaimsPrincipal? user)
        {
            // The claim must come from Jellyfin's own authentication scheme
            // (AuthenticationSchemes.CustomAuthentication, which is the identity's
            // AuthenticationType), not from any other scheme or a principal built elsewhere.
            var identity = user?.Identity;
            if (identity == null || !identity.IsAuthenticated || identity.AuthenticationType != JellyfinAuthScheme)
                return false;

            var value = user!.Claims
                .FirstOrDefault(c => c.Type.Equals("Jellyfin-IsApiKey", StringComparison.OrdinalIgnoreCase))?.Value;
            return bool.TryParse(value, out var isApiKey) && isApiKey;
        }

        /// <summary>Jellyfin 12.4's <c>AuthenticationSchemes.CustomAuthentication</c>.</summary>
        internal const string JellyfinAuthScheme = "CustomAuthentication";

        /// <summary>
        /// True when the given user account carries administrator rights. Used where a warning
        /// or a log line needs to reflect how much a session for that account is worth, rather
        /// than to authorise the caller — for that, check the caller's own policy directly.
        /// </summary>
        protected bool IsUserAdministrator(Guid userId)
        {
            var user = _userManager.GetUserById(userId);
            if (user == null) return false;

            try
            {
                return _userManager.GetUserDto(user, string.Empty).Policy?.IsAdministrator ?? false;
            }
            catch (Exception ex)
            {
                // Never let a policy lookup failure read as "not an administrator" without a
                // trace: the callers use this to decide how loudly to warn.
                _logger.LogWarning(ex, "Homestead: Could not read policy for user {Id}.", userId);
                return false;
            }
        }

        // ── User list ────────────────────────────────────────────────────────────────
        // Jellyfin 12.4 has a public IUserManager.GetUsers(), so no reflection is needed: a
        // missing member fails the build, not a request at run time.
        protected IEnumerable<Jellyfin.Database.Implementations.Entities.User> GetAllUsers()
            => _userManager.GetUsers();

        // ── Audit log helpers ───────────────────────────────────────────────────────
        // Stored in a separate audit_log.json rather than in PluginConfiguration.xml
        // so that a profile switch never causes the entire config to be rewritten.

        protected string GetAuditLogPath()
        {
            if (AuditLogPath != null) return AuditLogPath;
            lock (AuditLogLock)
            {
                if (AuditLogPath != null) return AuditLogPath;

                // Plugin.Instance can still be null the first time this is reached, before
                // the plugin has finished constructing. Without this guard the audit log
                // path throws on the very first request rather than degrading.
                var instance = Plugin.Instance;
                if (instance == null)
                {
                    _logger.LogError("Homestead: Plugin instance unavailable; audit log will not persist.");
                    return Path.Combine(Path.GetTempPath(), "homestead_audit_log_fallback.json"); // harmless fallback — writes silently to temp file
                }

                var folder = Path.Combine(instance.AppPaths.DataPath, "plugins", "Homestead");
                Directory.CreateDirectory(folder);
                AuditLogPath = Path.Combine(folder, "audit_log.json");
            }
            return AuditLogPath!;
        }

        // In-memory mirror of audit_log.json. Without it, every profile switch re-read and
        // re-deserialized the whole file (up to 1000 entries) before appending — synchronous
        // disk I/O and JSON parsing on the switch request path, which is exactly the click
        // that users perceive as a stall. Loaded once per process, then kept in step in memory.
        private static List<AuditLogEntry>? _auditCache;

        /// <summary>Reads the audit log from disk. Prefer <see cref="GetAuditLogs"/>, which caches.</summary>
        protected List<AuditLogEntry> ReadAuditLogs()
        {
            try
            {
                var path = GetAuditLogPath();
                if (System.IO.File.Exists(path))
                    return JsonSerializer.Deserialize<List<AuditLogEntry>>(
                        System.IO.File.ReadAllText(path)) ?? new List<AuditLogEntry>();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Homestead: Failed to read audit log.");
            }
            return new List<AuditLogEntry>();
        }

        /// <summary>Audit entries, loading from disk only on the first call. Caller must hold AuditLogLock.</summary>
        private List<AuditLogEntry> GetAuditLogsLocked()
            => _auditCache ??= ReadAuditLogs();

        /// <summary>Snapshot of the audit log for read-only callers (the admin dashboard).</summary>
        protected List<AuditLogEntry> GetAuditLogSnapshot()
        {
            lock (AuditLogLock)
            {
                return new List<AuditLogEntry>(GetAuditLogsLocked());
            }
        }

        protected void WriteAuditLogs(List<AuditLogEntry> logs)
        {
            try
            {
                System.IO.File.WriteAllText(
                    GetAuditLogPath(),
                    JsonSerializer.Serialize(logs, new JsonSerializerOptions { WriteIndented = false }));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Homestead: Failed to write audit log.");
            }
        }

        protected void RecordAuditLog(string masterUsername, string targetUsername)
        {
            // Client-supplied, and shown on the administrator's dashboard. The dashboard escapes
            // it; the cap stops one request from writing a megabyte into a log kept on disk.
            var device = Cap(GetAuthorizationParameter("Device") ?? "Unknown Device");
            var client = Cap(GetAuthorizationParameter("Client") ?? "Unknown Client");

            static string Cap(string value) => value.Length > 128 ? value.Substring(0, 128) : value;
            var ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "Unknown IP";

            List<AuditLogEntry> snapshot;
            lock (AuditLogLock)
            {
                var logs = GetAuditLogsLocked();
                logs.Add(new AuditLogEntry
                {
                    Timestamp = DateTime.UtcNow,
                    MasterUsername = masterUsername,
                    TargetUsername = targetUsername,
                    DeviceName = device,
                    Client = client,
                    IpAddress = ip
                });
                // Keep the newest 1000 but preserve oldest-first order on disk. Sorting
                // descending here (as this once did) flipped the file every time it was
                // trimmed, so later appends landed at the wrong end of the timeline.
                if (logs.Count > 1000)
                {
                    _auditCache = logs.OrderByDescending(l => l.Timestamp)
                                      .Take(1000)
                                      .OrderBy(l => l.Timestamp)
                                      .ToList();
                    logs = _auditCache;
                }
                snapshot = new List<AuditLogEntry>(logs);
            }

            // Persist off the request thread. Serialising and writing the whole file used to
            // happen inline on every switch, adding disk I/O to the click that takes the user
            // to the home screen. The trade-off is that a hard crash can lose the most recent
            // entries — acceptable for an informational switch log, and the in-memory copy
            // still serves the dashboard correctly in the meantime.
            _ = Task.Run(() =>
            {
                try
                {
                    lock (AuditLogLock)
                    {
                        WriteAuditLogs(snapshot);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Homestead: Background audit log write failed.");
                }
            });
        }

        // ── Misc shared helpers ─────────────────────────────────────────────────────

        /// <summary>
        /// Whether this account can reach the server's own settings.
        /// <para>
        /// Read here rather than inline in the route that needs it. `Policy.IsAdministrator`
        /// in a route body is how this codebase spells "administrators only", and
        /// tests/js/apidocs.js reads exactly that to check the documented authorisation
        /// level against the enforced one. Using the same token for a piece of DATA made a
        /// user-level route look admin-only and the harness said so — correctly, because a
        /// detector that cannot tell the two apart is a detector that will miss a real one
        /// later. Keep the token out of route bodies.
        /// </para>
        /// </summary>
        protected bool IsAdministratorAccount(Jellyfin.Database.Implementations.Entities.User user)
            => _userManager.GetUserDto(user, string.Empty).Policy?.IsAdministrator ?? false;

        /// <summary>
        /// Makes a profile's policy inherit its master's, on creation and on every switch.
        /// <para>
        /// A profile is a real Jellyfin account, and anything not written here is whatever
        /// Jellyfin gives a brand-new user. This used to copy eight fields, so every
        /// restriction an administrator set on a master — no remote access, an access
        /// schedule, a bitrate cap, no downloads, no Live TV — was absent from the master's
        /// profiles. Creating a profile was a way out of your own restrictions, and with
        /// sign-in from other apps the profile could be entered remotely on its own.
        /// </para>
        /// <para>Three kinds of field, so the rule for each is plain:</para>
        /// <list type="bullet">
        /// <item><description><b>Copied.</b> What the account may see and do, which a
        /// profile takes from its master exactly: folders, tags, rating (re-clamped by the
        /// caller), transcoding, remote access, playback, downloads, Live TV, channels,
        /// devices, schedules.</description></item>
        /// <item><description><b>The stricter of the two.</b> Limits a profile may tighten
        /// but never loosen: bitrate, session count, SyncPlay, forced transcoding, blocked
        /// unrated items.</description></item>
        /// <item><description><b>Never more than the master.</b> Management permissions a
        /// new account may get by default: a profile keeps one only if its master has it.
        /// </description></item>
        /// </list>
        /// <para>Static so tests/cs/switchpolicy can drive it with real policies.</para>
        /// </summary>
        internal static void CopyUserPolicy(
            MediaBrowser.Model.Users.UserPolicy source,
            MediaBrowser.Model.Users.UserPolicy destination,
            Guid destinationUserId)
        {
            // ── copied ──
            destination.EnabledFolders = source.EnabledFolders;
            destination.EnableAllFolders = source.EnableAllFolders;
            destination.MaxParentalRating = source.MaxParentalRating;
            destination.MaxParentalSubRating = source.MaxParentalSubRating;
            destination.BlockedTags = source.BlockedTags;
            destination.AllowedTags = source.AllowedTags;
            destination.EnablePlaybackRemuxing = source.EnablePlaybackRemuxing;
            destination.EnableVideoPlaybackTranscoding = source.EnableVideoPlaybackTranscoding;
            destination.EnableAudioPlaybackTranscoding = source.EnableAudioPlaybackTranscoding;
            destination.EnableRemoteAccess = source.EnableRemoteAccess;
            destination.EnableMediaPlayback = source.EnableMediaPlayback;
            destination.EnableContentDownloading = source.EnableContentDownloading;
            destination.EnableSyncTranscoding = source.EnableSyncTranscoding;
            destination.EnableMediaConversion = source.EnableMediaConversion;
            destination.EnableLiveTvAccess = source.EnableLiveTvAccess;
            destination.EnableAllChannels = source.EnableAllChannels;
            destination.EnabledChannels = source.EnabledChannels ?? Array.Empty<Guid>();
            destination.BlockedChannels = source.BlockedChannels ?? Array.Empty<Guid>();
            destination.EnableAllDevices = source.EnableAllDevices;
            destination.EnabledDevices = source.EnabledDevices ?? Array.Empty<string>();

            // New rows owned by the profile. Jellyfin adds whatever objects it is handed to
            // the user's schedule set; handing it the master's own rows would try to move
            // them, keyed by the master's id, onto another account.
            destination.AccessSchedules = (source.AccessSchedules ?? Array.Empty<AccessSchedule>())
                .Select(s => new AccessSchedule(s.DayOfWeek, s.StartHour, s.EndHour, destinationUserId))
                .ToArray();

            // ── the stricter of the two ──
            destination.RemoteClientBitrateLimit = StricterLimit(source.RemoteClientBitrateLimit, destination.RemoteClientBitrateLimit);
            destination.MaxActiveSessions = StricterLimit(source.MaxActiveSessions, destination.MaxActiveSessions);
            destination.ForceRemoteSourceTranscoding = source.ForceRemoteSourceTranscoding || destination.ForceRemoteSourceTranscoding;
            // CreateAndJoinGroups, JoinGroups, None: a larger value allows less.
            if ((int)source.SyncPlayAccess > (int)destination.SyncPlayAccess)
            {
                destination.SyncPlayAccess = source.SyncPlayAccess;
            }

            var masterUnrated = source.BlockUnratedItems;
            var profileUnrated = destination.BlockUnratedItems;
            destination.BlockUnratedItems = masterUnrated == null ? profileUnrated
                : profileUnrated == null ? masterUnrated
                : masterUnrated.Union(profileUnrated).ToArray();

            // ── never more than the master ──
            destination.IsAdministrator = false;
            destination.EnableUserPreferenceAccess &= source.EnableUserPreferenceAccess;
            destination.EnableRemoteControlOfOtherUsers &= source.EnableRemoteControlOfOtherUsers;
            destination.EnableSharedDeviceControl &= source.EnableSharedDeviceControl;
            destination.EnableLiveTvManagement &= source.EnableLiveTvManagement;
            destination.EnableContentDeletion &= source.EnableContentDeletion;
            destination.EnableCollectionManagement &= source.EnableCollectionManagement;
            destination.EnableSubtitleManagement &= source.EnableSubtitleManagement;
            destination.EnableLyricManagement &= source.EnableLyricManagement;
            destination.EnablePublicSharing &= source.EnablePublicSharing;
            if (!destination.EnableContentDeletion)
            {
                destination.EnableContentDeletionFromFolders = Array.Empty<string>();
            }
        }

        /// <summary>
        /// Writes the five inherited limits worked out by <see cref="Auth.InheritedLimits.Resolve"/>
        /// onto a profile's policy (unrated-items block: create and update use the same rule as every sync).
        /// </summary>
        internal static void ApplyLimits(MediaBrowser.Model.Users.UserPolicy policy, ProfileLimits applied)
        {
            policy.RemoteClientBitrateLimit = applied.RemoteClientBitrateLimit;
            policy.MaxActiveSessions = applied.MaxActiveSessions;
            policy.ForceRemoteSourceTranscoding = applied.ForceRemoteSourceTranscoding;
            policy.SyncPlayAccess = applied.SyncPlayAccess;
            policy.BlockUnratedItems = applied.BlockUnratedItems.ToArray();
        }

        /// <summary>The smaller of two limits where zero means "none".</summary>
        private static int StricterLimit(int a, int b)
        {
            if (a <= 0) return Math.Max(b, 0);
            if (b <= 0) return a;
            return Math.Min(a, b);
        }

        /// <summary>
        /// A profile's parental rating, never above its master's.
        /// <para>
        /// A rating is a score and a sub-score, compared in that order; a null score means
        /// no limit, and a null sub-score means no limit within that score. The switch path
        /// used to restore the profile's own rating after inheriting and never compare it
        /// with the master's again, so tightening a master to PG-13 left its profiles at
        /// whatever they were created with. The sub-score (new in 10.11) was never looked
        /// at anywhere.
        /// </para>
        /// </summary>
        internal static (int? Score, int? SubScore) ClampRating(
            int? profileScore, int? profileSubScore, int? masterScore, int? masterSubScore)
        {
            if (!masterScore.HasValue) return (profileScore, profileSubScore);

            if (!profileScore.HasValue || profileScore.Value > masterScore.Value)
            {
                return (masterScore, masterSubScore);
            }

            if (profileScore.Value < masterScore.Value || !masterSubScore.HasValue)
            {
                return (profileScore, profileSubScore);
            }

            // Same score: the sub-score may not be above the master's either.
            return (profileScore,
                profileSubScore.HasValue ? Math.Min(profileSubScore.Value, masterSubScore.Value) : masterSubScore);
        }

        /// <summary>
        /// The device id of the device the caller's token belongs to, from Jellyfin's own device
        /// record, or null. The token comes from Jellyfin's <c>Jellyfin-Token</c>
        /// claim, whichever header or query parameter carried it.
        /// </summary>
        protected string? TokenDeviceId()
        {
            var token = User?.FindFirst("Jellyfin-Token")?.Value;
            if (string.IsNullOrEmpty(token)) token = GetAuthorizationParameter("Token");
            if (string.IsNullOrEmpty(token)) return null;
            try
            {
                var devices = _deviceManager?.GetDevices(new Jellyfin.Data.Queries.DeviceQuery { AccessToken = token })?.Items;
                return devices == null || devices.Count != 1 ? null : devices[0].DeviceId;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Homestead: could not read the device of the caller's token.");
                return null;
            }
        }

        /// <summary>
        /// Counts one PIN attempt for the web switcher, or returns the 429 to send. Per
        /// address and profile, and against the account's one allowance across every door
        /// (<see cref="PinBudget"/>). Counted before the PIN is checked, so concurrent guesses
        /// cannot all pass together. Pair with <see cref="EndPinAttempt"/> on success.
        /// </summary>
        protected ActionResult? BeginPinAttempt(string addressKey, Guid profileId)
        {
            if (!RateLimiter.Pin.TryBegin(addressKey))
            {
                LogPinLockout(profileId, "address");
                return TooManyAttempts(RateLimiter.Pin, addressKey, "Too many failed PIN attempts.");
            }

            if (!PinBudget.TryBegin(profileId))
            {
                LogPinLockout(profileId, "account");
                return TooManyAttempts(PinBudget.RetryAfter(profileId), "Too many failed PIN attempts.");
            }

            return null;
        }

        /// <summary>
        /// a wrong PIN leaves a trace: whose PIN, who typed it and from where.
        /// Never the PIN itself.
        /// </summary>
        protected void LogWrongPin(Guid pinOwner, string door)
        {
            _logger.LogWarning(
                "Homestead: wrong PIN for {Owner} at {Door}, from {Caller} at {Address}.",
                pinOwner, door, GetCurrentUserId(), HttpContext?.Connection?.RemoteIpAddress?.ToString() ?? "unknown");
        }

        /// <summary>a PIN allowance ran out (429).</summary>
        protected void LogPinLockout(Guid pinOwner, string which)
        {
            _logger.LogWarning(
                "Homestead: too many wrong PINs for {Owner} ({Which} allowance), from {Caller} at {Address}; refused.",
                pinOwner, which, GetCurrentUserId(), HttpContext?.Connection?.RemoteIpAddress?.ToString() ?? "unknown");
        }

        /// <summary>
        /// The right PIN: both allowances start again. Only after a PIN was actually checked and
        /// was right (1.1.22): never when no PIN was needed or it was skipped on the home
        /// network, or a profile could refill an allowance for free.
        /// </summary>
        protected static void EndPinAttempt(string addressKey, Guid profileId)
        {
            RateLimiter.Pin.Reset(addressKey);
            PinBudget.End(profileId);
        }

        /// <summary>
        /// Counts a master-PIN check on a profile edit. Keyed on the account: the caller is
        /// already signed in as that master, but these checks had no limit at all, which
        /// made every edit endpoint an unthrottled way to learn the master's PIN — the one
        /// that also opens the account on other apps and across a Homestead.
        /// </summary>
        protected bool VerifyMasterPinLimited(string? pin, ProfileMapping masterMapping, PluginConfiguration config, out ActionResult? refusal)
        {
            // The same allowance as every other door to this PIN (PinBudget). It had its own,
            // ten a quarter hour with no daily cap, and a child reaches it through "more time".
            var mainId = masterMapping.ProfileUserId;
            // 1.1.10: a Full profile's tries come from its own allowance, so
            // it can't spend the main account's (the main account would be refused everywhere
            // for the rest of the day). Anyone else's, the main account's included, from the PIN's.
            // and on a count of its own (main + profile), not its own account's,
            // which it can reset by opening itself.
            var caller = GetCurrentUserId();
            var spender = caller is Guid c && c != mainId && config.Mappings.Any(m => m.ProfileUserId == c && m.MasterUserId == mainId)
                ? PinBudget.HouseholdKey(mainId, c)
                : mainId.ToString("N");
            if (!PinBudget.TryBeginKey(spender))
            {
                LogPinLockout(mainId, "household");
                refusal = TooManyAttempts(PinBudget.RetryAfterKey(spender), "Too many failed PIN attempts.");
                return false;
            }

            // 1.1.22: and the household's profiles together, 20 a day.
            var byProfile = spender != mainId.ToString("N");
            var allKey = PinBudget.HouseholdAllKey(mainId);
            if (byProfile && !RateLimiter.AccountPinDaily.TryBegin(allKey))
            {
                LogPinLockout(mainId, "household, all profiles");
                refusal = TooManyAttempts(RateLimiter.AccountPinDaily.RetryAfter(allKey), "Too many failed PIN attempts.");
                return false;
            }

            if (!VerifyPinAndUpgrade(pin, masterMapping, config))
            {
                LogWrongPin(mainId, "household PIN");
                refusal = BadRequest(WrongHouseholdPinMessage);
                return false;
            }

            PinBudget.EndKey(spender);
            RateLimiter.AccountPinDaily.Reset(allKey);
            refusal = null;
            return true;
        }

        /// <summary>
        /// A 429 that says how long the wait actually is, and carries a <c>Retry-After</c>
        /// header so anything automated can read the same number the person is shown.
        /// <para>
        /// Every one of these used to end "please try again in 15 minutes", which is the
        /// width of the window rather than the wait. The limiter slides: it frees a slot
        /// when the oldest counted attempt ages out, so the real answer is usually far
        /// less, and fifteen was not even a safe over-estimate to quote — it was simply a
        /// different quantity.
        /// </para>
        /// </summary>
        internal ActionResult TooManyAttempts(RateLimiter limiter, string key, string what)
            => TooManyAttempts(limiter.RetryAfter(key), what);

        internal ActionResult TooManyAttempts(TimeSpan wait, string what)
        {
            if (wait > TimeSpan.Zero)
            {
                Response.Headers["Retry-After"] =
                    ((int)Math.Ceiling(wait.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
            }

            return StatusCode(
                StatusCodes.Status429TooManyRequests,
                what + " Please try again " + RateLimiter.DescribeWait(wait) + ".");
        }

        // ── Reading a submitted configuration ───────────────────────────────────────

        /// <summary>
        /// Finds a property on a JSON object, matching the name without regard to case.
        /// <para>
        /// Case-insensitive because the casing a configuration export comes back in is not
        /// something an administrator should have to know about. Jellyfin's REST serialiser
        /// emits PascalCase today; the client that reads a saved file and posts it back is
        /// not necessarily this one, and a file that round-trips through any other tool can
        /// easily arrive camelCased. Binding straight to the type would have silently treated
        /// every such file as an empty configuration.
        /// </para>
        /// </summary>
        internal static bool TryProperty(JsonElement obj, string name, out JsonElement value)
        {
            value = default;
            if (obj.ValueKind != JsonValueKind.Object) return false;

            foreach (var p in obj.EnumerateObject())
            {
                if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = p.Value;
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Jellyfin's own JSON options (JsonDefaults), as its API writes an export: ids without
        /// dashes, enums by name. 1.1.21: plain options failed on the "N" ids of every export, so
        /// an export never imported back (the 14 Dec staging wipe). Either casing.
        /// </summary>
        internal static readonly JsonSerializerOptions ImportJson = new(Jellyfin.Extensions.Json.JsonDefaults.Options)
        {
            PropertyNameCaseInsensitive = true,
        };

        /// <summary>
        /// Deserialises a JSON element, tolerating either casing, and returning null rather
        /// than throwing on anything malformed. A caller must treat null as "couldn't read it",
        /// never as an empty value.
        /// </summary>
        internal static T? Read<T>(JsonElement element) where T : class => Read<T>(element, out _);

        /// <summary>As <see cref="Read{T}(JsonElement)"/>, with where reading failed (for the log).</summary>
        internal static T? Read<T>(JsonElement element, out string? error) where T : class
        {
            try
            {
                error = null;
                return element.Deserialize<T>(ImportJson);
            }
            catch (Exception ex) when (ex is JsonException || ex is FormatException || ex is InvalidOperationException || ex is NotSupportedException)
            {
                // Where it failed, for the log: a JsonException names the path ("$.Mappings[2].ProfileUserId").
                error = ex is JsonException json && !string.IsNullOrEmpty(json.Path) ? json.Path + ": " + ex.Message : ex.Message;
                return null;
            }
        }




        protected int GetMaxProfilesForUser(Guid userId, PluginConfiguration config)
        {
            lock (ConfigLock)
            {
                var ov = config.UserProfileLimitOverrides?.FirstOrDefault(o => o.UserId == userId);
                return ov?.MaxProfiles ?? config.MaxProfilesPerUser;
            }
        }

        /// <summary>
        /// The size a picture saved now must fit in: the administrator's picture quality
        /// setting (<see cref="ImageQualities"/>). Standard is the 2 MB this always was.
        /// </summary>
        protected static int MaxProfileImageBytes
            => ImageQualities.For(Plugin.Instance?.Configuration?.ProfileImageQuality).MaxBytes;

        /// <summary>
        /// The largest request body a picture or import route reads (1.1.0): 16 MB, room for the largest picture tier (8 MB) and its thumbnail as
        /// base64. Anything bigger is refused before it is read.
        /// </summary>
        internal const long PictureRequestLimit = 16L * 1024 * 1024;

        /// <summary>
        /// 1.1.10: the body a picture route may send for a picture of at most
        /// <paramref name="maxPictureBytes"/>: the picture and a thumbnail as base64 (a third larger
        /// each), and 64 KB for the rest of the form. 5.6 MB at the standard 2 MB, not 16 MB.
        /// </summary>
        internal static long PictureRequestBudget(int maxPictureBytes)
            => 2L * ((maxPictureBytes + 2L) / 3 * 4) + 64 * 1024;

        /// <summary><see cref="PictureRequestBudget"/> at the administrator's picture quality.</summary>
        internal static long CurrentPictureRequestBudget => PictureRequestBudget(MaxProfileImageBytes);

        // ── 1.1.10: what one profile's form may hold ──────────────────
        internal const int MaxTagsPerList = 100;
        internal const int MaxTagLength = 100;
        internal const int MaxFolderIdsPerRequest = 1000;
        internal const int MaxMenuItemsPerProfile = 60;
        internal const int MaxRatingNameLength = 64;
        internal const int MaxPictureAddressLength = 2048;
        internal const int MaxThumbnailDataLength = 1024 * 1024;
        internal const int MaxPinFieldLength = 16;
        internal const int MaxAnyNameLength = 256;

        /// <summary>
        /// Why a /create or /update form is out of bounds, or null (1.1.10).
        /// Every list and text a profile's row or its Jellyfin policy keeps is bounded here,
        /// before anything is checked or written, so no signed-in account can grow the
        /// configuration file (every save rewrites it, and every write request copies it).
        /// </summary>
        internal static string? CheckProfileFormBounds(
            string? name, List<string>? blockedTags, List<string>? allowedTags,
            List<string>? enabledFolders, List<string>? allowedMenuItems, string? maxParentalRating,
            string? profileImage, string? profileImageThumb, string? avatarLibraryId, string? pin, string? masterPin, string? avatarColor)
        {
            if ((name ?? string.Empty).Length > MaxAnyNameLength) return "That name is too long.";

            foreach (var (tags, what) in new[] { (blockedTags, "blocked"), (allowedTags, "allowed") })
            {
                if (tags == null) continue;
                if (tags.Count > MaxTagsPerList) return $"At most {MaxTagsPerList} {what} tags.";
                if (tags.Any(t => (t ?? string.Empty).Length > MaxTagLength)) return $"A tag is at most {MaxTagLength} characters.";
            }

            if (enabledFolders != null && enabledFolders.Count > MaxFolderIdsPerRequest) return "Too many libraries.";
            if (allowedMenuItems != null && allowedMenuItems.Count > MaxMenuItemsPerProfile) return $"At most {MaxMenuItemsPerProfile} extra menu items.";
            if ((maxParentalRating ?? string.Empty).Length > MaxRatingNameLength) return "That isn't a rating.";
            if (!string.IsNullOrEmpty(profileImage) && !profileImage.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
                && profileImage.Length > MaxPictureAddressLength) return "That picture address is too long.";
            if ((profileImageThumb ?? string.Empty).Length > MaxThumbnailDataLength) return "That thumbnail is too large.";
            if ((avatarLibraryId ?? string.Empty).Length > MaxAnyNameLength) return "That isn't an avatar.";
            if ((pin ?? string.Empty).Length > MaxPinFieldLength || (masterPin ?? string.Empty).Length > MaxPinFieldLength) return "That isn't a PIN.";
            if ((avatarColor ?? string.Empty).Length > MaxAnyNameLength) return "That isn't a colour.";
            return null;
        }

        /// <summary>
        /// 1.1.10: pictures are uploads or built-in avatars. A profile that
        /// still has an http(s) picture link from an earlier version loses it (its letter shows);
        /// run once at start-up. Called with the configuration lock held; returns how many.
        /// </summary>
        internal static int DropRemotePictureLinks(PluginConfiguration config)
        {
            var n = 0;
            foreach (var row in config.Mappings ?? new List<ProfileMapping>())
            {
                var image = row?.ProfileImage?.Trim() ?? string.Empty;
                if (image.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || image.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                    || image.StartsWith("//", StringComparison.Ordinal))
                {
                    row!.ProfileImage = null;
                    n++;
                }
            }

            return n;
        }

        /// <summary>
        /// The address of <paramref name="user"/>'s Jellyfin picture, <c>/Users/{id}/Images/Primary?tag=…</c>
        /// (anonymous in Jellyfin, as Homestead's own pictures are), or null when it has none.
        /// </summary>
        protected string? JellyfinPictureUrl(Jellyfin.Database.Implementations.Entities.User? user)
        {
            if (user?.ProfileImage == null) return null;
            try
            {
                var tag = _userManager.GetUserDto(user, string.Empty)?.PrimaryImageTag;
                return "/Users/" + user.Id.ToString("N") + "/Images/Primary"
                    + (string.IsNullOrEmpty(tag) ? string.Empty : "?tag=" + Uri.EscapeDataString(tag));
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>Jellyfin's per-user folder root, where an account's own picture is kept.</summary>
        internal static string? JellyfinUserFolder
            => (Plugin.Instance?.AppPaths as MediaBrowser.Controller.IServerApplicationPaths)?.UserConfigurationDirectoryPath;

        /// <summary>The stored master picture of <paramref name="profileId"/>, or null.</summary>
        /// <summary>1.1.18: the built-in cartoon colour of the profile's stored picture, or null.</summary>
        internal static string? CartoonColorOf(Guid profileId) => Auth.CartoonColors.Of(StoredPictureBytes(profileId));

        internal static byte[]? StoredPictureBytes(Guid profileId)
        {
            try
            {
                var found = FindImageFile(ProfileImageFolder, profileId.ToString(), false);
                return found == null ? null : System.IO.File.ReadAllBytes(found.Value.Path);
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// 1.1.1: after a picture is stored for <paramref name="userId"/>, a built-in
        /// avatar becomes its Jellyfin picture too (<see cref="Auth.JellyfinPictureSync"/>); after
        /// one is removed, a built-in Jellyfin picture goes with it. Someone's own photo stays.
        /// </summary>
        protected async Task SyncJellyfinPictureAsync(Guid userId, bool removed)
        {
            // The profile's synced choice, which the apps read: the avatar's id, or
            // "" for a letter, a removed picture or an uploaded photo ("use my picture").
            var bytes = removed ? null : StoredPictureBytes(userId);
            Auth.AvatarKeySync.WriteChoice(DisplayPreferences, userId, Auth.AvatarKeySync.OfferedIdOf(bytes) ?? string.Empty, Auth.AvatarKeySync.NowStamp(), _logger);

            if (removed)
            {
                await Auth.JellyfinPictureSync.ClearIfBuiltInAsync(_userManager, userId, _logger).ConfigureAwait(false);
                return;
            }

            if (bytes == null) return;
            await Auth.JellyfinPictureSync.ApplyAsync(_userManager, JellyfinUserFolder, userId, bytes, _logger).ConfigureAwait(false);
        }

        /// <summary>
        /// 1.1.2: what the apps are told of "Restricted profiles can request through
        /// Seerr": the administrator's setting, and only while Jellyfin Enhanced is installed and
        /// active; false otherwise.
        /// </summary>
        protected bool RestrictedMayRequestNow(PluginConfiguration? config)
            => config?.RestrictedMayRequest == true && JellyfinEnhancedActive(
                HttpContext?.RequestServices?.GetService(typeof(MediaBrowser.Common.Plugins.IPluginManager)) as MediaBrowser.Common.Plugins.IPluginManager);

        /// <summary>Whether Jellyfin Enhanced is installed and active (or waiting for a restart).</summary>
        internal static bool JellyfinEnhancedActive(MediaBrowser.Common.Plugins.IPluginManager? plugins)
            => (plugins?.Plugins ?? Array.Empty<MediaBrowser.Common.Plugins.LocalPlugin>()).Any(p =>
                p?.Manifest != null
                && (p.Manifest.Status == MediaBrowser.Model.Plugins.PluginStatus.Active || p.Manifest.Status == MediaBrowser.Model.Plugins.PluginStatus.Restart)
                && System.Text.RegularExpressions.Regex.IsMatch(p.Name ?? string.Empty, @"^\s*Jellyfin\s*Enhanced\s*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase));

        /// <summary>Jellyfin's display preferences, from the request's services (null outside a request).</summary>
        protected MediaBrowser.Controller.IDisplayPreferencesManager? DisplayPreferences
            => HttpContext?.RequestServices?.GetService(typeof(MediaBrowser.Controller.IDisplayPreferencesManager)) as MediaBrowser.Controller.IDisplayPreferencesManager;

        /// <summary>The key of a limit counted across the whole server.</summary>
        internal const string ServerWideKey = "server";

        /// <summary>
        /// The key an address is rate-limited under an IPv4 address
        /// as it is (an IPv4-mapped IPv6 address as its IPv4 form), an IPv6 address by its /64,
        /// because one host is routinely given a whole /64 and can use any address in it.
        /// </summary>
        internal static string AddressKey(IPAddress? address)
        {
            if (address == null) return "127.0.0.1";
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
            if (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6) return address.ToString();

            var bytes = address.GetAddressBytes();
            for (var i = 8; i < 16; i++) bytes[i] = 0;
            return new IPAddress(bytes).ToString() + "/64";
        }

        /// <summary>
        /// Streams an image from disk with a cache validator.
        /// <para>
        /// All four image endpoints did <c>File(System.IO.File.ReadAllBytes(path), type)</c>
        /// — the whole file onto the managed heap, per image, per request. The profile gate
        /// renders every avatar in the household at once, so opening it allocated all of
        /// them together; a 2 MB picture goes straight to the large object heap, which is
        /// not compacted by default. <c>PhysicalFile</c> hands the path to the server's
        /// <c>SendFileAsync</c>, which streams it without the copy.
        /// </para>
        /// <para>
        /// The validator is length plus last-write time rather than a hash of the content:
        /// hashing would mean reading the whole file to avoid reading the whole file. It
        /// changes whenever the image does, which is what a validator has to do. With it,
        /// a browser that already has the picture gets a 304 and no body at all — and these
        /// are re-requested constantly, because the gate is drawn on every page load.
        /// </para>
        /// <para>
        /// <c>private</c>, not <c>public</c>: the endpoints are anonymous so the gate can
        /// render before sign-in, but the images are one household's faces and have no
        /// business in a shared proxy cache.
        /// </para>
        /// </summary>
        protected ActionResult ImageFileResult(string path, string contentType)
        {
            FileInfo info;
            try
            {
                info = new FileInfo(path);
                if (!info.Exists) return NotFound();
            }
            catch (Exception ex)
            {
                // Deleted between being found and being served, or unreadable.
                _logger.LogWarning(ex, "Homestead: Could not stat image {Path}.", path);
                return NotFound();
            }

            var etag = new Microsoft.Net.Http.Headers.EntityTagHeaderValue(
                "\"" + info.Length.ToString("x", CultureInfo.InvariantCulture)
                + "-" + info.LastWriteTimeUtc.Ticks.ToString("x", CultureInfo.InvariantCulture) + "\"");

            Response.Headers["Cache-Control"] = "private, max-age=3600";
            // the stored type is the only reading of the bytes.
            Response.Headers["X-Content-Type-Options"] = "nosniff";

            // This overload answers If-None-Match and If-Modified-Since itself, so the 304
            // is handled by the framework rather than by a branch here that could drift.
            return PhysicalFile(path, contentType, info.LastWriteTimeUtc, etag);
        }

        // Bounds for both the server-wide limit and the per-account override. The lower bound
        // was already checked in one place and not the other; the upper bound was checked
        // nowhere, so the settings page happily saved 2,000,000,000 and the gate then tried to
        // lay out that many tiles. Anything above about a dozen is already past what the
        // "Who's Watching?" screen can show without scrolling on a TV.
        protected const int MinProfilesPerUser = 1;
        protected const int MaxProfilesPerUserLimit = 20;

        /// <summary>
        /// Null when <paramref name="value"/> is within bounds, otherwise the message to
        /// return. Says what the bound is: "must be between 1 and 20" tells an administrator
        /// what to type next, where "invalid value" sends them back to the documentation.
        /// </summary>
        protected static string? ValidateProfileLimit(int value) =>
            value < MinProfilesPerUser || value > MaxProfilesPerUserLimit
                ? $"Maximum profiles must be between {MinProfilesPerUser} and {MaxProfilesPerUserLimit}."
                : null;

        /// <summary>
        /// Minimum length of the emergency disable code. It is submitted without any
        /// authentication, so length is doing the work that a login would normally do; the
        /// rate limiter caps guessing at five an hour, but a short code would still fall.
        /// </summary>
        protected const int MinPanicCodeLength = 10;

        // ── Presentation-value validation ───────────────────────────────────────────
        // Avatar colours and image URLs are stored server-side and rendered on other
        // accounts' switcher screens via Homestead groups. They are validated here so a
        // hostile value can never reach the client in the first place; profiles.js
        // re-validates on render as defence in depth.

        private static readonly System.Text.RegularExpressions.Regex HexColorRegex =
            new("^#[0-9a-fA-F]{6}$", System.Text.RegularExpressions.RegexOptions.Compiled);

        internal const string DefaultAvatarColor = "#00A4DC";

        /// <summary>
        /// Library ids from a request, keeping the ones that are ids and dropping the rest.
        /// Null stays null: it means "inherit the master's libraries", which is not the same
        /// as an empty list. See <see cref="Models.CreateProfileRequest.EnabledFolders"/>.
        /// </summary>
        internal static List<Guid>? ParseFolderIds(IEnumerable<string>? ids)
        {
            if (ids == null) return null;

            return ids
                .Select(s => Guid.TryParse(s, out var g) ? g : Guid.Empty)
                .Where(g => g != Guid.Empty)
                .Distinct()
                .ToList();
        }

        /// <summary>Selected libraries on a new profile needs at least one.</summary>
        internal const string ChooseOneLibraryMessage = "Choose at least one library.";

        /// <summary>1.1.22: a rating field that is none of "none", "" or a score.</summary>
        internal const string NotAnAgeLimitMessage = "That isn't an age limit.";

        /// <summary>1.1.22: allLibraries and a library list in one request.</summary>
        internal const string BothLibraryChoicesMessage = "Send either allLibraries or enabledFolders, not both.";

        /// <summary>1.1.22: allLibraries: false with no list.</summary>
        internal const string NoLibraryChoiceMessage = "allLibraries: false needs an enabledFolders list.";

        /// <summary>
        /// The highest score taken as an age limit. Jellyfin 12.4's rating files go up to 1001
        /// (1000 for X and adult ratings, 1001 for banned or refused ones; checked 16 Dec), so the cap is well above that.
        /// </summary>
        internal const int MaxRatingScore = 10000;

        /// <summary>
        /// 1.1.22: reads a profile form's age limit. Null: not sent. "none" or "" (any
        /// case, spaces around): no limit. Digits only, 0 to <see cref="MaxRatingScore"/>: that score.
        /// Anything else is false, and the caller refuses it: it used to be read as "no limit", so
        /// a mistyped or unknown value removed a child's age limit.
        /// </summary>
        internal static bool TryReadRatingField(string? raw, out bool sent, out int? score)
        {
            sent = raw != null;
            score = null;
            if (raw == null) return true;
            var text = raw.Trim();
            if (text.Length == 0 || string.Equals(text, "none", StringComparison.OrdinalIgnoreCase)) return true;
            if (int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var value)
                && value <= MaxRatingScore)
            {
                score = value;
                return true;
            }

            return false;
        }

        /// <summary>
        /// a new profile's libraries. Null is All libraries (what every
        /// app sends by default, older ones included) and passes; a list is Selected
        /// libraries and needs at least one library the main account can see itself. An
        /// empty list, only junk, or only libraries out of the main account's reach used to
        /// create a profile that saw nothing. Missing age limits and types aren't refused:
        /// an older app's default can't be told from a choice, and the apps ask for them.
        /// </summary>
        internal static string? CheckCreateLibraries(List<string>? enabledFolders, ICollection<Guid> accessible)
        {
            if (enabledFolders == null) return null;
            var ids = ParseFolderIds(enabledFolders) ?? new List<Guid>();
            return ids.Any(accessible.Contains) ? null : ChooseOneLibraryMessage;
        }

        /// <summary>The longest name a household may give a profile.</summary>
        internal const int MaxProfileNameLength = 32;

        // The characters Jellyfin accepts in a username, since the name becomes part of one.
        private static readonly Regex ProfileNameRegex = new(@"^[\w\-'.@+ ]+$", RegexOptions.Compiled);

        /// <summary>
        /// Why a profile name cannot be used, or null when it can.
        /// <para>
        /// Nothing checked the name before. A null one threw a 500; an empty one created an
        /// account called <c>master_</c>; one with a character Jellyfin refuses in a
        /// username failed inside <c>CreateUserAsync</c> as a 500 with no message; and a
        /// long one went unchecked into every screen that shows it, other households'
        /// switchers included.
        /// </para>
        /// </summary>
        internal static string? ValidateProfileName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "Enter a name for the profile.";

            var trimmed = name.Trim();
            if (trimmed.Length > MaxProfileNameLength)
                return $"A profile name can be at most {MaxProfileNameLength} characters.";
            if (!ProfileNameRegex.IsMatch(trimmed))
                return "A profile name can use letters, numbers, spaces and - ' . _ @ +.";

            return null;
        }

        /// <summary>
        /// A new PIN, for a profile or the main account: exactly four ASCII digits. <c>char.IsDigit</c> also
        /// accepts every other script's digits, so a PIN could be saved that no television
        /// remote can type. Only new PINs are checked here: a stored PIN of another length
        /// still opens its profile until it is changed.
        /// </summary>
        internal static bool IsValidPin(string pin)
            => pin.Length == PinLength && pin.All(char.IsAsciiDigit);

        /// <summary>The length of every new PIN.</summary>
        internal const int PinLength = 4;

        /// <summary>The 400 text for a new PIN that is not exactly four digits.</summary>
        internal const string PinLengthMessage = "A PIN must be 4 digits.";

        /// <summary>the household PIN can be changed, never removed. The apps' wording.</summary>
        internal const string HouseholdPinRequiredMessage = "A household needs a PIN to approve changes to profiles.";

        /// <summary>The inactivity lock, in minutes: zero (off) to a day.</summary>
        internal static int ClampLockoutMinutes(int minutes) => Math.Clamp(minutes, 0, 24 * 60);

        /// <summary>
        /// Returns the colour if it is a plain 6-digit hex triplet, otherwise the default.
        /// Anything else could break out of the <c>style="..."</c> attribute it lands in.
        /// </summary>
        protected static string SanitizeAvatarColor(string? color)
            => !string.IsNullOrWhiteSpace(color) && HexColorRegex.IsMatch(color.Trim())
                ? color.Trim()
                : DefaultAvatarColor;

        // ── Image storage ───────────────────────────────────────────────────────────
        // Every stored image is written twice: a full-size master and a small thumbnail.
        // Both are produced by the browser's canvas before upload rather than resized here,
        // which keeps the plugin free of any image-processing dependency. The thumbnail is
        // what grids and switcher cards request — a picker showing twenty full-size avatars
        // would otherwise decode tens of megabytes of bitmap, which is enough to stall the
        // TV browsers this plugin explicitly supports.

        /// <summary>Suffix distinguishing the thumbnail file from its master.</summary>
        protected const string ThumbSuffix = "_t";

        /// <summary>
        /// Formats accepted from a data URL. The client re-encodes everything through a
        /// canvas, so this is the set it can emit, not the set a user may pick from — the
        /// browser decodes far more than this on the way in.
        /// <para>
        /// SVG is deliberately absent: it can carry script, and these files are served from
        /// the server's own origin.
        /// </para>
        /// </summary>
        private static readonly (string Mime, string Extension, string ContentType)[] StorableImageFormats =
        {
            ("image/png",  ".png",  "image/png"),
            ("image/webp", ".webp", "image/webp"),
            ("image/gif",  ".gif",  "image/gif"),
            ("image/jpeg", ".jpg",  "image/jpeg"),
        };

        /// <summary>All extensions this plugin may have written, newest scheme first.</summary>
        /// <summary>Most files one folder import will list. A guard against a folder of thousands.</summary>
        protected const int MaxScanFiles = 200;

        /// <summary>Largest file the folder import will hand to the browser to resize.</summary>
        protected const long MaxScanFileBytes = 25L * 1024 * 1024;

        protected static readonly string[] StorableImageExtensions = { ".jpg", ".png", ".webp", ".gif" };

        /// <summary>Maps a stored file extension back to a MIME type for the response.</summary>
        protected static string ContentTypeForExtension(string extension)
        {
            foreach (var f in StorableImageFormats)
                if (string.Equals(f.Extension, extension, StringComparison.OrdinalIgnoreCase)) return f.ContentType;
            return "application/octet-stream";
        }

        /// <summary>
        /// Decodes a <c>data:image/…;base64,…</c> payload. Returns null for anything that is
        /// not a well-formed, in-budget image in a format we are willing to store.
        /// </summary>
        protected (byte[] Bytes, string Extension)? DecodeImageDataUrl(string? dataUrl, string context)
        {
            if (string.IsNullOrEmpty(dataUrl) ||
                !dataUrl.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)) return null;

            var read = ReadImageDataUrl(dataUrl, MaxProfileImageBytes);
            if (read.Error != null)
            {
                var comma = dataUrl.IndexOf(',');
                var header = comma < 0 ? dataUrl : dataUrl.Substring(0, comma);
                _logger.LogWarning(
                    "Homestead: Rejected image for {Context} ('{Header}'): {Reason}",
                    context, header.Length > 64 ? header.Substring(0, 64) : header, read.Error);
                return null;
            }

            return (read.Bytes!, read.Extension!);
        }

        /// <summary>
        /// Reads a <c>data:image/…;base64,…</c> payload strictly:
        /// the header must be exactly <c>data:</c>, one of <see cref="StorableImageFormats"/>'
        /// types and <c>;base64</c>, nothing else; the bytes must start with that type's own
        /// signature (PNG, JPEG, GIF or WebP); and they must fit <paramref name="maxBytes"/>.
        /// It used to accept any header that merely contained a type's name, and took the bytes
        /// on trust. Answers the bytes and extension, or a reason.
        /// </summary>
        internal static (byte[]? Bytes, string? Extension, string? Error) ReadImageDataUrl(string? dataUrl, int maxBytes)
        {
            if (string.IsNullOrEmpty(dataUrl)) return (null, null, "Not a supported image.");
            var comma = dataUrl.IndexOf(',');
            if (comma < 0) return (null, null, "That image could not be read.");

            var header = dataUrl.Substring(0, comma);
            string? mime = null, extension = null;
            foreach (var f in StorableImageFormats)
            {
                if (string.Equals(header, "data:" + f.Mime + ";base64", StringComparison.OrdinalIgnoreCase))
                {
                    mime = f.Mime;
                    extension = f.Extension;
                    break;
                }
            }

            // Reject rather than defaulting. Falling back to .jpg would store
            // "data:image/svg+xml,<script>…" as a JPEG and then serve it as one — the format
            // is excluded precisely because these files come back from our own origin.
            if (mime == null) return (null, null, "Not a supported image.");

            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(dataUrl.Substring(comma + 1));
            }
            catch (FormatException)
            {
                return (null, null, "That image could not be read.");
            }

            if (bytes.Length > maxBytes) return (null, null, "That image is too large.");
            if (!HasImageSignature(mime, bytes)) return (null, null, "That image could not be read.");
            return (bytes, extension, null);
        }

        /// <summary>True when <paramref name="bytes"/> start with <paramref name="mime"/>'s file signature.</summary>
        internal static bool HasImageSignature(string mime, byte[] bytes)
        {
            static bool StartsWith(byte[] b, int at, params byte[] sig)
            {
                if (b.Length < at + sig.Length) return false;
                for (var i = 0; i < sig.Length; i++)
                    if (b[at + i] != sig[i]) return false;
                return true;
            }

            switch (mime.ToLowerInvariant())
            {
                case "image/png":
                    return StartsWith(bytes, 0, 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A);
                case "image/jpeg":
                    return StartsWith(bytes, 0, 0xFF, 0xD8, 0xFF);
                case "image/gif":
                    return StartsWith(bytes, 0, (byte)'G', (byte)'I', (byte)'F', (byte)'8', (byte)'7', (byte)'a')
                        || StartsWith(bytes, 0, (byte)'G', (byte)'I', (byte)'F', (byte)'8', (byte)'9', (byte)'a');
                case "image/webp":
                    return StartsWith(bytes, 0, (byte)'R', (byte)'I', (byte)'F', (byte)'F')
                        && StartsWith(bytes, 8, (byte)'W', (byte)'E', (byte)'B', (byte)'P');
                default:
                    return false;
            }
        }

        /// <summary>Removes every variant of a stored image, in both formats and both sizes.</summary>
        protected static void DeleteImageFiles(string folder, string baseName)
        {
            foreach (var ext in StorableImageExtensions)
            {
                foreach (var name in new[] { $"{baseName}{ext}", $"{baseName}{ThumbSuffix}{ext}" })
                {
                    var p = Path.Combine(folder, name);
                    if (System.IO.File.Exists(p)) System.IO.File.Delete(p);
                }
            }
        }

        /// <summary>
        /// Writes a master image and, when supplied, its thumbnail. Stale variants are
        /// cleared first so a format change cannot leave the previous file shadowing the new
        /// one. Returns the stored extension, or null if nothing was written.
        /// </summary>
        protected string? WriteImageFiles(string folder, string baseName, string? dataUrl, string? thumbDataUrl, string context)
        {
            var master = DecodeImageDataUrl(dataUrl, context);
            if (master == null) return null;

            Directory.CreateDirectory(folder);
            DeleteImageFiles(folder, baseName);

            System.IO.File.WriteAllBytes(Path.Combine(folder, $"{baseName}{master.Value.Extension}"), master.Value.Bytes);

            // A missing or unusable thumbnail is not fatal — the master is served in its
            // place. Falling back costs bandwidth; refusing the whole save would cost the
            // user their picture.
            var thumb = DecodeImageDataUrl(thumbDataUrl, context + " thumbnail");
            if (thumb != null)
            {
                System.IO.File.WriteAllBytes(
                    Path.Combine(folder, $"{baseName}{ThumbSuffix}{thumb.Value.Extension}"), thumb.Value.Bytes);
            }

            return master.Value.Extension;
        }

        /// <summary>
        /// Resolves a stored image on disk, preferring the thumbnail when one is asked for
        /// and falling back to the master when it does not exist.
        /// </summary>
        protected static (string Path, string ContentType)? FindImageFile(string folder, string baseName, bool wantThumb)
        {
            var names = wantThumb
                ? new[] { baseName + ThumbSuffix, baseName }
                : new[] { baseName };

            foreach (var name in names)
            {
                foreach (var ext in StorableImageExtensions)
                {
                    var p = Path.Combine(folder, $"{name}{ext}");
                    if (System.IO.File.Exists(p)) return (p, ContentTypeForExtension(ext));
                }
            }
            return null;
        }

        /// <summary>The directory holding per-profile avatar images.</summary>
        protected static string ProfileImageFolder => Path.Combine(
            Plugin.Instance?.AppPaths.DataPath ?? Path.GetTempPath(),
            "plugins", "Homestead");

        /// <summary>The directory holding the administrator's shared avatar library.</summary>
        protected static string AvatarLibraryFolder => Path.Combine(ProfileImageFolder, "avatars");

        /// <summary>
        /// True when the administrator has restricted profile pictures to the avatar library.
        /// Hiding the upload control is presentation; this is the rule.
        /// </summary>
        protected bool AreCustomAvatarsBlocked()
            => Plugin.Instance?.Configuration?.DisallowCustomAvatarUploads == true;

        /// <summary>
        /// Copies a library avatar to a profile, server-side, byte for byte.
        /// <para>
        /// This exists so the "only allow avatars from this library" setting can actually be
        /// enforced. Choosing a library picture normally means the client crops it and posts
        /// the result, which arrives looking exactly like any other upload — the server has no
        /// way to tell them apart. Passing the library id instead makes the choice verifiable:
        /// nothing is decoded, and the only bytes that can land are ones the administrator
        /// published. The cost is that a locked-down server gives up per-user cropping, which
        /// is a fair trade for a setting whose point is a consistent set.
        /// </para>
        /// </summary>
        /// <para>
        /// Answers (Url, Error), never a bare null: a null here was read by the callers as
        /// "no picture", so a library avatar that did not exist removed the one the profile
        /// had, with a 200 and no message (R-1108). Exactly one of the two is set.
        /// </para>
        protected (string? Url, string? Error) CopyLibraryAvatarToProfile(Guid profileId, string libraryAvatarId)
        {
            var error = CheckLibraryAvatar(libraryAvatarId);
            if (error != null) return (null, error);

            return CopyLibraryAvatar(libraryAvatarId, ProfileImageFolder, profileId.ToString())
                ? (PictureKeys.ImageUrl(profileId, PictureKeyFor(profileId), DateTime.UtcNow.Ticks), null)
                : (null, "That picture is no longer available.");
        }

        /// <summary>
        /// Why a library avatar can't be chosen, or null. Writes nothing, so a caller can
        /// refuse a request before it has changed anything else.
        /// </summary>
        protected string? CheckLibraryAvatar(string libraryAvatarId)
        {
            var config = Plugin.Instance?.Configuration;
            if (StarterAvatars.IsStarterId(libraryAvatarId))
            {
                return StarterAvatars.Find(libraryAvatarId) != null && StarterAvatars.Enabled(config)
                    ? null
                    : "No such avatar.";
            }

            var item = config?.AvatarLibrary.FirstOrDefault(a =>
                string.Equals(a.Id, libraryAvatarId, StringComparison.OrdinalIgnoreCase));
            if (item == null) return "No such avatar.";
            return FindImageFile(AvatarLibraryFolder, item.Id, false) == null ? "That picture is no longer available." : null;
        }

        /// <summary>
        /// Why a picture can't be saved for <paramref name="profileId"/>, or null. Writes
        /// nothing. The same rules <see cref="SaveProfileImage"/> applies, asked first so a
        /// request that would be refused is refused before anything else in it is done.
        /// </summary>
        protected string? CheckProfileImage(Guid profileId, string? input, string? currentImage)
        {
            if (string.IsNullOrEmpty(input)) return null;

            // Our own picture URL, and only this profile's: the unchanged current value, or
            // its address with a cache-buster. Anything else under the prefix was stored
            // unchecked, so a quote, "../" or another profile's URL could be written into
            // what is later rendered into an img src (R-1109).
            if (input.StartsWith(PictureKeys.ImagePrefix, StringComparison.OrdinalIgnoreCase))
            {
                return IsOwnImageUrl(profileId, input) || string.Equals(input, currentImage, StringComparison.Ordinal)
                    ? null
                    : "Not a supported image.";
            }

            if (AreCustomAvatarsBlocked()) return "This server only allows pictures from the avatar library.";
            // 1.1.10: no http(s) links: every household device and the
            // administrator's dashboard fetched them from wherever they pointed.
            if (!input.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)) return "Not a supported image.";

            // the same strict reading the save makes.
            return ReadImageDataUrl(input, MaxProfileImageBytes).Error;
        }

        /// <summary>
        /// This profile's own picture address: its id, and at most a key and a version.
        /// The key is not checked here; <see cref="SaveProfileImage"/> writes back the address
        /// with the row's real key, so a stale or made-up one is never stored.
        /// </summary>
        private static bool IsOwnImageUrl(Guid profileId, string url)
            => PictureKeys.TryParseImageUrl(url, out var parsed, out _, out _) && parsed == profileId;

        /// <summary>
        /// The picture key of <paramref name="profileId"/>'s row, or a new one when it has no row
        /// yet (a profile being created, a main account's first own row). A new key reaches the
        /// row from the address it is in, when the configuration is saved
        /// (<see cref="PictureKeys.EnsureAll"/>).
        /// </summary>
        protected static string PictureKeyFor(Guid profileId)
        {
            lock (ConfigLock)
            {
                return PictureKeys.KeyOf(Plugin.Instance?.Configuration?.Mappings, profileId) ?? PictureKeys.New();
            }
        }

        /// <summary>
        /// Copies a published library avatar to <paramref name="destFolder"/> under
        /// <paramref name="baseName"/>, master and thumbnail alike. Returns false when the id
        /// is unknown or nothing is on disk for it.
        /// </summary>
        protected bool CopyLibraryAvatar(string libraryAvatarId, string destFolder, string baseName)
        {
            var config = Plugin.Instance?.Configuration;

            // A starter avatar is written out of the assembly. One file, no thumbnail: at
            // 256px it already is thumbnail size, and FindImageFile falls back to the master.
            if (StarterAvatars.IsStarterId(libraryAvatarId))
            {
                var starter = StarterAvatars.Find(libraryAvatarId);
                if (starter == null || !StarterAvatars.Enabled(config))
                {
                    _logger.LogWarning(
                        "Homestead: Asked for starter avatar '{Avatar}', which is unknown or switched off.",
                        libraryAvatarId);
                    return false;
                }

                using var source = StarterAvatars.Open(starter.Value.Slug);
                if (source == null)
                {
                    _logger.LogWarning("Homestead: Starter avatar {Slug} is missing from the plugin assembly.", starter.Value.Slug);
                    return false;
                }

                // Copied beside the old picture first, and only swapped in once it is whole.
                // It used to delete the old one and then copy: a copy that failed halfway
                // left the profile with no picture at all (R-1108).
                Directory.CreateDirectory(destFolder);
                var stagedStarter = Path.Combine(destFolder, baseName + ".tmp");
                try
                {
                    using (var target = System.IO.File.Create(stagedStarter))
                    {
                        source.CopyTo(target);
                    }

                    DeleteImageFiles(destFolder, baseName);
                    System.IO.File.Move(stagedStarter, Path.Combine(destFolder, baseName + StarterAvatars.Extension), true);
                }
                finally
                {
                    if (System.IO.File.Exists(stagedStarter)) System.IO.File.Delete(stagedStarter);
                }
                return true;
            }

            var item = config?.AvatarLibrary.FirstOrDefault(a =>
                string.Equals(a.Id, libraryAvatarId, StringComparison.OrdinalIgnoreCase));
            if (item == null)
            {
                _logger.LogWarning(
                    "Homestead: Asked for library avatar '{Avatar}', which does not exist.",
                    libraryAvatarId);
                return false;
            }

            // Confirmed before anything is removed: a listed avatar whose file has gone
            // would otherwise clear the destination and leave the caller pointing at a
            // picture that no longer exists.
            if (FindImageFile(AvatarLibraryFolder, item.Id, false) == null)
            {
                _logger.LogWarning(
                    "Homestead: Library avatar {Avatar} is listed but has no file on disk.", item.Id);
                return false;
            }

            Directory.CreateDirectory(destFolder);

            // Every file is copied beside the old ones first and swapped in after, so a copy
            // that fails leaves the profile's current picture alone (R-1108).
            var staged = new List<(string Temp, string Final)>();
            try
            {
                foreach (var (suffix, wantThumb) in new[] { (string.Empty, false), (ThumbSuffix, true) })
                {
                    var source = FindImageFile(AvatarLibraryFolder, item.Id, wantThumb);
                    // FindImageFile falls back to the master when no thumbnail exists; only copy
                    // it into the thumbnail slot if it really is a distinct file.
                    if (source == null) continue;
                    if (wantThumb && !Path.GetFileNameWithoutExtension(source.Value.Path).EndsWith(ThumbSuffix, StringComparison.Ordinal))
                        continue;

                    var extension = Path.GetExtension(source.Value.Path);
                    var final = Path.Combine(destFolder, $"{baseName}{suffix}{extension}");
                    var temp = final + ".tmp";
                    System.IO.File.Copy(source.Value.Path, temp, true);
                    staged.Add((temp, final));
                }

                if (staged.Count == 0)
                {
                    _logger.LogWarning(
                        "Homestead: Library avatar {Avatar} is listed but has no file on disk.", item.Id);
                    return false;
                }

                DeleteImageFiles(destFolder, baseName);
                foreach (var (temp, final) in staged)
                {
                    System.IO.File.Move(temp, final, true);
                }
                return true;
            }
            finally
            {
                foreach (var (temp, _) in staged)
                {
                    if (System.IO.File.Exists(temp)) System.IO.File.Delete(temp);
                }
            }
        }

        /// <summary>
        /// Saves a profile's picture. Answers (Url, Error): an empty input is a deliberate
        /// removal and answers (null, null); a refusal answers (null, reason) and touches
        /// nothing. It used to answer a bare null for both, and the callers stored that
        /// straight into the profile, so a picture that was merely too large removed the
        /// one already there, with a 200 and no message (R-1108).
        /// </summary>
        protected (string? Url, string? Error) SaveProfileImage(
            Guid profileId, string? profileImageInput, string? thumbInput = null, string? currentImage = null)
        {
            var folder = ProfileImageFolder;

            if (string.IsNullOrEmpty(profileImageInput))
            {
                DeleteImageFiles(folder, profileId.ToString());
                return (null, null);
            }

            // Enforced by CheckProfileImage, not only by hiding the upload control, so a
            // hand-written request cannot walk around a setting the administrator is
            // relying on. A locked-down server accepts pictures solely through
            // CopyLibraryAvatarToProfile.
            var error = CheckProfileImage(profileId, profileImageInput, currentImage);
            if (error != null)
            {
                _logger.LogWarning("Homestead: Rejected a profile picture for {Id}: {Reason}", profileId, error);
                return (null, error);
            }

            // Our own address comes back with the row's key, whatever key it arrived with.
            if (profileImageInput.StartsWith(PictureKeys.ImagePrefix, StringComparison.OrdinalIgnoreCase))
            {
                return PictureKeys.TryParseImageUrl(profileImageInput, out var ownId, out _, out var version) && ownId == profileId
                    ? (PictureKeys.ImageUrl(profileId, PictureKeyFor(profileId), version ?? DateTime.UtcNow.Ticks), null)
                    : (profileImageInput, null);
            }

            try
            {
                var ext = WriteImageFiles(folder, profileId.ToString(), profileImageInput, thumbInput,
                    $"profile {profileId}");
                if (ext != null)
                {
                    // The cache-buster is what makes a changed picture appear immediately;
                    // without it browsers keep showing the previous one at the same URL.
                    return (PictureKeys.ImageUrl(profileId, PictureKeyFor(profileId), DateTime.UtcNow.Ticks), null);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Homestead: Failed to save image for {Id}.", profileId);
            }

            return (null, "That image could not be read.");
        }


        protected HashSet<Guid> GetMasterAccessibleFolders(UserPolicy masterPolicy)
            => MasterAccessibleFolders(_libraryManager, masterPolicy);

        /// <summary>Static so <see cref="Auth.ProfilePolicySync"/> can use it outside a request.</summary>
        internal static HashSet<Guid> MasterAccessibleFolders(ILibraryManager libraryManager, UserPolicy masterPolicy)
        {
            HashSet<Guid> masterAccessibleFolders;
            if (masterPolicy.EnableAllFolders)
            {
                masterAccessibleFolders = libraryManager.GetVirtualFolders()
                    .Select(f => Guid.TryParse(f.ItemId, out var id) ? id : Guid.Empty)
                    .Where(id => id != Guid.Empty)
                    .ToHashSet();
            }
            else
            {
                masterAccessibleFolders = (masterPolicy.EnabledFolders ?? Array.Empty<Guid>()).ToHashSet();
            }
            var masterBlocked = masterPolicy.BlockedMediaFolders ?? Array.Empty<Guid>();
            masterAccessibleFolders.ExceptWith(masterBlocked);
            return masterAccessibleFolders;
        }

        // ── Tag-based filtering ─────────────────────────────────────────────────────
        // Jellyfin enforces BlockedTags/AllowedTags in BaseItem.IsVisibleViaTags, matching
        // against an item's *inherited* tags (its own, plus every parent, plus the collection
        // folder). Tagging a series or a whole library therefore cascades to everything inside.

        /// <summary>
        /// Trims, drops blanks, and de-duplicates a tag list case-insensitively.
        /// Never returns null, so callers can treat "unset" and "empty" alike.
        /// </summary>
        protected static List<string> NormalizeTags(IEnumerable<string>? tags)
        {
            if (tags == null) return new List<string>();
            return tags
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .Select(t => t.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        /// <summary>
        /// Resolves the tag policy actually written to a sub-profile's Jellyfin user, clamped so
        /// the profile can never see more than its master.
        /// Blocked tags are additive (a sub-profile cannot unblock what the master blocks); the
        /// allow-list is intersected with the master's when the master has one, so a sub-profile
        /// can narrow it but never widen it.
        /// </summary>
        internal static (string[] Blocked, string[] Allowed) ResolveTagPolicy(
            UserPolicy masterPolicy,
            IEnumerable<string>? profileBlocked,
            IEnumerable<string>? profileAllowed)
        {
            var masterBlockedTags = NormalizeTags(masterPolicy.BlockedTags);
            var masterAllowedTags = NormalizeTags(masterPolicy.AllowedTags);

            var blocked = NormalizeTags(profileBlocked)
                .Concat(masterBlockedTags)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var allowed = NormalizeTags(profileAllowed);
            if (masterAllowedTags.Count > 0)
            {
                allowed = allowed.Count == 0
                    ? masterAllowedTags
                    : allowed.Where(t => masterAllowedTags.Contains(t, StringComparer.OrdinalIgnoreCase)).ToList();

                // None of the profile's allowed tags is allowed for its master any more. The
                // create/update endpoints refuse that up front, so this is a master whose
                // allow-list changed after the profile was set up.
                //
                // What the profile should see is what carries one of ITS tags AND one of the
                // master's, and Jellyfin's allow-list cannot say AND. This used to fall back to
                // the master's list, which shows the profile everything the master may see — a
                // profile limited to "Kids" under a master now limited to "Family" got all of
                // Family. Showing nothing is the answer that never shows too much. The tag says
                // why, for whoever opens the account in Dashboard -> Users, and editing the
                // profile asks for tags its master allows.
                if (allowed.Count == 0) allowed = new List<string> { NoAllowedTagMatches };
            }

            return (blocked.ToArray(), allowed.ToArray());
        }

        /// <summary>
        /// The allow-list written when none of a profile's allowed tags is still allowed for its
        /// master. No item carries it, so the profile sees nothing until it is edited.
        /// </summary>
        internal const string NoAllowedTagMatches = "Homestead: none of this profile's allowed tags are allowed for its main account";

        /// <summary>
        /// Validates a requested allow-list against the master's. Returns an error message when the
        /// request would leave the profile with nothing visible, otherwise null.
        /// </summary>
        protected string? ValidateAllowedTags(UserPolicy masterPolicy, IEnumerable<string>? profileAllowed)
        {
            var requested = NormalizeTags(profileAllowed);
            if (requested.Count == 0) return null;

            var masterAllowedTags = NormalizeTags(masterPolicy.AllowedTags);
            if (masterAllowedTags.Count == 0) return null;

            if (!requested.Any(t => masterAllowedTags.Contains(t, StringComparer.OrdinalIgnoreCase)))
            {
                return "None of the selected allowed tags are permitted by your account. "
                     + "A sub-profile can only narrow the tags you are allowed to see, not add new ones. "
                     + $"Your account allows: {string.Join(", ", masterAllowedTags)}.";
            }

            return null;
        }
    }
}
