using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Session;

namespace Jellyfin.Plugin.Homestead.Models
{
    /// <summary>
    /// One TV in <c>GET /plugins/homestead/remote/sessions</c>: the fields of Jellyfin's
    /// <c>SessionInfoDto</c> a remote needs, under the same names, so an app reads the list with
    /// its Jellyfin session type.
    /// <para>
    /// A projection rather than <c>ISessionManager.ToSessionInfoDto</c>, which would also send
    /// the TV's IP address, its device profile, transcoding details and queue, and whatever
    /// Jellyfin adds to the DTO later. Only what is listed here leaves the server.
    /// </para>
    /// <para>
    /// The same goes for <see cref="NowPlayingItem"/>: see <see cref="NowPlaying"/>.
    /// </para>
    /// </summary>
    public class HouseholdRemoteSession
    {
        public string Id { get; set; } = string.Empty;

        public Guid UserId { get; set; }

        public string? DeviceId { get; set; }

        public string? DeviceName { get; set; }

        public string? Client { get; set; }

        public DateTime LastActivityDate { get; set; }

        public DateTime LastPlaybackCheckIn { get; set; }

        public bool SupportsMediaControl { get; set; }

        public bool SupportsRemoteControl { get; set; }

        public IReadOnlyList<MediaType> PlayableMediaTypes { get; set; } = Array.Empty<MediaType>();

        public IReadOnlyList<GeneralCommandType> SupportedCommands { get; set; } = Array.Empty<GeneralCommandType>();

        /// <summary>What the TV is playing, cut down to what a remote shows: <see cref="NowPlaying"/>.</summary>
        public BaseItemDto? NowPlayingItem { get; set; }

        public PlayerStateInfo? PlayState { get; set; }

        /// <summary>The fields above, copied from a live session.</summary>
        public static HouseholdRemoteSession From(SessionInfo session) => new()
        {
            Id = session.Id ?? string.Empty,
            UserId = session.UserId,
            DeviceId = session.DeviceId,
            DeviceName = session.DeviceName,
            Client = session.Client,
            LastActivityDate = session.LastActivityDate,
            LastPlaybackCheckIn = session.LastPlaybackCheckIn,
            SupportsMediaControl = session.SupportsMediaControl,
            SupportsRemoteControl = session.SupportsRemoteControl,
            PlayableMediaTypes = session.PlayableMediaTypes ?? Array.Empty<MediaType>(),
            SupportedCommands = session.SupportedCommands ?? Array.Empty<GeneralCommandType>(),
            NowPlayingItem = NowPlaying(session.NowPlayingItem),
            PlayState = session.PlayState,
        };

        /// <summary>
        /// The now-playing item, as a new object with only the fields a remote shows: the title,
        /// the series and episode, the year, length and rating, the image tags, and the audio and
        /// subtitle tracks (<see cref="Track"/>).
        /// <para>
        /// Jellyfin fills a session's now-playing item with nearly every field
        /// (<c>SessionManager.GetItemInfo</c> drops only a few), including the file's path on the
        /// server, the overview, provider ids, chapters and trickplay details, and every stream of
        /// the playing version with an external subtitle's path and delivery URL. The list is read
        /// about once a second, so the rest would be weight as well as more than a remote needs.
        /// A copy, never the session's own object, which Jellyfin goes on using.
        /// </para>
        /// </summary>
        internal static BaseItemDto? NowPlaying(BaseItemDto? item)
        {
            if (item == null) return null;

            return new BaseItemDto
            {
                Id = item.Id,
                ServerId = item.ServerId,
                Name = item.Name,
                Type = item.Type,
                MediaType = item.MediaType,
                IsFolder = item.IsFolder,
                SeriesId = item.SeriesId,
                SeriesName = item.SeriesName,
                SeasonId = item.SeasonId,
                SeasonName = item.SeasonName,
                ParentIndexNumber = item.ParentIndexNumber,
                IndexNumber = item.IndexNumber,
                IndexNumberEnd = item.IndexNumberEnd,
                ProductionYear = item.ProductionYear,
                RunTimeTicks = item.RunTimeTicks,
                OfficialRating = item.OfficialRating,
                CommunityRating = item.CommunityRating,
                CriticRating = item.CriticRating,
                ImageTags = item.ImageTags == null ? null : new Dictionary<ImageType, string>(item.ImageTags),
                BackdropImageTags = item.BackdropImageTags?.ToArray(),
                ParentBackdropItemId = item.ParentBackdropItemId,
                ParentBackdropImageTags = item.ParentBackdropImageTags?.ToArray(),
                ParentThumbItemId = item.ParentThumbItemId,
                ParentThumbImageTag = item.ParentThumbImageTag,
                ParentPrimaryImageItemId = item.ParentPrimaryImageItemId,
                ParentPrimaryImageTag = item.ParentPrimaryImageTag,
                SeriesPrimaryImageTag = item.SeriesPrimaryImageTag,
                SeriesThumbImageTag = item.SeriesThumbImageTag,
                PrimaryImageAspectRatio = item.PrimaryImageAspectRatio,
                Album = item.Album,
                AlbumId = item.AlbumId,
                AlbumArtist = item.AlbumArtist,
                Artists = item.Artists?.ToArray(),
                ChannelId = item.ChannelId,
                ChannelName = item.ChannelName,
                MediaStreams = item.MediaStreams?
                    .Where(s => s != null && (s.Type == MediaStreamType.Audio || s.Type == MediaStreamType.Subtitle))
                    .Select(Track)
                    .ToArray(),
            };
        }

        /// <summary>
        /// An audio or subtitle track: what the remote's track lists show and what Jellyfin's own
        /// <see cref="MediaStream.DisplayTitle"/> is made from, so it reads the same as on the TV.
        /// Never the stream's path, delivery URL or codec details.
        /// </summary>
        private static MediaStream Track(MediaStream stream) => new()
        {
            Type = stream.Type,
            Index = stream.Index,
            Codec = stream.Codec,
            Profile = stream.Profile,
            Language = stream.Language,
            Title = stream.Title,
            Channels = stream.Channels,
            ChannelLayout = stream.ChannelLayout,
            IsDefault = stream.IsDefault,
            IsForced = stream.IsForced,
            IsHearingImpaired = stream.IsHearingImpaired,
            IsExternal = stream.IsExternal,
            IsOriginal = stream.IsOriginal,
            LocalizedUndefined = stream.LocalizedUndefined,
            LocalizedDefault = stream.LocalizedDefault,
            LocalizedForced = stream.LocalizedForced,
            LocalizedExternal = stream.LocalizedExternal,
            LocalizedHearingImpaired = stream.LocalizedHearingImpaired,
            LocalizedLanguage = stream.LocalizedLanguage,
            LocalizedOriginal = stream.LocalizedOriginal,
        };
    }
}
