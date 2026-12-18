using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Homestead.LibraryArt
{
    /// <summary>Jellyfin's libraries, accounts and titles, as <see cref="SafeArtService"/> reads them.</summary>
    internal sealed class JellyfinSafeArtLibrary : ISafeArtLibrary
    {
        private readonly ILibraryManager _library;
        private readonly IUserManager _users;
        private readonly ILogger _logger;

        internal JellyfinSafeArtLibrary(ILibraryManager library, IUserManager users, ILogger logger)
        {
            _library = library;
            _users = users;
            _logger = logger;
        }

        public IReadOnlyList<ArtLibrary> Libraries()
            => _library.GetUserRootFolder().Children.OfType<CollectionFolder>()
                .Select(f => new ArtLibrary { Id = f.Id, Name = f.Name ?? string.Empty, CollectionType = f.CollectionType?.ToString() })
                .ToList();

        public IReadOnlyList<ArtLevel> Levels()
        {
            var levels = new Dictionary<string, ArtLevel>(StringComparer.Ordinal);
            foreach (var user in _users.GetUsers())
            {
                if (user.HasPermission(PermissionKind.IsDisabled)) continue;
                var key = SafeArtLevels.KeyOf(user);
                if (key == null || levels.ContainsKey(key)) continue;
                levels[key] = new ArtLevel { Key = key, MaxScore = user.MaxParentalRatingScore, Representative = user.Id };
            }

            return levels.Values.ToList();
        }

        /// <summary>The level of an account; null when it has none (no content limits beyond libraries).</summary>
        internal ArtLevel? LevelOf(User user)
        {
            var key = SafeArtLevels.KeyOf(user);
            return key == null ? null : new ArtLevel { Key = key, MaxScore = user.MaxParentalRatingScore, Representative = user.Id };
        }

        public IReadOnlyList<ArtCandidate> Candidates(ArtLibrary library, ArtLevel level, ISet<Guid> neverUse, int limit)
        {
            if (_library.GetItemById(library.Id) is not CollectionFolder folder) return Array.Empty<ArtCandidate>();
            var user = _users.GetUserById(level.Representative);
            if (user == null) return Array.Empty<ArtCandidate>();

            // Jellyfin's own query for a library picture (CollectionFolderImageProvider), with no
            // user, so an account's library access doesn't narrow it; every title is then judged
            // for the level (IsParentalAllowed: rating, unrated blocks and tags).
            var items = folder.GetItemList(new InternalItemsQuery
            {
                CollapseBoxSetItems = false,
                Recursive = true,
                DtoOptions = new DtoOptions(false),
                ImageTypes = new[] { ImageType.Primary },
                Limit = limit,
                OrderBy = new[] { (ItemSortBy.Random, SortOrder.Ascending) },
                IncludeItemTypes = KindsFor(folder.CollectionType),
            });

            return items.Select(i => new ArtCandidate { Facts = Judge(i, user, neverUse), PicturePath = PictureOf(i) }).ToList();
        }

        public bool StillQualifies(Guid titleId, ArtLevel level, ISet<Guid> neverUse)
        {
            try
            {
                var item = _library.GetItemById(titleId);
                var user = _users.GetUserById(level.Representative);
                if (item == null || user == null) return false;
                var facts = Judge(item, user, neverUse);
                return SafeArtRules.Choose(new[] { facts }, level.MaxScore) == titleId;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Homestead: couldn't re-check a library picture's source title.");
                return false;
            }
        }

        private static TitleFacts Judge(BaseItem item, User user, ISet<Guid> neverUse)
            => new TitleFacts
            {
                Id = item.Id,
                Rated = item.GetParentalRatingScore() != null,
                Allowed = item.IsParentalAllowed(user, false),
                Collection = item is BoxSet || item.GetBaseItemKind() == BaseItemKind.BoxSet,
                NeverUse = neverUse.Contains(item.Id),
                HasPicture = PictureOf(item) != null,
            };

        /// <summary>As Jellyfin draws a library picture: the backdrop, else the poster, else the thumb; local files only.</summary>
        internal static string? PictureOf(BaseItem item)
        {
            foreach (var type in new[] { ImageType.Backdrop, ImageType.Primary, ImageType.Thumb })
            {
                var image = item.GetImageInfo(type, 0);
                if (image != null && image.IsLocalFile && !string.IsNullOrEmpty(image.Path)) return image.Path;
            }

            return null;
        }

        /// <summary>Jellyfin.Api's DtoExtensions.GetBaseItemKindsForCollectionType (not referenced by plugins).</summary>
        internal static BaseItemKind[] KindsFor(CollectionType? type) => type switch
        {
            CollectionType.movies => new[] { BaseItemKind.Movie },
            CollectionType.tvshows => new[] { BaseItemKind.Series },
            CollectionType.musicvideos => new[] { BaseItemKind.MusicVideo },
            CollectionType.books => new[] { BaseItemKind.Book, BaseItemKind.AudioBook },
            CollectionType.homevideos or CollectionType.photos => new[] { BaseItemKind.Video, BaseItemKind.Photo },
            _ => new[] { BaseItemKind.Video, BaseItemKind.Audio, BaseItemKind.Photo, BaseItemKind.Movie, BaseItemKind.Series },
        };
    }

    /// <summary>Jellyfin's own library-picture drawing (StripCollageBuilder.BuildThumbCollage, through IImageProcessor).</summary>
    internal sealed class JellyfinCollageMaker : ICollageMaker
    {
        internal const int Width = 960;
        internal const int Height = 540;

        private readonly IImageProcessor _images;

        internal JellyfinCollageMaker(IImageProcessor images) => _images = images;

        public bool Supported => _images.SupportsImageCollageCreation;

        public void Make(IReadOnlyList<string> inputs, string outputPath, string name)
            => _images.CreateImageCollage(new ImageCollageOptions { InputPaths = inputs, OutputPath = outputPath, Width = Width, Height = Height }, name);
    }
}
