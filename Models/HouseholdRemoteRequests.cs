using System.Collections.Generic;

namespace Jellyfin.Plugin.Homestead.Models
{
    // The household remote's request bodies. Enum values arrive as
    // strings and are matched by name in Auth/HouseholdRemote, so a bad value is a 400 that says
    // what was wrong, not a model-binding failure that names no field (issue #33).

    /// <summary><c>POST /plugins/homestead/remote/sessions/{sessionId}/play</c>.</summary>
    public class RemotePlayRequest
    {
        public List<string>? ItemIds { get; set; }

        /// <summary><c>PlayNow</c> (the default), <c>PlayNext</c>, <c>PlayLast</c> or <c>PlayShuffle</c>.</summary>
        public string? PlayCommand { get; set; }

        public long? StartPositionTicks { get; set; }

        public string? MediaSourceId { get; set; }

        public int? AudioStreamIndex { get; set; }

        /// <summary>-1 turns subtitles off.</summary>
        public int? SubtitleStreamIndex { get; set; }

        public int? StartIndex { get; set; }
    }

    /// <summary><c>POST /plugins/homestead/remote/sessions/{sessionId}/playstate</c>.</summary>
    public class RemotePlaystateRequest
    {
        /// <summary>A Jellyfin playstate command by name: <c>PlayPause</c>, <c>Seek</c>, <c>Stop</c>…</summary>
        public string? Command { get; set; }

        /// <summary>Required for <c>Seek</c>; ignored otherwise.</summary>
        public long? SeekPositionTicks { get; set; }
    }

    /// <summary><c>POST /plugins/homestead/remote/sessions/{sessionId}/command</c>.</summary>
    public class RemoteGeneralCommandRequest
    {
        /// <summary><c>SetAudioStreamIndex</c>, <c>SetSubtitleStreamIndex</c>, <c>SetVolume</c>, <c>Mute</c> or <c>Unmute</c>.</summary>
        public string? Name { get; set; }

        /// <summary><c>Index</c> for the track commands, <c>Volume</c> for <c>SetVolume</c>.</summary>
        public Dictionary<string, string>? Arguments { get; set; }
    }
}
