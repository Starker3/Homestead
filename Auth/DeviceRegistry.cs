using System;
using System.Collections.Generic;
using System.Text;
using System.Linq;
using Jellyfin.Plugin.Homestead.Configuration;

namespace Jellyfin.Plugin.Homestead.Auth
{
    /// <summary>
    /// Whether two device ids are one physical device (issue #41), for
    /// <see cref="SameDeviceSessions"/>. 1.1.19: Homestead's own device list
    /// (KnownDevices), the per-profile device allowlist that needed it, and the recording,
    /// renaming and merging that kept it are removed; only the id matching is left.
    /// </summary>
    public static class DeviceRegistry
    {
        // Homestead: FindMaster, ResolveSignInDevice, the sign-in screen
        // memory and IsOwnedBy served only the removed TVs & Apps PIN sign-in and profile list.

        /// <summary>
        /// Whether two device ids are one television, by the derivations the clients this
        /// plugin supports apply to their own id once somebody is signed in: Jellyfin for
        /// Android appends the account id, Android TV hashes it (or the name typed). A
        /// television sends its bare id before anyone is signed in and a derived one
        /// afterwards. Applied in both directions, over <paramref name="householdMembers"/>.
        /// (1.1.19: Roku's name-appended ids were matched through the removed device list.)
        /// </summary>
        public static bool IsSameDevice(
            string? a,
            string? b,
            IEnumerable<Guid>? householdMembers,
            IEnumerable<string>? memberNames = null)
        {
            var x = a?.Trim();
            var y = b?.Trim();
            if (string.IsNullOrEmpty(x) || string.IsNullOrEmpty(y)) return false;
            if (string.Equals(x, y, StringComparison.OrdinalIgnoreCase)) return true;

            foreach (var userId in householdMembers ?? Enumerable.Empty<Guid>())
            {
                if (userId == Guid.Empty) continue;
                var suffix = userId.ToString();

                if (DerivedFrom(x, y, suffix) || DerivedFrom(y, x, suffix)) return true;
            }

            // The id Android TV signs in with: sha1(bare + "+" + the name typed). The session
            // that sign-in starts is recorded under it, so it is a row an administrator can
            // tick - and then the sign-in screen, which asks with the bare id, was filtered
            // out of its own profile because only account ids were tried above.
            foreach (var name in memberNames ?? Enumerable.Empty<string>())
            {
                if (string.IsNullOrWhiteSpace(name)) continue;

                if (string.Equals(y, Sha1Hex(x + "+" + name), StringComparison.OrdinalIgnoreCase)
                    || string.Equals(x, Sha1Hex(y + "+" + name), StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            // 1.1.19: Roku's name-appended ids were matched through the device list, which is gone.
            return false;
        }

        /// <summary>
        /// Whether <paramref name="other"/> is an id the device that sent
        /// <paramref name="sent"/> has used, under any account Homestead knows (issue #41).
        ///
        /// <para><see cref="IsSameDevice"/> relates a bare id to its derivations. This also
        /// relates two derivations of one bare id to each other: Jellyfin for Android sends
        /// <c>base + mainId</c> from the picker and <c>base + profileId</c> once the page has
        /// reloaded into the profile, and neither is derived from the other. So the bare id is
        /// recovered first, by stripping a known account id from the end (Android appends,
        /// which is reversible), and every derivation is then compared against that. A SHA-1
        /// id (Android TV) cannot be stripped, but it still matches its own bare id here.</para>
        /// </summary>
        public static bool IsSamePhysicalDevice(string? sent, string? other, PluginConfiguration? config)
        {
            var x = sent?.Trim();
            var y = other?.Trim();
            if (string.IsNullOrEmpty(x) || string.IsNullOrEmpty(y)) return false;
            if (string.Equals(x, y, StringComparison.OrdinalIgnoreCase)) return true;
            if (config == null) return false;

            var members = HouseholdMembers(config).ToList();
            var names = HouseholdNames(config).ToList();
            var bares = new List<string> { x };
            foreach (var userId in members)
            {
                var suffix = userId.ToString();
                if (x.Length - suffix.Length >= MinimumBareDeviceIdLength
                    && x.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    bares.Add(x.Substring(0, x.Length - suffix.Length));
                }
            }

            return bares.Any(b => IsSameDevice(b, y, members, names));
        }

        /// <summary>
        /// True when <paramref name="derived"/> is what <paramref name="bare"/> becomes once
        /// the account <paramref name="userSuffix"/> signs in: Jellyfin for Android appends
        /// the id, Jellyfin Android TV hashes <c>bare + "+" + id</c>.
        /// </summary>
        private static bool DerivedFrom(string bare, string derived, string userSuffix)
            => string.Equals(derived, bare + userSuffix, StringComparison.OrdinalIgnoreCase)
               || string.Equals(derived, Sha1Hex(bare + "+" + userSuffix), StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// The names households gave their profiles - what an Android TV sign-in screen
        /// shows and so what it hashes into the device id it signs in with.
        /// </summary>
        internal static IEnumerable<string> HouseholdNames(PluginConfiguration config)
        {
            if (config.Mappings == null) return Enumerable.Empty<string>();

            return config.Mappings
                .Where(m => m.ProfileUserId != m.MasterUserId && !string.IsNullOrWhiteSpace(m.ProfileName))
                .Select(m => m.ProfileName)
                .Distinct(StringComparer.Ordinal)
                .ToList();
        }

        /// <summary>
        /// Every account in any household Homestead runs — masters and sub-profiles both.
        /// <para>
        /// Sub-profiles are included because after the first switch it is a profile, not the
        /// master, that a television is signed in as, so the per-user id is derived over the
        /// profile's own guid while the record still belongs to the household.
        /// </para>
        /// </summary>
        private static IEnumerable<Guid> HouseholdMembers(PluginConfiguration config)
        {
            if (config.Mappings == null) yield break;

            var seen = new HashSet<Guid>();
            foreach (var m in config.Mappings)
            {
                if (m.MasterUserId != Guid.Empty && seen.Add(m.MasterUserId)) yield return m.MasterUserId;
                if (m.ProfileUserId != Guid.Empty && seen.Add(m.ProfileUserId)) yield return m.ProfileUserId;
            }
        }

        /// <summary>
        /// The shortest device id we will ever store as a derivation of another. Roku's own
        /// id is a 36-character channel client id, so this rejects nothing real — it exists
        /// so an account with a short name can never strip a device id down to a stub that
        /// some unrelated client might genuinely send.
        /// </summary>
        internal const int MinimumBareDeviceIdLength = 8;

        // Homestead: BareDeviceIdFor, which reversed Roku's appended account name when
        // a sign-in was recorded, served only the removed sign-in screen and Roku PIN login.

        /// <summary>
        /// Lowercase hex SHA-1, matching Kotlin's
        /// <c>digest().joinToString("") { "%02x".format(it) }</c>.
        /// <para>
        /// Not a security use — it re-derives an identifier another program already chose,
        /// so the algorithm is theirs to pick and ours to match.
        /// </para>
        /// </summary>
        private static string Sha1Hex(string value)
        {
#pragma warning disable CA5350 // matching a client's own identifier, not protecting anything
            var hash = System.Security.Cryptography.SHA1.HashData(Encoding.UTF8.GetBytes(value));
#pragma warning restore CA5350
            return Convert.ToHexString(hash).ToLowerInvariant();
        }
    }
}
