using System;
using System.Collections.Generic;
using System.Linq;

namespace Jellyfin.Plugin.Homestead.Auth
{
    /// <summary>
    /// Quick Connect sign-ins a household profile may complete (owner, 7 Dec; 1.1.0): one for
    /// each code Homestead approved for that profile through
    /// <c>POST /plugins/homestead/quickconnect/authorize</c>, with the household PIN, and only
    /// within Jellyfin's ten minutes for a code.
    /// <para>
    /// sign-in guard still refuses every other Quick Connect sign-in that would open a profile
    /// (<see cref="HouseholdSignInGuard"/>), and Jellyfin's own <c>/QuickConnect/Authorize</c>
    /// stays refused for profiles, so this route is the only way in. In memory only: a restart
    /// forgets them, and the new device simply asks for a new code.
    /// </para>
    /// </summary>
    internal static class QuickConnectAllowances
    {
        /// <summary>How long an approval stands: Jellyfin forgets a code after ten minutes.</summary>
        internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

        private static readonly object QuickConnectAllowancesLock = new();
        private static readonly Dictionary<Guid, List<DateTime>> Granted = new();

        /// <summary>One more sign-in for <paramref name="userId"/>, until <see cref="Lifetime"/> from now.</summary>
        internal static void Grant(Guid userId, DateTime nowUtc)
        {
            if (userId == Guid.Empty) return;
            lock (QuickConnectAllowancesLock)
            {
                Prune(nowUtc);
                if (!Granted.TryGetValue(userId, out var list)) Granted[userId] = list = new List<DateTime>();
                list.Add(nowUtc + Lifetime);
            }
        }

        /// <summary>Uses up one unexpired approval for <paramref name="userId"/>; false when there is none.</summary>
        internal static bool TryUse(Guid userId, DateTime nowUtc)
        {
            lock (QuickConnectAllowancesLock)
            {
                Prune(nowUtc);
                if (!Granted.TryGetValue(userId, out var list) || list.Count == 0) return false;
                list.RemoveAt(0);
                if (list.Count == 0) Granted.Remove(userId);
                return true;
            }
        }

        /// <summary>For the harnesses.</summary>
        internal static void Clear()
        {
            lock (QuickConnectAllowancesLock) Granted.Clear();
        }

        private static void Prune(DateTime nowUtc)
        {
            foreach (var id in Granted.Keys.ToList())
            {
                Granted[id].RemoveAll(until => until <= nowUtc);
                if (Granted[id].Count == 0) Granted.Remove(id);
            }
        }
    }
}
