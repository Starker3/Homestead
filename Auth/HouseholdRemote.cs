using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Jellyfin.Plugin.Homestead.Configuration;
using Jellyfin.Plugin.Homestead.Controllers;
using Jellyfin.Plugin.Homestead.Models;
using MediaBrowser.Model.Session;

namespace Jellyfin.Plugin.Homestead.Auth
{
    /// <summary>
    /// The household remote's rules, as pure functions so
    /// <c>tests/cs/householdremote</c> drives them directly and <c>HouseholdRemoteController</c>
    /// can't disagree with them.
    /// <para>
    /// Owner decision C2 (20 Nov): a phone controls its household's TVs through Homestead, not
    /// through Jellyfin's "Allow remote control of other users", which reaches every user's
    /// devices on the server. Only a household's main account may: that is the main-account rule (only the
    /// main account acts on the household), and a profile that could list a sibling's TVs would
    /// see titles above its own age limit in "what's playing".
    /// </para>
    /// </summary>
    internal static class HouseholdRemote
    {
        /// <summary>Twelve hours: the iPhone app's own bound (<c>CompanionTargets.activeWithinSeconds</c>).</summary>
        internal const int DefaultActiveWithinSeconds = 43200;
        internal const int MinActiveWithinSeconds = 60;
        internal const int MaxActiveWithinSeconds = 43200;
        internal const int MaxItemIds = 50;
        internal const int MaxMediaSourceIdLength = 64;
        internal const int MaxStreamIndex = 9999;

        /// <summary><see cref="ProfilesBaseController.RefusalHeader"/> value: the TV's profile can't see an item in the Play.</summary>
        internal const string ProfileLimitsCode = "profile-limits";

        internal const string MainOnlyMessage = "Only the household's main account can control the household's TVs.";
        internal const string NoSuchTvMessage = "That TV isn't available.";
        internal const string ProfileLimitsMessage = "The TV's profile can't play that.";

        internal static readonly PlayCommand[] RelayedPlayCommands =
        {
            PlayCommand.PlayNow, PlayCommand.PlayNext, PlayCommand.PlayLast, PlayCommand.PlayShuffle,
        };

        /// <summary>
        /// Tracks, volume and (1.0.4, ruling SW13) quality. No menu navigation (decision C1), no
        /// messages or typing on someone else's TV, and no <c>DisplayContent</c> ("Show on TV" was
        /// dropped, owner 21 Nov: opening a page leaves the TV's player).
        /// </summary>
        internal static readonly GeneralCommandType[] RelayedGeneralCommands =
        {
            GeneralCommandType.SetAudioStreamIndex,
            GeneralCommandType.SetSubtitleStreamIndex,
            GeneralCommandType.SetVolume,
            GeneralCommandType.Mute,
            GeneralCommandType.Unmute,
            GeneralCommandType.SetMaxStreamingBitrate,
        };

        /// <summary>The lowest <c>SetMaxStreamingBitrate</c> relayed, in bits a second; the highest is <see cref="int.MaxValue"/> (both TV apps read it as an int).</summary>
        internal const int MinBitrate = 1;

        internal sealed record PlayCheck(string? Error, Guid[] ItemIds, PlayCommand Command);

        internal sealed record PlaystateCheck(string? Error, PlaystateCommand Command, long? SeekPositionTicks);

        internal sealed record GeneralCheck(string? Error, GeneralCommandType Name, Dictionary<string, string> Arguments);

