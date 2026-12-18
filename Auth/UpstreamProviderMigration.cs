using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MediaBrowser.Controller.Authentication;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Homestead.Auth
{
    /// <summary>
    /// Moves accounts that Bonfire bound to its own PIN sign-in provider back to Jellyfin's default provider.
    /// <para>
    /// Bonfire wrote its own provider id into Jellyfin's user table (<c>AuthenticationProviderId</c>)
    /// for profiles and for main accounts with a PIN. That provider doesn't exist in Homestead,
    /// and Jellyfin offers an account bound to a missing provider nothing it can sign in with.
    /// So at every start-up each account still bound to Bonfire's provider is put back on
    /// Jellyfin's default provider (set the property, <c>UpdateUserAsync</c>).
    /// </para>
    /// <para>
    /// Only <c>AuthenticationProviderId</c> changes. The stored password hash is left exactly
    /// as it is. An account on any other provider (Jellyfin's own, LDAP, SSO, ...) is never
    /// touched, so on a server where the feature was never used this does nothing.
    /// </para>
    /// <para>
    /// The one exception: an account with <b>no</b> password. On
    /// Jellyfin's default provider such an account opens with an empty password, so it is given
    /// a random one in the same write (hashed with Jellyfin's own <c>ICryptoProvider</c>), and
    /// the log says so. The password itself is never logged: an administrator who wants the
    /// account to sign in sets a new one in Dashboard &gt; Users.
    /// </para>
    /// </summary>
    internal static class UpstreamProviderMigration
    {
        /// <summary>A random password nobody is told: 256 bits as hex.</summary>
        internal static string NewPassword()
            => Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));

        /// <summary>The id upstream Bonfire wrote (AHouseOfBards, MIT): the full type name of its PIN provider. It is a literal on purpose: this plugin has no such type, and a server that ever ran upstream Bonfire with "TVs & Apps" on may hold accounts bound to it.</summary>
        internal const string UpstreamProviderId = "Jellyfin.Profiles.Auth.BonfirePinAuthenticationProvider";

        /// <summary>Jellyfin's default provider, used if the running one can't be found.</summary>
        internal const string DefaultProviderIdFallback =
            "Jellyfin.Server.Implementations.Users.DefaultAuthenticationProvider";

        /// <summary>True when <paramref name="providerId"/> names upstream Bonfire's removed provider.</summary>
        internal static bool IsUpstreamProvider(string? providerId)
            => !string.IsNullOrEmpty(providerId)
               && string.Equals(providerId.Trim(), UpstreamProviderId, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// The id of the running server's default provider: the full type name of the
        /// registered provider called <c>DefaultAuthenticationProvider</c>. Jellyfin matches a
        /// user's id against provider type names, so this is the value it will recognise.
        /// Falls back to <see cref="DefaultProviderIdFallback"/>.
        /// </summary>
        internal static string ResolveDefaultProviderId(IEnumerable<IAuthenticationProvider>? providers)
        {
            var match = providers?
                .Select(p => p?.GetType())
                .FirstOrDefault(t => t != null && string.Equals(t.Name, "DefaultAuthenticationProvider", StringComparison.Ordinal));
            return match?.FullName ?? DefaultProviderIdFallback;
        }

        /// <summary>
        /// Re-points every account bound to upstream Bonfire's provider at <paramref name="defaultProviderId"/>.
        /// Logs each change. Returns how many accounts were changed.
        /// </summary>
        internal static async Task<int> RunAsync(
            IUserManager users,
            string defaultProviderId,
            ILogger logger,
            Func<string, string>? hashPassword = null)
        {
            ArgumentNullException.ThrowIfNull(users);
            ArgumentNullException.ThrowIfNull(logger);

            // Never write an empty id: Jellyfin cannot load a user row with one (upstream 1.6.1.2).
            if (string.IsNullOrWhiteSpace(defaultProviderId) || IsUpstreamProvider(defaultProviderId))
            {
                logger.LogError("Homestead: no usable default authentication provider id; accounts were not migrated.");
                return 0;
            }

            List<Jellyfin.Database.Implementations.Entities.User> everyone;
            try
            {
                everyone = users.GetUsers().ToList();
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Homestead: could not list accounts to check for upstream Bonfire's removed PIN provider.");
                return 0;
            }

            int changed = 0;
            foreach (var user in everyone)
            {
                if (user == null || !IsUpstreamProvider(user.AuthenticationProviderId)) continue;

                var previous = user.AuthenticationProviderId;
                var previousPassword = user.Password;
                var noPassword = string.IsNullOrEmpty(user.Password);
                string? fresh = noPassword ? NewPassword() : null;
                var hashedHere = false;
                if (fresh != null && hashPassword != null)
                {
                    try
                    {
                        user.Password = hashPassword(fresh);
                        hashedHere = !string.IsNullOrEmpty(user.Password);
                    }
                    catch (Exception ex)
                    {
                        user.Password = previousPassword;
                        logger.LogWarning(ex, "Homestead: could not hash a new password for account {Id}; setting it after the move.", user.Id);
                    }
                }

                user.AuthenticationProviderId = defaultProviderId;
                try
                {
                    await users.UpdateUserAsync(user).ConfigureAwait(false);
                    if (fresh != null && !hashedHere)
                    {
                        try
                        {
                            await users.ChangePassword(user.Id, fresh).ConfigureAwait(false);
                        }
                        catch
                        {
                            // Never leave it on the default provider with no password: back on
                            // the removed provider it opens with nothing, as before.
                            user.AuthenticationProviderId = previous;
                            user.Password = previousPassword;
                            await users.UpdateUserAsync(user).ConfigureAwait(false);
                            throw;
                        }
                    }

                    changed++;
                    if (fresh == null)
                    {
                        logger.LogWarning(
                            "Homestead: account {User} ({Id}) was bound to upstream Bonfire's removed PIN provider; "
                            + "set back to {Provider}. Its password was not changed.",
                            user.Username,
                            user.Id,
                            defaultProviderId);
                    }
                    else
                    {
                        logger.LogWarning(
                            "Homestead: account {User} ({Id}) was bound to upstream Bonfire's removed PIN provider and had no password; "
                            + "set back to {Provider} and given a random password, so it can't be opened with an empty one. "
                            + "To sign in to it, set a new password in Dashboard > Users > {User}.",
                            user.Username,
                            user.Id,
                            defaultProviderId,
                            user.Username);
                    }
                }
                catch (Exception ex)
                {
                    user.AuthenticationProviderId = previous;
                    user.Password = previousPassword;
                    logger.LogError(
                        ex,
                        "Homestead: could not move account {User} ({Id}) off upstream Bonfire's removed PIN provider. "
                        + "Fix it in Dashboard > Users > {User} > Authentication provider.",
                        user.Username,
                        user.Id,
                        user.Username);
                }
            }

            if (changed > 0)
            {
                logger.LogWarning(
                    "Homestead: moved {Count} account(s) off upstream Bonfire's removed PIN provider.", changed);
            }

            return changed;
        }
    }
}
