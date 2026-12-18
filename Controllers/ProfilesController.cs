using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Jellyfin.Plugin.Homestead.Configuration;
using Jellyfin.Plugin.Homestead.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Jellyfin.Data.Queries;
using MediaBrowser.Controller.Devices;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Session;
using MediaBrowser.Model.Users;
using Microsoft.Extensions.Logging;
using MediaBrowser.Common.Net;
using System.Net;

namespace Jellyfin.Plugin.Homestead.Controllers
{

    [Route("plugins/homestead")]
    public class ProfilesController : ProfilesBaseController
    {
        public ProfilesController(
            IUserManager userManager,
            ISessionManager sessionManager,
            IDeviceManager deviceManager,
            ILibraryManager libraryManager,
            INetworkManager networkManager,
            ILogger<ProfilesController> logger)
            : base(userManager, sessionManager, deviceManager, libraryManager, networkManager, logger)
        {
        }


        [HttpGet("list")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        public ActionResult<IEnumerable<object>> GetProfiles()
        {
            _logger.LogDebug("Homestead: GetProfiles endpoint called.");

            var config = Plugin.Instance?.Configuration;
            if (config == null) return BadRequest("Plugin configuration missing.");

            // Resolve Master ID from caller claims context (preventing spoofing)
            var currentUserIdVal = GetCurrentUserId();
            if (currentUserIdVal == null)
            {
                return Unauthorized();
            }
            Guid currentUserId = currentUserIdVal.Value;

            // 1.1.2: the same value on every row; false without Jellyfin Enhanced.
            var mayRequest = RestrictedMayRequestNow(config);

            // every read counted, per account.
            var listKey = "list_" + currentUserId.ToString("N");
            if (!RateLimiter.ListReads.TryBegin(listKey))
            {
                return TooManyAttempts(RateLimiter.ListReads, listKey, "Too many requests.");
            }

            var currentMapping = config.Mappings.FirstOrDefault(m => m.ProfileUserId == currentUserId);
            Guid masterUserId = currentMapping != null ? currentMapping.MasterUserId : currentUserId;

            var masterUser = _userManager.GetUserById(masterUserId);
            if (masterUser == null) return NotFound("The household's main account wasn't found.");

            var remoteIp = HttpContext.Connection.RemoteIpAddress;
            bool isLocal = remoteIp != null && _networkManager.IsInLocalNetwork(remoteIp);

            // Homestead: only the caller's own household is listed;
            // other households are never offered. A sub-profile's token still gets the list
            // (names and pictures) so the web picker can draw, but CanOpen is true only on its
            // own tile: /switch refuses it everything else.
            bool callerIsProfile = IsSubProfileCaller(config.Mappings, currentUserId);
            var profileList = new List<object>();

            {
                var linkedId = masterUserId;
                var linkedUser = masterUser;

                var linkedMapping = config.Mappings.FirstOrDefault(m => m.ProfileUserId == linkedId);
                bool masterRequiresPin = linkedMapping != null && !string.IsNullOrEmpty(linkedMapping.PinHash)
                    && !CanSkipPin(linkedMapping, isLocal, LanBypassAllowed(config));

                profileList.Add(new
                {
                    ProfileUserId = linkedId,
                    ProfileName = linkedUser.Username,
                    AvatarInitial = string.IsNullOrEmpty(linkedUser.Username) ? "M" : linkedUser.Username.Substring(0, 1).ToUpper(),
                    AvatarColor = linkedMapping?.AvatarColor ?? "#00A4DC",
                    TransparentAvatar = linkedMapping?.TransparentAvatar ?? false,
                    RequiresPin = masterRequiresPin,
                    HasPin = !string.IsNullOrEmpty(linkedMapping?.PinHash),
                    IsMaster = true,
                    // Only so the PIN field can warn that this PIN opens an account which
                    // can reach server settings. Sent for masters only; a sub-profile is
                    // never created with administrator rights.
                    IsAdministrator = IsAdministratorAccount(linkedUser),
                    LockoutMinutes = linkedMapping?.LockoutMinutes ?? 5,
                    MaxSubProfiles = GetMaxProfilesForUser(linkedId, config),
                    BypassPinOnLocalNetwork = EffectiveBypass(linkedMapping, config),
                    LanPinBypassAllowed = LanBypassAllowed(config),
                    IsHomestead = false,
                    // Homestead: whether /switch would open this tile for the caller.
                    CanOpen = !callerIsProfile,
                    // 1.1.1: with no Homestead picture, the main account's Jellyfin
                    // picture, which is where the apps put its avatar.
                    ProfileImage = string.IsNullOrEmpty(linkedMapping?.ProfileImage)
                        ? JellyfinPictureUrl(linkedUser)
                        : linkedMapping!.ProfileImage,
                    MasterUserId = linkedId,
                    // 1.1.0: a main account is always Full.
                    ProfileType = ProfileTypes.Full,
                    // 1.1.2: the server's "Restricted profiles can request" setting.
                    RestrictedMayRequest = mayRequest,
                    // 1.1.22: POST update-partial exists (left-out fields unchanged).
                    SupportsPartialUpdate = true
                });

                {
                    // The profile's restrictions are for the edit form, which only its own
                    // master can open. The household's other profiles used to receive them
                    // too, device ids included.
                    bool ownerView = currentUserId == linkedId;

                    var mappingsSnapshot = config.Mappings.ToList();

                    // Add all shadow profiles for this master
                    var shadowProfiles = config.Mappings
                        .Where(m => m.MasterUserId == linkedId && m.ProfileUserId != linkedId)
                        .Select(m => (Row: m, Rules: EvaluateCallerSwitch(
                            mappingsSnapshot, currentUserId, m.ProfileUserId)))
                        // Mirror /switch exactly: a tile it would refuse is a door that does
                        // not open. Tiles a profile can't open stay listed, with CanOpen false.
                        .Where(x => !x.Rules.Unauthorized)
                        .Select(x => {
                            var m = x.Row;
                            bool requiresPin = !string.IsNullOrEmpty(m.PinHash)
                                && !CanSkipPin(m, isLocal, LanBypassAllowed(config));
                            return new
                            {
                                m.ProfileUserId,
                                m.ProfileName,
                                AvatarInitial = string.IsNullOrEmpty(m.ProfileName) ? "?" : m.ProfileName.Substring(0, 1).ToUpper(),
                                m.AvatarColor,
                                m.TransparentAvatar,
                                RequiresPin = requiresPin,
                                // Whether a PIN EXISTS, independent of whether one will be
                                // asked for right now. RequiresPin goes false on the LAN when
                                // BypassPinOnLocalNetwork is set, so the edit form cannot use
                                // it to decide if a PIN is configured — doing so made a saved
                                // PIN look like it had never been stored.
                                HasPin = !string.IsNullOrEmpty(m.PinHash),
                                IsMaster = false,
                                m.LockoutMinutes,
                                EnabledFolders = ownerView ? (m.EnabledFolders ?? new List<Guid>()) : new List<Guid>(),
                                AllLibraries = ownerView && m.AllLibraries,
                                BlockedTags = ownerView ? (m.BlockedTags ?? new List<string>()) : new List<string>(),
                                AllowedTags = ownerView ? (m.AllowedTags ?? new List<string>()) : new List<string>(),
                                BypassPinOnLocalNetwork = EffectiveBypass(m, config),
                                LanPinBypassAllowed = LanBypassAllowed(config),
                                IsHomestead = false,
                                // Homestead: whether /switch would open this tile for the
                                // caller. For a profile's token, only its own tile.
                                CanOpen = x.Rules.Forbidden == null,
                                ProfileImage = m.ProfileImage,
                                m.MasterUserId,
                                // Full or Restricted (1.1.1: a missing value is Full).
                                ProfileType = ProfileTypes.Of(m),
                                // 1.1.2: for its main account's form and for the
                                // profile itself, whose pages show them.
                                AllowedMenuItems = ownerView || m.ProfileUserId == currentUserId
                                    ? (m.AllowedMenuItems ?? new List<string>())
                                    : new List<string>(),
                                // 1.1.2: the server's setting, on every row.
                                RestrictedMayRequest = mayRequest,
                                // 1.1.22: POST update-partial exists (left-out fields unchanged).
                                SupportsPartialUpdate = true
                            };
                        });

                    profileList.AddRange(shadowProfiles);
                }
            }

            return Ok(profileList);
        }

        [HttpGet("libraries")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public ActionResult<IEnumerable<object>> GetLibraries()
        {
            var currentUserIdVal = GetCurrentUserId();
            if (currentUserIdVal == null)
            {
                return Unauthorized();
            }
            Guid currentUserId = currentUserIdVal.Value;

            var caller = _userManager.GetUserById(currentUserId);
            if (caller == null) return NotFound("Calling user not found.");

            var folders = _libraryManager.GetVirtualFolders();

            // Filter folders by caller's user policy
            var callerDto = _userManager.GetUserDto(caller, string.Empty);
            if (!callerDto.Policy.EnableAllFolders)
            {
                var enabled = callerDto.Policy.EnabledFolders ?? Array.Empty<Guid>();
                var blocked = callerDto.Policy.BlockedMediaFolders ?? Array.Empty<Guid>();
                folders = folders.Where(f => Guid.TryParse(f.ItemId, out var id) && enabled.Contains(id) && !blocked.Contains(id)).ToList();
            }

            // A library with no item id — never scanned, or its folder is gone — cannot be
            // granted to anybody, and listing it put an "undefined" checkbox in the form that
            // failed the whole create the moment it was ticked (issue #33).
            var libraries = folders
                .Where(f => Guid.TryParse(f.ItemId, out var parsed) && parsed != Guid.Empty)
                .Select(f => new
            {
                Id = f.ItemId,
                Name = f.Name,
                CollectionType = f.CollectionType
            });
            return Ok(libraries);
        }

        /// <summary>
        /// The rating limits the profile form offers: the server's Preferred metadata
        /// country's own ratings, one per age. See <see cref="RatingSystems"/> for why this
        /// does not just pass /Localization/ParentalRatings through.
        /// <para>
        /// The two services are asked for here rather than injected, so the controller's
        /// constructor — which every harness builds — does not change for one read-only
        /// route, and a server that cannot supply one still answers.
        /// </para>
        /// </summary>
        [HttpGet("ratings")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        public ActionResult<object> GetRatings()
        {
            if (GetCurrentUserId() == null) return Unauthorized();

            var services = HttpContext?.RequestServices;
            var localization = services?.GetService(typeof(MediaBrowser.Model.Globalization.ILocalizationManager));
            var serverConfig = services?.GetService(typeof(MediaBrowser.Controller.Configuration.IServerConfigurationManager))
                as MediaBrowser.Controller.Configuration.IServerConfigurationManager;
            var country = serverConfig?.Configuration?.MetadataCountryCode;

            var ratings = localization == null
                ? new List<RatingChoice>()
                : RatingSystems.ForCountry(localization.GetType().Assembly, country, _logger);

            return Ok(new { Country = country, Ratings = ratings });
        }

        [HttpPost("create")]
        [RequestSizeLimit(PictureRequestLimit)]
        [PictureBodyLimit(Picture = true)]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        public async Task<ActionResult<object>> CreateProfile([FromBody] CreateProfileRequest request)
        {
            var config = Plugin.Instance?.Configuration;
            if (config == null) return BadRequest("Plugin configuration missing.");

            var currentUserIdVal = GetCurrentUserId();
            if (currentUserIdVal == null)
            {
                return Unauthorized();
            }
            Guid currentUserId = currentUserIdVal.Value;

            var currentMapping = config.Mappings.FirstOrDefault(m => m.ProfileUserId == currentUserId);
            Guid masterUserId = currentMapping != null ? currentMapping.MasterUserId : currentUserId;

            if (currentUserId != masterUserId)
            {
                return Unauthorized(MainAccountOnlyMessage);
            }

            // 1.1.1.1 (owner's rule, as in the apps): an administrator outside a household
            // doesn't start one.
            if (IsAdministratorOutsideHousehold(config, currentUserId))
            {
                return Refuse(AdminNotHouseholdMessage, AdminNotHouseholdCode);
            }

            // 1.1.10: bounded before anything is checked or written.
            var boundsError = CheckProfileFormBounds(request.ProfileName, request.BlockedTags, request.AllowedTags,
                request.EnabledFolders, null, request.MaxParentalRating, request.ProfileImage, request.ProfileImageThumb,
                request.AvatarLibraryId, request.Pin, request.MasterPin, request.AvatarColor);
            if (boundsError != null) return BadRequest(boundsError);

            // The household PIN, whenever the main account has one (always;
            // there is no switch to turn it off).
            {
                var masterMapping = config.Mappings.FirstOrDefault(m => m.ProfileUserId == masterUserId);
                if (masterMapping != null && !string.IsNullOrEmpty(masterMapping.PinHash))
                {
                    if (!VerifyMasterPinLimited(request.MasterPin, masterMapping, config, out var pinRefusal))
                    {
                        return pinRefusal!;
                    }
                }
            }

            var nameError = ValidateProfileName(request.ProfileName);
            if (nameError != null) return BadRequest(nameError);

            // One creation at a time. The limit is counted before the account is created and
            // the mapping written after it, so two requests arriving together both counted
            // the same number and both got past a limit meant to stop the second.
            await CreateGate.WaitAsync().ConfigureAwait(false);
            try
            {
                return await CreateProfileCore(request, config, masterUserId, request.ProfileName.Trim())
                    .ConfigureAwait(false);
            }
            finally
            {
                CreateGate.Release();
            }
        }

        private static readonly System.Threading.SemaphoreSlim CreateGate = new(1, 1);

        private sealed class GateRelease : IDisposable
        {
            private System.Threading.SemaphoreSlim? _gate;
            public GateRelease(System.Threading.SemaphoreSlim gate) { _gate = gate; }
            public void Dispose() => System.Threading.Interlocked.Exchange(ref _gate, null)?.Release();
        }

        /// <summary>Waits for <see cref="CreateGate"/>; dispose the result to release it.</summary>
        private static async Task<IDisposable> EnterHouseholdGateAsync()
        {
            await CreateGate.WaitAsync().ConfigureAwait(false);
            return new GateRelease(CreateGate);
        }

        private async Task<ActionResult<object>> CreateProfileCore(
            CreateProfileRequest request, PluginConfiguration config, Guid masterUserId, string profileName)
        {
            var masterUser = _userManager.GetUserById(masterUserId);
            if (masterUser == null) return NotFound("The household's main account wasn't found.");

            // Enforce max profiles limit
            var maxProfiles = GetMaxProfilesForUser(masterUserId, config);
            var existingCount = config.Mappings.Count(m => m.MasterUserId == masterUserId && m.ProfileUserId != masterUserId);
            if (existingCount >= maxProfiles)
            {
                return BadRequest($"Maximum profile limit of {maxProfiles} reached.");
            }

            // 1.1.0: Full or Restricted, or nothing (Restricted).
            if (!string.IsNullOrWhiteSpace(request.ProfileType) && !ProfileTypes.IsKnown(request.ProfileType))
            {
                return BadRequest(ProfileTypeMessage);
            }

            // PIN validation: exactly 4 ASCII digits
            if (!string.IsNullOrEmpty(request.Pin))
            {
                if (!IsValidPin(request.Pin))
                {
                    return BadRequest(PinLengthMessage);
                }
            }

            // Reject an allow-list that shares no tags with the master's, which would leave the
            // profile with an empty library. Checked before the user is created so we don't
            // leave a half-built account behind.
            var masterPolicyNow = _userManager.GetUserDto(masterUser, string.Empty).Policy;
            var allowedTagsError = ValidateAllowedTags(masterPolicyNow, request.AllowedTags);
            if (allowedTagsError != null)
            {
                return BadRequest(allowedTagsError);
            }

            // Selected libraries needs one the main account has.
            // 1.1.22: a rating that isn't one is refused, not read as no limit.
            if (!TryReadRatingField(request.MaxParentalRating, out _, out _)) return BadRequest(NotAnAgeLimitMessage);
            var librariesError = CheckCreateLibraries(request.EnabledFolders, GetMasterAccessibleFolders(masterPolicyNow));
            if (librariesError != null)
            {
                return BadRequest(librariesError);
            }

            // A picture that would be refused is refused now, before the account exists,
            // rather than after it: it used to be dropped silently and the profile made
            // without one (R-1108).
            var pictureError = !string.IsNullOrEmpty(request.AvatarLibraryId)
                ? CheckLibraryAvatar(request.AvatarLibraryId)
                : CheckProfileImage(Guid.Empty, request.ProfileImage, null);
            if (pictureError != null) return BadRequest(pictureError);

            // profile-name rule: profile names must differ only inside one household.
            if (ProfileNaming.NameTakenInHousehold(config.Mappings, masterUserId, masterUser.Username, profileName, null))
            {
                return BadRequest(ProfileNaming.AlreadyHaveMessage(profileName));
            }

            // profile-name rule: the hidden account's username never causes a refusal; a free one is found.
            var takenUsernames = new HashSet<string>(
                GetAllUsers().Select(u => u.Username), StringComparer.OrdinalIgnoreCase);
            string systemUsername = ProfileNaming.ChooseUsername(
                masterUser.Username, profileName, takenUsernames.Contains);

            // Create the hidden account, set a strong random password on it, apply the
            // inherited policy and only then write the mapping. Every step fails closed. If any of
            // them fails, the half-created account is deleted, no mapping is written and the
            // caller gets an error.
            string securePassword = NewProfilePassword();
            List<Guid> validatedFolders = new List<Guid>();
            Auth.InheritedLimits.Outcome? createdLimits = null;
            GivenAudioSettings? givenAudio = null;
            var profileBlockedTags = NormalizeTags(request.BlockedTags);
            var profileAllowedTags = NormalizeTags(request.AllowedTags);

            var outcome = await ProfileAccountProvisioner.CreateAsync(
                _userManager,
                systemUsername,
                securePassword,
                async targetUser =>
                {
                    // Fetch master user's details for inheritance
                    var masterUserDto = _userManager.GetUserDto(masterUser, string.Empty);
                    var masterPolicy = masterUserDto.Policy;
                    var masterConfig = masterUserDto.Configuration;

                    // Build target policy from the newly created Jellyfin user so required provider
                    // fields (e.g. AuthenticationProviderId) are preserved. Jellyfin 10.11 enforces
                    // AuthenticationProviderId as NOT NULL, so using new UserPolicy() would leave it
                    // null and cause UpdatePolicyAsync to throw. (Fix by PepeTechs, PR #6)
                    var targetUserDto = _userManager.GetUserDto(targetUser, string.Empty);
                    var targetPolicy = targetUserDto.Policy;
                    var newAccountLimits = Auth.ProfilePolicySync.LimitsOf(targetPolicy);
                    CopyUserPolicy(masterPolicy, targetPolicy, targetUser.Id);
                    targetPolicy.IsAdministrator = false;
                    targetPolicy.IsHidden = true;
                    targetPolicy.IsDisabled = false;

                    // The requested rating, never above the master's.
                    if (!string.IsNullOrEmpty(request.MaxParentalRating) && int.TryParse(request.MaxParentalRating, out var rating))
                    {
                        targetPolicy.MaxParentalRating = rating;
                        targetPolicy.MaxParentalSubRating = null;
                    }
                    (targetPolicy.MaxParentalRating, targetPolicy.MaxParentalSubRating) = ClampRating(
                        targetPolicy.MaxParentalRating, targetPolicy.MaxParentalSubRating,
                        masterPolicy.MaxParentalRating, masterPolicy.MaxParentalSubRating);

                    // unrated-items block: the five inherited limits, worked out as every sync does, so a profile
                    // with an age limit below R18 blocks every kind of unrated item from its first second.
                    // Recorded on the mapping below, so the first sync reads the block as
                    // Homestead's own write and drops it again when the limit is removed.
                    createdLimits = Auth.InheritedLimits.Resolve(
                        Auth.ProfilePolicySync.LimitsOf(masterPolicy), newAccountLimits, null, null,
                        ageLimited: Auth.InheritedLimits.BlocksUnrated(targetPolicy.MaxParentalRating));
                    ApplyLimits(targetPolicy, createdLimits.Applied);

                    // Tag-based filtering. Stored on the mapping as the profile's own lists; the master's
                    // tags are merged in here and re-merged on every switch.
                    var (resolvedBlockedTags, resolvedAllowedTags) =
                        ResolveTagPolicy(masterPolicy, profileBlockedTags, profileAllowedTags);
                    targetPolicy.BlockedTags = resolvedBlockedTags;
                    targetPolicy.AllowedTags = resolvedAllowedTags;

                    // Library folder filtering (propagate master blocks)
                    if (request.EnabledFolders != null)
                    {
                        var masterAccessible = GetMasterAccessibleFolders(masterPolicy);
                        validatedFolders = (ParseFolderIds(request.EnabledFolders) ?? new List<Guid>()).Where(id => masterAccessible.Contains(id)).ToList();

                        targetPolicy.EnableAllFolders = false;
                        targetPolicy.EnabledFolders = validatedFolders.ToArray();

                        var allFolders = _libraryManager.GetVirtualFolders();
                        var blockedMediaFolders = allFolders
                            .Select(f => Guid.TryParse(f.ItemId, out var id) ? id : Guid.Empty)
                            .Where(id => id != Guid.Empty && !validatedFolders.Contains(id))
                            .ToArray();

                        var masterBlocked = masterPolicy.BlockedMediaFolders ?? Array.Empty<Guid>();
                        targetPolicy.BlockedMediaFolders = blockedMediaFolders.Union(masterBlocked).ToArray();
                    }
                    else
                    {
                        // Inherit blocked libraries and folder accessibility from master user
                        targetPolicy.EnableAllFolders = masterPolicy.EnableAllFolders;
                        targetPolicy.EnabledFolders = masterPolicy.EnabledFolders;
                        targetPolicy.BlockedMediaFolders = masterPolicy.BlockedMediaFolders;

                        var masterAccessible = GetMasterAccessibleFolders(masterPolicy);
                        validatedFolders = masterAccessible.ToList();
                    }

                    // Clone general non-admin user configurations. Audio sync (1.0.5): both audio values
                    // are the main account's, and recorded on the row as given (below), so the
                    // profile follows the main account until it changes them itself.
                    var targetConfig = Auth.AudioSettingsSync.NewProfileConfiguration(masterConfig);
                    givenAudio = Auth.AudioSettingsSync.ToRecord(Auth.AudioSettingsSync.Of(targetConfig));

                    // Persist the policy and configuration settings to the database
                    await _userManager.UpdatePolicyAsync(targetUser.Id, targetPolicy).ConfigureAwait(false);
                    await _userManager.UpdateConfigurationAsync(targetUser.Id, targetConfig).ConfigureAwait(false);
                },
                targetUser =>
                {
                    lock (ConfigLock)
                    {
                        var row = new ProfileMapping
                        {
                            ProfileUserId = targetUser.Id,
                            MasterUserId = masterUserId,
                            ProfileName = profileName,
                            PinHash = HashPin(request.Pin),
                            AvatarColor = SanitizeAvatarColor(request.AvatarColor),
                            TransparentAvatar = request.TransparentAvatar ?? false,
                            // The type sent (the web form always sends one); none sent stays
                            // none, which reads as Full.
                            ProfileType = ProfileTypes.IsKnown(request.ProfileType) ? ProfileTypes.Normalize(request.ProfileType) : null,
                            LockoutMinutes = ClampLockoutMinutes(request.LockoutMinutes ?? 5),
                            // Store the selected libraries as the plugin's own ground truth
                            EnabledFolders = validatedFolders,
                            // Nothing ticked means every library the master has, then and later.
                            AllLibraries = request.EnabledFolders == null,
                            // What was just written to the account, when it was a list. Without it the
                            // next sign-in would read this write as an administrator's change (R-1042).
                            LastAppliedFolders = request.EnabledFolders != null ? validatedFolders.ToList() : null,
                            BlockedTags = profileBlockedTags,
                            AllowedTags = profileAllowedTags,
                            // unrated-items block: what was just written, so the first sync can tell it from an
                            // administrator's change (see InheritedLimits).
                            OwnLimits = createdLimits?.Own,
                            LastAppliedLimits = createdLimits?.Applied,
                            // The audio settings just given from the main account.
                            LastGivenAudio = givenAudio,
                            BypassPinOnLocalNetwork = request.BypassPinOnLocalNetwork ?? false,
                            ProfileImage = !string.IsNullOrEmpty(request.AvatarLibraryId)
                                ? CopyLibraryAvatarToProfile(targetUser.Id, request.AvatarLibraryId).Url
                                : SaveProfileImage(targetUser.Id, request.ProfileImage, request.ProfileImageThumb).Url
                        };
                        // 1.1.18: a built-in cartoon's colour is Homestead's, whatever was sent.
                        var cartoon = string.IsNullOrEmpty(row.ProfileImage) ? null : CartoonColorOf(targetUser.Id);
                        if (cartoon != null)
                        {
                            row.AvatarColor = cartoon;
                            row.TransparentAvatar = false; // cartoons are opaque
                        }

                        config.Mappings.Add(row);
                        try
                        {
                            Plugin.Instance?.SaveConfiguration();
                        }
                        catch
                        {
                            // Fail closed: the account is about to be removed, so its row goes too.
                            config.Mappings.Remove(row);
                            throw;
                        }
                    }
                },
                _logger,
                // signs out anything that signed in to the account
                // while it had no password, once its mapping makes it a refused profile account.
                targetUser => Auth.AccountSignOut.EverywhereAsync(_sessionManager, _deviceManager, targetUser.Id, _logger)).ConfigureAwait(false);

            if (!outcome.Succeeded)
            {
                if (outcome.LeftoverId is Guid leftover)
                {
                    // Profile retirement: a half-made account that could not be
                    // deleted has no row; keep it refused, turned off and signed out.
                    try
                    {
                        lock (ConfigLock)
                        {
                            Auth.ProfileRetirement.Record(config, new[] { leftover });
                            Plugin.Instance?.SaveConfiguration();
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Homestead: could not record the half-made account {UserId} as retired.", leftover);
                    }

                    await Auth.ProfileRetirement.EnforceAsync(_userManager, _sessionManager, new[] { leftover }, _logger).ConfigureAwait(false);
                }

                return StatusCode(StatusCodes.Status500InternalServerError, outcome.Error);
            }

            // 1.1.1: a built-in avatar is the account's Jellyfin picture too.
            await SyncJellyfinPictureAsync(outcome.User!.Id, removed: false).ConfigureAwait(false);

            return Ok(new
            {
                ProfileUserId = outcome.User!.Id,
                ProfileName = profileName
            });
        }

        /// <summary>
        /// 256 bits from the system CSPRNG, hex-encoded. Nobody keeps it: a profile is only
        /// ever entered through /switch. Homestead.
        /// </summary>
        internal static string NewProfilePassword()
            => Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));

        [HttpPost("delete")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public async Task<ActionResult> DeleteProfile([FromBody] DeleteProfileRequest request)
        {
            var config = Plugin.Instance?.Configuration;
            if (config == null) return BadRequest("Plugin configuration missing.");

            var currentUserIdVal = GetCurrentUserId();
            if (currentUserIdVal == null)
            {
                return Unauthorized();
            }
            Guid currentUserId = currentUserIdVal.Value;

            var currentMapping = config.Mappings.FirstOrDefault(m => m.ProfileUserId == currentUserId);
            Guid masterUserId = currentMapping != null ? currentMapping.MasterUserId : currentUserId;

            if (currentUserId != masterUserId)
            {
                return Unauthorized(MainAccountOnlyMessage);
            }

            if (request.ProfileId == masterUserId)
            {
                return BadRequest("The household's main account can't be deleted here.");
            }

            // Verify Master PIN if master profile has a PIN
            var masterMapping = config.Mappings.FirstOrDefault(m => m.ProfileUserId == masterUserId);
            if (masterMapping != null && !string.IsNullOrEmpty(masterMapping.PinHash))
            {
                if (!VerifyMasterPinLimited(request.MasterPin, masterMapping, config, out var pinRefusal))
                {
                    return pinRefusal!;
                }
            }

            var mapping = config.Mappings.FirstOrDefault(m => m.ProfileUserId == request.ProfileId);
            if (mapping == null) return NotFound("Profile not found.");

            // Verify mapping ownership
            if (mapping.MasterUserId != masterUserId)
            {
                return Unauthorized("Unauthorized profile deletion attempt.");
            }

            // Delete underlying native system user.
            // Track whether the Jellyfin user was fully removed so we know whether
            // to remove the plugin mapping (if deletion failed we keep the mapping
            // so the ghost account remains visible and manageable in the dashboard).
            bool userFullyDeleted = false;
            var targetUser = _userManager.GetUserById(request.ProfileId);
            if (targetUser != null)
            {
                try
                {
                    // Terminate all active sessions for this profile user BEFORE calling
                    // DeleteUserAsync. Jellyfin throws an InvalidOperationException when you
                    // try to delete an account that still has a live session, which was the
                    // root cause of users seeing deletion always fail.
                    try
                    {
                        var activeSessions = _sessionManager.Sessions
                            .Where(s => s.UserId == request.ProfileId)
                            .ToList();
                        // Revoke each session's token so Jellyfin considers them dead.
                        // This prevents DeleteUserAsync from throwing due to an active session.
                        foreach (var session in activeSessions)
                        {
                            try
                            {
                                await _sessionManager.RevokeUserTokens(request.ProfileId, null).ConfigureAwait(false);
                                break; // RevokeUserTokens revokes ALL tokens for the user; no need to loop
                            }
                            catch (Exception sessionEx)
                            {
                                _logger.LogDebug(sessionEx,
                                    "Homestead: Could not revoke tokens before deleting user {UserId}.",
                                    request.ProfileId);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(ex,
                            "Homestead: Session enumeration failed before deleting {UserId}; attempting deletion anyway.",
                            request.ProfileId);
                    }

                    await _userManager.DeleteUserAsync(targetUser.Id).ConfigureAwait(false);
                    userFullyDeleted = true;
                }
                catch (Exception ex)
                {
                    // Best-effort fallback: disable the account so it cannot log in,
                    // but keep the plugin mapping so the admin can see and retry later.
                    _logger.LogError(ex,
                        "Homestead: Error deleting Jellyfin user {UserId}. " +
                        "Disabling the account as a fallback — the plugin mapping is PRESERVED " +
                        "so the profile remains visible in the dashboard for retry.",
                        targetUser.Id);
                    try
                    {
                        var targetUserDto = _userManager.GetUserDto(targetUser, string.Empty);
                        var targetPolicy = targetUserDto.Policy;
                        targetPolicy.IsDisabled = true;
                        await _userManager.UpdatePolicyAsync(targetUser.Id, targetPolicy).ConfigureAwait(false);
                    }
                    catch (Exception updateEx)
                    {
                        _logger.LogError(updateEx, "Homestead: Failed to disable underlying user {UserId} as fallback.", targetUser.Id);
                    }
                    // Return an error so the UI knows deletion did not fully complete.
                    return StatusCode(StatusCodes.Status500InternalServerError,
                        "Profile could not be fully deleted. The account has been disabled. " +
                        "Retry deletion after restarting Jellyfin.");
                }
            }
            else
            {
                // Underlying Jellyfin user already gone — treat as a clean delete.
                userFullyDeleted = true;
            }

            if (userFullyDeleted)
            {
                // Clean up static profile image if any
                SaveProfileImage(request.ProfileId, null);

                lock (ConfigLock)
                {
                    var mappingToRemove = config.Mappings.FirstOrDefault(m => m.ProfileUserId == request.ProfileId);
                    if (mappingToRemove != null)
                    {
                        config.Mappings.Remove(mappingToRemove);
                        Plugin.Instance?.SaveConfiguration();
                    }
                }
            }

            return Ok();
        }

        [HttpPost("switch")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public async Task<ActionResult<object>> SwitchProfile([FromBody] SwitchProfileRequest request)
        {
            // Switching is the click users perceive as "loading the home screen", so the
            // per-stage cost is logged at Debug. Enable debug logging for Jellyfin.Plugin.Homestead to
            // see which stage is responsible when a switch feels slow.
            var sw = System.Diagnostics.Stopwatch.StartNew();
            long tAuth = 0, tPolicy = 0, tSession = 0;

            var config = Plugin.Instance?.Configuration;
            if (config == null) return BadRequest("Plugin configuration missing.");

            // Master user is always valid. If no mapping exists for master, check if request is master user ID.
            var currentUserIdVal = GetCurrentUserId();
            if (currentUserIdVal == null)
            {
                return Unauthorized();
            }
            Guid currentUserId = currentUserIdVal.Value;

            var currentMapping = config.Mappings.FirstOrDefault(m => m.ProfileUserId == currentUserId);

            // Homestead: only the main account opens profiles. A
            // sub-profile's token may reopen only itself (with its own PIN); it can never
            // reach its main account or a sibling, PIN or not.
            if (IsRefusedProfileCaller(currentMapping, currentUserId, request.ProfileId))
            {
                _logger.LogWarning(
                    "Homestead: refused a switch from sub-profile {Caller} into {Target}: only the main account can open profiles.",
                    currentUserId, request.ProfileId);
                return Refuse(MainAccountRequiredMessage, MainAccountRequiredCode);
            }

            // A sub-profile reopening itself belongs to its main account's household.
            Guid callerMasterUserId = currentMapping?.MasterUserId is Guid owner && owner != Guid.Empty ? owner : currentUserId;

            ProfileMapping? mapping = config.Mappings.FirstOrDefault(m => m.ProfileUserId == request.ProfileId);

            var remoteIp = HttpContext.Connection.RemoteIpAddress;
            bool isLocal = remoteIp != null && _networkManager.IsInLocalNetwork(remoteIp);
            var ip = remoteIp?.ToString() ?? "127.0.0.1";

            // Who may enter what, decided in one place for /switch, /verify-pin and /list.
            var rules = EvaluateCallerSwitch(config.Mappings, currentUserId, request.ProfileId);
            if (rules.Forbidden != null)
            {
                _logger.LogWarning(
                    "Homestead: refused a switch from {Caller} into {Target}: {Reason}",
                    currentUserId, request.ProfileId, rules.Forbidden);
                return Refuse(rules.Forbidden, rules.ForbiddenCode ?? MainAccountRequiredCode);
            }

            if (rules.Unauthorized)
            {
                return Unauthorized("Unauthorized profile switch attempt.");
            }

            var rateLimitKey = $"{ip}_{request.ProfileId}";

            // Verify PIN if set
            var pinHashToCheck = mapping?.PinHash;
            if (!string.IsNullOrEmpty(pinHashToCheck))
            {
                bool bypass = CanSkipPin(mapping, isLocal, LanBypassAllowed(config));

                if (bypass)
                {
                    // Logged so an administrator can confirm the bypass only ever fires for
                    // genuinely local clients. Behind a reverse proxy that is NOT listed in
                    // Jellyfin's Known Proxies, every request arrives with the proxy's address
                    // and would therefore look local — this line is how that shows up.
                    _logger.LogInformation(
                        "Homestead: PIN skipped for profile {Profile} — client {Ip} was classified " +
                        "as local by Jellyfin's network settings.",
                        request.ProfileId, ip);
                }
                else
                {
                    var limited = BeginPinAttempt(rateLimitKey, request.ProfileId);
                    if (limited != null) return limited;

                    // mapping is non-null here — pinHashToCheck came from it.
                    if (!VerifyPinAndUpgrade(request.Pin, mapping!, config))
                    {
                        LogWrongPin(request.ProfileId, "switch");
                        return BadRequest("Invalid PIN code.");
                    }

                    // only a PIN that was checked and right starts the counts again.
                    EndPinAttempt(rateLimitKey, request.ProfileId);
                }
            }

            tAuth = sw.ElapsedMilliseconds;

            var targetUser = _userManager.GetUserById(request.ProfileId);
            if (targetUser == null) return NotFound("Underlying system user missing.");

            // An account turned off in Dashboard -> Users stays off. AuthenticateDirect does
            // not check IsDisabled at all, and the block below used to write
            // IsDisabled = false on every switch into a sub-profile, so disabling a profile's
            // account was undone the next time anyone picked it. That included the account
            // the delete route disables as its fallback "so it cannot log in".
            if (_userManager.GetUserDto(targetUser, string.Empty).Policy?.IsDisabled == true)
            {
                _logger.LogWarning(
                    "Homestead: refused a switch into {ProfileId}, whose account is disabled.",
                    request.ProfileId);
                return BadRequest("This profile's account is turned off on the server.");
            }

            // Nor does turning off the main account: a profile's own account is never the one
            // that was turned off, so its profiles stayed enterable (R-1135).
            if (MainAccountDisabled(_userManager, mapping))
            {
                _logger.LogWarning(
                    "Homestead: refused a switch into {ProfileId}, whose main account is disabled.",
                    request.ProfileId);
                return BadRequest("This profile's main account is turned off on the server.");
            }

            // Inherit/synchronize streaming policies and configurations from master user dynamically during switch
            var targetMasterUserId = mapping != null ? mapping.MasterUserId : request.ProfileId;
            var masterUser = _userManager.GetUserById(targetMasterUserId);

            // Only a genuine sub-profile inherits. See ShouldInheritMasterPolicy for what
            // this did to a main account when it ran there (issue #27): it cleared the
            // account's library access permanently, demoted an administrator, and hid them.
            // The work itself is shared with every other sign-in; see ProfilePolicySync.
            if (masterUser != null && ShouldInheritMasterPolicy(mapping, targetUser.Id, callerMasterUserId))
            {
                await Auth.ProfilePolicySync.ApplyAsync(_userManager, _libraryManager, _logger, targetUser.Id)
                    .ConfigureAwait(false);
            }

            var client = GetAuthorizationParameter("Client");
            var device = GetAuthorizationParameter("Device");
            var deviceId = GetAuthorizationParameter("DeviceId");
            var version = GetAuthorizationParameter("Version");

            // Jellyfin 10.11+ requires App, DeviceName, DeviceId, AppVersion to be non-null/non-empty.
            // Provide safe fallbacks in case the Authorization header couldn't be parsed.
            var authRequest = new AuthenticationRequest
            {
                // UserId must be set. Without it SessionManager falls back to a username
                // lookup, and any miss surfaces as "Invalid username or password entered."
                // even though AuthenticateDirect never checks a password (issue #15).
                UserId = targetUser.Id,
                Username = targetUser.Username,
                RemoteEndPoint = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "127.0.0.1",
                App = !string.IsNullOrEmpty(client) ? client : "JellyfinWeb",
                DeviceName = !string.IsNullOrEmpty(device) ? device : "Profiles Plugin",
                DeviceId = !string.IsNullOrEmpty(deviceId) ? deviceId : ("profiles-" + targetUser.Id.ToString("N")[..8]),
                AppVersion = !string.IsNullOrEmpty(version) ? version : "1.0.0"
            };
            tPolicy = sw.ElapsedMilliseconds;

            // The profile's earlier sessions on this same device go first. Jellyfin counts
            // them against MaxActiveSessions before it replaces any, so they made the switch
            // fail and the page reload into the picker in a loop (issue #41).
            // Best effort: if this fails, the switch goes ahead as it did before.
            try
            {
                await Auth.SameDeviceSessions.EndAsync(_sessionManager, _deviceManager, ReadConfigSnapshot(),
                    targetUser.Id, authRequest.DeviceId, _logger).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Homestead: could not end {User}'s earlier sessions on this device.", targetUser.Username);
            }

            // Authenticate directly bypassing password check (securely validated caller + PIN validation)
            // Never let this throw past us: Jellyfin's exception middleware turns these into a 401,
            // and the client reads a 401 as "the caller's session expired" and signs the master out.
            MediaBrowser.Controller.Authentication.AuthenticationResult session;
            try
            {
                session = await _sessionManager.AuthenticateDirect(authRequest).ConfigureAwait(false);
            }
            catch (MediaBrowser.Controller.Net.SecurityException ex)
            {
                _logger.LogWarning(ex, "Homestead: Session creation refused for {User}.", targetUser.Username);
                var reason = ex.Message.Contains("device", StringComparison.OrdinalIgnoreCase)
                    ? "This profile isn't allowed on this device."
                    : "This profile has too many active sessions.";
                return BadRequest(reason);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Homestead: Could not create a session for {User}.", targetUser.Username);
                return BadRequest("Couldn't sign in to that profile. Check the server log.");
            }

            tSession = sw.ElapsedMilliseconds;

            // 1.1.11: the web main-account lock. 1.1.14: a new main-account session
            // records the app it was made for, from this request, once.
            NoteMainSessionLock(config, currentUserId, targetUser.Id, session.AccessToken, authRequest.App);

            // Record profile switch audit log
            RecordAuditLog(masterUser?.Username ?? "Unknown", targetUser.Username);

            var total = sw.ElapsedMilliseconds;
            // Warn on switches slow enough for a user to notice; otherwise keep it at Debug.
            if (total >= 1000)
            {
                _logger.LogWarning(
                    "Homestead: Slow profile switch — {Total} ms total " +
                    "(auth/PIN {Auth} ms, policy sync {Policy} ms, session {Session} ms, audit {Audit} ms).",
                    total, tAuth, tPolicy - tAuth, tSession - tPolicy, total - tSession);
            }
            else
            {
                _logger.LogDebug(
                    "Homestead: Profile switch took {Total} ms " +
                    "(auth/PIN {Auth} ms, policy sync {Policy} ms, session {Session} ms, audit {Audit} ms).",
                    total, tAuth, tPolicy - tAuth, tSession - tPolicy, total - tSession);
            }

            return Ok(new
            {
                ActiveProfileToken = session.AccessToken,
                JellyfinUserId = targetUser.Id
            });
        }

        [HttpPost("verify-pin")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        public ActionResult VerifyPin([FromBody] SwitchProfileRequest request)
        {
            var config = Plugin.Instance?.Configuration;
            if (config == null) return BadRequest("Plugin configuration missing.");

            var currentUserIdVal = GetCurrentUserId();
            if (currentUserIdVal == null)
            {
                return Unauthorized();
            }
            Guid currentUserId = currentUserIdVal.Value;

            var currentMapping = config.Mappings.FirstOrDefault(m => m.ProfileUserId == currentUserId);

            // Homestead: same rule as /switch. Checked before the device
            // rule and the PIN, so a profile token cannot even spend guesses at another PIN.
            // A sub-profile may check only its own PIN.
            if (IsRefusedProfileCaller(currentMapping, currentUserId, request.ProfileId))
            {
                _logger.LogWarning(
                    "Homestead: refused a PIN check from sub-profile {Caller} for {Target}: only the main account can open profiles.",
                    currentUserId, request.ProfileId);
                return Refuse(MainAccountRequiredMessage, MainAccountRequiredCode);
            }

            // Same rules as /switch, through the same function, so this endpoint can never
            // green-light a switch /switch would then refuse. Checked before the device rule,
            // as /switch does another household's profile is
            // refused for who is asking, never answered with what its device rule says.
            var rules = EvaluateCallerSwitch(config.Mappings, currentUserId, request.ProfileId);
            if (rules.Forbidden != null)
            {
                return Refuse(rules.Forbidden, rules.ForbiddenCode ?? MainAccountRequiredCode);
            }

            if (rules.Unauthorized)
            {
                return Unauthorized("Unauthorized profile PIN verification.");
            }

            var mapping = config.Mappings.FirstOrDefault(m => m.ProfileUserId == request.ProfileId);

            var remoteIp = HttpContext.Connection.RemoteIpAddress;
            bool isLocal = remoteIp != null && _networkManager.IsInLocalNetwork(remoteIp);
            var ip = remoteIp?.ToString() ?? "127.0.0.1";
            var rateLimitKey = $"{ip}_{request.ProfileId}";

            var target = rules.Target;

            // 1.1.19: the household PIN prompt (Add profile, Manage Profiles). The main
            // account's own PIN, checked as /create, /update and /delete check it: no home-network
            // bypass, the household PIN's allowance. Opening a profile keeps the bypass (below).
            if (request.Household == true && request.ProfileId == currentUserId
                && !IsSubProfileCaller(config.Mappings, currentUserId)
                && target != null && !string.IsNullOrEmpty(target.PinHash))
            {
                if (!VerifyMasterPinLimited(request.Pin, target, config, out var householdRefusal))
                {
                    return householdRefusal!;
                }

                Auth.MainSessionLocks.Unlock(CallerToken(), DateTime.UtcNow);
                return Ok();
            }

            if (target != null && !string.IsNullOrEmpty(target.PinHash)
                && !CanSkipPin(target, isLocal, LanBypassAllowed(config)))
            {
                var limited = BeginPinAttempt(rateLimitKey, request.ProfileId);
                if (limited != null) return limited;

                if (!VerifyPinAndUpgrade(request.Pin, target, config))
                {
                    LogWrongPin(request.ProfileId, "verify-pin");
                    return BadRequest("Invalid PIN.");
                }

                // only a PIN that was checked and right starts the counts again.
                EndPinAttempt(rateLimitKey, request.ProfileId);

                // 1.1.11: the household PIN, checked (not skipped), typed on
                // Who's Watching with the main account's own session unlocks that session if the
                // web locked it.
                if (request.ProfileId == currentUserId && !IsSubProfileCaller(config.Mappings, currentUserId))
                {
                    Auth.MainSessionLocks.Unlock(CallerToken(), DateTime.UtcNow);
                }
            }

            return Ok();
        }

        /// <summary>The token this request was made with.</summary>
        private string? CallerToken()
        {
            var token = User?.FindFirst("Jellyfin-Token")?.Value;
            return string.IsNullOrEmpty(token) ? GetAuthorizationParameter("Token") : token;
        }

        /// <summary>
        /// The device the session <paramref name="token"/> belongs to: Jellyfin's device record for the
        /// token, never what this request says (1.1.14: a request's DeviceId is the caller's to set).
        /// </summary>
        private string? CallerDevice(string? token)
        {
            try
            {
                return string.IsNullOrEmpty(token) ? null
                    : _deviceManager?.GetDevices(new Jellyfin.Data.Queries.DeviceQuery { AccessToken = token })?.Items?.FirstOrDefault()?.DeviceId;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// 1.1.11 (the owner's option a): when the main account opens a profile
        /// from a web session, the session it used is locked (Auth.MainSessionLocks); a Starkfin
        /// app's is never. When it opens itself (back to the main account, with its PIN), the
        /// session it switches from and its others on that device are ended, so their records go.
        /// </summary>
        private void NoteMainSessionLock(PluginConfiguration config, Guid caller, Guid target, string? newToken, string? newClient)
        {
            try
            {
                if (IsSubProfileCaller(config.Mappings, caller)) return;
                var token = CallerToken();
                if (string.IsNullOrEmpty(token)) return;
                var deviceId = CallerDevice(token);
                lock (ConfigLock)
                {
                    bool changed;
                    if (target == caller)
                    {
                        // Back to the main account: the session it switched from, and that account's
                        // others on that token's own device (ended there by SameDeviceSessions).
                        changed = Auth.MainSessionLocks.Remove(config, token);
                        changed |= Auth.MainSessionLocks.RemoveFor(config, caller, deviceId) > 0;
                        changed |= Auth.MainSessionLocks.RecordClient(config, newToken, newClient, DateTime.UtcNow);
                    }
                    else if (Auth.MainSessionLocks.IsStarkfinClient(Auth.MainSessionLocks.RecordedClient(token)))
                    {
                        // 1.1.14: by the app the session was made for, never this request's.
                        return;
                    }
                    else
                    {
                        changed = Auth.MainSessionLocks.Lock(config, token, caller, deviceId, DateTime.UtcNow);
                    }

                    if (changed) Plugin.Instance?.SaveConfiguration();
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Homestead: could not record the main-account session lock.");
            }
        }

        /// <summary>
        /// 1.1.11: the web locks the main account's session again when it goes
        /// back to a profile session (Who's Watching or Manage Profiles closed). The main account of
        /// a household, from a session that isn't a Starkfin app's; anyone else: nothing happens.
        /// </summary>
        [HttpPost("lock")]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        public ActionResult LockMainSession()
        {
            var callerVal = GetCurrentUserId();
            if (callerVal == null) return Unauthorized();
            var config = Plugin.Instance?.Configuration;
            if (config == null) return BadRequest("Plugin configuration missing.");
            var caller = callerVal.Value;
            var token = CallerToken();
            if (string.IsNullOrEmpty(token) || IsSubProfileCaller(config.Mappings, caller)
                || !Auth.HouseholdSwitch.IsHouseholdMember(config.Mappings, config.RetiredProfileUserIds, caller))
            {
                return NoContent();
            }

            if (Auth.MainSessionLocks.IsStarkfinClient(Auth.MainSessionLocks.RecordedClient(token))) return NoContent();
            var deviceId = CallerDevice(token);
            lock (ConfigLock)
            {
                if (Auth.MainSessionLocks.Lock(config, token, caller, deviceId, DateTime.UtcNow)) Plugin.Instance?.SaveConfiguration();
            }

            return NoContent();
        }

        [HttpGet("admin/mappings")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        public ActionResult<object> GetAdminMappings()
        {
            var adminError = RequireAdministratorOrApiKey("view all mappings");
            if (adminError != null) return adminError;

            var config = Plugin.Instance?.Configuration;
            if (config == null) return BadRequest("Plugin configuration missing.");

            var subProfileIds = config.Mappings
                .Where(m => m.ProfileUserId != m.MasterUserId)
                .Select(m => m.ProfileUserId)
                .ToHashSet();

            var masterUsersList = new List<object>();
            var subProfilesList = new List<object>();

            var allUsers = GetAllUsers().ToList();
            foreach (var user in allUsers)
            {
                if (subProfileIds.Contains(user.Id))
                {
                    var mapping = config.Mappings.FirstOrDefault(m => m.ProfileUserId == user.Id);
                    var masterUser = mapping != null ? _userManager.GetUserById(mapping.MasterUserId) : null;
                    subProfilesList.Add(new
                    {
                        ProfileUserId = user.Id,
                        ProfileName = mapping?.ProfileName ?? user.Username,
                        MasterName = masterUser?.Username ?? "Unknown",
                        // Grouping key for the dashboard. Name alone is not safe to group by —
                        // it changes when an account is renamed and is not guaranteed unique.
                        MasterUserId = mapping?.MasterUserId ?? Guid.Empty,
                        RequiresPin = mapping != null && !string.IsNullOrEmpty(mapping.PinHash),
                        // Lets the settings page report pictures whose file has gone missing.
                        ProfileImage = mapping?.ProfileImage
                    });
                }
                else
                {
                    var mapping = config.Mappings.FirstOrDefault(m => m.ProfileUserId == user.Id);
                    var limitOverride = config.UserProfileLimitOverrides?.FirstOrDefault(o => o.UserId == user.Id)?.MaxProfiles;
                    masterUsersList.Add(new
                    {
                        ProfileUserId = user.Id,
                        ProfileName = user.Username,
                        RequiresPin = mapping != null && !string.IsNullOrEmpty(mapping.PinHash),
                        MaxProfiles = GetMaxProfilesForUser(user.Id, config),
                        LimitOverride = limitOverride,
                        ProfileImage = mapping?.ProfileImage
                    });
                }
            }

            // Re-read index.html so the dashboard reflects the file as it is right now.
            // These flags used to be a snapshot taken at server boot, which is why the
            // warning banner persisted after users ran the documented fix commands —
            // nothing re-checked until the next full Jellyfin restart.
            ProfilesBootstrapTask.RefreshInjectionStatus();

            return Ok(new
            {
                MasterUsers = masterUsersList,
                SubProfiles = subProfilesList,
                InjectionSucceeded = ProfilesBootstrapTask.InjectionSucceeded,
                IsVersionStale = ProfilesBootstrapTask.IsVersionStale,
                IndexPath = ProfilesBootstrapTask.IndexPath,
                FailureReason = ProfilesBootstrapTask.LastFailureReason,
                // Lets the dashboard emit a permission command naming the exact account
                // Jellyfin runs as, instead of guessing between service and desktop mode.
                ServiceAccount = ProfilesBootstrapTask.RunningAccount,
                IsWindows = OperatingSystem.IsWindows(),
                PluginVersion = GetPluginVersion(),
                Mechanism = DescribeInjectionMechanism()
            });
        }

        /// <summary>
        /// How the client script is reaching the browser, and whether the request-pipeline hook
        /// is doing anything.
        /// <para>
        /// Reported next to every injection status because from 1.4.1 an index.html with no tag
        /// in it is no longer necessarily a failure — it is the expected state when the plugin
        /// is injecting on the fly.
        /// </para>
        /// </summary>
        private static object DescribeInjectionMechanism()
        {
            var (runningVersion, newestInstalled) = ProfilesBootstrapTask.FindInstalledVersions();

            return new
            {
                // 1.1.19: the only mechanism; kept for older settings pages.
                Mode = "middleware",
                // Installed or updated on a running server, so this build's pipeline hook
                // was never registered and cannot be until Jellyfin restarts (issue #25).
                RestartRequired = ProfilesBootstrapTask.RestartRequired,
                // Both versions, so "restart required" is something the reader can check
                // rather than something they have to believe. They differ exactly when a
                // newer copy is on disk waiting for the process to come back.
                RunningVersion = runningVersion,
                NewestInstalledVersion = newestInstalled,
                NewerVersionInstalled = ProfilesBootstrapTask.NewerVersionInstalled(),
                MiddlewareRegistered = ProfilesIndexMiddleware.IsRegistered,
                MiddlewareActive = ProfilesIndexMiddleware.HasSeenIndexRequest,
                MiddlewareServed = ProfilesIndexMiddleware.ServedCountValue,
                MiddlewareLastServedUtc = ProfilesIndexMiddleware.LastServedUtc,
                MiddlewareError = ProfilesIndexMiddleware.LastError
            };
        }

        /// <summary>
        /// Re-runs the client-script injection on demand. Lets an administrator apply a file
        /// permission fix and click "Retry" instead of restarting the whole Jellyfin server.
        /// </summary>
        [HttpPost("admin/retry-injection")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        public ActionResult<object> RetryInjection()
        {
            var adminError = RequireAdministrator("retry script injection");
            if (adminError != null) return adminError;

            _logger.LogInformation("Homestead: Manual injection retry requested by {User}.", GetCurrentUserId());
            var succeeded = ProfilesBootstrapTask.RunInjectionNow();

            return Ok(new
            {
                InjectionSucceeded = succeeded,
                IsVersionStale = ProfilesBootstrapTask.IsVersionStale,
                IndexPath = ProfilesBootstrapTask.IndexPath,
                FailureReason = ProfilesBootstrapTask.LastFailureReason,
                // Lets the dashboard emit a permission command naming the exact account
                // Jellyfin runs as, instead of guessing between service and desktop mode.
                ServiceAccount = ProfilesBootstrapTask.RunningAccount,
                IsWindows = OperatingSystem.IsWindows(),
                PluginVersion = GetPluginVersion(),
                Mechanism = DescribeInjectionMechanism()
            });
        }

        /// <summary>
        /// Plugin version for display and cache-busting. Prefers the informational version,
        /// which carries any pre-release label (e.g. "1.2.7-beta") that the numeric assembly
        /// version cannot represent — Jellyfin requires the latter to be purely numeric.
        /// Falls back to the numeric version so this can never go stale the way a hardcoded
        /// literal does.
        /// </summary>
        private static string GetPluginVersion()
        {
            var informational = typeof(ProfilesBootstrapTask).Assembly
                .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>()
                ?.InformationalVersion;

            if (!string.IsNullOrWhiteSpace(informational))
            {
                // Strip a "+<sha>" build-metadata suffix if one ever slips in.
                var plus = informational.IndexOf('+');
                return plus > 0 ? informational.Substring(0, plus) : informational;
            }

            return Plugin.Instance?.Version?.ToString()
                   ?? typeof(ProfilesBootstrapTask).Assembly.GetName().Version?.ToString()
                   ?? "unknown";
        }

        [HttpPost("admin/reset-pin")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public ActionResult ResetPinAdmin([FromBody] DeleteProfileRequest request)
        {
            var adminError = RequireAdministrator("reset PINs");
            if (adminError != null) return adminError;

            var config = Plugin.Instance?.Configuration;
            if (config == null) return BadRequest("Plugin configuration missing.");

            lock (ConfigLock)
            {
                var mapping = config.Mappings.FirstOrDefault(m => m.ProfileUserId == request.ProfileId);
                if (mapping == null) return NotFound("Profile mapping not found.");

                // no administrator path for a household PIN. Its
                // main account resets it with "Forgot the PIN?" (its password and a new PIN); an
                // administrator can reset that Jellyfin password first if it's forgotten too.
                if (mapping.MasterUserId == mapping.ProfileUserId)
                {
                    return BadRequest(HouseholdPinRequiredMessage + " The main account changes it with \"Forgot the PIN?\".");
                }

                mapping.PinHash = string.Empty;
                Plugin.Instance?.SaveConfiguration();
            }

            return Ok();
        }



        /// <summary>
        /// Lists, and optionally removes, plugin state that points at Jellyfin users who no
        /// longer exist.
        /// <para>
        /// A profile deleted through Jellyfin's own user administration rather than through
        /// Homestead leaves its mapping behind, and nothing ever collects it. The leftovers are
        /// not inert: a mapping still counts against its master's profile limit, still appears
        /// in the household's device-scoping set, and still names its master — so a sub-profile
        /// whose <em>master</em> was deleted is an orphan that can never be reached or removed
        /// from the interface.
        /// </para>
        /// <para>
        /// <c>apply=false</c> is the default deliberately. This deletes configuration and the
        /// administrator should see the list first; the dashboard shows what would go and asks
        /// before sending the second call.
        /// </para>
        /// </summary>
        [HttpPost("admin/cleanup-orphans")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        public async Task<ActionResult> CleanupOrphans([FromQuery] bool apply = false)
        {
            var adminError = RequireAdministrator("clean up orphaned profiles");
            if (adminError != null) return adminError;

            var config = Plugin.Instance?.Configuration;
            if (config == null) return BadRequest("Plugin configuration missing.");

            // Resolved once, outside the lock: GetUserById is a database read per call and
            // the set is small. Doing it inside would hold the lock across all of them.
            bool Exists(Guid id) => id != Guid.Empty && _userManager.GetUserById(id) != null;

            int removed;
            List<Guid> retired;
            lock (ConfigLock)
            {
                var orphans = config.Mappings
                    .Where(m => !Exists(m.ProfileUserId) || !Exists(m.MasterUserId))
                    .Select(m => new
                    {
                        profileUserId = m.ProfileUserId,
                        masterUserId = m.MasterUserId,
                        profileName = m.ProfileName,
                        reason = !Exists(m.ProfileUserId)
                            ? "the profile's Jellyfin user was deleted"
                            : "the main account was deleted"
                    })
                    .ToList();

                // There are no groups. deadGroups and deadMembers stay in the answer, always empty,
                // as documented.
                var deadGroups = Array.Empty<object>();
                var deadMembers = Array.Empty<object>();

                if (!apply)
                {
                    return Ok(new { applied = false, orphans, deadGroups, deadMembers });
                }

                var orphanIds = orphans.Select(o => o.profileUserId).ToHashSet();
                var before = config.Mappings.ToList();
                config.Mappings.RemoveAll(m => orphanIds.Contains(m.ProfileUserId)
                                               && (!Exists(m.ProfileUserId) || !Exists(m.MasterUserId)));

                // Profile retirement: a profile whose main was deleted keeps its
                // own account. It is retired: the guard keeps refusing it, and it is turned
                // off and signed out below.
                retired = Auth.ProfileRetirement.Dropped(before, config.Mappings)
                    .Where(Exists)
                    .ToList();
                Auth.ProfileRetirement.Record(config, retired);

                // Devices are NOT touched here. A device outliving the profile that used it is
                // normal — the hardware is still in the house — and dropping one that some
                // other profile still names would empty that whitelist, which means "any
                // device". Device housekeeping has its own rules; see RemoveStaleDevices.
                Plugin.Instance?.SaveConfiguration();

                removed = orphans.Count;
            }

            await Auth.ProfileRetirement.EnforceAsync(_userManager, _sessionManager, retired, _logger).ConfigureAwait(false);

            return Ok(new
            {
                applied = true,
                removedMappings = removed,
                removedGroups = 0,
                removedMembers = 0,
                // Profile accounts that still exist: turned off, signed out, and kept refused.
                retiredProfiles = retired
            });
        }

        /// <summary>
        /// Live Jellyfin sessions belonging to Homestead profiles, so an administrator can see
        /// who is signed in where.
        /// <para>
        /// Jellyfin's own Devices page lists these too, but it lists them as bare usernames
        /// with no idea that half of them are sub-profiles of one household — and sub-profiles
        /// are hidden users, so the page reads as a list of strangers. Here each session is
        /// named against the account it belongs to.
        /// </para>
        /// </summary>
        [HttpGet("admin/sessions")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        public ActionResult GetProfileSessions()
        {
            var adminError = RequireAdministrator("view profile sessions");
            if (adminError != null) return adminError;

            var config = Plugin.Instance?.Configuration;
            if (config == null) return BadRequest("Plugin configuration missing.");

            List<ProfileMapping> mappings;
            lock (ConfigLock)
            {
                mappings = config.Mappings.ToList();
            }

            // Grouped first: a duplicated row — from an import, or two requests racing — made
            // ToDictionary throw and the whole page a 500.
            var byProfile = mappings
                .GroupBy(m => m.ProfileUserId)
                .ToDictionary(g => g.Key, g => g.First());

            var sessions = _sessionManager.Sessions
                .Where(s => s.UserId != Guid.Empty)
                .Select(s =>
                {
                    byProfile.TryGetValue(s.UserId, out var mapping);
                    var isSubProfile = mapping != null && mapping.ProfileUserId != mapping.MasterUserId;
                    var master = mapping == null
                        ? null
                        : _userManager.GetUserById(mapping.MasterUserId);

                    return new
                    {
                        sessionId = s.Id,
                        userId = s.UserId,
                        username = s.UserName,
                        // Null for a plain Jellyfin account that Homestead knows nothing about.
                        // The dashboard groups on this, so it has to say "not ours" rather
                        // than quietly attributing the session to somebody.
                        masterUsername = isSubProfile ? master?.Username : null,
                        isSubProfile,
                        deviceId = s.DeviceId,
                        deviceName = s.DeviceName,
                        client = s.Client,
                        appVersion = s.ApplicationVersion,
                        lastActivity = s.LastActivityDate,
                        remoteEndPoint = s.RemoteEndPoint,
                        nowPlaying = s.NowPlayingItem?.Name
                    };
                })
                .OrderByDescending(s => s.lastActivity)
                .ToList();

            return Ok(sessions);
        }

        /// <summary>
        /// Signs one device out, revoking its token.
        /// <para>
        /// Routed through <c>IDeviceManager</c> rather than <c>ISessionManager.Logout</c>:
        /// a <c>SessionInfo</c> does not carry its access token, so the device row for that
        /// (user, device) pair is what identifies the credential to revoke. Both are required
        /// — a device id alone would sign every profile on that television out at once, and
        /// the point of this is to end one session.
        /// </para>
        /// </summary>
        [HttpPost("admin/sessions/sign-out")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        public async Task<ActionResult> SignOutSession([FromBody] SignOutSessionRequest request)
        {
            var adminError = RequireAdministrator("sign a session out");
            if (adminError != null) return adminError;

            if (request == null || string.IsNullOrWhiteSpace(request.DeviceId) || request.UserId == Guid.Empty)
                return BadRequest("Both userId and deviceId are required.");

            var devices = _deviceManager.GetDevices(new DeviceQuery
            {
                DeviceId = request.DeviceId,
                UserId = request.UserId
            }).Items;

            if (devices.Count == 0) return BadRequest("No such session.");

            foreach (var device in devices)
            {
                await _sessionManager.Logout(device).ConfigureAwait(false);
            }

            _logger.LogInformation(
                "Homestead: administrator signed out {UserId} on device {DeviceId}.",
                request.UserId, request.DeviceId);

            return Ok(new { signedOut = devices.Count });
        }

        /// <summary>
        /// The whole plugin configuration as JSON, for keeping a copy of.
        /// <para>
        /// Every profile, PIN, Homestead, device whitelist and avatar record lives in one
        /// <c>PluginConfiguration.xml</c> with nothing behind it. A bad save, a disk problem
        /// or an experiment gone wrong flattens the household's entire setup, and rebuilding
        /// it by hand means knowing every PIN and every library tick that was ever set.
        /// </para>
        /// <para>
        /// PIN hashes are included, because a backup that cannot restore a working PIN is not
        /// a backup. They are PBKDF2-SHA256 with a per-PIN salt, so the file is no more
        /// sensitive than the configuration it came from — but it is exactly as sensitive as
        /// that, and it is a file an administrator can now put somewhere careless. Said plainly
        /// in the dashboard rather than left to be discovered.
        /// </para>
        /// </summary>
        [HttpGet("admin/config/export")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        public ActionResult ExportConfiguration()
        {
            var adminError = RequireAdministrator("export the configuration");
            if (adminError != null) return adminError;

            var config = Plugin.Instance?.Configuration;
            if (config == null) return BadRequest("Plugin configuration missing.");

            lock (ConfigLock)
            {
                return Ok(new
                {
                    exportedUtc = DateTime.UtcNow,
                    pluginVersion = Plugin.Instance?.Version?.ToString() ?? "unknown",
                    configuration = config
                });
            }
        }

        /// <summary>
        /// Replaces the plugin configuration with a previously exported one.
        /// <para>
        /// Deliberately all-or-nothing. A merge would have to decide what to do about a
        /// profile that exists in both copies with different PINs, different libraries and a
        /// different master, and every answer to that is a guess about what the administrator
        /// meant. Replacing is the thing they asked for and the thing they can predict.
        /// </para>
        /// <para>
        /// What it will not do is leave Jellyfin's own users half-attached: the import drops
        /// any mapping naming a user this server does not have, so restoring a backup onto a
        /// different server produces a smaller, consistent configuration rather than a set of
        /// orphans. Those are reported back, because silently dropping somebody's profile is
        /// worse than refusing.
        /// </para>
        /// </summary>
        [HttpPost("admin/config/import")]
        [RequestSizeLimit(PictureRequestLimit)]
        [PictureBodyLimit]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(StatusCodes.Status409Conflict)]
        public Task<ActionResult> ImportConfiguration(
            [FromBody] JsonElement body,
            [FromQuery] bool dryRun = false,
            [FromQuery] bool confirm = false,
            [FromQuery] string? plan = null)
            => ImportCore(body, dryRun, confirm, plan, keepBackup: null);

        /// <summary>
        /// The import, for admin/config/import and for restoring a saved copy. <paramref name="keepBackup"/>:
        /// the saved copy being restored, which the copy taken first must never prune.
        /// </summary>
        private async Task<ActionResult> ImportCore(JsonElement body, bool dryRun, bool confirm, string? plan, string? keepBackup)
        {
            var adminError = RequireAdministrator("import a configuration");
            if (adminError != null) return adminError;

            var config = Plugin.Instance?.Configuration;
            if (config == null) return BadRequest("Plugin configuration missing.");

            // Bound as a JsonElement rather than straight to PluginConfiguration, and this is
            // the most important line in the endpoint.
            //
            // PluginConfiguration initialises every one of its lists to an empty list. So a
            // body that fails to bind — a file whose properties are camelCase when the
            // serialiser wants PascalCase, a truncated download, an object from some other
            // tool — does not arrive as null and does not throw. It arrives as a pristine
            // default configuration, and every field below then writes that emptiness over
            // the real one. The administrator would have seen "Imported 0 profile(s)" and
            // lost the household.
            //
            // Reading the properties explicitly, case-insensitively, means "the file did not
            // contain this" is distinguishable from "the file contained an empty list", which
            // is the distinction the typed binding threw away.
            if (body.ValueKind != JsonValueKind.Object)
                return BadRequest("No configuration in the request body.");

            // The export wrapper is accepted as well as a bare configuration: editing an
            // export and pasting back the inner object is the obvious thing to do with it.
            var root = body;
            if (TryProperty(body, "configuration", out var inner) && inner.ValueKind == JsonValueKind.Object)
                root = inner;

            // At least one list this plugin owns must actually be present. Anything else is
            // not a Homestead configuration, whatever it is.
            var recognised = new[] { "Mappings", "KnownDevices", "AvatarLibrary" }
                .Count(name => TryProperty(root, name, out _));
            if (recognised == 0)
            {
                return BadRequest(
                    "That file does not look like a Homestead configuration — it has none of the "
                    + "expected sections. Nothing was changed.");
            }

            // 1.1.21: a file that can't be read changes nothing. It was read as an empty
            // configuration, which dropped and retired every profile (the 14 Dec staging wipe).
            var incoming = Read<PluginConfiguration>(root, out var readError);
            if (incoming == null)
            {
                _logger.LogWarning("Homestead: an import was refused: the file couldn't be read ({Error}).", readError);
                return BadRequest("Homestead couldn't read that file. Nothing was changed.");
            }

            // Anything absent from the file keeps its current value rather than being reset,
            // so a partial or older export cannot silently clear a setting it predates.
            var hasMappings = TryProperty(root, "Mappings", out _);
            // An export from an older version that still has household links or a device list
            // imports everything else, and says what it left out.
            var ignored = new[] { "HomesteadGroups", "CrossHouseholdEntries", "KnownDevices" }
                .Where(name => TryProperty(root, name, out var list) && list.ValueKind == JsonValueKind.Array && list.GetArrayLength() > 0)
                .ToList();
            var hasAvatars = TryProperty(root, "AvatarLibrary", out _);
            var hasLimits = TryProperty(root, "UserProfileLimitOverrides", out _);

            bool Exists(Guid id) => id != Guid.Empty && _userManager.GetUserById(id) != null;

            var droppedMappings = new List<string>();
            var retired = new List<Guid>();
            var bringBack = new List<Guid>();
            var droppedAvatars = 0;
            string? backup = null;

            lock (ConfigLock)
            {
                // Profile retirement: one row per profile id.
                var incomingRows = incoming.Mappings ?? new List<ProfileMapping>();
                foreach (var dup in Auth.ProfileRetirement.Deduplicate(incomingRows))
                {
                    _logger.LogWarning("Homestead: the import had a duplicate row for account {UserId}; it was left out.", dup.ProfileUserId);
                }

                var mappings = incomingRows
                    .Where(m =>
                    {
                        var ok = Exists(m.ProfileUserId) && Exists(m.MasterUserId);
                        if (!ok) droppedMappings.Add(string.IsNullOrEmpty(m.ProfileName)
                            ? m.ProfileUserId.ToString()
                            : m.ProfileName);
                        return ok;
                    })
                    .ToList();

                // 1.1.21: an import never removes every existing profile: not with rows for accounts
                // this server doesn't have (another server's file), and not with no rows at all
                // ("Mappings": [] or null). Nobody needs a wipe by import.
                if (hasMappings && mappings.Count == 0 && config.Mappings.Count > 0)
                {
                    return BadRequest("Importing that file would remove every profile on this server. Nothing was changed.");
                }

                // 1.1.22: rows are checked and tidied as /create and /update would: never an
                // administrator or another household's main made a profile, a name the forms accept,
                // PINs only in today's form, the same bounds. One bad row refuses the whole file.
                if (hasMappings)
                {
                    var rowProblem = CheckImportedRows(mappings, config);
                    if (rowProblem != null)
                    {
                        _logger.LogWarning("Homestead: an import was refused: {Problem}", rowProblem);
                        return BadRequest("Homestead can't import that file: " + rowProblem + " Nothing was changed.");
                    }
                }

                // what the import would do, worked out before anything changes.
                var changed = new List<(ProfileMapping Row, List<string> Fields)>();
                var added = new List<ProfileMapping>();
                if (hasMappings)
                {
                    // an import never leaves a household without its PIN.
                    // A main row that comes in with none keeps the one it has now.
                    foreach (var row in mappings.Where(m => m.ProfileUserId == m.MasterUserId && string.IsNullOrEmpty(m.PinHash)))
                    {
                        var live = config.Mappings.FirstOrDefault(m => m.ProfileUserId == row.ProfileUserId && m.MasterUserId == m.ProfileUserId);
                        if (live != null && !string.IsNullOrEmpty(live.PinHash))
                        {
                            row.PinHash = live.PinHash;
                            _logger.LogWarning("Homestead: the import had no household PIN for main account {UserId}; its current one is kept.", row.ProfileUserId);
                        }
                    }

                    // 1.1.22: a row that comes in with no picture key (an export from before keys) keeps
                    // the one it has, so its picture's address keeps working.
                    foreach (var row in mappings.Where(m => string.IsNullOrEmpty(m.PictureKey)))
                    {
                        var live = config.Mappings.FirstOrDefault(m => m.ProfileUserId == row.ProfileUserId);
                        if (!string.IsNullOrEmpty(live?.PictureKey)) row.PictureKey = live.PictureKey;
                    }

                    // Profile retirement: a profile this import leaves out, whose
                    // account still exists, is retired: kept refused, turned off, signed out.
                    retired = Auth.ProfileRetirement.Dropped(config.Mappings, mappings).Where(Exists).ToList();

                    // A retired profile whose row comes back is brought back (taken off the list, turned on).
                    var retiredNow = (config.RetiredProfileUserIds ?? new List<Guid>()).ToHashSet();
                    bringBack = mappings.Where(m => IsProfileRow(m) && retiredNow.Contains(m.ProfileUserId))
                        .Select(m => m.ProfileUserId).Distinct().ToList();

                    foreach (var row in mappings)
                    {
                        var live = config.Mappings.FirstOrDefault(m => m.ProfileUserId == row.ProfileUserId);
                        if (live == null)
                        {
                            if (!bringBack.Contains(row.ProfileUserId)) added.Add(row);
                            continue;
                        }

                        var fields = ImportChanges(live, row);
                        if (fields.Count > 0) changed.Add((row, fields));
                    }
                }

                // 1.1.22 nothing new is taken from the file's own RetiredProfileUserIds.
                // Ids already retired here stay so; a live profile the file leaves out is retired above
                // (Dropped). Taking more from the file could retire an account that was never a profile.

                var settings = ImportSettingChanges(root, incoming, config);

                string NameOf(Guid id)
                    => config.Mappings.FirstOrDefault(m => m.ProfileUserId == id)?.ProfileName is { Length: > 0 } n ? n
                        : mappings.FirstOrDefault(m => m.ProfileUserId == id)?.ProfileName is { Length: > 0 } f ? f
                        : _userManager.GetUserById(id)?.Username ?? id.ToString();
                // 1.1.22 an add needs confirming too.
                var needsConfirm = retired.Count > 0 || changed.Count > 0 || added.Count > 0 || bringBack.Count > 0 || settings.Count > 0;

                // 1.1.22: the plan's own fingerprint. The dry run hands it out; a confirmed
                // import must send it back, and is refused (409, with the plan as it now is) if anything
                // the plan names has changed since, so nothing is applied that wasn't shown.
                var planHash = ImportPlanHash(retired, changed.Select(c => (c.Row.ProfileUserId, c.Fields)), added.Select(r => r.ProfileUserId), bringBack, settings, droppedMappings);
                var config0 = config;
                object Plan(bool isDryRun, bool stale = false) => new
                {
                    dryRun = isDryRun,
                    needsConfirm,
                    planHash,
                    stale,
                    retire = retired.Select(id => new { id, name = NameOf(id) }).ToList(),
                    change = changed.Select(c => new { id = c.Row.ProfileUserId, name = NameOf(c.Row.ProfileUserId), fields = c.Fields }).ToList(),
                    // 1.1.22 the Jellyfin account next to the name, for what is added or brought back.
                    add = added.Select(r => new { id = r.ProfileUserId, name = NameOf(r.ProfileUserId), account = _userManager.GetUserById(r.ProfileUserId)?.Username }).ToList(),
                    bringBack = bringBack.Select(id => new { id, name = NameOf(id), account = _userManager.GetUserById(id)?.Username, staysOff = Auth.ProfileRetirement.StaysOff(config0, id) }).ToList(),
                    settings,
                    droppedMappings,
                    ignored
                };

                if (dryRun) return Ok(Plan(true));

                // Retiring, changing a profile or a setting, or bringing a profile back is done only when
                // confirmed with the plan that was shown (the dashboard shows the dry run first). An
                // import that only adds, or changes nothing, is done at once.
                if (needsConfirm && (!confirm || !string.Equals(plan, planHash, StringComparison.Ordinal)))
                {
                    return StatusCode(StatusCodes.Status409Conflict, Plan(false, stale: confirm));
                }

                // A dated copy of the file as it is, before anything changes. No copy, no import.
                try
                {
                    backup = Plugin.Instance?.BackUpConfiguration("before-import", keepBackup);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Homestead: an import was refused: the copy of the current configuration couldn't be written.");
                    return StatusCode(StatusCodes.Status500InternalServerError,
                        "Homestead couldn't save a copy of the current configuration first. Nothing was changed.");
                }

                // Put back as it was if the save fails, so the live configuration never differs from
                // the file and nobody is retired by a save that didn't happen.
                var before = Plugin.Snapshot(config);

                // Written field by field onto the live object rather than swapping the
                // reference. Jellyfin replaces Plugin.Configuration on its own whenever an
                // administrator saves the settings page, so anything holding the old
                // reference would be writing to an orphan — the same reason every write in
                // this plugin happens inside ConfigLock. This is the shape UpdateAdminSettings
                // uses.
                // Each section is written only if the file actually carried it. A default
                // value from a failed or partial bind must never overwrite a real one.
                if (hasMappings) config.Mappings = mappings;

                Auth.ProfileRetirement.Record(config, retired);
                Auth.ProfileRetirement.Unrecord(config, bringBack);
                if (hasLimits) config.UserProfileLimitOverrides = incoming.UserProfileLimitOverrides ?? new List<UserProfileLimitOverride>();
                if (hasAvatars)
                {
                    // an avatar id names files on disk, so only the
                    // form admin/avatars makes is taken.
                    config.AvatarLibrary = (incoming.AvatarLibrary ?? new List<AvatarLibraryItem>())
                        .Where(a =>
                        {
                            var ok = a != null && AvatarLibraryItem.IsValidId(a.Id);
                            if (!ok) droppedAvatars++;
                            return ok;
                        })
                        .ToList();
                }

                if (TryProperty(root, "MaxProfilesPerUser", out _))
                    config.MaxProfilesPerUser = incoming.MaxProfilesPerUser;
                if (TryProperty(root, "DisallowCustomAvatarUploads", out _))
                    config.DisallowCustomAvatarUploads = incoming.DisallowCustomAvatarUploads;
                if (TryProperty(root, "ProfileImageQuality", out _))
                    config.ProfileImageQuality = ImageQualities.Normalize(incoming.ProfileImageQuality);
                if (TryProperty(root, "DefaultAskOnStartup", out _))
                    config.DefaultAskOnStartup = incoming.DefaultAskOnStartup;
                if (TryProperty(root, "AlwaysStarkfinLook", out _))
                    config.AlwaysStarkfinLook = incoming.AlwaysStarkfinLook;
                // 1.1.20: the titles never used in safe library pictures.
                if (TryProperty(root, "SafeLibraryArtSkippedTitles", out _))
                    config.SafeLibraryArtSkippedTitles = incoming.SafeLibraryArtSkippedTitles?.Where(id => id != Guid.Empty).Distinct().ToList() ?? new List<Guid>();
                if (TryProperty(root, "RestrictedMayRequest", out _))
                    config.RestrictedMayRequest = incoming.RestrictedMayRequest;
                if (TryProperty(root, "PanicCodeHash", out _))
                    config.PanicCodeHash = incoming.PanicCodeHash;

                try
                {
                    Plugin.Instance?.SaveConfiguration();
                }
                catch (Exception ex)
                {
                    Plugin.Restore(before, config);
                    _logger.LogError(ex, "Homestead: an import couldn't be saved; the configuration in use was put back as it was.");
                    return StatusCode(StatusCodes.Status500InternalServerError,
                        "Homestead couldn't save the imported configuration. Nothing was changed.");
                }

                _logger.LogWarning(
                    "Homestead: a configuration was imported by {Admin}: {Retired} profile(s) retired, {Changed} changed, {Added} added, {Back} brought back. Copy of the configuration before: {Backup}.",
                    GetCurrentUserId(), retired.Count, changed.Count, added.Count, bringBack.Count, backup ?? "none (no file yet)");
            }

            await Auth.ProfileRetirement.EnforceAsync(_userManager, _sessionManager, retired, _logger).ConfigureAwait(false);
            await Auth.ProfileRetirement.BringBackAsync(_userManager, bringBack, _logger).ConfigureAwait(false);

            return Ok(new
            {
                mappings = (incoming.Mappings ?? new List<ProfileMapping>()).Count - droppedMappings.Count,
                droppedMappings,
                // Profile accounts left out whose Jellyfin account still exists: turned off,
                // signed out, and kept refused by the sign-in guard.
                retiredProfiles = retired,
                // 1.1.22: retired profiles whose row came back, taken off the list and turned on.
                broughtBack = bringBack,
                // 1.1.22: the dated copy taken first, in homestead-backups next to the file.
                backup,
                // Deprecated (1.1.19): always 0; the device list is gone.
                devices = 0,
                droppedDevices = 0,
                droppedAvatars,
                // Deprecated (1.1.6): always 0; links are gone.
                homesteads = 0,
                ignored
            });
        }

        /// <summary>
        /// what an imported row changes on the row in use, in words the dashboard
        /// shows ("PIN", "libraries", ...). Empty when it changes nothing an administrator would notice.
        /// </summary>
        internal static List<string> ImportChanges(ProfileMapping live, ProfileMapping incoming)
        {
            static bool SameIds(List<Guid>? a, List<Guid>? b)
                => (a ?? new List<Guid>()).OrderBy(x => x).SequenceEqual((b ?? new List<Guid>()).OrderBy(x => x));
            static bool SameTags(List<string>? a, List<string>? b)
                => (a ?? new List<string>()).OrderBy(x => x, StringComparer.Ordinal).SequenceEqual((b ?? new List<string>()).OrderBy(x => x, StringComparer.Ordinal), StringComparer.Ordinal);
            static string Json(object? o) => o == null ? string.Empty : JsonSerializer.Serialize(o);

            var fields = new List<string>();
            if (live.MasterUserId != incoming.MasterUserId) fields.Add("household");
            if (!string.Equals(live.ProfileName, incoming.ProfileName, StringComparison.Ordinal)) fields.Add("name");
            if (!string.Equals(live.PinHash ?? string.Empty, incoming.PinHash ?? string.Empty, StringComparison.Ordinal)) fields.Add("PIN");
            if (!string.Equals(ProfileTypes.Of(live), ProfileTypes.Of(incoming), StringComparison.Ordinal)) fields.Add("type");
            if (live.AllLibraries != incoming.AllLibraries || !SameIds(live.EnabledFolders, incoming.EnabledFolders)) fields.Add("libraries");
            if (!SameTags(live.BlockedTags, incoming.BlockedTags) || !SameTags(live.AllowedTags, incoming.AllowedTags)) fields.Add("tags");
            if (Json(live.OwnLimits) != Json(incoming.OwnLimits)) fields.Add("limits");
            if (live.LockoutMinutes != incoming.LockoutMinutes) fields.Add("lockout");
            if (live.BypassPinOnLocalNetwork != incoming.BypassPinOnLocalNetwork) fields.Add("PIN skip on the home network");
            if (!string.Equals(live.ProfileImage ?? string.Empty, incoming.ProfileImage ?? string.Empty, StringComparison.Ordinal)
                || !string.Equals(live.AvatarColor, incoming.AvatarColor, StringComparison.OrdinalIgnoreCase)) fields.Add("picture");
            if (!SameTags(live.AllowedMenuItems, incoming.AllowedMenuItems)) fields.Add("menu");
            // 1.1.22: every other field of a row (tests/cs/retire checks each one).
            if (live.TransparentAvatar != incoming.TransparentAvatar
                || !string.Equals(live.PictureKey ?? string.Empty, incoming.PictureKey ?? string.Empty, StringComparison.Ordinal))
            {
                if (!fields.Contains("picture")) fields.Add("picture");
            }

            if (live.AskOnStartup != incoming.AskOnStartup) fields.Add("Who's Watching on start");
            if (Json(live.LastAppliedLimits) != Json(incoming.LastAppliedLimits)
                // null and [] alike: Jellyfin's XML reader makes [] of a missing list, so a saved copy (and
                // every restart) has [] where the live row may still have null (staging, 16 Dec).
                || !SameIds(live.LastAppliedFolders, incoming.LastAppliedFolders)
                || Json(live.LastGivenAudio) != Json(incoming.LastGivenAudio))
            {
                fields.Add("what was last applied to the account");
            }

            return fields;
        }

        /// <summary>Whether <paramref name="id"/> is an administrator account on this server.</summary>
        private bool IsAdministratorAccount(Guid id)
        {
            var user = _userManager.GetUserById(id);
            return user != null && _userManager.GetUserDto(user, string.Empty).Policy?.IsAdministrator == true;
        }

        /// <summary>
        /// 1.1.22: why an import's rows can't be taken, or null. Tidies them in place as
        /// /create and /update would (colour, lockout, tags, menu items, no http(s) pictures).
        /// </summary>
        private string? CheckImportedRows(List<ProfileMapping> rows, PluginConfiguration live)
        {
            var mainsOfOthers = live.Mappings.Concat(rows)
                .Where(m => IsProfileRow(m))
                .Select(m => m.MasterUserId)
                .ToHashSet();
            static bool SameTags(List<string>? a, List<string>? b)
                => (a ?? new List<string>()).SequenceEqual(b ?? new List<string>(), StringComparer.Ordinal);
            foreach (var row in rows)
            {
                var account = _userManager.GetUserById(row.ProfileUserId);
                var who = account?.Username ?? row.ProfileUserId.ToString();
                // 1.1.22 what the server already holds for this same account is never
                // a reason to refuse: a restore of its own copy must always go through.
                var held = live.Mappings.FirstOrDefault(m => m.ProfileUserId == row.ProfileUserId);
                if (IsProfileRow(row))
                {
                    if (IsAdministratorAccount(row.ProfileUserId))
                        return who + " is an administrator account, so it can't be a profile.";
                    if (mainsOfOthers.Contains(row.ProfileUserId))
                        return who + " is the main account of other profiles, so it can't be a profile.";
                    // 1.1.22 a new profile row only for an account made as a profile
                    // (Homestead's profile accounts are hidden), never an ordinary account of its own.
                    if (held == null && account != null && _userManager.GetUserDto(account, string.Empty).Policy?.IsHidden != true)
                        return who + " isn't a profile account (it shows on the sign-in screen), so it can't be added as a profile.";
                    if (!string.Equals(row.ProfileName, held?.ProfileName, StringComparison.Ordinal))
                    {
                        var nameError = ValidateProfileName(row.ProfileName);
                        if (nameError != null) return "the profile " + who + ": " + nameError;
                        row.ProfileName = row.ProfileName.Trim();
                    }
                }

                var sameTags = SameTags(row.BlockedTags, held?.BlockedTags) && SameTags(row.AllowedTags, held?.AllowedTags);
                var sameMenu = SameTags(row.AllowedMenuItems, held?.AllowedMenuItems);
                var bounds = CheckProfileFormBounds(
                    string.Equals(row.ProfileName, held?.ProfileName, StringComparison.Ordinal) ? null : row.ProfileName,
                    sameTags ? null : row.BlockedTags, sameTags ? null : row.AllowedTags,
                    null, sameMenu ? null : row.AllowedMenuItems, null, row.ProfileImage, null, null, null, null, row.AvatarColor);
                if (bounds != null) return "the profile " + who + ": " + bounds;
                if (!Auth.PinHasher.IsCurrentFormat(row.PinHash) && !string.Equals(row.PinHash, held?.PinHash, StringComparison.Ordinal))
                    return who + "'s PIN is stored in an old or unknown form, so Homestead won't take it.";

                row.AvatarColor = SanitizeAvatarColor(row.AvatarColor);
                row.LockoutMinutes = ClampLockoutMinutes(row.LockoutMinutes);
                if (row.BlockedTags != null) row.BlockedTags = NormalizeTags(row.BlockedTags);
                if (row.AllowedTags != null) row.AllowedTags = NormalizeTags(row.AllowedTags);
                if (row.AllowedMenuItems != null)
                {
                    row.AllowedMenuItems = CleanMenuItemKeys(row.AllowedMenuItems)
                        .Where(k => !HouseholdManageController.IsJellyfinHomeKey(k)).ToList();
                }

                // 1.1.10: pictures are uploads or built-in avatars, never links.
                if (row.ProfileImage != null
                    && (row.ProfileImage.StartsWith("http:", StringComparison.OrdinalIgnoreCase) || row.ProfileImage.StartsWith("https:", StringComparison.OrdinalIgnoreCase)
                        || row.ProfileImage.StartsWith("//", StringComparison.Ordinal)))
                {
                    row.ProfileImage = null;
                }
            }

            return null;
        }

        /// <summary>
        /// 1.1.22: the settings an import would change, in words: only those the file
        /// carries and that differ from the server's.
        /// </summary>
        internal static List<string> ImportSettingChanges(JsonElement root, PluginConfiguration incoming, PluginConfiguration live)
        {
            static string Json(object? o) => o == null ? "null" : JsonSerializer.Serialize(o);
            var changes = new List<string>();
            void Check(string property, string label, object? now, object? then)
            {
                if (TryProperty(root, property, out _) && Json(now) != Json(then)) changes.Add(label);
            }

            Check("MaxProfilesPerUser", "profiles per account", live.MaxProfilesPerUser, incoming.MaxProfilesPerUser);
            Check("UserProfileLimitOverrides", "profile limits for some accounts", live.UserProfileLimitOverrides ?? new List<UserProfileLimitOverride>(), incoming.UserProfileLimitOverrides ?? new List<UserProfileLimitOverride>());
            Check("AvatarLibrary", "the avatar library", (live.AvatarLibrary ?? new List<AvatarLibraryItem>()).Select(a => a.Id + "|" + a.DisplayName),
                (incoming.AvatarLibrary ?? new List<AvatarLibraryItem>()).Where(a => a != null && AvatarLibraryItem.IsValidId(a.Id)).Select(a => a.Id + "|" + a.DisplayName));
            Check("DisallowCustomAvatarUploads", "picture uploads", live.DisallowCustomAvatarUploads, incoming.DisallowCustomAvatarUploads);
            Check("ProfileImageQuality", "picture quality", live.ProfileImageQuality, ImageQualities.Normalize(incoming.ProfileImageQuality));
            Check("DefaultAskOnStartup", "Who's Watching on start", live.DefaultAskOnStartup, incoming.DefaultAskOnStartup);
            Check("AlwaysStarkfinLook", "the Starkfin look", live.AlwaysStarkfinLook, incoming.AlwaysStarkfinLook);
            Check("SafeLibraryArtSkippedTitles", "titles never used in library pictures",
                (live.SafeLibraryArtSkippedTitles ?? new List<Guid>()).OrderBy(x => x),
                (incoming.SafeLibraryArtSkippedTitles ?? new List<Guid>()).Where(id => id != Guid.Empty).Distinct().OrderBy(x => x));
            Check("RestrictedMayRequest", "Restricted profiles may request", live.RestrictedMayRequest, incoming.RestrictedMayRequest);
            Check("PanicCodeHash", "the emergency disable code", live.PanicCodeHash ?? string.Empty, incoming.PanicCodeHash ?? string.Empty);
            return changes;
        }

        /// <summary>1.1.22: a fingerprint of an import's plan (ids, fields and settings, not names).</summary>
        internal static string ImportPlanHash(
            IEnumerable<Guid> retire, IEnumerable<(Guid Id, List<string> Fields)> change, IEnumerable<Guid> add,
            IEnumerable<Guid> bringBack, IEnumerable<string> settings, IEnumerable<string> dropped)
        {
            var text = new StringBuilder();
            text.Append("retire:").Append(string.Join(",", retire.OrderBy(x => x)));
            text.Append("|change:").Append(string.Join(",", change.OrderBy(c => c.Id).Select(c => c.Id + "=" + string.Join("+", c.Fields))));
            text.Append("|add:").Append(string.Join(",", add.OrderBy(x => x)));
            text.Append("|back:").Append(string.Join(",", bringBack.OrderBy(x => x)));
            text.Append("|settings:").Append(string.Join(",", settings));
            text.Append("|dropped:").Append(string.Join(",", dropped.OrderBy(x => x, StringComparer.Ordinal)));
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()))).Substring(0, 32).ToLowerInvariant();
        }

        /// <summary>
        /// 1.1.22 (owner, 16 Dec): the dated copies the import saves, newest first, for the
        /// settings page's "Saved copies".
        /// </summary>
        [HttpGet("admin/backups")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        public ActionResult ListBackups()
        {
            var adminError = RequireAdministrator("see the saved copies");
            if (adminError != null) return adminError;
            var plugin = Plugin.Instance;
            if (plugin == null) return BadRequest("Plugin configuration missing.");

            var copies = plugin.ListBackups().Select(f =>
            {
                var saved = Plugin.ReadBackup(f.FullName);
                var rows = saved?.Mappings ?? new List<ProfileMapping>();
                return new
                {
                    name = f.Name,
                    savedUtc = Plugin.BackupTime(f.Name) ?? f.LastWriteTimeUtc,
                    size = f.Length,
                    readable = saved != null,
                    households = saved == null ? (int?)null : rows.Count(m => m.ProfileUserId == m.MasterUserId),
                    profiles = saved == null ? (int?)null : rows.Count(IsProfileRow),
                };
            }).ToList();
            return Ok(copies);
        }

        /// <summary>
        /// 1.1.22 (owner, 16 Dec): restores a saved copy, through the import and nothing else: the
        /// same dry run (<paramref name="dryRun"/>), the same confirmation, a fresh copy first, and
        /// retired profiles whose row is in it brought back. The name must be one the plugin wrote,
        /// found in the folder's listing.
        /// </summary>
        [HttpPost("admin/backups/{name}/restore")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        [ProducesResponseType(StatusCodes.Status409Conflict)]
        public async Task<ActionResult> RestoreBackup([FromRoute] string name, [FromQuery] bool dryRun = false, [FromQuery] bool confirm = false, [FromQuery] string? plan = null)
        {
            var adminError = RequireAdministrator("restore a saved copy");
            if (adminError != null) return adminError;
            var plugin = Plugin.Instance;
            if (plugin == null) return BadRequest("Plugin configuration missing.");

            var path = plugin.BackupPath(name);
            if (path == null)
            {
                _logger.LogWarning("Homestead: a restore asked for a saved copy that isn't one ({Name}); refused.", name?.Length > 120 ? name.Substring(0, 120) : name);
                return NotFound("There's no saved copy by that name.");
            }

            var saved = Plugin.ReadBackup(path);
            if (saved == null) return BadRequest("Homestead couldn't read that saved copy. Nothing was changed.");

            var element = JsonSerializer.SerializeToElement(saved, ImportJson);
            return await ImportCore(element, dryRun, confirm, plan, keepBackup: System.IO.Path.GetFileName(path)).ConfigureAwait(false);
        }

        /// <summary>
        /// 1.1.22 (owner, 16 Dec): the retired profile accounts that still exist, for the settings
        /// page's "Bring back": whether each has a profile row (only then can it come back).
        /// </summary>
        [HttpGet("admin/retired")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        public ActionResult ListRetired()
        {
            var adminError = RequireAdministrator("see the retired profiles");
            if (adminError != null) return adminError;
            var config = Plugin.Instance?.Configuration;
            if (config == null) return BadRequest("Plugin configuration missing.");

            List<Guid> ids;
            List<ProfileMapping> rows;
            lock (ConfigLock)
            {
                ids = (config.RetiredProfileUserIds ?? new List<Guid>()).Distinct().ToList();
                rows = config.Mappings.ToList();
            }

            var list = ids.Select(id => (id, user: _userManager.GetUserById(id)))
                .Where(x => x.user != null)
                .Select(x =>
                {
                    var row = rows.FirstOrDefault(m => m.ProfileUserId == x.id && IsProfileRow(m));
                    var main = row == null ? null : _userManager.GetUserById(row.MasterUserId);
                    return new
                    {
                        id = x.id,
                        account = x.user!.Username,
                        name = row?.ProfileName,
                        household = main?.Username,
                        hasRow = row != null,
                        turnedOff = _userManager.GetUserDto(x.user, string.Empty).Policy?.IsDisabled == true,
                    };
                })
                .OrderBy(x => x.hasRow ? 0 : 1).ThenBy(x => x.account, StringComparer.OrdinalIgnoreCase)
                .ToList();
            return Ok(list);
        }

        /// <summary>
        /// brings back a retired profile whose row is present again (accounts
        /// left that way by an import before 1.1.22). Takes it off the retired list and turns the
        /// account back on. One with no row is refused: off the list, it would be an account of its own.
        /// </summary>
        [HttpPost("admin/retired/{profileUserId}/bring-back")]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        [ProducesResponseType(StatusCodes.Status409Conflict)]
        public async Task<ActionResult> UnretireProfile([FromRoute] Guid profileUserId)
        {
            var adminError = RequireAdministrator("bring back a retired profile");
            if (adminError != null) return adminError;

            var config = Plugin.Instance?.Configuration;
            if (config == null) return BadRequest("Plugin configuration missing.");
            if (_userManager.GetUserById(profileUserId) == null) return NotFound("There is no such account on this server.");

            // 1.1.22: never an administrator. A profile is entered from its household.
            if (IsAdministratorAccount(profileUserId))
            {
                return BadRequest("That account is an administrator account, so it can't be a profile.");
            }

            lock (ConfigLock)
            {
                if (config.RetiredProfileUserIds?.Contains(profileUserId) != true)
                    return NotFound("That account isn't a retired profile.");
                if (!config.Mappings.Any(m => m.ProfileUserId == profileUserId && IsProfileRow(m)))
                {
                    return StatusCode(StatusCodes.Status409Conflict,
                        "That account has no profile row, so it can't come back as a profile. Import a configuration with its row first.");
                }

                // 1.1.22 a save that fails leaves it retired, as the import does.
                var before = Plugin.Snapshot(config);
                Auth.ProfileRetirement.Unrecord(config, new[] { profileUserId });
                try
                {
                    Plugin.Instance?.SaveConfiguration();
                }
                catch (Exception ex)
                {
                    Plugin.Restore(before, config);
                    _logger.LogError(ex, "Homestead: bringing back {ProfileId} couldn't be saved; it stays retired.", profileUserId);
                    return StatusCode(StatusCodes.Status500InternalServerError,
                        "Homestead couldn't save that change. The profile is still retired.");
                }
            }

            await Auth.ProfileRetirement.BringBackAsync(_userManager, new[] { profileUserId }, _logger).ConfigureAwait(false);
            _logger.LogWarning("Homestead: retired profile {ProfileId} was brought back by {Admin}.", profileUserId, GetCurrentUserId());
            return NoContent();
        }

        [HttpPost("update")]
        [RequestSizeLimit(PictureRequestLimit)]
        [PictureBodyLimit(Picture = true)]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public Task<ActionResult> UpdateProfile([FromBody] UpdateProfileRequest request)
            => UpdateProfileCore(request, partial: false);

        /// <summary>
        /// 1.1.22: the same body as /update, but every field left out or
        /// null stays as it is. A route of its own, so a server without it answers 404 and a client
        /// that sends only what changed can never have the rest read as "no limit, every library"
        /// (as a flag in /update would be, by a server that predates it). /list rows and /preferences
        /// say SupportsPartialUpdate where this route exists.
        /// </summary>
        [HttpPost("update-partial")]
        [RequestSizeLimit(PictureRequestLimit)]
        [PictureBodyLimit(Picture = true)]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public Task<ActionResult> UpdateProfilePartial([FromBody] UpdateProfileRequest request)
            => UpdateProfileCore(request, partial: true);

        private async Task<ActionResult> UpdateProfileCore(UpdateProfileRequest request, bool partial)
        {
            var config = Plugin.Instance?.Configuration;
            if (config == null) return BadRequest("Plugin configuration missing.");

            var currentUserIdVal = GetCurrentUserId();
            if (currentUserIdVal == null)
            {
                return Unauthorized();
            }
            Guid currentUserId = currentUserIdVal.Value;

            var currentMapping = config.Mappings.FirstOrDefault(m => m.ProfileUserId == currentUserId);
            Guid masterUserId = currentMapping != null ? currentMapping.MasterUserId : currentUserId;

            if (currentUserId != masterUserId)
            {
                return Unauthorized(MainAccountOnlyMessage);
            }

            // 1.1.10: an account with no row of its own gets one here only if it
            // may have a household (a household of one, or a main account whose profiles name it):
            // an administrator outside a household is refused, as for Add profile.
            if (currentMapping == null && !Auth.HouseholdSwitch.IsHouseholdMember(config.Mappings, config.RetiredProfileUserIds, currentUserId)
                && !IsHouseholdOfOne(config, currentUserId))
            {
                return Refuse(AdminNotHouseholdMessage, AdminNotHouseholdCode);
            }

            // 1.1.10: bounded before anything is checked or written.
            var boundsError = CheckProfileFormBounds(request.ProfileName, request.BlockedTags, request.AllowedTags,
                request.EnabledFolders, request.AllowedMenuItems, request.MaxParentalRating, request.ProfileImage, request.ProfileImageThumb,
                request.AvatarLibraryId, request.Pin, request.MasterPin, request.AvatarColor);
            if (boundsError != null) return BadRequest(boundsError);
            // profile-name rule fix: a rename is serialised with create (the name check and the
            // mapping write must not interleave with another create or rename). Held to the
            // end of the method.
            using var householdGate = await EnterHouseholdGateAsync().ConfigureAwait(false);

            // 1.1.22: the age limit and libraries are read before anything else is
            // checked. A rating that isn't one used to remove the limit; now it is refused.
            if (!TryReadRatingField(request.MaxParentalRating, out var ratingSent, out var ratingScore))
            {
                return BadRequest(NotAnAgeLimitMessage);
            }

            if (request.AllLibraries == true && request.EnabledFolders != null)
            {
                return BadRequest(BothLibraryChoicesMessage);
            }

            // 1.1.22: "not every library" without saying which is no choice at all.
            if (request.AllLibraries == false && request.EnabledFolders == null)
            {
                return BadRequest(NoLibraryChoiceMessage);
            }

            // On /update (not update-partial), a left-out rating is no limit and left-out libraries every library,
            // as before (the Apple apps and Starkfin-other send those choices that way today).
            var changeRating = !partial || ratingSent;
            var changeLibraries = !partial || request.EnabledFolders != null || request.AllLibraries == true;
            // 1.1.22: a null name (not a left-out one, which binds as "") reached
            // request.ProfileName.Trim() for the main account and answered 500.
            if (!partial && request.ProfileName == null)
            {
                return BadRequest(ValidateProfileName(null));
            }

            if (partial)
            {
                // A left-out name is the one stored (a left-out colour is kept further down).
                var stored = config.Mappings.FirstOrDefault(m => m.ProfileUserId == request.ProfileId);
                if (string.IsNullOrWhiteSpace(request.ProfileName))
                {
                    request.ProfileName = stored?.ProfileName ?? string.Empty;
                }
            }

            // Verify Master PIN if master profile has a PIN
            var masterMapping = config.Mappings.FirstOrDefault(m => m.ProfileUserId == masterUserId);
            if (masterMapping != null && !string.IsNullOrEmpty(masterMapping.PinHash))
            {
                if (!VerifyMasterPinLimited(request.MasterPin, masterMapping, config, out var pinRefusal))
                {
                    return pinRefusal!;
                }
            }

            // Enforce ownership: the profile being edited must belong to the caller's master account.
            if (request.ProfileId != masterUserId)
            {
                var nameError = ValidateProfileName(request.ProfileName);
                if (nameError != null) return BadRequest(nameError);

                var mapping = config.Mappings.FirstOrDefault(m => m.ProfileUserId == request.ProfileId);
                if (mapping == null || mapping.MasterUserId != masterUserId)
                {
                    return Unauthorized("Unauthorized profile update attempt.");
                }
            }

            // 1.1.0: Full or Restricted, or nothing (unchanged).
            if (!string.IsNullOrWhiteSpace(request.ProfileType) && !ProfileTypes.IsKnown(request.ProfileType))
            {
                return BadRequest(ProfileTypeMessage);
            }

            // PIN validation: exactly 4 ASCII digits, if provided
            if (!string.IsNullOrEmpty(request.Pin))
            {
                if (!IsValidPin(request.Pin))
                {
                    return BadRequest(PinLengthMessage);
                }
            }

            // the main account's PIN is the household PIN, which approves changes
            // to profiles. It can be changed, never removed; a profile's own PIN still can be.
            // only when there is a PIN to remove. A main account with none today
            // (from before 1.1.21) whose older client sends pin "" on every save changes nothing.
            if (request.Pin == string.Empty && request.ProfileId == masterUserId
                && !string.IsNullOrEmpty(config.Mappings.FirstOrDefault(m => m.ProfileUserId == masterUserId)?.PinHash))
            {
                return BadRequest(HouseholdPinRequiredMessage);
            }

            var targetUser = _userManager.GetUserById(request.ProfileId);
            if (targetUser == null) return NotFound("Target user not found.");

            var masterUser = _userManager.GetUserById(masterUserId);
            if (masterUser == null) return NotFound("The household's main account wasn't found.");
            
            // profile-name rule: names differ only inside one household. Checked before anything is written
            // (the picture is saved a little further down).
            // A save that keeps the profile's own name (trimmed, case-insensitive) is never a
            // clash, even when data made before the profile-name rule already clashes.
            var storedName = config.Mappings.FirstOrDefault(m => m.ProfileUserId == request.ProfileId)?.ProfileName;
            var nameUnchanged = string.Equals(
                (storedName ?? string.Empty).Trim(), request.ProfileName.Trim(),
                StringComparison.OrdinalIgnoreCase);
            if (request.ProfileId != masterUserId
                && !nameUnchanged
                && ProfileNaming.NameTakenInHousehold(config.Mappings, masterUserId, masterUser.Username, request.ProfileName, request.ProfileId))
            {
                return BadRequest(ProfileNaming.AlreadyHaveMessage(request.ProfileName.Trim()));
            }

            var masterUserDto = _userManager.GetUserDto(masterUser, string.Empty);
            var masterPolicy = masterUserDto.Policy;

            // 1.1.22: a library list must name one the main account has, as on /create.
            // An empty list, or one of libraries it can't see, gave the profile no libraries at all.
            if (request.ProfileId != masterUserId && request.EnabledFolders != null)
            {
                var librariesError = CheckCreateLibraries(request.EnabledFolders, GetMasterAccessibleFolders(masterPolicy));
                if (librariesError != null) return BadRequest(librariesError);
            }

            var allowedTagsError = ValidateAllowedTags(masterPolicy, request.AllowedTags);
            if (allowedTagsError != null)
            {
                return BadRequest(allowedTagsError);
            }

            // Tag filters: a null list means "leave unchanged", so fall back to what's stored.
            var existingMapping = config.Mappings.FirstOrDefault(m => m.ProfileUserId == request.ProfileId);
            List<string>? profileBlockedTags = request.BlockedTags != null
                ? NormalizeTags(request.BlockedTags)
                : existingMapping?.BlockedTags;
            List<string>? profileAllowedTags = request.AllowedTags != null
                ? NormalizeTags(request.AllowedTags)
                : existingMapping?.AllowedTags;

            // 1.1.1: /list sends a main account with no Homestead picture its
            // Jellyfin picture's address, and the form sends back what it was given. That is
            // "unchanged", never a picture to store.
            if (request.ProfileImage != null && request.ProfileImage.StartsWith("/Users/", StringComparison.OrdinalIgnoreCase))
            {
                request.ProfileImage = null;
                request.ProfileImageThumb = null;
            }

            // The picture first, before anything else is written. A refused one answers 400
            // with the reason and leaves the profile exactly as it was: the picture it has,
            // its name and everything else in this request. A rejected picture used to be
            // stored as "none", so a 3 MB upload deleted the existing one and answered 200
            // (R-1108).
            string? newImageUrl = null;
            var imageChanged = false;
            if (!string.IsNullOrEmpty(request.AvatarLibraryId))
            {
                var copied = CopyLibraryAvatarToProfile(request.ProfileId, request.AvatarLibraryId);
                if (copied.Error != null) return BadRequest(copied.Error);
                newImageUrl = copied.Url;
                imageChanged = true;
            }
            else if (request.ProfileImage != null)
            {
                var saved = SaveProfileImage(request.ProfileId, request.ProfileImage, request.ProfileImageThumb, existingMapping?.ProfileImage);
                if (saved.Error != null) return BadRequest(saved.Error);
                newImageUrl = saved.Url;
                imageChanged = true;
            }

            // Renaming logic
            if (request.ProfileId != masterUserId)
            {
                // profile-name rule: keep the account's username when it already fits the new name, otherwise
                // find a free one. A taken username is never a reason to refuse.
                var takenUsernames = new HashSet<string>(
                    GetAllUsers().Where(u => u.Id != targetUser.Id).Select(u => u.Username),
                    StringComparer.OrdinalIgnoreCase);
                string systemUsername = ProfileNaming.ChooseUsername(
                    masterUser.Username, request.ProfileName, takenUsernames.Contains, targetUser.Username);
                if (!string.Equals(targetUser.Username, systemUsername, StringComparison.Ordinal))
                {
                    // Homestead: the public 12.4 RenameUser, which
                    // validates the name and its uniqueness itself, rather than writing
                    // Username onto the entity directly.
                    try
                    {
                        await _userManager.RenameUser(targetUser.Id, targetUser.Username, systemUsername).ConfigureAwait(false);
                    }
                    catch (ArgumentException ex)
                    {
                        _logger.LogWarning(ex, "Homestead: Jellyfin refused to rename {User} to {NewName}.", targetUser.Username, systemUsername);
                        return BadRequest("That profile name can't be used.");
                    }

                    targetUser = _userManager.GetUserById(targetUser.Id) ?? targetUser;
                }
            }

            // Update policy for sub-profiles
            List<Guid>? validatedFolders = null;
            if (request.ProfileId != masterUserId)
            {
                // unrated-items block: the sync's gate, taken before the account is read, so reading the
                // account, reading the limits record, working out the limits and writing them
                // all happen inside it. Read first and gated later, a sync running in between
                // wrote the account and the record, and this request then compared the old
                // account with the new record (the interleave the gate exists to prevent) and
                // wrote the old policy back over the sync's.
                using var limitsGate = await Auth.ProfilePolicySync.EnterAsync().ConfigureAwait(false);
                masterPolicy = _userManager.GetUserDto(masterUser, string.Empty).Policy;
                var targetUserDto = _userManager.GetUserDto(targetUser, string.Empty);
                var targetPolicy = targetUserDto.Policy;

                // Set parental rating, never above the master's.
                //
                // The form has no sub-score, so the one on the account survives as long as the
                // score is the one already set. Dropping it on every save loosened a TV-PG
                // limit set in Dashboard -> Users to "anything scored PG" whenever the profile
                // was saved for any reason, a new avatar included.
                // 1.1.22: read above; on update-partial, a left-out rating stays as it is.
                int? requestedRating = ratingScore;
                if (changeRating && requestedRating != targetPolicy.MaxParentalRating)
                {
                    targetPolicy.MaxParentalRating = requestedRating;
                    targetPolicy.MaxParentalSubRating = null;
                }

                (targetPolicy.MaxParentalRating, targetPolicy.MaxParentalSubRating) = ClampRating(
                    targetPolicy.MaxParentalRating, targetPolicy.MaxParentalSubRating,
                    masterPolicy.MaxParentalRating, masterPolicy.MaxParentalSubRating);

                // unrated-items block: a profile with an age limit below R18 blocks every kind of unrated item; one
                // without (or at 18 or more) goes back to its master's set (and anything set on the profile's own account).
                // The same rule and the same record as every sync, under the sync's gate (taken
                // above, before the account was read).
                Auth.InheritedLimits.Outcome savedLimits;
                ProfileLimits? ownBefore;
                ProfileLimits? lastAppliedBefore;
                lock (ConfigLock)
                {
                    var row = config.Mappings.FirstOrDefault(m => m.ProfileUserId == request.ProfileId);
                    ownBefore = row?.OwnLimits?.Copy();
                    lastAppliedBefore = row?.LastAppliedLimits?.Copy();
                }
                savedLimits = Auth.InheritedLimits.Resolve(
                    Auth.ProfilePolicySync.LimitsOf(masterPolicy), Auth.ProfilePolicySync.LimitsOf(targetPolicy),
                    ownBefore, lastAppliedBefore,
                    ageLimited: Auth.InheritedLimits.BlocksUnrated(targetPolicy.MaxParentalRating));
                ApplyLimits(targetPolicy, savedLimits.Applied);

                // Tag-based filtering (clamped so it can never exceed the master's)
                var (resolvedBlockedTags, resolvedAllowedTags) =
                    ResolveTagPolicy(masterPolicy, profileBlockedTags, profileAllowedTags);
                targetPolicy.BlockedTags = resolvedBlockedTags;
                targetPolicy.AllowedTags = resolvedAllowedTags;

                // Library access propagation
                if (request.EnabledFolders != null)
                {
                    var masterAccessible = GetMasterAccessibleFolders(masterPolicy);
                    validatedFolders = (ParseFolderIds(request.EnabledFolders) ?? new List<Guid>()).Where(id => masterAccessible.Contains(id)).ToList();

                    targetPolicy.EnableAllFolders = false;
                    targetPolicy.EnabledFolders = validatedFolders.ToArray();

                    var allFolders = _libraryManager.GetVirtualFolders();
                    var blockedMediaFolders = allFolders
                        .Select(f => Guid.TryParse(f.ItemId, out var id) ? id : Guid.Empty)
                        .Where(id => id != Guid.Empty && !validatedFolders.Contains(id))
                        .ToArray();

                    var masterBlocked = masterPolicy.BlockedMediaFolders ?? Array.Empty<Guid>();
                    targetPolicy.BlockedMediaFolders = blockedMediaFolders.Union(masterBlocked).ToArray();
                }
                else if (changeLibraries)
                {
                    targetPolicy.EnableAllFolders = masterPolicy.EnableAllFolders;
                    targetPolicy.EnabledFolders = masterPolicy.EnabledFolders;
                    targetPolicy.BlockedMediaFolders = masterPolicy.BlockedMediaFolders;

                    var masterAccessible = GetMasterAccessibleFolders(masterPolicy);
                    validatedFolders = masterAccessible.ToList();
                }

                await _userManager.UpdatePolicyAsync(targetUser.Id, targetPolicy).ConfigureAwait(false);

                // unrated-items block: recorded on the live row, as the sync does; saved with the rest below.
                lock (ConfigLock)
                {
                    var row = config.Mappings.FirstOrDefault(m => m.ProfileUserId == request.ProfileId);
                    if (row != null)
                    {
                        row.OwnLimits = savedLimits.Own;
                        row.LastAppliedLimits = savedLimits.Applied;
                    }
                }
            }

            lock (ConfigLock)
            {
                // Fetch or create mapping for this profile inside the lock
                var mappingEntry = config.Mappings.FirstOrDefault(m => m.ProfileUserId == request.ProfileId);
                if (mappingEntry == null && request.ProfileId == masterUserId)
                {
                    mappingEntry = new ProfileMapping
                    {
                        ProfileUserId = masterUserId,
                        MasterUserId = masterUserId,
                        ProfileName = masterUser.Username,
                    };
                    config.Mappings.Add(mappingEntry);
                }

                if (mappingEntry != null)
                {
                    // Update basic mapping properties (only for sub-profiles; master name is read-only)
                    if (request.ProfileId != masterUserId)
                    {
                        mappingEntry.ProfileName = request.ProfileName.Trim();
                    }

                    // 1.1.22: on update-partial, a left-out colour stays as it is.
                    if (!partial || request.AvatarColor != null)
                    {
                        mappingEntry.AvatarColor = SanitizeAvatarColor(request.AvatarColor);
                    }

                    // Null leaves it alone, so a caller that predates the field — or one
                    // sending a partial update — cannot silently switch the background off.
                    // The main account is always Full; a profile's type changes only when sent.
                    if (request.ProfileId != masterUserId && !string.IsNullOrWhiteSpace(request.ProfileType))
                    {
                        mappingEntry.ProfileType = ProfileTypes.Normalize(request.ProfileType);
                    }

                    if (request.TransparentAvatar.HasValue)
                    {
                        mappingEntry.TransparentAvatar = request.TransparentAvatar.Value;
                    }

                    if (imageChanged)
                    {
                        mappingEntry.ProfileImage = newImageUrl;
                    }

                    // 1.1.18: while the stored picture is a built-in cartoon, its colour is
                    // Homestead's, whatever was sent (an older app's tint included).
                    if (!string.IsNullOrEmpty(mappingEntry.ProfileImage))
                    {
                        var cartoon = CartoonColorOf(request.ProfileId);
                        if (cartoon != null)
                        {
                            mappingEntry.AvatarColor = cartoon;
                            mappingEntry.TransparentAvatar = false; // cartoons are opaque
                        }
                    }

                    // 1.1.2: the plugin menu items a Restricted profile may see.
                    if (request.AllowedMenuItems != null && request.ProfileId != masterUserId)
                    {
                        // 1.1.7: never Jellyfin's own home link (header:#/), which 1.1.5 offered.
                        mappingEntry.AllowedMenuItems = CleanMenuItemKeys(request.AllowedMenuItems)
                            .Where(k => !HouseholdManageController.IsJellyfinHomeKey(k)).ToList();
                    }

                    // Handle PIN updates
                    if (request.Pin == string.Empty)
                    {
                        mappingEntry.PinHash = string.Empty;
                    }
                    else if (request.Pin != null)
                    {
                        mappingEntry.PinHash = HashPin(request.Pin);
                    }

                    // Handle lockout timer update
                    if (request.LockoutMinutes.HasValue)
                    {
                        mappingEntry.LockoutMinutes = ClampLockoutMinutes(request.LockoutMinutes.Value);
                    }

                    // Update stored library list (plugin's ground truth)
                    if (validatedFolders != null)
                    {
                        mappingEntry.EnabledFolders = validatedFolders;
                        // Nothing ticked means every library the master has, then and later.
                        mappingEntry.AllLibraries = request.EnabledFolders == null;
                        // What was just written to the account, so the next sign-in does not
                        // take this save for an administrator's change in Dashboard -> Users
                        // (R-1042). Null when the master's own folder policy was copied: the
                        // sign-in records what it applies.
                        mappingEntry.LastAppliedFolders = request.EnabledFolders != null ? validatedFolders.ToList() : null;
                    }

                    // Store the profile's own tag lists, not the master-merged result, so later
                    // changes to the master's tags flow through instead of staying baked in.
                    // Sub-profiles only: the master's tag policy is managed in Jellyfin itself,
                    // and the block above never applies these to the master's user account.
                    if (request.ProfileId != masterUserId)
                    {
                        if (request.BlockedTags != null)
                        {
                            mappingEntry.BlockedTags = NormalizeTags(request.BlockedTags);
                        }
                        if (request.AllowedTags != null)
                        {
                            mappingEntry.AllowedTags = NormalizeTags(request.AllowedTags);
                        }
                    }

                    if (request.BypassPinOnLocalNetwork.HasValue)
                    {
                        mappingEntry.BypassPinOnLocalNetwork = request.BypassPinOnLocalNetwork.Value;
                    }
                }

                Plugin.Instance?.SaveConfiguration();
            }

            // 1.1.1: a built-in avatar is the account's Jellyfin picture too.
            if (imageChanged)
            {
                await SyncJellyfinPictureAsync(request.ProfileId, removed: newImageUrl == null).ConfigureAwait(false);
            }

            return Ok();
        }

        // ── A member's own picture ────────────────────────────────────────────────
        // A household member (a profile, or a main account) sets and reads its OWN picture
        // with its own token and no household PIN. Nothing else on the row changes, and no
        // other row is reachable: there is no profile id in the request. The Starkfin apps
        // call these for a profile's own avatar choice and read a 404 as an older Homestead,
        // so a refusal here is never a 404.

        internal const string OwnPictureRefusal = "Only a household member can set its own picture here.";
        internal const string OwnPictureMissing = "No picture was sent.";

        internal const string ProfileTypeMessage = "A profile type must be Full or Restricted.";

        /// <summary>The <c>X-Homestead-Refusal</c> value for an account outside any household.</summary>
        internal const string NotInHouseholdCode = "not-in-household";

        /// <summary>
        /// Whether the caller may set and read its own picture here: a household profile (one
        /// main, not retired), a household main (not retired, with its own row or a profile), or
        /// (1.1.2.4) any other account that isn't an administrator. Any account that isn't an
        /// administrator may start a household, as in the apps: with no profiles yet it is the
        /// main account of a household of one, and its picture is its own (its row is made, as
        /// for a main account with none). Refused: a retired profile, an account two mains claim,
        /// an administrator outside a household (the owner's rule), an account Jellyfin doesn't know.
        /// </summary>
        internal bool IsOwnPictureCaller(PluginConfiguration config, Guid callerId)
        {
            var rows = config.Mappings ?? new List<ProfileMapping>();
            var retired = config.RetiredProfileUserIds ?? new List<Guid>();
            if (Auth.HouseholdSwitch.MainOf(rows, retired, callerId) != null
                || Auth.HouseholdSwitch.IsHouseholdMember(rows, retired, callerId))
                return true;
            return IsHouseholdOfOne(config, callerId);
        }

        /// <summary>The caller's own current picture: <c>{ ProfileImage }</c>, null when it has none.</summary>
        [HttpGet("me/picture")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        public ActionResult<object> GetOwnPicture()
        {
            var callerVal = GetCurrentUserId();
            if (callerVal == null) return Unauthorized();
            var callerId = callerVal.Value;

            var snapshot = ReadConfigSnapshot();
            if (snapshot == null) return BadRequest("Plugin configuration missing.");
            if (!IsOwnPictureCaller(snapshot, callerId))
                return Refuse(OwnPictureRefusal, NotInHouseholdCode);

            var row = snapshot.Mappings.FirstOrDefault(m => m.ProfileUserId == callerId);
            return Ok(new OwnPictureAnswer { ProfileImage = string.IsNullOrEmpty(row?.ProfileImage) ? null : row!.ProfileImage });
        }

        /// <summary>
        /// Sets the caller's own picture, without the household PIN. The picture goes through
        /// <see cref="ProfilesBaseController.SaveProfileImage"/>, so every check <c>/update</c>
        /// makes (type, size, the uploads-off setting) applies, and only a <c>data:image/</c>
        /// picture is taken: a member can't point the household's screens at another server.
        /// Then, as <c>/update</c> does for a picture, the row's <c>ProfileImage</c> is written
        /// and the configuration saved; <c>/update</c> raises nothing else for a picture.
        /// </summary>
        [HttpPost("me/picture")]
        [RequestSizeLimit(PictureRequestLimit)]
        [PictureBodyLimit(Picture = true)]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
        public async Task<ActionResult<object>> SetOwnPicture([FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] OwnPictureRequest? request)
        {
            var callerVal = GetCurrentUserId();
            if (callerVal == null) return Unauthorized();
            var callerId = callerVal.Value;

            var config = Plugin.Instance?.Configuration;
            if (config == null) return BadRequest("Plugin configuration missing.");

            bool member;
            string? currentImage;
            lock (ConfigLock)
            {
                member = IsOwnPictureCaller(config, callerId);
                currentImage = config.Mappings.FirstOrDefault(m => m.ProfileUserId == callerId)?.ProfileImage;
            }
            if (!member) return Refuse(OwnPictureRefusal, NotInHouseholdCode);

            var key = "own-picture_" + callerId.ToString("N");
            if (!RateLimiter.OwnPicture.TryBegin(key))
                return TooManyAttempts(RateLimiter.OwnPicture, key, "Too many picture changes.");

            var input = request?.ProfileImage;
            var libraryId = request?.AvatarLibraryId?.Trim();
            if (string.IsNullOrEmpty(libraryId))
            {
                if (string.IsNullOrWhiteSpace(input)) return BadRequest(OwnPictureMissing);
                if (!input.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)) return BadRequest("Not a supported image.");
            }
            else
            {
                // 1.1.1: an avatar by id, under the same rules as /update.
                var libraryError = CheckLibraryAvatar(libraryId);
                if (libraryError != null) return BadRequest(libraryError);
            }

            // The same gate /update holds, so the two never write this row's picture at once.
            using var householdGate = await EnterHouseholdGateAsync().ConfigureAwait(false);

            var saved = string.IsNullOrEmpty(libraryId)
                ? SaveProfileImage(callerId, input, request!.ProfileImageThumb, currentImage)
                : CopyLibraryAvatarToProfile(callerId, libraryId);
            if (saved.Error != null) return BadRequest(saved.Error);
            // 1.1.18: a built-in cartoon brings its own colour, by its bytes (an app may upload the
            // PNG itself), and is opaque. Anything else keeps the profile's colour.
            var cartoonColor = CartoonColorOf(callerId);

            lock (ConfigLock)
            {
                // Checked again: the household can have changed while the picture was written.
                if (!IsOwnPictureCaller(config, callerId))
                    return Refuse(OwnPictureRefusal, NotInHouseholdCode);

                var rows = config.Mappings.Where(m => m.ProfileUserId == callerId).ToList();
                if (rows.Count == 0)
                {
                    // A main account with profiles but no row of its own, as /update makes one.
                    var user = _userManager.GetUserById(callerId);
                    var row = new ProfileMapping
                    {
                        ProfileUserId = callerId,
                        MasterUserId = callerId,
                        ProfileName = user?.Username ?? string.Empty,
                    };
                    config.Mappings.Add(row);
                    rows.Add(row);
                }
                foreach (var row in rows)
                {
                    row.ProfileImage = saved.Url;
                    if (cartoonColor != null)
                    {
                        row.AvatarColor = cartoonColor;
                        row.TransparentAvatar = false;
                    }
                }
                Plugin.Instance?.SaveConfiguration();
            }

            _logger.LogInformation("Homestead: {Id} set its own picture.", callerId);
            // 1.1.1: a built-in avatar is the account's Jellyfin picture too.
            await SyncJellyfinPictureAsync(callerId, removed: false).ConfigureAwait(false);
            return Ok(new OwnPictureAnswer { ProfileImage = saved.Url, AvatarColor = cartoonColor });
        }

        /// <summary>
        /// A built-in avatar to preselect (1.1.1): one no account in the caller's
        /// household uses, if any are left, else any offered one; at random. For the first-use
        /// step and Add profile.
        /// </summary>
        [HttpGet("me/avatar-suggestion")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        public ActionResult<object> GetAvatarSuggestion()
        {
            var callerVal = GetCurrentUserId();
            if (callerVal == null) return Unauthorized();
            var snapshot = ReadConfigSnapshot();
            if (snapshot == null) return BadRequest("Plugin configuration missing.");
            if (!IsOwnPictureCaller(snapshot, callerVal.Value)) return Refuse(OwnPictureRefusal, NotInHouseholdCode);
            return Ok(new AvatarSuggestion { AvatarId = SuggestAvatar(snapshot, callerVal.Value) });
        }

        /// <summary>
        /// The first-use avatar step (1.1.1, spec 2026-12-07-server-settings-and-first-avatar,
        /// part C), for the caller, in the spec's order: a synced choice (an <c>avatar</c> key,
        /// empty included) means nothing to do; a built-in avatar as its picture is adopted and
        /// seeded (stamped "0"); its own photo writes "" (stamped now); otherwise ask, with a
        /// suggestion. <c>KeepLetter</c> writes "" (stamped now). The web has no device-local
        /// choice, so the spec's step 2 doesn't apply.
        /// </summary>
        [HttpPost("me/first-avatar")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        public ActionResult<object> FirstAvatar([FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] FirstAvatarRequest? request)
        {
            var callerVal = GetCurrentUserId();
            if (callerVal == null) return Unauthorized();
            var callerId = callerVal.Value;
            var snapshot = ReadConfigSnapshot();
            if (snapshot == null) return BadRequest("Plugin configuration missing.");
            if (!IsOwnPictureCaller(snapshot, callerId)) return Refuse(OwnPictureRefusal, NotInHouseholdCode);

            var prefs = DisplayPreferences;
            if (prefs == null) return Ok(new FirstAvatarAnswer { Ask = false, Reason = "chosen" });

            if (request?.KeepLetter == true)
            {
                Auth.AvatarKeySync.WriteChoice(prefs, callerId, string.Empty, Auth.AvatarKeySync.NowStamp(), _logger);
                return Ok(new FirstAvatarAnswer { Ask = false, Reason = "kept" });
            }

            var current = Auth.AvatarKeySync.Read(prefs, callerId);
            if (current != null && current.ContainsKey(Auth.AvatarKeySync.AvatarKey))
                return Ok(new FirstAvatarAnswer { Ask = false, Reason = "chosen" });

            var stored = StoredPictureBytes(callerId);
            var user = _userManager.GetUserById(callerId);
            var jellyfin = user == null ? null : Auth.JellyfinPictureSync.CurrentBytes(user, out _);
            var slug = Auth.AvatarKeySync.OfferedIdOf(stored) ?? Auth.AvatarKeySync.OfferedIdOf(jellyfin);
            if (slug != null)
            {
                Auth.AvatarKeySync.Seed(prefs, callerId, slug, _logger);
                return Ok(new FirstAvatarAnswer { Ask = false, Reason = "adopted", AvatarId = StarterAvatars.IdPrefix + slug });
            }

            if ((stored != null && stored.Length > 0) || (jellyfin != null && jellyfin.Length > 0))
            {
                Auth.AvatarKeySync.WriteChoice(prefs, callerId, string.Empty, Auth.AvatarKeySync.NowStamp(), _logger);
                return Ok(new FirstAvatarAnswer { Ask = false, Reason = "photo" });
            }

            return Ok(new FirstAvatarAnswer { Ask = true, Reason = "ask", Suggested = SuggestAvatar(snapshot, callerId) });
        }

        /// <summary>A random offered built-in avatar no account in <paramref name="callerId"/>'s household uses, if any are left.</summary>
        internal string? SuggestAvatar(PluginConfiguration snapshot, Guid callerId)
        {
            var rows = snapshot.Mappings ?? new List<ProfileMapping>();
            var main = Auth.HouseholdSwitch.MainOf(rows, snapshot.RetiredProfileUserIds, callerId) ?? callerId;
            var members = rows.Where(m => m != null && (m.MasterUserId == main || m.ProfileUserId == main))
                .Select(m => m.ProfileUserId).Append(main).Distinct().ToList();
            var prefs = DisplayPreferences;
            var used = new HashSet<string>(StringComparer.Ordinal);
            foreach (var id in members)
            {
                var slug = Auth.AvatarKeySync.OfferedIdOf(StoredPictureBytes(id));
                if (slug != null) used.Add(slug);
                try
                {
                    var chosen = prefs == null ? null : Auth.AvatarKeySync.Read(prefs, id);
                    if (chosen != null && chosen.TryGetValue(Auth.AvatarKeySync.AvatarKey, out var key) && !string.IsNullOrEmpty(key)) used.Add(key!);
                }
                catch (Exception)
                {
                    // Unreadable prefs: that account's choice just isn't counted.
                }
            }

            var offered = StarterAvatars.Offered.Select(a => a.Slug).ToList();
            if (offered.Count == 0) return null;
            var free = offered.Where(s => !used.Contains(s)).ToList();
            var pool = free.Count > 0 ? free : offered;
            return StarterAvatars.IdPrefix + pool[System.Security.Cryptography.RandomNumberGenerator.GetInt32(pool.Count)];
        }

        /// <summary>
        /// Script served when the emergency disable is active. It only undoes what a
        /// previously loaded copy may have left behind — the overlay, the scroll lock, the
        /// injected button — and then does nothing at all.
        /// </summary>
        private const string InertProfilesJs =
            "/* Homestead: emergency disable active. Restart Jellyfin to restore the plugin. */\n" +
            "(function(){try{\n" +
            "  var o=document.getElementById('profiles-gate-overlay'); if(o)o.remove();\n" +
            "  var b=document.getElementById('profiles-floating-bubble'); if(b)b.remove();\n" +
            "  var s=document.getElementById('profiles-sidebar-link'); if(s)s.remove();\n" +
            "  document.body.classList.remove('profiles-no-scroll');\n" +
            "  document.documentElement.classList.remove('profiles-no-scroll');\n" +
            "  document.documentElement.style.removeProperty('opacity');\n" +
            // The head script's startup cover, raised for a gate this script will never draw.
            "  document.documentElement.removeAttribute('data-jpf-cover');\n" +
            "  localStorage.removeItem('jpf-sw');\n" +
            "  console.warn('Homestead is disabled until the server restarts.');\n" +
            "}catch(e){}})();\n";

        [HttpGet("profiles.js")]
        [AllowAnonymous]
        [Produces("application/javascript")]
        public ActionResult GetProfilesJs()
        {
            // Emergency disable: serve an inert script instead of the switcher. Answered
            // before the cache and the ETag so a browser holding a 304-able copy of the real
            // script still gets this one — the whole point is to recover a client that the
            // plugin has made unusable, and a conditional request must not defeat that.
            if (Plugin.IsPanicDisabled)
            {
                Response.Headers["Cache-Control"] = "no-store";
                return Content(InertProfilesJs, "application/javascript");
            }

            // CachedProfilesJs lives on ProfilesBaseController as a static field.
            // It is loaded once per app lifetime — no reason to read the embedded
            // resource on every browser page load.
            if (CachedProfilesJs == null)
            {
                lock (JsCacheLock)
                {
                    if (CachedProfilesJs == null)
                    {
                        var assembly = typeof(Plugin).Assembly;
                        using var stream = assembly.GetManifestResourceStream("Jellyfin.Plugin.Homestead.Web.profiles.js");
                        if (stream == null) return NotFound();
                        using var reader = new StreamReader(stream);
                        CachedProfilesJs = PublishStyles(PublishLocales(reader.ReadToEnd()));
                    }
                }
            }

            // The script URL normally carries a ?v={version} cache-buster, but when the plugin
            // cannot rewrite index.html (read-only web root) that query string stays pinned to
            // an older version. A long immutable cache would then serve stale client code
            // indefinitely and new features would silently never appear.
            //
            // Tagging the response with the plugin version and asking for revalidation means a
            // stale URL still picks up new code on its own within max-age, while unchanged
            // content costs only a 304.
            var etag = "\"" + GetPluginVersion() + "\"";
            Response.Headers["ETag"] = etag;
            Response.Headers["Cache-Control"] = "public, max-age=300, must-revalidate";

            if (string.Equals(Request.Headers["If-None-Match"].ToString(), etag, StringComparison.Ordinal))
            {
                return StatusCode(StatusCodes.Status304NotModified);
            }

            return Content(CachedProfilesJs, "application/javascript");
        }

        /// <summary>
        /// Fills in the client's list of available translations as the script is served.
        /// <para>
        /// profiles.js ships with an empty list and a marker comment. Rewriting it here
        /// means the browser knows which languages exist without a request that every
        /// English reader would also pay for, and — the point of it — without a
        /// contributor having to edit JavaScript to register a file they just added.
        /// </para>
        /// <para>
        /// A plain string replace on an exact literal, not a regex over the whole file:
        /// this runs on the script every client loads, and the failure mode of a clever
        /// pattern here is a corrupted script rather than a missing translation. If the
        /// marker is ever edited away the replace simply does nothing, the list stays
        /// empty, and every client keeps rendering English.
        /// </para>
        /// </summary>
        internal static string PublishLocales(string js)
        {
            const string marker = "let SUPPORTED_LOCALES = []; // __HOMESTEAD_LOCALES__";

            var codes = EmbeddedLocales.Value.OrderBy(c => c, StringComparer.Ordinal);
            var list = string.Join(", ", codes.Select(c => "'" + c + "'"));

            return js.Replace(
                marker,
                "let SUPPORTED_LOCALES = [" + list + "]; // __HOMESTEAD_LOCALES__",
                StringComparison.Ordinal);
        }

        // ── Translations ────────────────────────────────────────────────────────────
        // English ships inline in profiles.js — it is the fallback every client already
        // has, so it is never requested here. This endpoint only ever serves the other
        // languages, each embedded as its own Web/i18n/{locale}.json resource, fetched
        // by the client once Jellyfin's Display language for the signed-in user asks for
        // one.
        //
        // Adding a language is one JSON file in Web/i18n and nothing else: the .csproj
        // embeds that folder by wildcard, the set below is read back out of the assembly
        // rather than written by hand, and GetProfilesJs tells the client what it found.
        // See docs/developer-api.md, "Adding a translation".

        /// <summary>
        /// Locale codes with a translation file embedded in the assembly, discovered from
        /// the resource names rather than maintained as a list.
        /// <para>
        /// A hand-kept list is a second place to edit and therefore a place to forget: a
        /// contributor who added the file and not the entry got a file that was shipped,
        /// served, and never requested — working code that does nothing, with no error to
        /// point at it.
        /// </para>
        /// </summary>
        internal static IReadOnlyCollection<string> SupportedI18nLocales => EmbeddedLocales.Value;

        /// <summary>
        /// Splices <c>Web/styles.css</c> into the served script.
        /// <para>
        /// The stylesheet used to be a 1,400-line template literal inside
        /// <c>injectStyles</c>. In 1.5.2 a code comment in it contained two backticks; they
        /// closed and reopened the literal, the file stayed valid JavaScript so
        /// <c>node --check</c> passed, and at runtime <c>injectStyles</c> threw three calls
        /// into <c>init()</c> and took the nine steps after it down. 1.5.2 and 1.5.3-beta
        /// shipped dead. The stylesheet is a real .css file now, so there is no host string
        /// left for its contents to terminate.
        /// </para>
        /// <para>
        /// Encoded as a JSON string literal rather than interpolated. That is what makes the
        /// guarantee hold in both directions: JSON escaping is total, so a quote, a
        /// backslash, a newline or a backtick in the CSS is data, not syntax. The default
        /// encoder also escapes every non-ASCII character to <c>\uXXXX</c>, which
        /// incidentally removes U+2028 and U+2029 — legal in a JavaScript string only since
        /// ES2019, and a syntax error on the Chromium 68 televisions this has to run on.
        /// </para>
        /// <para>
        /// Same shape as <see cref="PublishLocales"/>: a plain replace on an exact literal.
        /// If the marker is ever edited away this does nothing and the plugin renders
        /// unstyled — loud and immediate, unlike a literal that truncates in silence.
        /// </para>
        /// </summary>
        internal static string PublishStyles(string js)
        {
            const string marker = "let HOMESTEAD_STYLES = \"\"; // __HOMESTEAD_STYLES__";

            var css = EmbeddedStyles.Value;
            if (css == null) return js;

            return js.Replace(
                marker,
                "let HOMESTEAD_STYLES = " + System.Text.Json.JsonSerializer.Serialize(css)
                    + "; // __HOMESTEAD_STYLES__",
                StringComparison.Ordinal);
        }

        /// <summary>The stylesheet, read once. Null when the resource is missing.</summary>
        private static readonly Lazy<string?> EmbeddedStyles = new(() =>
        {
            using var stream = typeof(ProfilesController).Assembly
                .GetManifestResourceStream("Jellyfin.Plugin.Homestead.Web.styles.css");
            if (stream == null) return null;
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        });

        private const string I18nResourcePrefix = "Jellyfin.Plugin.Homestead.Web.i18n.";

        /// <summary>A BCP-47-ish tag: "fr", "pt-BR", "zh-Hans". Deliberately narrow.</summary>
        private static readonly System.Text.RegularExpressions.Regex LocaleCodeRegex =
            new("^[a-zA-Z]{2,3}(-[a-zA-Z0-9]{2,8})*$",
                System.Text.RegularExpressions.RegexOptions.Compiled);

        private static readonly Lazy<HashSet<string>> EmbeddedLocales = new(() =>
        {
            var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // typeof(ProfilesController), not typeof(Plugin): same assembly, but naming
            // Plugin forces its base type out of MediaBrowser.Common to load, which makes
            // this unreachable from a test harness that has only the plugin DLL.
            foreach (var name in typeof(ProfilesController).Assembly.GetManifestResourceNames())
            {
                if (!name.StartsWith(I18nResourcePrefix, StringComparison.Ordinal)) continue;
                if (!name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;

                var code = name.Substring(
                    I18nResourcePrefix.Length,
                    name.Length - I18nResourcePrefix.Length - ".json".Length);

                // The name comes from the build, not from a request, but a malformed one
                // would still be published to every client as a locale to go and fetch.
                if (LocaleCodeRegex.IsMatch(code)) found.Add(code);
            }
            return found;
        });


        private static readonly ConcurrentDictionary<string, string?> CachedI18nJson = new();

        /// <summary>
        /// The embedded translation for <paramref name="code"/>, or null if it could not be
        /// read. Loaded once per app lifetime, the same reasoning as CachedProfilesJs — but
        /// <b>only a successful read is remembered</b>.
        /// <para>
        /// This was <c>GetOrAdd</c> with a factory that returned null on failure, and GetOrAdd
        /// stores whatever the factory returns. One read that came back empty, for any reason,
        /// put a permanent null in the dictionary: every later request for that language took
        /// the cached null and answered without going near the assembly again. The language
        /// was gone until the server restarted, and because <c>t()</c> falls back to English
        /// per key, what a household saw was the interface quietly reverting to English with
        /// nothing logged to say why.
        /// </para>
        /// <para>
        /// A read that throws is not cached either — that is precisely the transient case that
        /// has to be retried rather than remembered.
        /// </para>
        /// </summary>
        internal static string? ReadLocaleJson(string code, ILogger? logger = null)
        {
            // The set ignores case and the resource lookup does not. "pt-br" passed the
            // endpoint's membership check, then asked the assembly for a resource named
            // pt-br.json when the file is pt-BR.json, got null, and was answered 503 — "ask
            // again" — forever. Resolved to the embedded spelling first, which also keys the
            // cache by the file rather than by however the caller happened to type it.
            if (!EmbeddedLocales.Value.TryGetValue(code, out var canonical)) return null;
            code = canonical;

            if (CachedI18nJson.TryGetValue(code, out var cached) && cached != null) return cached;

            string? json = null;
            try
            {
                var assembly = typeof(Plugin).Assembly;
                using var stream = assembly.GetManifestResourceStream($"Jellyfin.Plugin.Homestead.Web.i18n.{code}.json");
                if (stream != null)
                {
                    using var reader = new StreamReader(stream);
                    json = reader.ReadToEnd();
                }
            }
            catch (Exception ex)
            {
                logger?.LogError(ex, "Homestead: Could not read the {Locale} translation.", code);
                return null;
            }

            if (json != null) CachedI18nJson[code] = json;
            return json;
        }

        /// <summary>Cached locale codes. For the harness — nothing in the plugin needs it.</summary>
        internal static IReadOnlyCollection<string> CachedLocaleCodes => CachedI18nJson.Keys.ToArray();

        [HttpGet("i18n/{locale}")]
        [AllowAnonymous]
        [Produces("application/json")]
        public ActionResult GetI18n(string locale)
        {
            // profiles.js requests "fr.json"; strip the extension so the lookup key
            // matches SupportedI18nLocales and the embedded resource name either way.
            var code = locale.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                ? locale[..^5]
                : locale;

            // Checked before the cache is touched, so an unknown code cannot grow the
            // dictionary — the key would otherwise be whatever the caller sent.
            if (!EmbeddedLocales.Value.TryGetValue(code, out var canonical)) return NotFound();
            code = canonical;

            var json = ReadLocaleJson(code, _logger);

            if (json == null)
            {
                // The code is in EmbeddedLocales, so the file is in the assembly and this is a
                // read that failed rather than a language nobody added. 503 says "ask again";
                // 404 would tell the client to stop asking.
                _logger.LogWarning(
                    "Homestead: The {Locale} translation is embedded but could not be read; "
                    + "the client will fall back to English and retry.", code);
                return StatusCode(StatusCodes.Status503ServiceUnavailable);
            }

            // Same cache contract as profiles.js: the plugin version is the cache-buster,
            // so a stale copy still picks up an updated translation within max-age.
            var etag = "\"" + GetPluginVersion() + "-" + code + "\"";
            Response.Headers["ETag"] = etag;
            Response.Headers["Cache-Control"] = "public, max-age=300, must-revalidate";

            if (string.Equals(Request.Headers["If-None-Match"].ToString(), etag, StringComparison.Ordinal))
            {
                return StatusCode(StatusCodes.Status304NotModified);
            }

            return Content(json, "application/json");
        }

        // ── Per-account preferences ────────────────────────────────────────────────
        // Settings that are a matter of taste rather than policy, chosen by the account
        // holder and not by the server administrator. Stored on the master's own mapping so
        // they follow the user to every device they sign in on.

        [HttpGet("preferences")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        public ActionResult<object> GetPreferences()
        {
            var config = Plugin.Instance?.Configuration;
            if (config == null) return BadRequest("Plugin configuration missing.");

            var currentUserIdVal = GetCurrentUserId();
            if (currentUserIdVal == null) return Unauthorized();
            Guid currentUserId = currentUserIdVal.Value;

            // A sub-profile reads its master's preference: the switcher behaves the same way
            // everywhere in the household rather than changing as you move between profiles.
            var currentMapping = config.Mappings.FirstOrDefault(m => m.ProfileUserId == currentUserId);
            Guid masterUserId = currentMapping != null ? currentMapping.MasterUserId : currentUserId;

            var masterMapping = config.Mappings.FirstOrDefault(m => m.ProfileUserId == masterUserId);
            var askOnStartup = StartupPrompt.AskOnStartup(masterMapping, config.DefaultAskOnStartup);
            var mayRequest = RestrictedMayRequestNow(config);
            // 1.1.1.1: no Who's Watching for an administrator outside a household (it can't
            // start one).
            var adminOutside = currentUserId == masterUserId && IsAdministratorOutsideHousehold(config, currentUserId);
            if (adminOutside) askOnStartup = false;

            return Ok(new
            {
                AskOnStartup = askOnStartup,
                // 1.1.1.1: true for an administrator outside a household: the web offers it no
                // Who's Watching, Add profile or Manage Profiles.
                AdministratorOutsideHousehold = adminOutside,
                // Fixed values for older cached scripts (nothing behind them is
                // stored). Switch profile has been in Jellyfin's user menu since 1.1.1.
                SwitcherLocation = "menu",
                SwitcherMode = askOnStartup ? "gate" : "native",
                // The client caches these in localStorage to decide whether to raise the gate
                // before this call returns. Echoing the account they belong to lets it throw
                // the cache away when a different user signs in on the same browser.
                MasterUserId = masterUserId,
                // Whether the switcher should offer the emergency disable link at all. Told
                // to signed-in users only, and it says nothing about what the code is.
                EmergencyCodeConfigured = !string.IsNullOrEmpty(config.PanicCodeHash),
                // Server-wide, set by the administrator: when true, Homestead's screens use
                // the Starkfin look instead of following the account's Jellyfin theme.
                AlwaysStarkfinLook = config.AlwaysStarkfinLook,
                // 1.1.2: Restricted profiles may request through Seerr (the apps show
                // them rating-filtered requesting when this is on).
                RestrictedMayRequest = mayRequest,
                // 1.1.22: POST update-partial exists (left-out fields unchanged).
                SupportsPartialUpdate = true
            });
        }

        [HttpPost("preferences")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        public ActionResult<object> UpdatePreferences([FromBody] UpdatePreferencesRequest request)
        {
            var config = Plugin.Instance?.Configuration;
            if (config == null) return BadRequest("Plugin configuration missing.");

            var currentUserIdVal = GetCurrentUserId();
            if (currentUserIdVal == null) return Unauthorized();
            Guid currentUserId = currentUserIdVal.Value;

            // Unlike reads, only the account holder may write — a sub-profile changing this
            // would silently rewrite the whole household's experience.
            var currentMapping = config.Mappings.FirstOrDefault(m => m.ProfileUserId == currentUserId);
            if (currentMapping != null && currentMapping.MasterUserId != currentUserId)
                return Unauthorized("Only the household's main account can change Who's Watching on start.");

            bool askOnStartup;
            lock (ConfigLock)
            {
                var masterMapping = config.Mappings.FirstOrDefault(m => m.ProfileUserId == currentUserId);
                if (masterMapping == null)
                {
                    masterMapping = new ProfileMapping
                    {
                        ProfileUserId = currentUserId,
                        MasterUserId = currentUserId,
                        ProfileName = _userManager.GetUserById(currentUserId)?.Username ?? "Main account",
                    };
                    config.Mappings.Add(masterMapping);
                }

                if (request.AskOnStartup.HasValue)
                    masterMapping.AskOnStartup = request.AskOnStartup.Value;

                // 1.1.19: a switcherLocation or 1.3.1 switcherMode an older script
                // sends is ignored; nothing about either is stored.
                askOnStartup = StartupPrompt.AskOnStartup(masterMapping, config.DefaultAskOnStartup);
                Plugin.Instance?.SaveConfiguration();
            }

            return Ok(new
            {
                AskOnStartup = askOnStartup,
                SwitcherLocation = "menu",
                SwitcherMode = askOnStartup ? "gate" : "native"
            });
        }

        /// <summary>
        /// Lists the pictures in a folder on the server, so an administrator with a prepared
        /// set can import it instead of uploading file by file (GitHub issue #14).
        /// <para>
        /// Listing and reading are split from importing on purpose. The plugin has no
        /// server-side image library and deliberately keeps it that way — every resize in
        /// Homestead happens on a canvas in the browser. So the browser reads each file through
        /// <c>admin/avatars/scan/file</c>, runs it through the same pipeline an upload uses,
        /// and posts the result back to <c>admin/avatars</c>. The server never decodes an
        /// image, and one code path produces every stored avatar.
        /// </para>
        /// </summary>
        [HttpGet("admin/avatars/scan")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        public ActionResult<object> ScanAvatarFolder([FromQuery] string? path)
        {
            var adminError = RequireAdministrator("import avatars from a folder");
            if (adminError != null) return adminError;

            if (string.IsNullOrWhiteSpace(path)) return BadRequest("Enter a folder path.");

            string full;
            try
            {
                full = Path.GetFullPath(path);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Homestead: Avatar scan path could not be resolved.");
                return BadRequest("That path is not valid.");
            }

            if (!Directory.Exists(full)) return BadRequest("No folder there. Check the path as the server sees it.");

            List<string> files;
            try
            {
                files = Directory.EnumerateFiles(full)
                    .Where(f => StorableImageExtensions.Contains(
                        Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
                    .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                    .Take(MaxScanFiles + 1)
                    .ToList();
            }
            catch (UnauthorizedAccessException)
            {
                return BadRequest("Jellyfin cannot read that folder.");
            }
            catch (IOException ex)
            {
                return BadRequest("That folder could not be read: " + ex.Message);
            }

            bool truncated = files.Count > MaxScanFiles;
            if (truncated) files = files.Take(MaxScanFiles).ToList();

            return Ok(new
            {
                Folder = full,
                Truncated = truncated,
                // Length is read defensively: the folder is on a live filesystem and a
                // file removed between the listing and here would otherwise throw out of
                // the handler as a 500, past the error messages above.
                Files = files.Select(f => new
                {
                    Name = Path.GetFileName(f),
                    Size = FileLengthOrZero(f)
                }).ToList()
            });
        }

        /// <summary>
        /// Returns one file from a scanned folder so the browser can resize it. Administrator
        /// only, and the name is treated as a name rather than a path.
        /// </summary>
        [HttpGet("admin/avatars/scan/file")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        public ActionResult ReadAvatarFolderFile([FromQuery] string? path, [FromQuery] string? name)
        {
            var adminError = RequireAdministrator("import avatars from a folder");
            if (adminError != null) return adminError;

            if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(name)) return BadRequest("Missing file.");

            // A name, not a path. Rejecting separators outright is clearer than normalising
            // them away, and the containment check below is the belt to this pair of braces.
            if (name.IndexOfAny(new[] { '/', '\\' }) >= 0 || name.Contains("..", StringComparison.Ordinal))
            {
                return BadRequest("Invalid file name.");
            }

            var extension = Path.GetExtension(name);
            if (!StorableImageExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
            {
                return BadRequest("Not a supported image.");
            }

            string folder, file;
            try
            {
                folder = Path.GetFullPath(path);
                file = Path.GetFullPath(Path.Combine(folder, name));
            }
            catch
            {
                return BadRequest("That path is not valid.");
            }

            // The resolved file must still be inside the resolved folder.
            var prefix = folder.EndsWith(Path.DirectorySeparatorChar) ? folder : folder + Path.DirectorySeparatorChar;
            if (!file.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return BadRequest("Invalid file name.");
            if (!System.IO.File.Exists(file)) return NotFound();

            var info = new FileInfo(file);
            if (info.Length > MaxScanFileBytes) return BadRequest("That image is too large to import.");

            return ImageFileResult(file, ContentTypeForExtension(extension));
        }

        private static long FileLengthOrZero(string path)
        {
            try { return new FileInfo(path).Length; }
            catch { return 0; }
        }

        /// <summary>
        /// Serves a profile's stored avatar image.
        ///
        /// Intentionally unauthenticated: the URL is used directly as an &lt;img src&gt;, and
        /// browsers do not attach the Authorization header to image requests. This mirrors
        /// how Jellyfin serves its own user images (/Users/{id}/Images/Primary) — the GUID
        /// is the capability, and the content is a low-sensitivity avatar.
        /// </summary>
        /// <param name="size">Pass <c>thumb</c> for the small variant used by grids.</param>
        [HttpGet("image/{profileId}")]
        [AllowAnonymous]
        public ActionResult GetProfileImage(Guid profileId, [FromQuery] string? size = null, [FromQuery(Name = "k")] string? key = null)
        {
            var config = Plugin.Instance?.Configuration;
            if (config == null) return NotFound();

            var mapping = config.Mappings.FirstOrDefault(m => m.ProfileUserId == profileId);
            if (mapping == null || string.IsNullOrEmpty(mapping.ProfileImage)) return NotFound();

            // the address's secret, not the id alone. A wrong or
            // missing key is a picture that doesn't exist.
            if (!PictureKeys.Matches(mapping.PictureKey, key)) return NotFound();

            if (Plugin.Instance == null) return NotFound();

            bool wantThumb = string.Equals(size, "thumb", StringComparison.OrdinalIgnoreCase);
            var found = FindImageFile(ProfileImageFolder, profileId.ToString(), wantThumb);

            if (found == null)
            {
                // The mapping says there is a picture but the file is gone — a manual
                // deletion, a failed restore, or a half-migrated data directory. Logged so
                // the cause is discoverable; the dashboard surfaces a count separately, and
                // the client falls back to the initial-and-colour tile.
                _logger.LogWarning(
                    "Homestead: Profile {Id} references an image that is missing from {Folder}.",
                    profileId, ProfileImageFolder);
                return NotFound();
            }

            // No redirect for externally hosted images: this endpoint is anonymous, so
            // forwarding to a stored URL would turn it into an open redirect. Clients render
            // http(s) avatars straight from the URL in the profile list instead.
            return ImageFileResult(found.Value.Path, found.Value.ContentType);
        }

        // ── Emergency disable ──────────────────────────────────────────────────────
        // If the switcher breaks badly it can make the Jellyfin web interface hard to use —
        // including the settings page needed to uninstall the plugin. This is an escape
        // hatch for that: an administrator sets a long code in advance, and entering it
        // anywhere in the client shuts the plugin's script down until Jellyfin restarts.
        //
        // What it does NOT do is widen anyone's access to content. Library access, parental
        // ratings and tag filters are all enforced in Jellyfin's own user policy server-side,
        // and /switch still demands the target profile's PIN. The real exposure is narrower
        // and worth stating plainly: the gate is what stands between "signed in as the master
        // account" and "must pick a profile", so anyone who knows the code can skip that
        // prompt on a device already signed in to the master account.
        //
        // Hence: off by default, hashed like a PIN, validated only here, rate limited hard,
        // and logged loudly.

        /// <summary>
        /// Validates an emergency disable code and, if it matches, disables the plugin's
        /// client script until the server restarts.
        /// <para>
        /// Deliberately unauthenticated. The whole point is to work when the interface is
        /// broken — an administrator locked behind a failed switcher may be holding a
        /// sub-profile's token, or none at all, so requiring admin rights here would make the
        /// feature useless exactly when it is needed.
        /// </para>
        /// </summary>
        [HttpPost("panic")]
        [AllowAnonymous]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
        public ActionResult<object> Panic([FromBody] PanicRequest request)
        {
            var config = Plugin.Instance?.Configuration;
            if (config == null) return BadRequest("Plugin configuration missing.");

            var ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "127.0.0.1";

            // keyed per IPv6 /64, not per address, since one host
            // has billions of addresses in its /64; and a limit for the whole server on top.
            var addressKey = AddressKey(HttpContext.Connection.RemoteIpAddress);

            // Rate limiting comes first, before the configured/not-configured branch below.
            // Checking it afterwards would make an armed server answer 429 on the sixth
            // attempt while an unarmed one kept answering 400 — the very oracle the matching
            // error messages exist to close.
            // 1.1.10: the home network doesn't count toward the server-wide
            // limit, so guesses from outside can't lock the administrator out at home. It still
            // has its own per-address limit.
            var remote = HttpContext.Connection.RemoteIpAddress;
            var home = remote != null && _networkManager != null && _networkManager.IsInLocalNetwork(remote);
            if (!RateLimiter.Panic.TryBegin(addressKey) || (!home && !RateLimiter.PanicServer.TryBegin(ServerWideKey)))
            {
                _logger.LogWarning(
                    "Homestead: Emergency disable code rate limit hit from {Ip}. Someone is guessing.", ip);
                return StatusCode(StatusCodes.Status429TooManyRequests,
                    "Too many attempts. Try again in an hour, or restart Jellyfin.");
            }

            // Nothing to match against. Answer exactly as a wrong code does, so the response
            // cannot be used to discover whether a server has the feature armed.
            if (string.IsNullOrEmpty(config.PanicCodeHash) || !VerifyPinHash(request.Code, config.PanicCodeHash))
            {
                return BadRequest("Incorrect code.");
            }

            RateLimiter.Panic.Reset(addressKey);
            Plugin.TripPanicDisable();

            // Error level so it stands out in the log without anyone having to know what to
            // look for: this is a deliberate, unauthenticated shutdown of a security feature.
            _logger.LogError(
                "Homestead: EMERGENCY DISABLE activated from {Ip} (device '{Device}', client '{Client}'). " +
                "The profile switcher is now inert and will stay that way until Jellyfin is restarted.",
                ip,
                GetAuthorizationParameter("Device") ?? "unknown",
                GetAuthorizationParameter("Client") ?? "unknown");

            return Ok(new { Disabled = true });
        }

        /// <summary>
        /// Whether the plugin is currently disabled. Unauthenticated and deliberately
        /// minimal: it reveals only what is already obvious from the client's behaviour, and
        /// nothing about whether a code is configured.
        /// <para>
        /// Exists because profiles.js is served with a five-minute cache. A browser reloading
        /// inside that window can re-run the real script from cache after a disable, so the
        /// script asks this on startup whenever it finds its own local disable marker — and
        /// clears the marker when the server says the plugin is back.
        /// </para>
        /// </summary>
        [HttpGet("panic-state")]
        [AllowAnonymous]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public ActionResult<object> GetPanicState()
        {
            Response.Headers["Cache-Control"] = "no-store";
            return Ok(new { Disabled = Plugin.IsPanicDisabled });
        }

        /// <summary>Whether a code is configured, and whether it has been used this run.</summary>
        [HttpGet("admin/panic-status")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        public ActionResult<object> GetPanicStatus()
        {
            var adminError = RequireAdministrator("view the emergency disable settings");
            if (adminError != null) return adminError;

            var config = Plugin.Instance?.Configuration;
            if (config == null) return BadRequest("Plugin configuration missing.");

            // The code itself is never returned — it is stored as a PBKDF2 hash and cannot be
            // read back even here.
            return Ok(new
            {
                IsConfigured = !string.IsNullOrEmpty(config.PanicCodeHash),
                IsCurrentlyDisabled = Plugin.IsPanicDisabled
            });
        }

        [HttpPost("admin/panic-code")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        public ActionResult SetPanicCode([FromBody] PanicRequest request)
        {
            var adminError = RequireAdministrator("change the emergency disable code");
            if (adminError != null) return adminError;

            var config = Plugin.Instance?.Configuration;
            if (config == null) return BadRequest("Plugin configuration missing.");

            // Empty clears it, which is how the feature is turned back off.
            if (string.IsNullOrWhiteSpace(request.Code))
            {
                lock (ConfigLock)
                {
                    config.PanicCodeHash = null;
                    Plugin.Instance?.SaveConfiguration();
                }
                _logger.LogInformation("Homestead: Emergency disable code cleared.");
                return Ok();
            }

            var code = request.Code.Trim();

            // Long, because this is submitted without authentication. The rate limiter caps
            // guessing at five an hour, but a four-digit code would still be reachable.
            if (code.Length < MinPanicCodeLength)
                return BadRequest($"The code must be at least {MinPanicCodeLength} characters.");

            if (code.Length > 128)
                return BadRequest("The code is too long.");

            lock (ConfigLock)
            {
                config.PanicCodeHash = HashPin(code);
                Plugin.Instance?.SaveConfiguration();
            }

            _logger.LogInformation("Homestead: Emergency disable code set by an administrator.");
            return Ok();
        }

        // ── Avatar library ─────────────────────────────────────────────────────────
        // A set of pictures the administrator uploads once for everyone on the server to
        // choose from. The motivating case is TV: <input type="file"> is unusable on a
        // television, so before this the only ways to set a picture there were pasting a
        // URL with an on-screen keyboard, or giving up.

        /// <summary>
        /// The avatars anyone may choose from, plus whether custom uploads are still allowed.
        /// Metadata only — the images themselves come from <c>avatars/{id}</c>.
        /// </summary>
        [HttpGet("avatars")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        public ActionResult<object> GetAvatarLibrary()
        {
            var config = Plugin.Instance?.Configuration;
            if (config == null) return BadRequest("Plugin configuration missing.");
            if (GetCurrentUserId() == null) return Unauthorized();

            return Ok(new
            {
                AllowCustomUploads = !config.DisallowCustomAvatarUploads,
                // What the browser should render a picture at before sending it. Every
                // resize happens on a canvas there, so this is the whole of the quality
                // setting as far as a client is concerned; the server checks MaxBytes.
                Image = DescribeImageSpec(config),
                StarterAvatarsEnabled = StarterAvatars.Enabled(config),
                // The administrator's own first: a household that went to the trouble of
                // uploading pictures wants those seen before the built-in set.
                Avatars = config.AvatarLibrary.Select(a => new
                {
                    a.Id,
                    a.DisplayName,
                    Url = $"/plugins/homestead/avatars/{a.Id}",
                    ThumbUrl = $"/plugins/homestead/avatars/{a.Id}?size=thumb",
                    IsStarter = false,
                    Group = (string?)null,
                    Color = (string?)null
                }).Concat((StarterAvatars.Enabled(config) ? StarterAvatars.Offered : Enumerable.Empty<(string Slug, string DisplayName, string Group)>())
                    .Select(s => new
                    {
                        Id = StarterAvatars.IdFor(s.Slug),
                        s.DisplayName,
                        // 512px PNGs, the apps' own; there is no second rendering.
                        Url = $"/plugins/homestead/avatars/{StarterAvatars.IdFor(s.Slug)}",
                        ThumbUrl = $"/plugins/homestead/avatars/{StarterAvatars.IdFor(s.Slug)}",
                        IsStarter = true,
                        // 1.1.0: the picker's heading for it (Animals, Fantasy, Space, Nature, Food).
                        Group = (string?)s.Group,
                        // 1.1.18: its own background, the profile's avatar colour when chosen.
                        Color = StarterAvatars.ColorFor(s.Slug)
                    })).ToList()
            });
        }

        /// <summary>
        /// Serves a library avatar. Unauthenticated for the same reason as
        /// <see cref="GetProfileImage"/>: it is rendered as an &lt;img src&gt;, and browsers
        /// do not attach Authorization headers to image requests. These are pictures the
        /// administrator published to every user on the server, so there is nothing here
        /// that an authenticated user could not already fetch.
        /// </summary>
        private static object DescribeImageSpec(PluginConfiguration config)
        {
            var spec = ImageQualities.For(config.ProfileImageQuality);
            return new
            {
                Quality = ImageQualities.Normalize(config.ProfileImageQuality),
                spec.MasterSize,
                spec.ThumbSize,
                spec.JpegQuality,
                spec.MaxBytes
            };
        }

        [HttpGet("avatars/{id}")]
        [AllowAnonymous]
        public ActionResult GetLibraryAvatar(string id, [FromQuery] string? size = null)
        {
            var config = Plugin.Instance?.Configuration;
            if (config == null) return NotFound();

            // A starter avatar is served from the assembly. Gone the moment the set is
            // switched off, like any other avatar the administrator withdraws; profiles that
            // chose one hold their own copy and are served from /image, not from here.
            if (StarterAvatars.IsStarterId(id))
            {
                var starter = StarterAvatars.Find(id);
                if (starter == null || !StarterAvatars.Enabled(config)) return NotFound();
                var stream = StarterAvatars.Open(starter.Value.Slug);
                if (stream == null)
                {
                    _logger.LogWarning("Homestead: Starter avatar {Slug} is missing from the plugin assembly.", starter.Value.Slug);
                    return NotFound();
                }

                Response.Headers["Cache-Control"] = "private, max-age=3600";
                Response.Headers["X-Content-Type-Options"] = "nosniff";
                // Streamed from the manifest resource, which is already mapped memory, and
                // answers If-None-Match itself: the validator changes with the plugin version.
                return File(stream, StarterAvatars.ContentType, null,
                    new Microsoft.Net.Http.Headers.EntityTagHeaderValue(StarterAvatars.ETagFor(starter.Value.Slug)));
            }

            // Look the id up rather than trusting it as a filename — it arrives from the
            // URL, and joining unvalidated input to a path is how directory traversal works.
            var item = config.AvatarLibrary.FirstOrDefault(a =>
                string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase));
            if (item == null) return NotFound();

            bool wantThumb = string.Equals(size, "thumb", StringComparison.OrdinalIgnoreCase);
            var found = FindImageFile(AvatarLibraryFolder, item.Id, wantThumb);
            if (found == null)
            {
                _logger.LogWarning(
                    "Homestead: Library avatar {Id} ({Name}) is listed but its file is missing from {Folder}.",
                    item.Id, item.DisplayName, AvatarLibraryFolder);
                return NotFound();
            }

            return ImageFileResult(found.Value.Path, found.Value.ContentType);
        }

        // ── Admin Endpoints ────────────────────────────────────────────────────────

        /// <summary>
        /// Adds an image to the shared avatar library. The client supplies both a full-size
        /// and a thumbnail rendering; nothing is resized server-side.
        /// </summary>
        [HttpPost("admin/avatars")]
        [RequestSizeLimit(PictureRequestLimit)]
        [PictureBodyLimit]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        public ActionResult<object> AddLibraryAvatar([FromBody] AddAvatarRequest request)
        {
            var adminError = RequireAdministrator("manage the avatar library");
            if (adminError != null) return adminError;

            var config = Plugin.Instance?.Configuration;
            if (config == null) return BadRequest("Plugin configuration missing.");

            if (string.IsNullOrWhiteSpace(request.Image))
                return BadRequest("No image supplied.");

            // Hex rather than a raw GUID so the id reads cleanly in a URL and on disk.
            var id = Guid.NewGuid().ToString("N").Substring(0, 12);

            string? extension;
            try
            {
                extension = WriteImageFiles(AvatarLibraryFolder, id, request.Image, request.Thumb, $"library avatar {id}");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Homestead: Failed to write library avatar {Id}.", id);
                return BadRequest("Could not save that image. Check the Jellyfin log for details.");
            }

            if (extension == null)
                return BadRequest($"That image could not be read, or it is larger than the {MaxProfileImageBytes / (1024 * 1024)} MB limit.");

            var name = string.IsNullOrWhiteSpace(request.DisplayName)
                ? "Avatar"
                : request.DisplayName.Trim();
            if (name.Length > 60) name = name.Substring(0, 60);

            var item = new AvatarLibraryItem
            {
                Id = id,
                DisplayName = name,
                Extension = extension,
                UploadedUtc = DateTime.UtcNow
            };

            lock (ConfigLock)
            {
                config.AvatarLibrary.Add(item);
                Plugin.Instance?.SaveConfiguration();
            }

            _logger.LogInformation("Homestead: Added library avatar {Id} ({Name}).", id, name);

            return Ok(new
            {
                item.Id,
                item.DisplayName,
                Url = $"/plugins/homestead/avatars/{item.Id}",
                ThumbUrl = $"/plugins/homestead/avatars/{item.Id}?size=thumb"
            });
        }

        [HttpDelete("admin/avatars/{id}")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public ActionResult DeleteLibraryAvatar(string id)
        {
            var adminError = RequireAdministrator("manage the avatar library");
            if (adminError != null) return adminError;

            var config = Plugin.Instance?.Configuration;
            if (config == null) return BadRequest("Plugin configuration missing.");

            lock (ConfigLock)
            {
                var item = config.AvatarLibrary.FirstOrDefault(a =>
                    string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase));
                if (item == null) return NotFound("No such avatar.");

                try
                {
                    DeleteImageFiles(AvatarLibraryFolder, item.Id);
                }
                catch (Exception ex)
                {
                    // Losing the file but keeping the entry would leave a permanently broken
                    // tile in the picker, so drop the entry either way and log the orphan.
                    _logger.LogWarning(ex,
                        "Homestead: Could not delete files for library avatar {Id}; removing the entry anyway.",
                        item.Id);
                }

                config.AvatarLibrary.Remove(item);
                Plugin.Instance?.SaveConfiguration();
                _logger.LogInformation("Homestead: Removed library avatar {Id} ({Name}).", item.Id, item.DisplayName);
            }

            // Profiles that chose this avatar keep their own copy of the image, so nothing
            // they see changes — only the picker loses the option.
            return Ok();
        }

        /// <summary>
        /// Saves the six server-wide settings the plugin's settings page owns.
        /// </summary>
        /// <remarks>
        /// This exists because the settings page used to save through Jellyfin's generic
        /// plugin-configuration API: GET the entire PluginConfiguration, change six fields on
        /// the copy in the browser, PUT the whole thing back. Everything else in that document
        /// — every profile mapping, every known device, every Homestead group, the avatar
        /// library and the emergency-disable hash — went along for the ride. A profile created
        /// while the settings page sat open was reverted the moment an administrator pressed
        /// Save, with no error and nothing in the log to connect the two.
        ///
        /// It also happened to be the one call that made Jellyfin replace the configuration
        /// instance, which is what orphaned every lock taken on it. Both problems have the
        /// same cure: send the six fields, mutate in place under ConfigLock.
        /// </remarks>
        [HttpPost("admin/settings")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        public ActionResult UpdateAdminSettings([FromBody] AdminSettingsRequest request)
        {
            var adminError = RequireAdministrator("change plugin settings");
            if (adminError != null) return adminError;

            if (request == null) return BadRequest("No settings were sent.");

            // Validate everything before touching anything, so a request with one bad field
            // is rejected whole rather than half-applied.
            if (request.MaxProfilesPerUser.HasValue)
            {
                var limitError = ValidateProfileLimit(request.MaxProfilesPerUser.Value);
                if (limitError != null) return BadRequest(limitError);
            }

            // Normalize() silently falls back to a default, which is right when reading a
            // configuration written by an older version and wrong when an administrator is
            // telling us what they want: saving "middleware" because they typed something
            // unrecognised looks like the setting did not take.


            if (request.ProfileImageQuality != null && !ImageQualities.IsKnown(request.ProfileImageQuality))
            {
                return BadRequest($"Picture quality must be '{ImageQualities.Standard}', "
                                + $"'{ImageQualities.High}' or '{ImageQualities.Maximum}'.");
            }

            lock (ConfigLock)
            {
                var config = Plugin.Instance?.Configuration;
                if (config == null) return BadRequest("Plugin configuration missing.");

                if (request.ProfileImageQuality != null)
                    config.ProfileImageQuality = ImageQualities.Normalize(request.ProfileImageQuality);
                if (request.MaxProfilesPerUser.HasValue)
                    config.MaxProfilesPerUser = request.MaxProfilesPerUser.Value;
                if (request.AllowLanPinBypass.HasValue)
                    config.AllowLanPinBypass = request.AllowLanPinBypass.Value;
                if (request.DisallowCustomAvatarUploads.HasValue)
                    config.DisallowCustomAvatarUploads = request.DisallowCustomAvatarUploads.Value;
                if (request.EnableStarterAvatars.HasValue)
                    config.EnableStarterAvatars = request.EnableStarterAvatars.Value;
                if (request.DefaultAskOnStartup.HasValue)
                    config.DefaultAskOnStartup = request.DefaultAskOnStartup.Value;
                if (request.AlwaysStarkfinLook.HasValue)
                    config.AlwaysStarkfinLook = request.AlwaysStarkfinLook.Value;
                if (request.RestrictedMayRequest.HasValue)
                    config.RestrictedMayRequest = request.RestrictedMayRequest.Value;

                Plugin.Instance?.SaveConfiguration();
            }

            _logger.LogInformation("Homestead: Plugin settings updated by an administrator.");
            return Ok();
        }

        [HttpPost("admin/set-profile-limit")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        public ActionResult SetProfileLimit([FromBody] SetProfileLimitRequest request)
        {
            var adminError = RequireAdministrator("update profile limits");
            if (adminError != null) return adminError;

            // Checked before the lock, and against both bounds. This used to test only
            // `< 1`, so an override of two billion was accepted and then handed to the gate
            // as the number of tiles to lay out.
            if (request.MaxProfiles.HasValue)
            {
                var limitError = ValidateProfileLimit(request.MaxProfiles.Value);
                if (limitError != null) return BadRequest(limitError);
            }

            var config = Plugin.Instance?.Configuration;
            if (config == null) return BadRequest("Plugin configuration missing.");

            lock (ConfigLock)
            {
                if (request.MaxProfiles.HasValue)
                {
                    var existing = config.UserProfileLimitOverrides.FirstOrDefault(o => o.UserId == request.UserId);
                    if (existing != null)
                        existing.MaxProfiles = request.MaxProfiles.Value;
                    else
                        config.UserProfileLimitOverrides.Add(new UserProfileLimitOverride
                        {
                            UserId = request.UserId,
                            MaxProfiles = request.MaxProfiles.Value
                        });
                }
                else
                {
                    config.UserProfileLimitOverrides.RemoveAll(o => o.UserId == request.UserId);
                }

                Plugin.Instance?.SaveConfiguration();
            }

            return Ok();
        }

        [HttpGet("admin/audit-logs")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        public ActionResult<IEnumerable<AuditLogEntry>> GetAuditLogs()
        {
            var adminError = RequireAdministrator("view audit logs");
            if (adminError != null) return adminError;

            lock (AuditLogLock)
            {
                // Served from the in-memory cache so the dashboard reflects entries whose
                // background write may not have landed yet.
                return Ok(GetAuditLogSnapshot().OrderByDescending(l => l.Timestamp).ToList());
            }
        }

    }
}