        /// <summary>
        /// The accounts whose TVs <paramref name="callerId"/> may control: itself and its own
        /// profiles. Null when it may control none through Homestead: no caller, a sub-profile
        /// (<see cref="ProfilesBaseController.IsSubProfileCaller"/>, decided over all its rows), or
        /// a retired account.
        /// <para>
        /// A profile is in the household only when every one of its rows names the caller: a
        /// profile two main accounts claim (a corrupt or hand-edited configuration) belongs to
        /// neither. Retired profiles are left out. Worked out on every request from the
        /// configuration as it is, so a profile moved, deleted or retired drops out at once.
        /// </para>
        /// <para>
        /// A profile with its own PIN is left out too: in 1.0.2 its main
        /// account had to type that PIN to open it, so the remote must not show what it plays or
        /// control its TVs without one. A PIN on any of its rows is enough. The caller's own PIN
        /// is irrelevant: the caller's own TVs are always its own. Re-read on every request like
        /// the rest, so a PIN set or cleared takes effect on the next one.
        /// </para>
        /// </summary>
        internal static HashSet<Guid>? Members(IEnumerable<ProfileMapping>? mappings, IEnumerable<Guid>? retired, Guid callerId)
        {
            if (callerId == Guid.Empty) return null;

            var rows = (mappings ?? Enumerable.Empty<ProfileMapping>()).Where(m => m != null).ToList();
            var retiredIds = new HashSet<Guid>(retired ?? Enumerable.Empty<Guid>());
            if (retiredIds.Contains(callerId)) return null;
            if (ProfilesBaseController.IsSubProfileCaller(rows, callerId)) return null;

            var members = new HashSet<Guid> { callerId };
            foreach (var profile in rows.Where(m => ProfilesBaseController.IsProfileRow(m)).GroupBy(m => m.ProfileUserId))
            {
                var mains = profile.Select(m => m.MasterUserId).Distinct().ToList();
                if (profile.Key != Guid.Empty && mains.Count == 1 && mains[0] == callerId && !retiredIds.Contains(profile.Key)
                    && !profile.Any(m => HasOwnPin(m)))
                {
                    members.Add(profile.Key);
                }
            }

            return members;
        }

        /// <summary>
        /// The profile has a PIN of its own. A cleared PIN is stored as <c>""</c> (the profile
        /// forms' "remove PIN"), so only a non-empty hash counts, as everywhere else in Homestead.
        /// </summary>
        internal static bool HasOwnPin(ProfileMapping row) => !string.IsNullOrEmpty(row.PinHash);

        /// <summary>
        /// A session the household remote lists and relays to: its primary user is in
        /// <paramref name="members"/> (Jellyfin's "additional users" never count, and a session
        /// with no user, such as a sign-in screen, never does), and it takes remote control, as
        /// Jellyfin's own <c>controllableByUserId</c> filter requires.
        /// </summary>
        internal static bool IsControllable(Guid sessionUserId, bool supportsRemoteControl, ISet<Guid> members)
            => sessionUserId != Guid.Empty && supportsRemoteControl && members.Contains(sessionUserId);

        internal static bool IsRecent(DateTime lastActivityUtc, DateTime nowUtc, int windowSeconds)
            => lastActivityUtc >= nowUtc.AddSeconds(-windowSeconds);

        internal static int ClampWindow(int? requested)
            => requested is int seconds
                ? Math.Clamp(seconds, MinActiveWithinSeconds, MaxActiveWithinSeconds)
                : DefaultActiveWithinSeconds;

        internal static PlayCheck CheckPlay(RemotePlayRequest? request)
        {
            static PlayCheck Fail(string error) => new(error, Array.Empty<Guid>(), PlayCommand.PlayNow);

            if (request == null) return Fail("A Play needs a body.");

            var command = PlayCommand.PlayNow;
            if (request.PlayCommand != null && !TryName(request.PlayCommand, RelayedPlayCommands, out command))
            {
                return Fail("That play command isn't relayed.");
            }

            var raw = request.ItemIds ?? new List<string>();
            if (raw.Count == 0) return Fail("A Play needs at least one item.");
            if (raw.Count > MaxItemIds) return Fail($"A Play can name at most {MaxItemIds} items.");

            var ids = new Guid[raw.Count];
            for (var i = 0; i < raw.Count; i++)
            {
                if (!Guid.TryParse(raw[i], out var id) || id == Guid.Empty) return Fail("That isn't an item id.");
                ids[i] = id;
            }

            if (request.StartPositionTicks is < 0) return Fail("The start can't be before the beginning.");
            if (request.MediaSourceId != null && !IsMediaSourceId(request.MediaSourceId)) return Fail("That isn't a version id.");
            if (request.AudioStreamIndex is < 0 or > MaxStreamIndex) return Fail("That audio track isn't valid.");
            if (request.SubtitleStreamIndex is < -1 or > MaxStreamIndex) return Fail("That subtitle track isn't valid.");
            if (request.StartIndex is int start && (start < 0 || start >= raw.Count)) return Fail("The start index isn't in the list.");

            return new PlayCheck(null, ids, command);
        }

