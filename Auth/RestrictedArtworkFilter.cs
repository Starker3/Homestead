using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Homestead.LibraryArt;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.Search;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Homestead.Auth
{
    /// <summary>
    /// A folder's picture (a library's collage, a genre's, a
    /// collection's, a playlist's) is made from what is inside it, for every account alike, so
    /// it can show titles an account with content restrictions can't open. For such an account
    /// this result filter takes the picture tags off folder-type items in every answer that
    /// carries Jellyfin's item DTOs, so apps draw the folder's icon and name instead.
    /// <para>
    /// Who: any caller whose account <c>HasContentRestrictions()</c> (a rating limit, tags,
    /// unrated blocks, limited or blocked libraries), not only Restricted profiles. An account
    /// that can't be resolved is treated as restricted (fails closed). Adults are untouched.
    /// </para>
    /// <para>
    /// What: <see cref="BaseItemDto"/>, <see cref="QueryResult{T}"/> of it, any sequence of it,
    /// and <see cref="SearchHintResult"/>, from any controller (plugins' included). On a
    /// folder-type item: <c>ImageTags</c>, <c>BackdropImageTags</c>, <c>ImageBlurHashes</c> and
    /// <c>PrimaryImageAspectRatio</c>. On any item: the <c>Parent…ImageTag(s)</c> that point at
    /// a folder-type item (and their blurhashes). In search hints: a folder-type hint's
    /// pictures, and a thumb or backdrop that points at a folder. The DTOs are built per
    /// request (DtoService), so editing them in place touches nothing stored. Per request, so
    /// a library scan or refresh can't bring a picture back.
    /// </para>
    /// <para>
    /// A library (<c>CollectionFolder</c>) shown to an account with a level
    /// gets its level's safe picture instead: <c>ImageTags.Primary</c> is <c>hs-&lt;hash&gt;</c>,
    /// which <see cref="SafeArtImageFilter"/> answers. An account limited only by which
    /// libraries it sees gets Jellyfin's library pictures (owner); its other folders are
    /// still stripped.
    /// </para>
    /// </summary>
    public class RestrictedArtworkFilter : IAsyncResultFilter
    {
        /// <summary>Folder-type items, by Jellyfin 12.4's <see cref="BaseItemKind"/> names (checked at start-up).</summary>
        internal static readonly IReadOnlyCollection<string> FolderKindNames = new[]
        {
            "CollectionFolder", "UserView", "Folder", "AggregateFolder", "UserRootFolder",
            "Genre", "MusicGenre", "BoxSet", "Playlist", "PlaylistsFolder", "ManualPlaylistsFolder",
            "PhotoAlbum", "Year",
        };

        internal static readonly HashSet<BaseItemKind> FolderKinds = new(
            FolderKindNames.Select(n => Enum.TryParse<BaseItemKind>(n, out var k) ? (BaseItemKind?)k : null)
                .Where(k => k.HasValue).Select(k => k!.Value));

        /// <summary>The names in <see cref="FolderKindNames"/> this Jellyfin doesn't have (start-up check).</summary>
        internal static IReadOnlyList<string> MissingKinds()
            => FolderKindNames.Where(n => !Enum.TryParse<BaseItemKind>(n, out _)).ToList();

        private readonly IUserManager _users;
        private readonly ILibraryManager? _library;
        private readonly ILogger<RestrictedArtworkFilter> _logger;
        private readonly ISafeArtSource? _art;

        public RestrictedArtworkFilter(IUserManager users, ILogger<RestrictedArtworkFilter> logger, ILibraryManager? library = null, SafeArtHost? safeArt = null)
            : this(users, logger, library, (ISafeArtSource?)safeArt)
        {
        }

        internal RestrictedArtworkFilter(IUserManager users, ILogger<RestrictedArtworkFilter> logger, ILibraryManager? library, ISafeArtSource? art)
        {
            _users = users;
            _logger = logger;
            _library = library;
            _art = art;
        }

        /// <summary>Who this request's answers are edited for (see <see cref="SafeArtCallers.Classify"/>).</summary>
        private sealed class Viewer
        {
            public ArtCaller Caller { get; init; }

            public string? Level { get; init; }

            /// <summary>Libraries keep Jellyfin's pictures (only library limits).</summary>
            public bool LibrariesAsIs => Caller == ArtCaller.LibraryOnly;
        }

        private Viewer ViewerOf(ResultExecutingContext context)
        {
            var (caller, _, level) = SafeArtCallers.Classify(context.HttpContext.User, _users, u => _art != null ? _art.LevelOf(u) : SafeArtLevels.KeyOf(u));
            return new Viewer { Caller = caller, Level = level };
        }

        /// <summary>
        /// Whether the caller's answers are edited: true for an account with content
        /// restrictions, and for a caller whose account can't be found.
        /// </summary>
        internal bool ShouldStrip(ResultExecutingContext context)
        {
            // An API key is an administrator in Jellyfin (CustomAuthenticationHandler gives it the
            // Administrator role) and belongs to no account: an integration (Home Assistant,
            // Seerr's library sync), not a child's app. Its answers are left alone (1.1.2).
            if (string.Equals(context.HttpContext.User?.FindFirst("Jellyfin-IsApiKey")?.Value, "true", StringComparison.OrdinalIgnoreCase)) return false;
            var value = context.HttpContext.User?.FindFirst("Jellyfin-UserId")?.Value;
            if (!Guid.TryParse(value, out var id) || id == Guid.Empty) return true;
            try
            {
                var user = _users.GetUserById(id);
                return user == null || user.HasContentRestrictions();
            }
            catch (Exception)
            {
                return true;
            }
        }

        /// <inheritdoc />
        public async Task OnResultExecutionAsync(ResultExecutingContext context, ResultExecutionDelegate next)
        {
            if (context.Result is ObjectResult info && info.Value is List<MediaBrowser.Model.Dto.ImageInfo> images && images.Count > 0
                && context.RouteData.Values.TryGetValue("itemId", out var rawId) && Guid.TryParse(rawId?.ToString(), out var itemId)
                && ShouldStrip(context) && IsFolderItem(itemId, new Dictionary<Guid, bool>(), ViewerOf(context)))
            {
                // /Items/{id}/Images: a folder's picture list, which names the tags too.
                images.Clear();
            }
            else if (context.Result is ObjectResult o && o.Value != null && Carries(o.Value) && ShouldStrip(context))
            {
                try
                {
                    var stripped = Strip(o.Value, new Dictionary<Guid, bool>(), ViewerOf(context));
                    if (stripped > 0)
                    {
                        _logger.LogDebug("Homestead: took the pictures off {Count} folder item(s) for an account with content restrictions.", stripped);
                    }
                }
                catch (Exception ex)
                {
                    // Never a broken answer: but a picture that may not be shown isn't sent.
                    _logger.LogWarning(ex, "Homestead: folder pictures couldn't be checked; the answer is withheld.");
                    context.Result = new StatusCodeResult(500);
                }
            }

            await next().ConfigureAwait(false);
        }

        /// <summary>True for a value this filter edits.</summary>
        internal static bool Carries(object value)
            => value is BaseItemDto || value is QueryResult<BaseItemDto> || value is SearchHintResult
               || (value is IEnumerable e && value is not string && value.GetType().GetInterfaces()
                   .Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>) && typeof(BaseItemDto).IsAssignableFrom(i.GetGenericArguments()[0])));

        /// <summary>Edits <paramref name="value"/> in place; returns how many folder items lost their pictures.</summary>
        internal int Strip(object value, Dictionary<Guid, bool> folderCache) => Strip(value, folderCache, new Viewer { Caller = ArtCaller.Unknown });

        private int Strip(object value, Dictionary<Guid, bool> folderCache, Viewer viewer)
        {
            switch (value)
            {
                case BaseItemDto dto:
                    return StripItem(dto, folderCache, viewer) ? 1 : 0;
                case QueryResult<BaseItemDto> q:
                    return (q.Items ?? Array.Empty<BaseItemDto>()).Count(d => d != null && StripItem(d, folderCache, viewer));
                case SearchHintResult hints:
                    return (hints.SearchHints ?? Array.Empty<SearchHint>()).Count(h => h != null && StripHint(h, folderCache, viewer));
                case IEnumerable seq:
                    return seq.OfType<BaseItemDto>().Count(d => StripItem(d, folderCache, viewer));
                default:
                    return 0;
            }
        }

        internal static bool IsFolderKind(BaseItemKind kind) => FolderKinds.Contains(kind);

        /// <summary>A folder kind whose pictures this viewer doesn't get (a library is fine for a library-only account).</summary>
        private static bool Hides(BaseItemKind kind, Viewer viewer)
            => IsFolderKind(kind) && !(kind == BaseItemKind.CollectionFolder && viewer.LibrariesAsIs);

        /// <summary>Whether the item with id <paramref name="id"/> is a folder-type item this viewer doesn't get pictures of (unknown ids count: fails closed).</summary>
        private bool IsFolderItem(Guid? id, Dictionary<Guid, bool> cache, Viewer viewer)
        {
            if (id == null || id.Value == Guid.Empty) return false;
            if (cache.TryGetValue(id.Value, out var known)) return known;
            bool folder;
            try
            {
                var item = _library?.GetItemById(id.Value);
                folder = item == null || Hides(item.GetBaseItemKind(), viewer);
            }
            catch (Exception)
            {
                folder = true;
            }

            cache[id.Value] = folder;
            return folder;
        }

        private bool StripItem(BaseItemDto dto, Dictionary<Guid, bool> cache, Viewer viewer)
        {
            var removedTags = new List<string>();
            var folder = Hides(dto.Type, viewer);
            if (folder)
            {
                dto.ImageTags = null;
                dto.BackdropImageTags = null;
                dto.ImageBlurHashes = null;
                dto.PrimaryImageAspectRatio = null;
                SafePicture(dto, viewer);
            }

            // Pictures an item borrows from its parents (DtoService.AddInheritedImages), when
            // the parent is a folder.
            if (dto.ParentLogoImageTag != null && IsFolderItem(dto.ParentLogoItemId, cache, viewer))
            {
                removedTags.Add(dto.ParentLogoImageTag);
                dto.ParentLogoImageTag = null;
                dto.ParentLogoItemId = null;
            }

            if (dto.ParentArtImageTag != null && IsFolderItem(dto.ParentArtItemId, cache, viewer))
            {
                removedTags.Add(dto.ParentArtImageTag);
                dto.ParentArtImageTag = null;
                dto.ParentArtItemId = null;
            }

            if (dto.ParentThumbImageTag != null && IsFolderItem(dto.ParentThumbItemId, cache, viewer))
            {
                removedTags.Add(dto.ParentThumbImageTag);
                dto.ParentThumbImageTag = null;
                dto.ParentThumbItemId = null;
            }

            if (dto.ParentPrimaryImageTag != null && IsFolderItem(dto.ParentPrimaryImageItemId, cache, viewer))
            {
                removedTags.Add(dto.ParentPrimaryImageTag);
                dto.ParentPrimaryImageTag = null;
                dto.ParentPrimaryImageItemId = null;
            }

            if (dto.ParentBackdropImageTags != null && dto.ParentBackdropImageTags.Length > 0 && IsFolderItem(dto.ParentBackdropItemId, cache, viewer))
            {
                removedTags.AddRange(dto.ParentBackdropImageTags);
                dto.ParentBackdropImageTags = null;
                dto.ParentBackdropItemId = null;
            }

            if (removedTags.Count > 0 && dto.ImageBlurHashes != null)
            {
                foreach (var hashes in dto.ImageBlurHashes.Values)
                {
                    foreach (var tag in removedTags) hashes?.Remove(tag);
                }
            }

            return folder || removedTags.Count > 0;
        }

        /// <summary>
        /// a library shown to an account with a level gets its level's safe picture,
        /// the only tag on it. Nothing when safe artwork is off or no picture can be made: the
        /// library stays bare, as before.
        /// </summary>
        private void SafePicture(BaseItemDto dto, Viewer viewer)
        {
            if (dto.Type != BaseItemKind.CollectionFolder || viewer.Caller != ArtCaller.Restricted || viewer.Level == null || _art == null || !_art.Enabled) return;
            try
            {
                var library = _art.Library(dto.Id);
                var entry = library == null ? null : _art.ForLevel(library, viewer.Level);
                if (entry == null) return;
                dto.ImageTags = new Dictionary<MediaBrowser.Model.Entities.ImageType, string> { [MediaBrowser.Model.Entities.ImageType.Primary] = SafeArtServing.TagPrefix + entry.Hash };
                dto.PrimaryImageAspectRatio = 16.0 / 9.0;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Homestead: couldn't find a safe picture for library {Library}; it stays blank.", dto.Name);
                dto.ImageTags = null;
                dto.PrimaryImageAspectRatio = null;
            }
        }

        private bool StripHint(SearchHint hint, Dictionary<Guid, bool> cache, Viewer viewer)
        {
            var changed = false;
            if (Hides(hint.Type, viewer))
            {
                hint.PrimaryImageTag = null;
                hint.ThumbImageTag = null;
                hint.ThumbImageItemId = null;
                hint.BackdropImageTag = null;
                hint.BackdropImageItemId = null;
                hint.PrimaryImageAspectRatio = null;
                return true;
            }

            if (hint.ThumbImageTag != null && Guid.TryParse(hint.ThumbImageItemId, out var thumb) && IsFolderItem(thumb, cache, viewer))
            {
                hint.ThumbImageTag = null;
                hint.ThumbImageItemId = null;
                changed = true;
            }

            if (hint.BackdropImageTag != null && Guid.TryParse(hint.BackdropImageItemId, out var backdrop) && IsFolderItem(backdrop, cache, viewer))
            {
                hint.BackdropImageTag = null;
                hint.BackdropImageItemId = null;
                changed = true;
            }

            return changed;
        }
    }
}
