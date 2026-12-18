using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using Jellyfin.Plugin.Homestead.Configuration;

namespace Jellyfin.Plugin.Homestead.Controllers
{
    /// <summary>
    /// Profile names and the hidden Jellyfin usernames behind them (Homestead,
    /// profile-name rule).
    /// <para>
    /// A profile has two names: the one people see (<see cref="ProfileMapping.ProfileName"/>)
    /// and the username of its hidden Jellyfin account. The shown name must differ only from
    /// the other profiles of the same household (<see cref="NameTakenInHousehold"/>). The
    /// username is never a reason to refuse anything: <see cref="ChooseUsername"/> finds a
    /// free one.
    /// </para>
    /// </summary>
    internal static class ProfileNaming
    {
        /// <summary>The highest number tried after the base name ("-2" to "-50").</summary>
        internal const int UsernameSuffixCap = 50;

        /// <summary>
        /// True when <paramref name="name"/> (trimmed, case-insensitive) is already the name
        /// of another profile of <paramref name="masterId"/>, or is the main account's own
        /// username. <paramref name="exceptProfileId"/> is the profile being renamed, which
        /// never clashes with itself.
        /// </summary>
        internal static bool NameTakenInHousehold(
            IEnumerable<ProfileMapping> mappings, Guid masterId, string masterUsername,
            string name, Guid? exceptProfileId)
        {
            var wanted = (name ?? string.Empty).Trim();
            if (string.Equals(wanted, (masterUsername ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase))
                return true;

            return mappings.Any(m =>
                m.MasterUserId == masterId
                && m.ProfileUserId != masterId
                && m.ProfileUserId != exceptProfileId
                && string.Equals((m.ProfileName ?? string.Empty).Trim(), wanted, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// The username for a profile's hidden account. The base is
        /// <c>{masterUsername}_{name without spaces}</c>. When
        /// <paramref name="currentUsername"/> (a rename) is the base, or the base plus a
        /// "-number" suffix, it is kept. Otherwise the base is used if
        /// <paramref name="isTaken"/> says it is free, then "-2", "-3" and so on up to
        /// <see cref="UsernameSuffixCap"/>, then the base with a short random hex suffix.
        /// </summary>
        internal static string ChooseUsername(
            string masterUsername, string profileName, Func<string, bool> isTaken, string? currentUsername = null)
        {
            var baseName = $"{masterUsername}_{(profileName ?? string.Empty).Trim().Replace(" ", "")}";

            if (!string.IsNullOrEmpty(currentUsername) && IsBaseOrNumbered(currentUsername, baseName))
                return currentUsername;

            if (!isTaken(baseName)) return baseName;
            for (var n = 2; n <= UsernameSuffixCap; n++)
            {
                var candidate = $"{baseName}-{n}";
                if (!isTaken(candidate)) return candidate;
            }

            // Past the cap: random, and checked, so even a pathological server gets a name.
            for (var attempt = 0; attempt < 20; attempt++)
            {
                var candidate = $"{baseName}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(3)).ToLowerInvariant()}";
                if (!isTaken(candidate)) return candidate;
            }
            return $"{baseName}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant()}";
        }

        private static bool IsBaseOrNumbered(string current, string baseName)
        {
            if (string.Equals(current, baseName, StringComparison.OrdinalIgnoreCase)) return true;
            if (current.Length <= baseName.Length + 1) return false;
            if (!current.StartsWith(baseName + "-", StringComparison.OrdinalIgnoreCase)) return false;
            var tail = current.Substring(baseName.Length + 1);
            // "-2".."-50" (digits), or the random fallback: 6 or 12 lowercase hex characters.
            if (tail.All(char.IsAsciiDigit)) return true;
            return (tail.Length == 6 || tail.Length == 12)
                && tail.All(c => char.IsAsciiDigit(c) || (c >= 'a' && c <= 'f'));
        }

        /// <summary>The 400 text when a household already has a profile (or the main account) of that name.</summary>
        internal static string AlreadyHaveMessage(string trimmedName) => $"You already have a profile called {trimmedName}.";
    }
}