        internal static PlaystateCheck CheckPlaystate(RemotePlaystateRequest? request)
        {
            if (request == null || !TryName(request.Command, Enum.GetValues<PlaystateCommand>(), out var command))
            {
                return new PlaystateCheck("That playback command isn't relayed.", PlaystateCommand.Stop, null);
            }

            if (command != PlaystateCommand.Seek) return new PlaystateCheck(null, command, null);

            if (request.SeekPositionTicks is not long ticks)
            {
                return new PlaystateCheck("A seek needs a position.", command, null);
            }

            if (ticks < 0)
            {
                return new PlaystateCheck("A seek position can't be negative.", command, null);
            }

            return new PlaystateCheck(null, command, ticks);
        }

        internal static GeneralCheck CheckGeneralCommand(RemoteGeneralCommandRequest? request)
        {
            if (request == null || !TryName(request.Name, RelayedGeneralCommands, out var name))
            {
                return new GeneralCheck("That command isn't relayed.", GeneralCommandType.Mute, new Dictionary<string, string>());
            }

            switch (name)
            {
                case GeneralCommandType.SetAudioStreamIndex:
                    return Track(request, name, lowest: 0);
                case GeneralCommandType.SetSubtitleStreamIndex:
                    return Track(request, name, lowest: -1);
                case GeneralCommandType.SetVolume:
                {
                    if (!TryInt(Argument(request, "Volume"), out var level) || level < 0 || level > 100)
                    {
                        return new GeneralCheck("A volume is 0 to 100.", name, new Dictionary<string, string>());
                    }

                    return new GeneralCheck(null, name, new Dictionary<string, string> { ["Volume"] = level.ToString(CultureInfo.InvariantCulture) });
                }

                case GeneralCommandType.SetMaxStreamingBitrate:
                {
                    if (!TryInt(Argument(request, "Bitrate"), out var bitrate) || bitrate < MinBitrate)
                    {
                        return new GeneralCheck("A quality is a whole number of bits a second, above 0.", name, new Dictionary<string, string>());
                    }

                    return new GeneralCheck(null, name, new Dictionary<string, string> { ["Bitrate"] = bitrate.ToString(CultureInfo.InvariantCulture) });
                }

                default:
                    return new GeneralCheck(null, name, new Dictionary<string, string>());
            }
        }

        /// <summary>Jellyfin's media source ids are GUIDs in "N" format: 32 hex digits, nothing else.</summary>
        private static bool IsMediaSourceId(string value)
        {
            if (value.Length != MaxMediaSourceIdLength / 2) return false;

            foreach (var c in value)
            {
                if (!Uri.IsHexDigit(c)) return false;
            }

            return true;
        }

        private static GeneralCheck Track(RemoteGeneralCommandRequest request, GeneralCommandType name, int lowest)
        {
            if (!TryInt(Argument(request, "Index"), out var index) || index < lowest || index > MaxStreamIndex)
            {
                return new GeneralCheck("That track isn't valid.", name, new Dictionary<string, string>());
            }

            return new GeneralCheck(null, name, new Dictionary<string, string> { ["Index"] = index.ToString(CultureInfo.InvariantCulture) });
        }

        private static string? Argument(RemoteGeneralCommandRequest request, string key)
        {
            if (request.Arguments == null) return null;

            foreach (var pair in request.Arguments)
            {
                if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase)) return pair.Value;
            }

            return null;
        }

        private static bool TryInt(string? value, out int result)
            => int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out result);

        /// <summary>
        /// Matches an enum value by its name only, ignoring case. Never by number:
        /// <c>Enum.TryParse</c> would take "1" as <c>PlayNext</c>, and any number as some value.
        /// </summary>
        private static bool TryName<T>(string? value, IEnumerable<T> allowed, out T result)
            where T : struct, Enum
        {
            var wanted = value?.Trim();
            foreach (var candidate in allowed)
            {
                if (string.Equals(candidate.ToString(), wanted, StringComparison.OrdinalIgnoreCase))
                {
                    result = candidate;
                    return true;
                }
            }

            result = default;
            return false;
        }
    }
}
