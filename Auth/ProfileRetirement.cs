using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Plugin.Homestead.Configuration;
using Jellyfin.Plugin.Homestead.Controllers;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Homestead.Auth
{
    /// <summary>
    /// Profile retirement: a household profile account that loses
    /// its mapping row while its Jellyfin account lives on.
    /// <para>
    /// The sign-in guard only knows an account is a profile from its row. Orphan clean-up, a
    /// configuration import and a configuration save can all drop a row and leave the account,
    /// its tokens and its devices behind; from then on the account could reset its own
    /// password and sign in by name like any other. So wherever a row goes and the account
    /// stays, the account id is added to <see cref="PluginConfiguration.RetiredProfileUserIds"/>
    /// (the guard keeps refusing it), the account is turned off, and every session and device
    /// it has is signed out.
    /// </para>
    /// </summary>
    internal static class ProfileRetirement
    {
        /// <summary>
        /// Turns off and signs out accounts retired outside a request (a configuration saved
        /// through Jellyfin's own plugin route, which has no services). Set at start-up by
        /// <c>ProfilesBootstrapTask</c>.
        /// </summary>
        internal static Func<IReadOnlyCollection<Guid>, Task>? Enforcer { get; set; }

        /// <summary>
        /// Accounts that are household profiles in <paramref name="before"/> and no longer
        /// are in <paramref name="after"/>: their row went, or it now makes them a main.
        /// </summary>
        internal static List<Guid> Dropped(IEnumerable<ProfileMapping>? before, IEnumerable<ProfileMapping>? after)
        {
            var still = (after ?? Enumerable.Empty<ProfileMapping>())
                .Where(ProfilesBaseController.IsProfileRow)
                .Select(m => m.ProfileUserId)
                .ToHashSet();
            return (before ?? Enumerable.Empty<ProfileMapping>())
                .Where(ProfilesBaseController.IsProfileRow)
                .Select(m => m.ProfileUserId)
                .Where(id => id != Guid.Empty && !still.Contains(id))
                .Distinct()
                .ToList();
        }

        /// <summary>
        /// Adds <paramref name="ids"/> to the retired list. Caller holds
        /// <see cref="ProfilesBaseController.ConfigLock"/> and saves.
        /// </summary>
        internal static void Record(PluginConfiguration config, IEnumerable<Guid> ids)
        {
            config.RetiredProfileUserIds ??= new List<Guid>();
            foreach (var id in ids)
            {
                if (id != Guid.Empty && !config.RetiredProfileUserIds.Contains(id))
                {
                    config.RetiredProfileUserIds.Add(id);
                }
            }
        }

        /// <summary>
        /// takes <paramref name="ids"/> off the retired list: profiles whose row
        /// is back (an import that brings it, or an administrator's admin/retired/{id}/bring-back).
        /// Caller holds <see cref="ProfilesBaseController.ConfigLock"/>, has checked each id has a
        /// profile row, and saves.
        /// </summary>
        internal static void Unrecord(PluginConfiguration config, IEnumerable<Guid> ids)
        {
            var set = ids.ToHashSet();
            config.RetiredProfileUserIds?.RemoveAll(set.Contains);
        }

        /// <summary>
        /// turns back on each account brought back. Retiring turned it off; its
        /// tokens stay revoked, so it signs in again through its household like any profile.
        /// </summary>
        internal static async Task BringBackAsync(IUserManager users, IEnumerable<Guid> ids, ILogger logger)
        {
            var list = ids.Distinct().ToList();
            var config = Plugin.Instance?.Configuration;
            HashSet<Guid> wasOff;
            lock (ProfilesBaseController.ConfigLock)
            {
                wasOff = (config?.RetiredWhileOff ?? new List<Guid>()).ToHashSet();
            }

            foreach (var id in list)
            {
                var user = users.GetUserById(id);
                if (user == null) continue;
                try
                {
                    var policy = users.GetUserDto(user, string.Empty).Policy;
                    // Never an administrator: a profile is entered from its household.
                    if (policy.IsAdministrator)
                    {
                        logger.LogWarning("Homestead: retired account {UserId} is an administrator; it was not turned on as a profile.", id);
                        continue;
                    }

                    // 1.1.22: one that was off before it was retired stays off.
                    if (wasOff.Contains(id))
                    {
                        logger.LogWarning("Homestead: retired profile account {UserId} has its household row again and is off the retired list; it was turned off before it was retired, so it stays off.", id);
                        continue;
                    }

                    if (policy.IsDisabled)
                    {
                        policy.IsDisabled = false;
                        await users.UpdatePolicyAsync(id, policy).ConfigureAwait(false);
                    }

                    logger.LogWarning("Homestead: retired profile account {UserId} has its household row again; it was taken off the retired list and turned back on.", id);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Homestead: could not turn retired profile account {UserId} back on. Turn it on in Dashboard > Users.", id);
                }
            }

            if (config != null && list.Any(wasOff.Contains))
            {
                lock (ProfilesBaseController.ConfigLock)
                {
                    config.RetiredWhileOff?.RemoveAll(list.Contains);
                    Plugin.Instance?.SaveConfiguration();
                }
            }
        }

        /// <summary>1.1.22: whether bringing <paramref name="id"/> back leaves it off.</summary>
        internal static bool StaysOff(PluginConfiguration config, Guid id)
            => config.RetiredWhileOff?.Contains(id) == true;

        /// <summary>
        /// One row per profile id. Where an id has several rows, a row that makes it a
        /// sub-profile is kept over one that doesn't, so a duplicate can never turn a profile
        /// into a main account. Returns the rows removed.
        /// </summary>
        internal static List<ProfileMapping> Deduplicate(List<ProfileMapping> rows)
        {
            var removed = new List<ProfileMapping>();
            foreach (var group in rows.GroupBy(m => m.ProfileUserId).Where(g => g.Count() > 1).ToList())
            {
                var keep = group.FirstOrDefault(ProfilesBaseController.IsProfileRow) ?? group.First();
                foreach (var row in group)
                {
                    if (!ReferenceEquals(row, keep))
                    {
                        removed.Add(row);
                    }
                }
            }

            if (removed.Count > 0)
            {
                rows.RemoveAll(r => removed.Any(x => ReferenceEquals(x, r)));
            }

            return removed;
        }

        /// <summary>
        /// Turns off each account that still exists and signs out all its sessions and
        /// devices. Logs each one, by id. Returns how many accounts were found.
        /// </summary>
        internal static async Task<int> EnforceAsync(
            IUserManager users,
            ISessionManager sessions,
            IEnumerable<Guid> ids,
            ILogger logger)
        {
            int found = 0;
            var alreadyOff = new List<Guid>();
            foreach (var id in ids.Distinct())
            {
                var user = users.GetUserById(id);
                if (user == null)
                {
                    continue;
                }

                found++;
                try
                {
                    var policy = users.GetUserDto(user, string.Empty).Policy;
                    if (!policy.IsDisabled)
                    {
                        policy.IsDisabled = true;
                        await users.UpdatePolicyAsync(id, policy).ConfigureAwait(false);
                    }
                    else
                    {
                        // 1.1.22: off already, for a reason of the administrator's own.
                        alreadyOff.Add(id);
                    }
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Homestead: could not turn off retired profile account {UserId}. Turn it off in Dashboard > Users.", id);
                }

                try
                {
                    await sessions.RevokeUserTokens(id, null!).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Homestead: could not sign out retired profile account {UserId}. Sign it out in Dashboard > Devices.", id);
                }

                logger.LogWarning(
                    "Homestead: profile account {UserId} lost its household row but still exists; it was turned off, signed out everywhere, and stays refused by the sign-in guard. Delete it in Dashboard > Users if it is no longer needed.",
                    id);
            }

            var config = Plugin.Instance?.Configuration;
            if (config != null && alreadyOff.Count > 0)
            {
                lock (ProfilesBaseController.ConfigLock)
                {
                    config.RetiredWhileOff ??= new List<Guid>();
                    foreach (var id in alreadyOff.Where(id => !config.RetiredWhileOff.Contains(id))) config.RetiredWhileOff.Add(id);
                    Plugin.Instance?.SaveConfiguration();
                }
            }

            return found;
        }
    }
}
