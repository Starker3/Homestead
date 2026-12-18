using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Extensions;

namespace Jellyfin.Plugin.Homestead.LibraryArt
{
    /// <summary>
    /// a level is what an account's content limits are, the parts Jellyfin's
    /// own item queries read (<c>InternalItemsQuery.SetUser</c>): the age limit and its
    /// sub-score, the unrated kinds it blocks, and its blocked and allowed tags. Accounts with
    /// the same limits share one picture per library. Homestead's "under 18 blocks unrated"
    /// rule is already written into the account's unrated blocks, so it is in the key.
    /// <para>
    /// No level for an account whose only limit is which libraries it sees (owner): its
    /// libraries' pictures are Jellyfin's, since every title in a library it sees is one it may
    /// open.
    /// </para>
    /// </summary>
    internal static class SafeArtLevels
    {
        /// <summary>Under this age a level's picture is made from rated titles only (owner).</summary>
        internal const int RatedOnlyBelow = 18;

        /// <summary>A 16-hex key for these limits, or null when there are none.</summary>
        internal static string? KeyOf(int? maxScore, int? maxSubScore, IEnumerable<string>? blockUnrated, IEnumerable<string>? blockedTags, IEnumerable<string>? allowedTags)
        {
            // As Jellyfin reads them (InternalItemsQuery.SetUser): unrated "Other" means nothing,
            // tags are compared accent-folded and in lower case.
            var unrated = (blockUnrated ?? Array.Empty<string>())
                .Where(u => !string.IsNullOrWhiteSpace(u) && !string.Equals(u.Trim(), "Other", StringComparison.OrdinalIgnoreCase))
                .Select(u => u.Trim().ToLowerInvariant()).Distinct().OrderBy(u => u, StringComparer.Ordinal).ToList();
            var blocked = Tags(blockedTags);
            var allowed = Tags(allowedTags);

            if (!maxScore.HasValue && unrated.Count == 0 && blocked.Count == 0 && allowed.Count == 0) return null;

            var canonical = new StringBuilder("v1");
            canonical.Append(";r=").Append(maxScore.HasValue ? maxScore.Value.ToString(CultureInfo.InvariantCulture) : "-");
            canonical.Append('.').Append(maxScore.HasValue && maxSubScore.HasValue ? maxSubScore.Value.ToString(CultureInfo.InvariantCulture) : "-");
            canonical.Append(";u=").Append(string.Join(",", unrated));
            canonical.Append(";b=").Append(string.Join("\u001f", blocked));
            canonical.Append(";a=").Append(string.Join("\u001f", allowed));
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString()));
            return Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
        }

        /// <summary>The level of a Jellyfin account, or null (no content limits beyond libraries).</summary>
        internal static string? KeyOf(User user)
        {
            ArgumentNullException.ThrowIfNull(user);
            return KeyOf(
                user.MaxParentalRatingScore,
                user.MaxParentalRatingSubScore,
                user.GetPreference(PreferenceKind.BlockUnratedItems),
                user.GetPreference(PreferenceKind.BlockedTags),
                user.GetPreference(PreferenceKind.AllowedTags));
        }

        /// <summary>Under 18: only titles with a rating Jellyfin recognises (owner).</summary>
        internal static bool RatedOnly(int? maxScore) => maxScore.HasValue && maxScore.Value < RatedOnlyBelow;

        private static List<string> Tags(IEnumerable<string>? tags)
            => (tags ?? Array.Empty<string>())
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .Select(t => t.Trim().RemoveDiacritics().ToLowerInvariant())
                .Distinct(StringComparer.Ordinal)
                .OrderBy(t => t, StringComparer.Ordinal)
                .ToList();
    }

    /// <summary>What <see cref="SafeArtRules.Choose"/> needs to know about one candidate title.</summary>
    internal sealed class TitleFacts
    {
        public Guid Id { get; set; }

        /// <summary>Jellyfin recognises its rating (a score, not just a string).</summary>
        public bool Rated { get; set; }

        /// <summary>An account at the level may open it (Jellyfin's <c>IsParentalAllowed</c>, tags included).</summary>
        public bool Allowed { get; set; }

        /// <summary>A collection (box set): its art can show any of its titles.</summary>
        public bool Collection { get; set; }

        /// <summary>The administrator ruled it out of library pictures.</summary>
        public bool NeverUse { get; set; }

        /// <summary>It has a local picture to draw from.</summary>
        public bool HasPicture { get; set; }
    }

    /// <summary>Which title a level's picture is made from.</summary>
    internal static class SafeArtRules
    {
        /// <summary>
        /// The first rated title the level may open; at 18 and over, or with no age limit, the
        /// first unrated one when there is no rated one (owner). Never a collection, a title
        /// the administrator ruled out, or one with no picture. Null: the text tile.
        /// <paramref name="candidates"/> come in Jellyfin's random order.
        /// </summary>
        internal static Guid? Choose(IReadOnlyList<TitleFacts> candidates, int? maxScore)
        {
            var usable = (candidates ?? Array.Empty<TitleFacts>())
                .Where(t => t != null && t.Allowed && !t.Collection && !t.NeverUse && t.HasPicture)
                .ToList();
            var rated = usable.FirstOrDefault(t => t.Rated);
            if (rated != null) return rated.Id;
            if (SafeArtLevels.RatedOnly(maxScore)) return null;
            return usable.FirstOrDefault()?.Id;
        }
    }
}
