using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;

namespace Jellyfin.Plugin.Homestead.LibraryArt
{
    /// <summary>One level as the settings page shows it.</summary>
    internal sealed class LevelSummary
    {
        public string Key { get; init; } = string.Empty;

        public int? AgeLimit { get; init; }

        /// <summary>Who is at this level, by profile name.</summary>
        public IReadOnlyList<string> Accounts { get; init; } = Array.Empty<string>();

        public IReadOnlyList<string> BlockedTags { get; init; } = Array.Empty<string>();

        public IReadOnlyList<string> AllowedTags { get; init; } = Array.Empty<string>();
    }

    /// <summary>what the settings page's "Library pictures" tab reads and changes.</summary>
    internal static class SafeArtAdmin
    {
        /// <summary>The levels in use, youngest first and tags-only last, each with its accounts.</summary>
        internal static IReadOnlyList<LevelSummary> LevelSummaries(IEnumerable<(User User, string Name)> accounts)
        {
            return accounts
                .Where(a => a.User != null && !a.User.HasPermission(PermissionKind.IsDisabled))
                .Select(a => (a.User, a.Name, Key: SafeArtLevels.KeyOf(a.User)))
                .Where(a => a.Key != null)
                .GroupBy(a => a.Key!, StringComparer.Ordinal)
                .Select(g =>
                {
                    var first = g.First().User;
                    return new LevelSummary
                    {
                        Key = g.Key,
                        AgeLimit = first.MaxParentalRatingScore,
                        Accounts = g.Select(a => a.Name).ToList(),
                        BlockedTags = first.GetPreference(PreferenceKind.BlockedTags).Where(t => !string.IsNullOrWhiteSpace(t)).ToList(),
                        AllowedTags = first.GetPreference(PreferenceKind.AllowedTags).Where(t => !string.IsNullOrWhiteSpace(t)).ToList(),
                    };
                })
                .OrderBy(l => l.AgeLimit.HasValue ? 0 : 1)
                .ThenBy(l => l.AgeLimit ?? int.MaxValue)
                .ThenBy(l => l.Key, StringComparer.Ordinal)
                .ToList();
        }

        /// <summary>Rules a title out of (or back into) safe pictures. True when the list changed.</summary>
        internal static bool SetSkipped(List<Guid> skipped, Guid titleId, bool skip)
        {
            if (skipped == null || titleId == Guid.Empty) return false;
            if (skip)
            {
                if (skipped.Contains(titleId)) return false;
                skipped.Add(titleId);
                return true;
            }

            return skipped.Remove(titleId);
        }
    }
}
