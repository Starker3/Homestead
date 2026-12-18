using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Jellyfin.Plugin.Homestead.Configuration
{
    /// <summary>
    /// The secret in a profile's picture address.
    /// <para>
    /// A profile's picture is served without a sign-in, because an <c>&lt;img&gt;</c> sends
    /// no Authorization header. It used to be served by the profile's
    /// account id alone, and any signed-in account can list account ids through
    /// <c>/Users</c>. Now each household row carries a random 128-bit key, the addresses
    /// Homestead hands out carry it (<c>/plugins/homestead/image/{id}?k={key}&amp;v={version}</c>),
    /// and a wrong or missing key is answered as a picture that doesn't exist (404). The apps use the address exactly as <c>/list</c> and
    /// <c>me/picture</c> give it, query string included, so they need no change.
    /// </para>
    /// <para>
    /// Rows saved before 1.1.0 get a key, and their stored picture address is rewritten to
    /// carry it, the first time the configuration is saved (<see cref="Plugin.SaveConfiguration(PluginConfiguration)"/>),
    /// which start-up does when anything needed one.
    /// </para>
    /// </summary>
    internal static class PictureKeys
    {
        /// <summary>The start of a profile picture address.</summary>
        internal const string ImagePrefix = "/plugins/homestead/image/";

        /// <summary>A new key: 128 random bits as 32 lower-case hex characters.</summary>
        internal static string New()
            => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

        /// <summary>True for a well-formed key.</summary>
        internal static bool IsValid(string? key)
            => key != null && key.Length == 32 && key.All(Uri.IsHexDigit);

        /// <summary>
        /// True when <paramref name="given"/> is <paramref name="expected"/>, compared in constant
        /// time. A missing or malformed key never matches, and neither does a row with no key.
        /// </summary>
        internal static bool Matches(string? expected, string? given)
        {
            if (!IsValid(expected) || !IsValid(given)) return false;
            return CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(expected!.ToLowerInvariant()),
                Encoding.ASCII.GetBytes(given!.ToLowerInvariant()));
        }

        /// <summary>A profile picture address: the key, then the version that changes with the picture.</summary>
        internal static string ImageUrl(Guid profileId, string key, long version)
            => ImagePrefix + profileId + "?k=" + key + "&v=" + version.ToString(CultureInfo.InvariantCulture);

        /// <summary>
        /// Reads one of Homestead's own picture addresses: the profile id, the key (null when it
        /// has none) and the version (null when it has none). False for anything else, including
        /// an address with any other query parameter or a malformed one.
        /// </summary>
        internal static bool TryParseImageUrl(string? url, out Guid profileId, out string? key, out long? version)
        {
            profileId = Guid.Empty;
            key = null;
            version = null;
            if (string.IsNullOrEmpty(url) || !url.StartsWith(ImagePrefix, StringComparison.OrdinalIgnoreCase)) return false;

            var rest = url.Substring(ImagePrefix.Length);
            var q = rest.IndexOf('?');
            var id = q < 0 ? rest : rest.Substring(0, q);
            if (!Guid.TryParse(id, out profileId)) return false;
            if (q < 0) return true;

            var query = rest.Substring(q + 1);
            if (query.Length == 0) return false;
            foreach (var part in query.Split('&'))
            {
                var eq = part.IndexOf('=');
                if (eq <= 0) return false;
                var name = part.Substring(0, eq);
                var value = part.Substring(eq + 1);
                if (name == "k" && key == null && IsValid(value))
                {
                    key = value.ToLowerInvariant();
                }
                else if (name == "v" && version == null && value.Length is > 0 and <= 19 && value.All(char.IsAsciiDigit)
                         && long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var v))
                {
                    version = v;
                }
                else
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>The key of <paramref name="profileId"/>'s row, or null when it has none yet.</summary>
        internal static string? KeyOf(IEnumerable<ProfileMapping>? mappings, Guid profileId)
            => mappings?.Where(m => m != null && m.ProfileUserId == profileId)
                .Select(m => m.PictureKey)
                .FirstOrDefault(IsValid);

        /// <summary>
        /// Gives every row a key and makes every stored picture address of Homestead's own carry
        /// its row's key. Rows of one profile share one key. Returns true when anything changed.
        /// Caller holds the configuration lock.
        /// </summary>
        internal static bool EnsureAll(PluginConfiguration? config)
        {
            if (config?.Mappings == null) return false;
            var changed = false;
            var byProfile = new Dictionary<Guid, string>();

            foreach (var row in config.Mappings)
            {
                if (row == null) continue;
                if (IsValid(row.PictureKey) && !byProfile.ContainsKey(row.ProfileUserId))
                {
                    byProfile[row.ProfileUserId] = row.PictureKey!.ToLowerInvariant();
                }
            }

            foreach (var row in config.Mappings)
            {
                if (row == null) continue;
                changed |= Ensure(row, byProfile);
            }

            return changed;
        }

        private static bool Ensure(ProfileMapping row, Dictionary<Guid, string> byProfile)
        {
            var changed = false;
            if (!byProfile.TryGetValue(row.ProfileUserId, out var key))
            {
                // A picture saved before this row existed carries the key it was given; keep it,
                // so the address already handed out goes on working.
                key = TryParseImageUrl(row.ProfileImage, out var urlId, out var urlKey, out _) && urlId == row.ProfileUserId && urlKey != null
                    ? urlKey
                    : New();
                byProfile[row.ProfileUserId] = key;
            }

            if (!string.Equals(row.PictureKey, key, StringComparison.Ordinal))
            {
                row.PictureKey = key;
                changed = true;
            }

            if (TryParseImageUrl(row.ProfileImage, out var id, out var k, out var version) && id == row.ProfileUserId && k != key)
            {
                row.ProfileImage = ImageUrl(row.ProfileUserId, key, version ?? DateTime.UtcNow.Ticks);
                changed = true;
            }

            return changed;
        }
    }
}
