using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Jellyfin.Plugin.Homestead.Configuration;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Homestead.Auth
{
    /// <summary>
    /// The profile's synced avatar choice (Homestead 1.1.1): Jellyfin DisplayPreferences
    /// id <c>starkfin-profile</c>, client <c>starkfin</c>, CustomPrefs <c>avatar</c> (the avatar's
    /// id; <c>""</c> is "use my picture") and <c>avatarChanged</c> (the time of the choice, Unix
    /// milliseconds, as a string; <c>"0"</c> for a seed). The apps read the avatar from there.
    /// <para>
    /// Why the server writes it: when the main account chooses a profile's picture (/create,
    /// /update) its token can't write another user's prefs, so before this the profile's own
    /// devices kept their old choice. Homestead writes the key for the profile whenever it saves
    /// the profile's picture, and seeds it once at start-up where it is missing.
    /// </para>
    /// <para>
    /// The format is the apps' (spec 2026-12-07-avatar-picker-design, "What a choice does"):
    /// read, merge and write back, because a write replaces every CustomPrefs key; every other
    /// key is kept, null ones included. A seed never replaces an <c>avatar</c> key that exists,
    /// empty included. A retired avatar (sunrise) is never written anywhere new.
    /// </para>
    /// </summary>
    internal static class AvatarKeySync
    {
        internal const string PreferencesId = "starkfin-profile";
        internal const string Client = "starkfin";
        internal const string AvatarKey = "avatar";
        internal const string ChangedKey = "avatarChanged";
        internal const string SeedStamp = "0";

        /// <summary>The item id Jellyfin keeps <c>starkfin-profile</c> under (its MD5, as DisplayPreferencesController does).</summary>
        internal static Guid ItemId => PreferencesId.GetMD5();

        /// <summary>The offered built-in avatar these bytes are, or null (a photo, nothing, or a retired avatar).</summary>
        internal static string? OfferedIdOf(byte[]? bytes)
        {
            if (bytes == null || bytes.Length == 0) return null;
            if (!JellyfinPictureSync.KnownAvatars.TryGetValue(JellyfinPictureSync.Sha256(bytes), out var slug)) return null;
            return StarterAvatars.Retired.Contains(slug) ? null : slug;
        }

        /// <summary>Now, as the apps stamp a choice.</summary>
        internal static long NowStamp() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        /// <summary>The profile's custom prefs as stored, or null when they can't be read.</summary>
        internal static Dictionary<string, string?>? Read(IDisplayPreferencesManager prefs, Guid userId)
            => prefs.ListCustomItemDisplayPreferences(userId, ItemId, Client);

        /// <summary>
        /// Writes a choice: <c>avatar</c> = <paramref name="avatarId"/> (<c>""</c> for "use my picture")
        /// stamped <paramref name="stampMs"/>. Never throws; a failure is logged.
        /// </summary>
        internal static bool WriteChoice(IDisplayPreferencesManager? prefs, Guid userId, string avatarId, long stampMs, ILogger logger)
        {
            if (prefs == null || userId == Guid.Empty) return false;
            try
            {
                var merged = new Dictionary<string, string?>(Read(prefs, userId) ?? new Dictionary<string, string?>(), StringComparer.Ordinal)
                {
                    [AvatarKey] = avatarId ?? string.Empty,
                    [ChangedKey] = stampMs.ToString(CultureInfo.InvariantCulture),
                };
                prefs.SetCustomItemDisplayPreferences(userId, ItemId, Client, merged);
                return true;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Homestead: could not sync the avatar choice of {UserId}.", userId);
                return false;
            }
        }

        /// <summary>
        /// Seeds <c>avatar</c> = <paramref name="avatarId"/> stamped <c>"0"</c>, only when the
        /// profile has no <c>avatar</c> key at all. Never throws.
        /// </summary>
        internal static bool Seed(IDisplayPreferencesManager? prefs, Guid userId, string avatarId, ILogger logger)
        {
            if (prefs == null || userId == Guid.Empty || string.IsNullOrEmpty(avatarId)) return false;
            try
            {
                var current = Read(prefs, userId) ?? new Dictionary<string, string?>();
                if (current.ContainsKey(AvatarKey)) return false;
                var merged = new Dictionary<string, string?>(current, StringComparer.Ordinal)
                {
                    [AvatarKey] = avatarId,
                    [ChangedKey] = SeedStamp,
                };
                prefs.SetCustomItemDisplayPreferences(userId, ItemId, Client, merged);
                return true;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Homestead: could not seed the avatar choice of {UserId}.", userId);
                return false;
            }
        }

        /// <summary>
        /// Start-up, once: every household account with no <c>avatar</c> key whose picture is an
        /// offered built-in avatar (Homestead's stored picture first, else its Jellyfin picture)
        /// is seeded with that id, stamped <c>"0"</c>. Returns how many were seeded.
        /// </summary>
        internal static int SeedAll(
            IDisplayPreferencesManager? prefs,
            IUserManager users,
            IEnumerable<ProfileMapping> rows,
            Func<Guid, byte[]?> storedPicture,
            ILogger logger)
        {
            if (prefs == null) return 0;
            var seeded = 0;
            foreach (var id in rows.Where(r => r != null && r.ProfileUserId != Guid.Empty).Select(r => r.ProfileUserId).Distinct())
            {
                var slug = OfferedIdOf(storedPicture(id));
                if (slug == null)
                {
                    var user = users.GetUserById(id);
                    if (user != null) slug = OfferedIdOf(JellyfinPictureSync.CurrentBytes(user, out _));
                }

                if (slug != null && Seed(prefs, id, slug, logger)) seeded++;
            }

            return seeded;
        }
    }
}
