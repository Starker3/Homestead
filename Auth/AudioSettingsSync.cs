using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Homestead.Configuration;
using Jellyfin.Plugin.Homestead.Controllers;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Homestead.Auth
{
    /// <summary>What one profile's sync came to.</summary>
    internal enum AudioSyncOutcome
    {
        /// <summary>Its values are the main account's already: nothing written, the record set to them.</summary>
        InStep,

        /// <summary>It follows the main account: given the main account's values, recorded.</summary>
        Follows,

        /// <summary>Its own choice: left alone.</summary>
        OwnChoice,
    }

    /// <summary>The two audio values, as read from a Jellyfin user configuration or Homestead's record.</summary>
    internal readonly record struct AudioValues(bool PlayDefaultAudioTrack, string? AudioLanguagePreference);

    /// <summary>
    /// Profiles follow their main account's audio settings: <c>PlayDefaultAudioTrack</c> ("Play default audio track regardless of language")
    /// and <c>AudioLanguagePreference</c> ("Preferred audio language"), unless the profile changed
    /// its own.
    /// <para>
    /// Homestead records on each profile's row what it last gave it
    /// (<see cref="ProfileMapping.LastGivenAudio"/>). A profile whose values are still that record
    /// follows; one whose values are something else chose them itself and is left alone, until it
    /// is set back to match its main account. With no record yet (a profile from before 1.0.5),
    /// each value counts as following when it's Jellyfin's default (<c>true</c>, no language) or
    /// the main account's (<see cref="FollowsWithoutRecord"/>).
    /// </para>
    /// <para>
    /// Jellyfin 12.4 raises no event for a configuration change (plan Task 1: <c>UpdateConfigurationAsync</c>
    /// publishes nothing), so this runs a minute after Homestead starts and every five minutes
    /// (<see cref="AudioSettingsSyncService"/>). Homestead's own writes raise nothing either.
    /// </para>
    /// </summary>
    internal static class AudioSettingsSync
    {
        /// <summary>A new Jellyfin account's values: <c>true</c> and no language.</summary>
        internal static readonly AudioValues JellyfinDefaults = new(true, null);

        /// <summary>One run at a time: the timer's runs never overlap, and a run that finds one going skips.</summary>
        private static readonly SemaphoreSlim Gate = new(1, 1);

        /// <summary>Equal values: the same switch, and the same language ignoring case, with none and empty the same.</summary>
        internal static bool Same(AudioValues a, AudioValues b)
            => a.PlayDefaultAudioTrack == b.PlayDefaultAudioTrack
                && string.Equals(a.AudioLanguagePreference ?? string.Empty, b.AudioLanguagePreference ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        internal static AudioValues Of(UserConfiguration configuration)
            => new(configuration.PlayDefaultAudioTrack, configuration.AudioLanguagePreference);

        internal static AudioValues? Of(GivenAudioSettings? record)
            => record == null ? null : new AudioValues(record.PlayDefaultAudioTrack, record.AudioLanguagePreference);

        internal static GivenAudioSettings ToRecord(AudioValues values)
            => new() { PlayDefaultAudioTrack = values.PlayDefaultAudioTrack, AudioLanguagePreference = values.AudioLanguagePreference };

        /// <summary>
        /// The rule (spec §3), for one profile: equal to the main account's → in step, and the record
        /// becomes the main account's values (so a profile set back to match follows again); else
        /// equal to the record → it follows; else it's the profile's own choice and the record stays
        /// as it was. With no record yet (<see cref="FollowsWithoutRecord"/>) the first run's rule
        /// decides instead of the record.
        /// </summary>
        internal static (AudioSyncOutcome Outcome, AudioValues? Record) Decide(AudioValues main, AudioValues profile, AudioValues? record)
        {
            if (Same(profile, main)) return (AudioSyncOutcome.InStep, main);
            var follows = record is AudioValues given ? Same(profile, given) : FollowsWithoutRecord(main, profile);
            return follows ? (AudioSyncOutcome.Follows, main) : (AudioSyncOutcome.OwnChoice, record);
        }

        /// <summary>
        /// The first run, with no record yet, value by value: the switch is
        /// Jellyfin's default (<c>true</c>) or the main account's, and the language is empty or the
        /// main account's. That covers Jellyfin's defaults and what Homestead's create gave a profile
        /// before 1.0.5 (the main account's language, the switch left at <c>true</c>), so the
        /// profiles that exist today follow; a profile with a value of its own is left alone.
        /// </summary>
        internal static bool FollowsWithoutRecord(AudioValues main, AudioValues profile)
            => (profile.PlayDefaultAudioTrack == JellyfinDefaults.PlayDefaultAudioTrack || profile.PlayDefaultAudioTrack == main.PlayDefaultAudioTrack)
                && (string.IsNullOrEmpty(profile.AudioLanguagePreference)
                    || string.Equals(profile.AudioLanguagePreference, main.AudioLanguagePreference ?? string.Empty, StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// A new profile's configuration (Homestead's create): the main account's audio and subtitle
        /// preferences and both audio values, no local password. Recorded as given
        /// (<see cref="ToRecord"/> of <see cref="Of(UserConfiguration)"/>) on the new row.
        /// </summary>
        internal static UserConfiguration NewProfileConfiguration(UserConfiguration master) => new()
        {
            AudioLanguagePreference = master.AudioLanguagePreference,
            PlayDefaultAudioTrack = master.PlayDefaultAudioTrack,
            SubtitleLanguagePreference = master.SubtitleLanguagePreference,
            SubtitleMode = master.SubtitleMode,
            EnableLocalPassword = false,
        };

        /// <summary>
        /// The profiles that follow a main account (AS2): each profile all of whose rows name one main
        /// account, neither retired (<see cref="HouseholdSwitch.MainOf"/>). A main account's own
        /// settings are never written.
        /// </summary>
        internal static List<(Guid Profile, Guid Main)> Households(IEnumerable<ProfileMapping>? mappings, IEnumerable<Guid>? retired)
        {
            var rows = (mappings ?? Enumerable.Empty<ProfileMapping>()).Where(m => m != null).ToList();
            return rows.Where(ProfilesBaseController.IsProfileRow)
                .Select(m => m.ProfileUserId)
                .Distinct()
                .Select(p => (Profile: p, Main: HouseholdSwitch.MainOf(rows, retired, p)))
                .Where(x => x.Main is Guid)
                .Select(x => (Profile: x.Profile, Main: x.Main!.Value))
                .ToList();
        }

        /// <summary>
        /// Syncs every household once. Returns how many profiles were given their main account's
        /// values, or -1 when another run was going (this one skipped). Never throws for one
        /// profile: a failure is logged and the rest carry on. <paramref name="cancellation"/> is
        /// checked between profiles (Jellyfin stopping).
        /// </summary>
        internal static async Task<int> RunAsync(IUserManager users, ILogger logger, CancellationToken cancellation = default)
        {
            if (!await Gate.WaitAsync(0).ConfigureAwait(false)) return -1;
            try
            {
                return await RunCoreAsync(users, logger, cancellation).ConfigureAwait(false);
            }
            finally
            {
                Gate.Release();
            }
        }

        private static async Task<int> RunCoreAsync(IUserManager users, ILogger logger, CancellationToken cancellation)
        {
            var snapshot = ProfilesBaseController.ReadConfigSnapshot();
            if (snapshot == null) return 0;

            var given = 0;
            var mains = new Dictionary<Guid, (AudioValues Values, string Name)?>();

            foreach (var (profileId, mainId) in Households(snapshot.Mappings, snapshot.RetiredProfileUserIds))
            {
                if (cancellation.IsCancellationRequested) break;
                try
                {
                    if (!mains.TryGetValue(mainId, out var main))
                    {
                        var mainUser = users.GetUserById(mainId);
                        var mainConfig = mainUser == null ? null : users.GetUserDto(mainUser, string.Empty)?.Configuration;
                        main = mainUser == null || mainConfig == null ? null : (Of(mainConfig), mainUser.Username);
                        mains[mainId] = main;
                    }

                    if (main is not { } mainValues) continue;

                    var profileUser = users.GetUserById(profileId);
                    var profileConfig = profileUser == null ? null : users.GetUserDto(profileUser, string.Empty)?.Configuration;
                    if (profileUser == null || profileConfig == null) continue;

                    var record = Of(snapshot.Mappings.FirstOrDefault(m => m.ProfileUserId == profileId && m.LastGivenAudio != null)?.LastGivenAudio);
                    var (outcome, newRecord) = Decide(mainValues.Values, Of(profileConfig), record);

                    if (outcome == AudioSyncOutcome.Follows)
                    {
                        // Read again just before the write: a profile whose two values
                        // changed since the decision chose them itself just now, and is left alone.
                        // Everything but the two values goes back as this read has it (AS3). The
                        // window left is between this read and Jellyfin's save.
                        var fresh = users.GetUserDto(profileUser, string.Empty)?.Configuration;
                        if (fresh == null || !Same(Of(fresh), Of(profileConfig)))
                        {
                            logger.LogInformation(
                                "Homestead: profile {Profile}'s audio settings changed during the sync; left as they are.", profileId);
                            continue;
                        }

                        fresh.PlayDefaultAudioTrack = mainValues.Values.PlayDefaultAudioTrack;
                        fresh.AudioLanguagePreference = mainValues.Values.AudioLanguagePreference;
                        await users.UpdateConfigurationAsync(profileId, fresh).ConfigureAwait(false);

                        // Its record at once, before anything else can fail: a run cut
                        // short never leaves a profile written without its record.
                        SaveRecord(profileId, newRecord);
                        record = newRecord;
                        given++;
                        logger.LogInformation(
                            "Homestead: profile {Profile} was given its main account {Main}'s audio settings.", profileId, mainId);
                        logger.LogDebug(
                            "Homestead: profile {ProfileName} follows {MainName}'s audio settings.", profileUser.Username, mainValues.Name);
                    }

                    // In step, set back to match: the record moves to the main account's values, saved
                    // for this profile now.
                    if (!SameRecord(record, newRecord)) SaveRecord(profileId, newRecord);
                }
                catch (Exception ex)
                {
                    logger.LogWarning("Homestead: couldn't sync profile {Profile}'s audio settings ({Error}).", profileId, ex.GetType().FullName);
                }
            }

            if (given > 0) logger.LogInformation("Homestead: {Count} profile(s) now follow their main account's audio settings.", given);
            return given;
        }

        /// <summary>
        /// The record on the profile's live rows, inside the lock: an administrator's save may have
        /// replaced the configuration object since the snapshot.
        /// </summary>
        private static void SaveRecord(Guid profileId, AudioValues? value)
        {
            lock (ProfilesBaseController.ConfigLock)
            {
                var live = Plugin.Instance?.Configuration?.Mappings;
                if (live == null) return;
                foreach (var row in live.Where(m => m != null && m.ProfileUserId == profileId))
                {
                    row.LastGivenAudio = value is AudioValues v ? ToRecord(v) : null;
                }

                Plugin.Instance?.SaveConfiguration();
            }
        }

        private static bool SameRecord(AudioValues? a, AudioValues? b)
            => a is AudioValues x ? b is AudioValues y && x.PlayDefaultAudioTrack == y.PlayDefaultAudioTrack
                && string.Equals(x.AudioLanguagePreference, y.AudioLanguagePreference, StringComparison.Ordinal)
                : b == null;
    }
}
