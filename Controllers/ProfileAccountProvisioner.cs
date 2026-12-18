using System;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Homestead.Controllers
{
    /// <summary>
    /// Creates the hidden Jellyfin account behind a new profile, and fails closed.
    /// <para>
    /// A profile with no password would be accepted with any password by Jellyfin's default
    /// provider, so the password is set through the public
    /// <see cref="IUserManager.ChangePassword(Guid, string)"/> of Jellyfin 12.4, and then
    /// read back: the account must carry a stored password hash before anything else is
    /// done with it.
    /// </para>
    /// <para>
    /// The account is created under a random, unguessable name (<see cref="TempNamePrefix"/>
    /// plus 128 random bits) and only renamed to its real, predictable name once its password
    /// is set and verified. Between creating an account and setting its password, Jellyfin's
    /// default provider would accept any password for it; under a name nobody can guess, that
    /// window is worth nothing.
    /// </para>
    /// <para>
    /// the name is not secret after all. Any signed-in account can
    /// list users, and Jellyfin 12.4's <c>IUserManager</c> has only
    /// <c>CreateUserAsync(string)</c>, which saves the account with no password before it
    /// returns: there is no way to create it with a password, or turned off, in one write. So the
    /// window is closed from the other side. <see cref="Auth.HouseholdSignInGuard"/> refuses
    /// every sign-in for a name starting with <see cref="TempNamePrefix"/>, before and after
    /// Jellyfin runs, and once the mapping is saved <paramref name="afterCommit"/> in
    /// <see cref="CreateAsync"/> signs the new account out everywhere (its tokens and device
    /// rows), so a sign-in that slipped into the window keeps nothing.
    /// </para>
    /// <para>
    /// If anything after <see cref="IUserManager.CreateUserAsync(string)"/> fails, including
    /// <paramref name="configure"/> and <paramref name="commit"/> in
    /// <see cref="CreateAsync"/>, the half-created account is deleted and no mapping is
    /// committed. There is no "log and continue" path.
    /// </para>
    /// </summary>
    internal static class ProfileAccountProvisioner
    {
        /// <summary>The start of every temporary account name. Never a profile's real name.</summary>
        internal const string TempNamePrefix = "homestead_tmp_";

        /// <summary>A fresh temporary account name: the prefix and 128 random bits as hex.</summary>
        internal static string NewTempName()
            => TempNamePrefix + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

        /// <summary>True for a temporary account name (any case): such an account never signs in.</summary>
        internal static bool IsTempName(string? name)
            => !string.IsNullOrEmpty(name) && name.TrimStart().StartsWith(TempNamePrefix, StringComparison.OrdinalIgnoreCase);

        /// <summary>What happened to a half-created account.</summary>
        internal enum RollbackOutcome
        {
            /// <summary>Nothing needed undoing.</summary>
            None,

            /// <summary>The account was deleted.</summary>
            Deleted,

            /// <summary>Delete failed; the account was turned off and hidden instead.</summary>
            Disabled,

            /// <summary>Delete and turning it off both failed; the account is still there.</summary>
            Failed,
        }

        /// <summary>The outcome of <see cref="CreateAsync"/>.</summary>
        internal sealed class Result
        {
            /// <summary>The created account, on success only.</summary>
            public User? User { get; init; }

            /// <summary>A user-facing reason, on failure only.</summary>
            public string? Error { get; init; }

            /// <summary>What happened to the half-created account, on failure.</summary>
            public RollbackOutcome Rollback { get; init; }

            /// <summary>True when the half-created account could not be removed afterwards.</summary>
            public bool RollbackFailed => Rollback == RollbackOutcome.Disabled || Rollback == RollbackOutcome.Failed;

            /// <summary>The leftover account's id, when <see cref="RollbackFailed"/>.</summary>
            public Guid? LeftoverId { get; init; }

            public bool Succeeded => User != null && Error == null;
        }

        /// <summary>
        /// Creates the account under a temporary name, sets <paramref name="password"/>,
        /// verifies it was stored, renames it to <paramref name="username"/>, runs
        /// <paramref name="configure"/> (policy and configuration), and only then
        /// <paramref name="commit"/> (the plugin's mapping row). Any failure removes the
        /// account again.
        /// </summary>
        internal static async Task<Result> CreateAsync(
            IUserManager users,
            string username,
            string password,
            Func<User, Task> configure,
            Action<User> commit,
            ILogger logger,
            Func<User, Task>? afterCommit = null)
        {
            ArgumentNullException.ThrowIfNull(users);
            ArgumentNullException.ThrowIfNull(configure);
            ArgumentNullException.ThrowIfNull(commit);
            ArgumentNullException.ThrowIfNull(logger);

            if (string.IsNullOrEmpty(password))
            {
                // Never create an account that would be opened by an empty password.
                return new Result { Error = "Couldn't create the profile: no password was generated." };
            }

            var tempName = NewTempName();
            User created;
            try
            {
                created = await users.CreateUserAsync(tempName).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Homestead: could not create the Jellyfin account {User} for a new profile.", username);
                return new Result { Error = "Couldn't create the profile's account. Check the server log." };
            }

            if (created == null)
            {
                logger.LogError("Homestead: CreateUserAsync returned no account for {User}.", username);
                return new Result { Error = "Couldn't create the profile's account. Check the server log." };
            }

            var id = created.Id;
            try
            {
                await users.ChangePassword(id, password).ConfigureAwait(false);

                // Read back. A call that "succeeded" but left no hash is a failure.
                var fresh = users.GetUserById(id)
                    ?? throw new InvalidOperationException("The new account disappeared after its password was set.");
                if (string.IsNullOrEmpty(fresh.Password))
                {
                    throw new InvalidOperationException("Jellyfin stored no password for the new account.");
                }

                // Only now does the account get its real, guessable name.
                await users.RenameUser(id, fresh.Username, username).ConfigureAwait(false);
                fresh = users.GetUserById(id)
                    ?? throw new InvalidOperationException("The new account disappeared after it was renamed.");
                if (!string.Equals(fresh.Username, username, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("Jellyfin did not rename the new account.");
                }

                await configure(fresh).ConfigureAwait(false);
                commit(fresh);
            }
            catch (Exception ex)
            {
                logger.LogError(
                    ex,
                    "Homestead: creating profile account {User} ({Id}) failed after the account was made; removing it.",
                    username,
                    id);
                var outcome = await RollbackAsync(users, id, logger).ConfigureAwait(false);
                return new Result
                {
                    Error = RollbackMessage(outcome),
                    Rollback = outcome,
                    LeftoverId = outcome == RollbackOutcome.Deleted ? null : id,
                };
            }

            // the mapping is saved, so from here on the account is a household profile and
            // the sign-in guard refuses it by id. Anything signed in during the window, while it
            // had no password, is signed out now. A failure here doesn't undo the profile: it is
            // logged, and the account still can't sign in again.
            if (afterCommit != null)
            {
                for (var attempt = 1; attempt <= 2; attempt++)
                {
                    try
                    {
                        await afterCommit(users.GetUserById(id) ?? created).ConfigureAwait(false);
                        break;
                    }
                    catch (Exception ex)
                    {
                        if (attempt == 2)
                        {
                            logger.LogCritical(
                                ex,
                                "Homestead: could not sign out the new profile account {Id} after creating it. Sign it out in Dashboard > Devices.",
                                id);
                        }
                    }
                }
            }

            User? final = null;
            try
            {
                final = users.GetUserById(id);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Homestead: could not read back the new profile account {Id}.", id);
            }

            return new Result { User = final ?? created };
        }

        /// <summary>The message for the caller, accurate for each rollback outcome.</summary>
        internal static string RollbackMessage(RollbackOutcome outcome) => outcome switch
        {
            RollbackOutcome.Deleted =>
                "Couldn't create the profile. Nothing was saved. Check the server log.",
            RollbackOutcome.Disabled =>
                "Couldn't create the profile, and its half-made account could not be deleted. "
                + "It has been turned off and hidden. Delete it in Dashboard > Users. Check the server log.",
            _ =>
                "Couldn't create the profile, and its half-made account could not be deleted or turned off. "
                + "Delete it in Dashboard > Users now. Check the server log.",
        };

        /// <summary>
        /// Deletes the half-created account. If that fails, turns it off and hides it so it
        /// cannot sign in. Says which of the two happened, or that neither did.
        /// </summary>
        internal static async Task<RollbackOutcome> RollbackAsync(IUserManager users, Guid id, ILogger logger)
        {
            try
            {
                await users.DeleteUserAsync(id).ConfigureAwait(false);
                if (users.GetUserById(id) == null)
                {
                    logger.LogWarning("Homestead: removed the half-created profile account {Id}.", id);
                    return RollbackOutcome.Deleted;
                }

                logger.LogCritical("Homestead: DeleteUserAsync returned but account {Id} still exists.", id);
            }
            catch (Exception ex)
            {
                logger.LogCritical(ex, "Homestead: could not delete the half-created profile account {Id}.", id);
            }

            try
            {
                var user = users.GetUserById(id);
                if (user == null)
                {
                    // Gone after all (deleted by the failed call, or by someone else).
                    return RollbackOutcome.Deleted;
                }

                var policy = users.GetUserDto(user, string.Empty).Policy;
                policy.IsDisabled = true;
                policy.IsHidden = true;
                policy.IsAdministrator = false;
                await users.UpdatePolicyAsync(id, policy).ConfigureAwait(false);
                logger.LogCritical(
                    "Homestead: half-created profile account {Id} could not be deleted and has been turned off. Delete it in Dashboard > Users.",
                    id);
                return RollbackOutcome.Disabled;
            }
            catch (Exception ex)
            {
                logger.LogCritical(
                    ex,
                    "Homestead: could not turn off the half-created profile account {Id} either. Delete it in Dashboard > Users now.",
                    id);
                return RollbackOutcome.Failed;
            }
        }
    }
}
