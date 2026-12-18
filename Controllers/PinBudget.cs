using System;

namespace Jellyfin.Plugin.Homestead.Controllers
{
    /// <summary>
    /// One allowance of PIN guesses per account, shared by every door a PIN goes through:
    /// the web switcher and verify-pin, the main-PIN check on household changes (which a
    /// child reaches through "more time") and another app's sign-in box. Five a quarter
    /// hour and <see cref="DailyLimit"/> a day (R-1002, R-1298).
    ///
    /// <para><b>Why one.</b> There were three, each with its own count and only one with a
    /// daily cap: ten a quarter hour on the web, ten more on the main-PIN check, five and
    /// twenty a day on apps. About 1,900 guesses a day at the same main PIN, so four digits
    /// fell in about three days to anyone sitting at the gate signed in as the household.
    /// Counted on the account whose PIN it is, whichever door the guess came through.</para>
    ///
    /// <para><b>The day is spent only by a guess the quarter hour let through</b> (R-1001).
    /// Both were counted on every request, so twenty refused requests from anyone closed a
    /// profile's PIN for a day, renewable one request at a time.</para>
    ///
    /// <para><b>What it costs.</b> Someone who keeps guessing can stop the owner's PIN for
    /// the rest of the day. The password still works everywhere, and a right PIN starts
    /// both counts again; a guesser can't make a right PIN, so that reset can't be bought.
    /// So "twenty a day" is twenty wrong in a row within a day (owner, 16 Dec: kept, and
    /// the docs say so). A household profile's guesses at the household PIN are counted apart
    /// (<see cref="HouseholdKey"/>), so it can't buy the reset by opening itself.
    /// Twenty a day is a fixed limit, not a setting.</para>
    /// </summary>
    internal static class PinBudget
    {
        /// <summary>Guesses a day per account. A limit, not a setting: never raised.</summary>
        internal const int DailyLimit = 20;

        private static string Key(Guid accountId) => accountId.ToString("N");

        /// <summary>
        /// Counts one guess at <paramref name="accountId"/>'s PIN before it is checked, and
        /// says whether it may be checked at all.
        /// </summary>
        internal static bool TryBegin(Guid accountId)
        {
            var key = Key(accountId);
            if (!RateLimiter.AccountPin.TryBegin(key)) return false;
            return RateLimiter.AccountPinDaily.TryBegin(key);
        }

        /// <summary>The PIN was right: both counts start again.</summary>
        internal static void End(Guid accountId)
        {
            var key = Key(accountId);
            RateLimiter.AccountPin.Reset(key);
            RateLimiter.AccountPinDaily.Reset(key);
            // A right PIN of the account's own is a right household PIN when it is a main account.
            RateLimiter.AccountPinDaily.Reset(HouseholdAllKey(accountId));
        }

        /// <summary>How long until a guess is let through again; zero if it would be now.</summary>
        internal static TimeSpan RetryAfter(Guid accountId) => RetryAfterKey(Key(accountId));

        /// <summary>
        /// a household profile's guesses at its household's PIN (the main
        /// account's). A count of their own: not the profile's own PIN's, which it can reset by
        /// opening itself, and not the main account's, which it mustn't be able to spend. Only a
        /// right household PIN from that profile, or a household-PIN reset, clears it.
        /// </summary>
        internal static string HouseholdKey(Guid mainId, Guid profileId)
            => "household:" + mainId.ToString("N") + ":" + profileId.ToString("N");

        /// <summary>
        /// 1.1.22: every household profile's guesses at its household's PIN together,
        /// <see cref="DailyLimit"/> a day, so someone who can open several Full profiles gets 20,
        /// not 20 each. Daily only (each profile keeps its own quarter hour). A right household PIN
        /// (<see cref="End"/> on the main account) or a household-PIN reset clears it.
        /// </summary>
        internal static string HouseholdAllKey(Guid mainId)
            => "household:" + mainId.ToString("N") + ":all";

        internal static bool TryBeginKey(string key)
        {
            if (!RateLimiter.AccountPin.TryBegin(key)) return false;
            return RateLimiter.AccountPinDaily.TryBegin(key);
        }

        internal static void EndKey(string key)
        {
            RateLimiter.AccountPin.Reset(key);
            RateLimiter.AccountPinDaily.Reset(key);
        }

        internal static TimeSpan RetryAfterKey(string key)
        {
            var a = RateLimiter.AccountPin.RetryAfter(key);
            var b = RateLimiter.AccountPinDaily.RetryAfter(key);
            return a > b ? a : b;
        }

        /// <summary>A household-PIN reset: every profile's household count for that main account starts again.</summary>
        internal static void EndHousehold(Guid mainId)
        {
            var prefix = "household:" + mainId.ToString("N") + ":";
            RateLimiter.AccountPin.ResetPrefix(prefix);
            RateLimiter.AccountPinDaily.ResetPrefix(prefix);
        }
    }
}
