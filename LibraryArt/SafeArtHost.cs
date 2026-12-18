using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Homestead.Controllers;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Homestead.LibraryArt
{
    /// <summary>
    /// the one safe-artwork service for the server (a DI singleton), built from
    /// Jellyfin's library, accounts and image processor, keeping its files in Homestead's data
    /// folder. <see cref="Enabled"/> is set by the start-up check: only then do answers carry
    /// <c>hs-</c> tags (an <c>hs-</c> tag with nothing to answer it would get Jellyfin's real
    /// picture, cached for a year).
    /// </summary>
    public sealed class SafeArtHost : ISafeArtSource
    {
        internal const string BackgroundResource = "Jellyfin.Plugin.Homestead.LibraryArt.text-tile-background.png";

        private readonly ILibraryManager _library;
        private readonly IUserManager _users;
        private readonly IImageProcessor _images;
        private readonly ILogger<SafeArtHost> _logger;
        private readonly object ServiceLock = new();
        private SafeArtService? _service;
        private JellyfinSafeArtLibrary? _jellyfin;

        public SafeArtHost(ILibraryManager library, IUserManager users, IImageProcessor images, ILogger<SafeArtHost> logger)
        {
            _library = library;
            _users = users;
            _images = images;
            _logger = logger;
        }

        /// <summary>Set at start-up when Jellyfin's image routes are where this release expects them.</summary>
        internal static bool Enabled { get; set; }

        /// <summary>Why it is off, for the log and the settings page; null when on.</summary>
        internal static string? DisabledReason { get; set; } = "not checked yet";

        internal ILibraryManager LibraryManager => _library;

        internal SafeArtService Service
        {
            get
            {
                lock (ServiceLock)
                {
                    if (_service != null) return _service;
                    var folder = Path.Combine(Plugin.Instance?.AppPaths.DataPath ?? Path.GetTempPath(), "plugins", "Homestead");
                    var store = new SafeArtStore(folder);
                    var background = Path.Combine(store.Root, "text-tile-background.png");
                    WriteBackground(background);
                    _jellyfin = new JellyfinSafeArtLibrary(_library, _users, _logger);
                    _service = new SafeArtService(store, _jellyfin, new JellyfinCollageMaker(_images), background, NeverUse, _logger);
                    return _service;
                }
            }
        }

        bool ISafeArtSource.Enabled => Enabled;

        /// <summary>The account's level, or null (no limits beyond libraries).</summary>
        internal ArtLevel? LevelFor(User user)
        {
            _ = Service;
            return _jellyfin!.LevelOf(user);
        }

        string? ISafeArtSource.LevelOf(User user) => SafeArtLevels.KeyOf(user);

        ArtLibrary? ISafeArtSource.Library(Guid itemId)
        {
            if (_library.GetItemById(itemId) is not MediaBrowser.Controller.Entities.CollectionFolder folder) return null;
            return new ArtLibrary { Id = folder.Id, Name = folder.Name ?? string.Empty, CollectionType = folder.CollectionType?.ToString() };
        }

        SafeArtEntry? ISafeArtSource.ForLevel(ArtLibrary library, string level)
        {
            var known = Service.LevelByKey(level);
            if (known == null)
            {
                // A level no enabled account has (just changed): nothing to judge titles with yet.
                return Service.EnsureText(library);
            }

            return Service.Current(library, known);
        }

        SafeArtEntry? ISafeArtSource.ByHash(string hash) => Service.Store.FindByHash(hash);

        SafeArtEntry? ISafeArtSource.Text(ArtLibrary library) => Service.EnsureText(library);

        string ISafeArtSource.FileOf(SafeArtEntry entry) => Service.Store.FileOf(entry);

        bool ISafeArtSource.CanSee(Guid libraryId, User user)
            => _library.GetItemById<MediaBrowser.Controller.Entities.BaseItem>(libraryId, user) != null;

        bool ISafeArtSource.IsJellyfinTag(Guid itemId, MediaBrowser.Model.Entities.ImageType type, int index, string tag)
        {
            if (string.IsNullOrEmpty(tag)) return false;
            var item = _library.GetItemById(itemId);
            var image = item?.GetImageInfo(type, index);
            if (item == null || image == null) return false;
            return string.Equals(_images.GetImageCacheTag(item, image), tag, StringComparison.OrdinalIgnoreCase);
        }

        private static ISet<Guid> NeverUse()
        {
            lock (ProfilesBaseController.ConfigLock)
            {
                return new HashSet<Guid>(Plugin.Instance?.Configuration?.SafeLibraryArtSkippedTitles ?? new List<Guid>());
            }
        }

        private void WriteBackground(string path)
        {
            try
            {
                if (File.Exists(path)) return;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using var resource = typeof(SafeArtHost).Assembly.GetManifestResourceStream(BackgroundResource);
                if (resource == null) return;
                using var file = File.Create(path);
                resource.CopyTo(file);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Homestead: couldn't write the text tile's background; restricted library tiles stay blank.");
            }
        }
    }
}
