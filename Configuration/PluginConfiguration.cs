using System;
using System.Collections.Generic;
using System.Linq;
using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.Homestead.Configuration
{
    public class PluginConfiguration : BasePluginConfiguration
    {
        public int MaxProfilesPerUser { get; set; } = 5;
        // 1.1.19: RequireMasterPinForCreation is gone; adding a profile always needs
        // the household PIN when the main account has one. An older file with it loads.

        /// <summary>
        /// Whether a profile's own <see cref="ProfileMapping.BypassPinOnLocalNetwork"/> may
        /// skip its PIN at all. Off by default and changeable only by an administrator.
        /// "Local" is Jellyfin's <c>IsInLocalNetwork(RemoteIpAddress)</c>; behind a reverse
        /// proxy that is not in Known proxies every outside request looks local. A configuration
        /// file written before this setting existed has no element for it, so XML
        /// deserialisation leaves this initialiser's value: false.
        /// </summary>
        public bool AllowLanPinBypass { get; set; } = false;
        public List<ProfileMapping> Mappings { get; set; } = new List<ProfileMapping>();

        /// <summary>
        /// Homestead: Jellyfin accounts that were household profiles
        /// and lost their mapping row while the account itself lived on (orphan clean-up,
        /// or a configuration import that left the row out; before 1.1.22, Jellyfin's own
        /// plugin-configuration save too). The sign-in guard keeps
        /// treating them as profile accounts, so they never sign in on their own, even if the
        /// account is turned back on by hand. Only a profile whose row is back leaves it (1.1.22,
        /// an import that brings the row, or admin/retired/{id}/bring-back).
        /// </summary>
        public List<Guid> RetiredProfileUserIds { get; set; } = new List<Guid>();

        /// <summary>
        /// 1.1.22: retired accounts that were already turned off when they were retired
        /// (by an administrator, for a reason of their own). Bringing one back leaves it off.
        /// </summary>
        public List<Guid> RetiredWhileOff { get; set; } = new List<Guid>();

        // An older file with elements this class no longer has (household links, linked sign-ins,
        // device lists) still loads: Jellyfin's XmlSerializer skips elements it has no property for.
        public List<UserProfileLimitOverride> UserProfileLimitOverrides { get; set; } = new List<UserProfileLimitOverride>();
        // AuditLogs have been moved to a separate audit_log.json file so they no longer
        // cause a full PluginConfiguration.xml rewrite on every profile switch.

        /// <summary>
        /// Avatar images the administrator has uploaded for anyone on the server to choose
        /// from. Managed entirely through the plugin settings page — the files are never
        /// meant to be dropped into the folder by hand.
        /// </summary>
        public List<AvatarLibraryItem> AvatarLibrary { get; set; } = new List<AvatarLibraryItem>();

        /// <summary>
        /// 1.1.1: the plugins whose routes a Restricted profile may use to change
        /// things, by plugin id ("Allow Restricted profiles to make changes" on Homestead's
        /// settings page). Empty by default, so every plugin, one installed later included, is
        /// read-only for a Restricted profile. See <c>RestrictedProfileGuard</c>.
        /// </summary>
        public List<Guid> RestrictedWritablePlugins { get; set; } = new List<Guid>();

        /// <summary>
        /// 1.1.3: the items other plugins add to Jellyfin's menu page, side menu and
        /// user dropdown, as the household's browsers have seen them (the main account's and its
        /// Full profiles'), per household, so Edit Profile's Extra menu items lists them on any
        /// device. Names only; seeing an item changes nothing the guard refuses.
        /// </summary>
        public List<LearntMenuItem> LearntMenuItems { get; set; } = new List<LearntMenuItem>();

        /// <summary>
        /// 1.1.11: the main-account sessions locked on the web because a
        /// profile was opened from them, by the token's SHA-256 (never the token). Kept here so a
        /// restart doesn't unlock them; see <c>Auth.MainSessionLocks</c>.
        /// </summary>
        public List<LockedMainSession> LockedMainSessions { get; set; } = new List<LockedMainSession>();

        /// <summary>
        /// 1.1.14 (code review of 1.1.13): the app each session was made for, recorded once when its
        /// token was made (a sign-in, or <c>/switch</c> to the main account), by the token's SHA-256.
        /// The web lock's Starkfin exemption reads only this, never a later request.
        /// </summary>
        public List<MainSessionClient> MainSessionClients { get; set; } = new List<MainSessionClient>();

        /// <summary>
        /// A copy to read from outside <c>ConfigLock</c>, taken while holding it
        /// (<c>ProfilesBaseController.ReadConfigSnapshot</c>). Never save one.
        /// <para>
        /// For code that runs on Jellyfin's own events rather than on Homestead's requests (the
        /// session listener's policy sync). Walking <see cref="Mappings"/> unlocked while a
        /// save replaces them can throw "collection was modified". (Homestead: the PIN provider and the sign-in-list, own-name and
        /// Quick Connect rewrites that also read it are removed.)
        /// </para>
        /// <para>
        /// The lists are copied, and so is each mapping. Everything else is a value or an
        /// immutable string and is shared.
        /// </para>
        /// </summary>
        public PluginConfiguration SnapshotForReading()
        {
            var copy = (PluginConfiguration)MemberwiseClone();
            copy.Mappings = Mappings?.Select(m => m.CopyForReading()).ToList() ?? new List<ProfileMapping>();
            copy.RetiredProfileUserIds = RetiredProfileUserIds?.ToList() ?? new List<Guid>();
            copy.UserProfileLimitOverrides = UserProfileLimitOverrides?.ToList() ?? new List<UserProfileLimitOverride>();
            copy.AvatarLibrary = AvatarLibrary?.ToList() ?? new List<AvatarLibraryItem>();
            copy.RestrictedWritablePlugins = RestrictedWritablePlugins?.ToList() ?? new List<Guid>();
            copy.SafeLibraryArtSkippedTitles = SafeLibraryArtSkippedTitles?.ToList() ?? new List<Guid>();
            copy.LearntMenuItems = LearntMenuItems?.Select(i => i.Copy()).ToList() ?? new List<LearntMenuItem>();
            copy.LockedMainSessions = LockedMainSessions?.Select(i => i.Copy()).ToList() ?? new List<LockedMainSession>();
            copy.MainSessionClients = MainSessionClients?.Select(i => i.Copy()).ToList() ?? new List<MainSessionClient>();
            return copy;
        }

        /// <summary>
        /// When true, profile pictures can only be chosen from <see cref="AvatarLibrary"/>;
        /// uploading an arbitrary image is refused. For households that want a curated,
        /// consistent set rather than whatever each family member picks.
        /// </summary>
        public bool DisallowCustomAvatarUploads { get; set; } = false;

        /// <summary>
        /// Offers Starkfin's built-in <see cref="StarterAvatars"/> alongside
        /// <see cref="AvatarLibrary"/>. On by default, including for a configuration saved by
        /// an older version: the serializer leaves a missing element at this initializer.
        /// Turning it off removes them from the picker; profiles that already chose one keep
        /// their own copy.
        /// </summary>
        public bool EnableStarterAvatars { get; set; } = true;

        /// <summary>
        /// How large profile pictures and library avatars are stored. See
        /// <see cref="ImageQualities"/>. Applies to pictures saved from now on; pictures
        /// already stored keep the size they were saved at.
        /// </summary>
        public string ProfileImageQuality { get; set; } = ImageQualities.Standard;

        /// <summary>
        /// What an account gets before it chooses for itself: whether the "Who's Watching?"
        /// screen appears on startup.
        /// <para>
        /// Requested in GitHub issue #14 — on a household server the administrator is usually
        /// the only person who will ever open these settings, and setting every account by
        /// hand does not scale. An account that has made its own choice keeps it; these only
        /// fill in the blank. See <see cref="StartupPrompt.AskOnStartup"/>.
        /// </para>
        /// </summary>
        public bool DefaultAskOnStartup { get; set; } = true;

        // Homestead: the three "TVs & Apps" settings (EnableClientPinLogin,
        // EnableClientProfileList, SkipQuickConnectOnKnownDevices) and QuickConnectSharedDeviceNames
        // are removed. A configuration file that still has them is read without them.

        /// <summary>
        /// When true, every Homestead screen a viewer sees (the switcher, the PIN pad and the
        /// profile forms) uses the Starkfin look, whatever Jellyfin theme the account has.
        /// Off by default: Homestead's screens follow Jellyfin's own theme.
        /// <para>
        /// Replaces the nine Homestead themes of 1.0.5 and earlier. A configuration file that
        /// still has <c>DefaultTheme</c>, <c>AllowProfileThemes</c> or a mapping's
        /// <c>Theme</c> is read without them: Jellyfin's XmlSerializer skips elements it has
        /// no property for, and this setting keeps its initialiser.
        /// </para>
        /// </summary>
        public bool AlwaysStarkfinLook { get; set; } = false;

        /// <summary>
        /// titles the administrator ruled out of safe library pictures
        /// ("never use this title" on the settings page). A picture made from one is remade.
        /// </summary>
        public List<Guid> SafeLibraryArtSkippedTitles { get; set; } = new List<Guid>();

        /// <summary>
        /// 1.1.2: Restricted profiles may request titles through Jellyfin
        /// Enhanced's Seerr proxy. Off by default. On: the guard lets their POST to
        /// <c>JellyfinEnhanced/jellyseerr/request</c> through, and only that route; every other
        /// change through Jellyfin Enhanced stays refused, and the web still hides its Seerr parts
        /// (they don't filter by each profile's rating; the Starkfin apps do).
        /// </summary>
        public bool RestrictedMayRequest { get; set; } = false;

        // 1.1.19: IndexInjectionMode is gone. The client script is only ever served
        // live (1.4.1's middleware); index.html is never written. An older file with it loads.

        /// <summary>
        /// PBKDF2 hash of the emergency disable code, or null when the feature is off (the
        /// default). Entering the code shuts the plugin's client script down until the
        /// server restarts — see <see cref="Plugin.IsPanicDisabled"/>.
        /// <para>
        /// Hashed like a PIN, so the code cannot be read back from it. None of this plugin's
        /// own endpoints return the field — <c>admin/panic-status</c> reports only whether one
        /// is set. Note that it is still part of the plugin configuration, which Jellyfin
        /// exposes to administrators through its own <c>/Plugins/{id}/Configuration</c>
        /// endpoint; that is the same audience that can set it, and only the hash is there.
        /// </para>
        /// </summary>
        public string? PanicCodeHash { get; set; }
    }

    /// <summary>
    /// One administrator-supplied avatar. The image itself lives in the plugin's data
    /// directory under <c>avatars/</c>; only metadata is kept in the configuration.
    /// </summary>
    public class AvatarLibraryItem
    {
        /// <summary>
        /// 12 hex characters, as <c>admin/avatars</c> makes them. The id names files on disk, so
        /// an imported configuration may hold nothing else.
        /// </summary>
        public string Id { get; set; } = string.Empty;

        /// <summary>True for an id <c>admin/avatars</c> could have made: exactly 12 hex characters.</summary>
        public static bool IsValidId(string? id)
            => id != null && id.Length == 12 && id.All(System.Uri.IsHexDigit);
        /// <summary>Shown under the image in the picker. Free text, escaped on render.</summary>
        public string DisplayName { get; set; } = string.Empty;
        /// <summary>File extension including the dot, e.g. ".jpg" — the stored format.</summary>
        public string Extension { get; set; } = ".jpg";
        public DateTime UploadedUtc { get; set; }
    }

    /// <summary>
    /// Whether "Who's Watching?" appears on start, the one switcher preference. An older file
    /// with a switcher location or a combined "switcher mode" still loads; they are ignored.
    /// </summary>
    public static class StartupPrompt
    {
        /// <summary>An account's own choice, else the administrator's default.</summary>
        public static bool AskOnStartup(ProfileMapping? mapping, bool defaultAskOnStartup = true)
            => mapping?.AskOnStartup ?? defaultAskOnStartup;
    }

    /// <summary>
    /// The sizes pictures are stored at. Every resize happens in the browser, on a canvas —
    /// the plugin has no server-side image library and keeps it that way — so this decides
    /// what the browser is told to render, and the server enforces the matching byte limit.
    /// <para>
    /// Standard is what every picture was before this setting existed: 512 pixels square,
    /// which is sharp on a phone and soft on a large television or a high-density screen.
    /// The larger tiers cost disk and bandwidth, and every switcher on the server loads the
    /// full-size picture of whoever is shown large, so they are opt-in.
    /// </para>
    /// </summary>
    public static class ImageQualities
    {
        public const string Standard = "standard";
        public const string High = "high";
        public const string Maximum = "maximum";

        /// <summary>What one tier means.</summary>
        public sealed record Spec(int MasterSize, int ThumbSize, double JpegQuality, int MaxBytes);

        private static readonly Spec StandardSpec = new(512, 128, 0.85, 2 * 1024 * 1024);
        private static readonly Spec HighSpec = new(1024, 256, 0.9, 4 * 1024 * 1024);
        private static readonly Spec MaximumSpec = new(2048, 256, 0.92, 8 * 1024 * 1024);

        /// <summary>Whether this is one of the three names, exactly (case aside).</summary>
        public static bool IsKnown(string? quality)
            => string.Equals(quality, Standard, System.StringComparison.OrdinalIgnoreCase)
               || string.Equals(quality, High, System.StringComparison.OrdinalIgnoreCase)
               || string.Equals(quality, Maximum, System.StringComparison.OrdinalIgnoreCase);

        /// <summary>Maps arbitrary input to a known tier, falling back to <see cref="Standard"/>.</summary>
        public static string Normalize(string? quality)
        {
            if (string.Equals(quality, High, System.StringComparison.OrdinalIgnoreCase)) return High;
            if (string.Equals(quality, Maximum, System.StringComparison.OrdinalIgnoreCase)) return Maximum;
            return Standard;
        }

        public static Spec For(string? quality) => Normalize(quality) switch
        {
            High => HighSpec,
            Maximum => MaximumSpec,
            _ => StandardSpec
        };
    }

    /// <summary>
    /// The five limits a profile takes as the stricter of its own and its master's. Each
    /// field's "no limit" value — 0, false, CreateAndJoinGroups, empty — is also what an
    /// unset field means, so a profile with no limits of its own is simply the default.
    /// See <see cref="Auth.InheritedLimits"/>.
    /// </summary>
    public class ProfileLimits
    {
        public int RemoteClientBitrateLimit { get; set; }
        public int MaxActiveSessions { get; set; }
        public bool ForceRemoteSourceTranscoding { get; set; }
        public Jellyfin.Database.Implementations.Enums.SyncPlayUserAccessType SyncPlayAccess { get; set; }
        public List<Jellyfin.Data.Enums.UnratedItem> BlockUnratedItems { get; set; } = new();

        public ProfileLimits Copy()
        {
            var copy = (ProfileLimits)MemberwiseClone();
            copy.BlockUnratedItems = BlockUnratedItems?.ToList() ?? new();
            return copy;
        }
    }

    /// <summary>
    /// The two audio settings a profile follows from its main account:
    /// Jellyfin's "Play default audio track regardless of language" and "Preferred
    /// audio language". Replaced whole, never edited in place.
    /// </summary>
    public class GivenAudioSettings
    {
        public bool PlayDefaultAudioTrack { get; set; } = true;
        public string? AudioLanguagePreference { get; set; }

        public GivenAudioSettings Copy() => (GivenAudioSettings)MemberwiseClone();
    }

    public class ProfileMapping
    {
        public Guid ProfileUserId { get; set; }
        public Guid MasterUserId { get; set; }
        public string ProfileName { get; set; } = string.Empty;
        public string? PinHash { get; set; }
        public string AvatarColor { get; set; } = "#1F77B4";
        /// <summary>
        /// Suppresses <see cref="AvatarColor"/> behind the profile picture, for pictures
        /// that are cut out rather than rectangular — a circular avatar over a coloured
        /// square shows the colour in the corners (issue #23).
        /// </summary>
        /// <remarks>
        /// The client sets this automatically when it detects transparent corners in an
        /// uploaded picture, and the edit form can override it either way. It has no
        /// effect when no picture is set: the colour is the entire background then.
        /// </remarks>
        public bool TransparentAvatar { get; set; }
        // 1.1.19: IsHidden, written but never read, is gone; an older file with it loads.
        /// <summary>
        /// Minutes of inactivity before auto-lock. 0 = never. Default 5.
        /// Only honoured when the profile has a PIN set.
        /// </summary>
        public int LockoutMinutes { get; set; } = 5;
        /// <summary>
        /// The plugin's ground-truth list of library GUIDs this profile can access.
        /// Stored here so it survives Jellyfin server restarts that may reset user policies.
        /// Empty list = no library access. Null = not yet set (legacy; falls back to Jellyfin policy).
        /// </summary>
        public List<Guid>? EnabledFolders { get; set; }
        /// <summary>
        /// Tags this profile must never see. Stored as the profile's own list — the master's
        /// blocked tags are merged in when the policy is applied, so unblocking a tag on the
        /// master flows through to sub-profiles instead of staying baked in here.
        /// Null or empty = block nothing.
        /// </summary>
        public List<string>? BlockedTags { get; set; }
        /// <summary>
        /// When non-empty, this profile can only see items carrying at least one of these tags.
        /// Jellyfin matches against an item's *inherited* tags, so tagging a series or a whole
        /// library cascades to everything inside it. Null or empty = no allow-list.
        /// </summary>
        public List<string>? AllowedTags { get; set; }
        public bool BypassPinOnLocalNetwork { get; set; } = false;
        // 1.1.19: AllowedDeviceIds, the per-profile device allowlist, is gone; an older file with it loads.

        /// <summary>
        /// The profile was saved with no library ticked, which the form promises means "every
        /// library your account does". <see cref="EnabledFolders"/> still holds the list as it
        /// was at that save, but it is not what is applied: the master's libraries are, as they
        /// are when the profile is opened, so a library added later reaches it too.
        /// <para>
        /// Default false, so a profile saved before this existed keeps its fixed list. Nothing
        /// in an old configuration can tell "ticked nothing" apart from "ticked everything",
        /// and guessing the first would widen the second.
        /// </para>
        /// </summary>
        public bool AllLibraries { get; set; } = false;

        /// <summary>
        /// Limits that belong to the profile itself rather than to its master — set on the
        /// profile's own account in Dashboard -> Users. Null until the profile is first opened
        /// on this version. See <see cref="Auth.InheritedLimits"/>.
        /// </summary>
        public ProfileLimits? OwnLimits { get; set; }

        /// <summary>
        /// What Homestead last wrote for those limits, so a later change on the account can be
        /// told apart from Homestead's own earlier write. See <see cref="Auth.InheritedLimits"/>.
        /// </summary>
        public ProfileLimits? LastAppliedLimits { get; set; }

        /// <summary>
        /// The library list Homestead last wrote to the profile's account, so a change made on
        /// the account in Dashboard -> Users can be told apart from Homestead's own write and
        /// from a reset (R-1042). Null on a configuration from before this existed: the first
        /// sign-in then behaves as it always did and records it. See
        /// <see cref="Auth.LibraryAccessReconciler.ReconcileWithLastApplied"/>.
        /// </summary>
        public List<Guid>? LastAppliedFolders { get; set; }

        /// <summary>
        /// Audio sync (1.0.5): the audio settings Homestead last gave this profile from its main account,
        /// so a value the profile changed itself can be told from Homestead's own earlier write and
        /// left alone. Null until the first sync (or creation) records one. See
        /// <see cref="Auth.AudioSettingsSync"/>.
        /// </summary>
        public GivenAudioSettings? LastGivenAudio { get; set; }

        /// <summary>A copy for <see cref="PluginConfiguration.SnapshotForReading"/>.</summary>
        public ProfileMapping CopyForReading()
        {
            var copy = (ProfileMapping)MemberwiseClone();
            copy.OwnLimits = OwnLimits?.Copy();
            copy.LastAppliedLimits = LastAppliedLimits?.Copy();
            copy.EnabledFolders = EnabledFolders?.ToList();
            copy.LastAppliedFolders = LastAppliedFolders?.ToList();
            copy.LastGivenAudio = LastGivenAudio?.Copy();
            copy.BlockedTags = BlockedTags?.ToList();
            copy.AllowedTags = AllowedTags?.ToList();
            copy.AllowedMenuItems = AllowedMenuItems?.ToList();
            return copy;
        }

        public string? ProfileImage { get; set; }

        /// <summary>
        /// The secret in this profile's picture address (1.1.0): 32 hex characters, made by <see cref="PictureKeys"/>. Those routes are
        /// anonymous, so without it an account id, which <c>/Users</c> lists, was enough.
        /// </summary>
        public string? PictureKey { get; set; }

        // 1.1.19 (owner, 13 Dec): per-profile library artwork (LibraryArtwork) is removed. An
        // older file that has it still loads; XmlSerializer skips the element, and the next
        // save leaves it out. The pictures stay on disk under libraryart/, unused.
        /// <summary>
        /// Whether the "Who's Watching?" screen appears when the client first loads. It is
        /// shown once per browser session, not on every trip to the home screen.
        /// <para>
        /// Null means never explicitly set, in which case the server-wide
        /// <see cref="PluginConfiguration.DefaultAskOnStartup"/> applies
        /// (<see cref="StartupPrompt.AskOnStartup"/>). That distinction is the whole reason this
        /// is nullable rather than defaulting to true.
        /// </para>
        /// </summary>
        public bool? AskOnStartup { get; set; }

        /// <summary>
        /// The profile's type (owner, 7 Dec; 1.1.0): <see cref="ProfileTypes.Full"/> (all of
        /// Settings, and managing other profiles) or <see cref="ProfileTypes.Restricted"/>
        /// (only its own settings), as the Starkfin apps type a profile. Only an explicit
        /// "Restricted" restricts: null and anything else read as Full (ruling 7 Dec, 1.1.1;
        /// 1.1.0 read them as Restricted). Nothing is written into existing rows. A household's
        /// main account is always Full, whatever its row
        /// says (<see cref="ProfileTypes.Of"/>). Set by the main account, through /create and
        /// /update, behind the household PIN.
        /// </summary>
        public string? ProfileType { get; set; }

        /// <summary>
        /// 1.1.2: for a Restricted profile, the menu and side-menu items other
        /// plugins add that it may see on the web, by the key the web gives each one (for
        /// example <c>drawer:.je-nav-bookmarks-item</c>). Null or empty: none, as in 1.1.1.
        /// Seeing an item changes nothing the guard refuses.
        /// </summary>
        public List<string>? AllowedMenuItems { get; set; }
    }

    /// <summary>
    /// A household profile's type (owner, 7 Dec; 1.1.0). The names and their meaning are the
    /// Starkfin apps' (ProfileTypes.swift): Full has all of Settings and manages other
    /// profiles; Restricted has only its own settings. Approving a Quick Connect code from a
    /// profile needs Full (<c>POST /plugins/homestead/quickconnect/authorize</c>).
    /// </summary>
    public static class ProfileTypes
    {
        public const string Full = "Full";
        public const string Restricted = "Restricted";

        /// <summary>True for "Full" or "Restricted", in any case.</summary>
        public static bool IsKnown(string? value) =>
            string.Equals(value?.Trim(), Full, System.StringComparison.OrdinalIgnoreCase)
            || string.Equals(value?.Trim(), Restricted, System.StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// A stored or sent value as one of the two. Only an explicit "Restricted" restricts: a
        /// missing or unknown type is Full (ruling 7 Dec, 1.1.1), as before 1.1.0, so the
        /// household profiles made before types existed keep what they could do.
        /// </summary>
        public static string Normalize(string? value) =>
            string.Equals(value?.Trim(), Restricted, System.StringComparison.OrdinalIgnoreCase) ? Restricted : Full;

        /// <summary>The type of the account on <paramref name="row"/>: a main account's own row is Full.</summary>
        public static string Of(ProfileMapping? row) =>
            row != null && row.MasterUserId != System.Guid.Empty && row.ProfileUserId == row.MasterUserId
                ? Full
                : Normalize(row?.ProfileType);
    }

    public class UserProfileLimitOverride
    {
        public Guid UserId { get; set; }
        public int MaxProfiles { get; set; }
    }


    /// <summary>1.1.14: the app a session's token was made for (<c>Auth.MainSessionLocks</c>).</summary>
    public class MainSessionClient
    {
        /// <summary>SHA-256 of the token, lower-case hex.</summary>
        public string TokenHash { get; set; } = string.Empty;

        /// <summary>The client it was made in, as the request that made it said.</summary>
        public string Client { get; set; } = string.Empty;

        /// <summary>When it was recorded, UTC.</summary>
        public DateTime RecordedAt { get; set; }

        /// <summary>A copy.</summary>
        public MainSessionClient Copy() => (MainSessionClient)MemberwiseClone();
    }

    /// <summary>1.1.11: a main-account session locked on the web (<c>Auth.MainSessionLocks</c>).</summary>
    public class LockedMainSession
    {
        /// <summary>SHA-256 of the token, lower-case hex.</summary>
        public string TokenHash { get; set; } = string.Empty;

        /// <summary>The main account the token is for.</summary>
        public Guid MainUserId { get; set; }

        /// <summary>The device the token was issued on (for the sweep and the switch back).</summary>
        public string DeviceId { get; set; } = string.Empty;

        /// <summary>When it was locked, UTC.</summary>
        public DateTime LockedAt { get; set; }

        /// <summary>A copy.</summary>
        public LockedMainSession Copy() => (LockedMainSession)MemberwiseClone();
    }

    /// <summary>
    /// One plugin item a household's browser has seen (1.1.3): its key as the web makes it
    /// (<c>where:#id</c>, <c>where:.class</c> or <c>where:#/address</c>), its name and plugin as
    /// shown, and where it is (<c>menu</c>, <c>drawer</c> or <c>dropdown</c>).
    /// </summary>
    public class LearntMenuItem
    {
        /// <summary>The household's main account.</summary>
        public Guid MasterUserId { get; set; }

        /// <summary>The item's key.</summary>
        public string Key { get; set; } = string.Empty;

        /// <summary>Its name as shown.</summary>
        public string Name { get; set; } = string.Empty;

        /// <summary>The plugin that adds it, when known.</summary>
        public string Plugin { get; set; } = string.Empty;

        /// <summary>menu, drawer, dropdown, tab or header.</summary>
        public string Where { get; set; } = string.Empty;

        /// <summary>
        /// 1.1.7 when a browser of the household last reported it, in UTC.
        /// Edit Profile lists only items seen in the last 30 days, and one not seen for 90 days is
        /// removed. 1.1.9: an item a server before 1.1.7 stored has none; it is stamped with the
        /// time this server first loads it and kept.
        /// </summary>
        public DateTime LastSeen { get; set; }

        /// <summary>A copy, for configuration snapshots.</summary>
        public LearntMenuItem Copy() => (LearntMenuItem)MemberwiseClone();
    }
}

