using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Homestead.LibraryArt
{
    /// <summary>A library, as safe artwork needs it.</summary>
    internal sealed class ArtLibrary
    {
        public Guid Id { get; init; }

        public string Name { get; init; } = string.Empty;

        /// <summary>Jellyfin's collection type (movies, tvshows, music…), lower case; null for mixed.</summary>
        public string? CollectionType { get; init; }
    }

    /// <summary>A level in use: its key, its age limit, and one account at it.</summary>
    internal sealed class ArtLevel
    {
        public string Key { get; init; } = string.Empty;

        public int? MaxScore { get; init; }

        /// <summary>Any account at this level: Jellyfin's <c>IsParentalAllowed</c> is asked about it.</summary>
        public Guid Representative { get; init; }
    }

    /// <summary>A candidate title and the local file its picture would be drawn from.</summary>
    internal sealed class ArtCandidate
    {
        public TitleFacts Facts { get; init; } = new TitleFacts();

        public string? PicturePath { get; init; }
    }

    /// <summary>What safe artwork reads from Jellyfin's library (a fake in tests).</summary>
    internal interface ISafeArtLibrary
    {
        IReadOnlyList<ArtLibrary> Libraries();

        /// <summary>The levels of the enabled accounts that have one.</summary>
        IReadOnlyList<ArtLevel> Levels();

        /// <summary>Up to <paramref name="limit"/> titles of the library in random order, judged for the level.</summary>
        IReadOnlyList<ArtCandidate> Candidates(ArtLibrary library, ArtLevel level, ISet<Guid> neverUse, int limit);

        /// <summary>Whether a picture's source title still qualifies for the level (re-rated, retagged or gone).</summary>
        bool StillQualifies(Guid titleId, ArtLevel level, ISet<Guid> neverUse);
    }

    /// <summary>Jellyfin's collage maker (a fake in tests).</summary>
    internal interface ICollageMaker
    {
        bool Supported { get; }

        /// <summary>Draws the first decodable input at 960×540, darkened, with <paramref name="name"/> on it.</summary>
        void Make(IReadOnlyList<string> inputs, string outputPath, string name);
    }

    /// <summary>
    /// makes and keeps each library's picture for each level. A level's picture is
    /// made from one title it may open (see <see cref="SafeArtRules"/>); with none, it is the
    /// library's text tile. Pictures are remade when missing, older than 7 days, or when their
    /// source title no longer qualifies (owner).
    /// </summary>
    internal sealed class SafeArtService
    {
        /// <summary>Collection types whose Jellyfin picture isn't made from rated titles (owner, Q-B): always the text tile.</summary>
        internal static readonly IReadOnlySet<string> TextOnlyTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "music", "playlists", "boxsets",
        };

        internal const int CandidateLimit = 60;

        private readonly SafeArtStore _store;
        private readonly ISafeArtLibrary _library;
        private readonly ICollageMaker _maker;
        private readonly string _textBackground;
        private readonly Func<ISet<Guid>> _neverUse;
        private readonly ILogger _logger;
        private readonly ConcurrentDictionary<string, object> _locks = new();
        private readonly ConcurrentDictionary<string, byte> _queued = new();

        internal SafeArtService(SafeArtStore store, ISafeArtLibrary library, ICollageMaker maker, string textBackgroundPath, Func<ISet<Guid>> neverUse, ILogger logger)
        {
            _store = store;
            _library = library;
            _maker = maker;
            _textBackground = textBackgroundPath;
            _neverUse = neverUse;
            _logger = logger;
        }

        internal SafeArtStore Store => _store;

        internal ArtLibrary? LibraryById(Guid id) => _library.Libraries().FirstOrDefault(l => l.Id == id);

        internal ArtLevel? LevelByKey(string key) => _library.Levels().FirstOrDefault(l => l.Key == key);

        /// <summary>
        /// The level's picture for the library: the stored one while it is fresh and its source
        /// still qualifies, otherwise a new one. Null only when not even the text tile can be made.
        /// </summary>
        /// <param name="retryText">A text tile used because nothing qualified is tried again (after a scan).</param>
        internal SafeArtEntry? Ensure(ArtLibrary library, ArtLevel level, bool force = false, bool retryText = false)
        {
            var pictureLock = _locks.GetOrAdd(library.Id.ToString("N") + "/" + level.Key, _ => new object());
            lock (pictureLock)
            {
                var neverUse = _neverUse();
                var existing = _store.Find(library.Id, level.Key);
                if (!force && existing != null && File.Exists(_store.FileOf(existing)) && _store.IsFresh(existing)
                    && (existing.Text
                        ? !(retryText && !TextOnlyTypes.Contains(library.CollectionType ?? string.Empty))
                        : existing.SourceId.HasValue && _library.StillQualifies(existing.SourceId.Value, level, neverUse)))
                {
                    return existing;
                }

                return Make(library, level, neverUse);
            }
        }

        /// <summary>
        /// The picture to use right now without making one: the stored one if its source still
        /// qualifies (stale is fine; a remake is queued), else the text tile, with a remake queued.
        /// </summary>
        internal SafeArtEntry? Current(ArtLibrary library, ArtLevel level)
        {
            var existing = _store.Find(library.Id, level.Key);
            if (existing != null && File.Exists(_store.FileOf(existing)))
            {
                var stillGood = existing.Text || (existing.SourceId.HasValue && _library.StillQualifies(existing.SourceId.Value, level, _neverUse()));
                if (stillGood)
                {
                    if (!_store.IsFresh(existing)) Queue(library, level);
                    return existing;
                }
            }

            Queue(library, level);
            return EnsureText(library);
        }

        /// <summary>The library's name on a dark background.</summary>
        internal SafeArtEntry? EnsureText(ArtLibrary library)
        {
            var pictureLock = _locks.GetOrAdd(library.Id.ToString("N") + "/" + SafeArtStore.TextLevel, _ => new object());
            lock (pictureLock)
            {
                var existing = _store.Find(library.Id, SafeArtStore.TextLevel);
                if (existing != null && File.Exists(_store.FileOf(existing))) return existing;
                if (!_maker.Supported || !File.Exists(_textBackground)) return null;
                try
                {
                    var path = _store.TextPathFor(library.Id);
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    _maker.Make(new[] { _textBackground }, path, library.Name);
                    return File.Exists(path) ? _store.Record(library.Id, SafeArtStore.TextLevel, null, true) : null;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Homestead: couldn't make the text tile for library {Library}.", library.Name);
                    return null;
                }
            }
        }

        /// <summary>
        /// After a scan, weekly, or from the settings page: every library's picture for every
        /// level in use, remade where missing, older than 7 days or no longer qualifying
        /// (<paramref name="force"/>: all of them). Returns how many were made.
        /// </summary>
        /// <param name="afterScan">A text tile used because nothing qualified is tried again: the scan may have added titles.</param>
        internal int Refresh(bool force, CancellationToken cancel = default, Guid? onlyLibrary = null, bool afterScan = false)
        {
            var made = 0;
            var levels = _library.Levels();
            var libraries = _library.Libraries();

            // pictures for a library or level no longer in use go.
            if (onlyLibrary == null)
            {
                var libraryIds = new HashSet<Guid>(libraries.Select(l => l.Id));
                var levelKeys = new HashSet<string>(levels.Select(l => l.Key), StringComparer.Ordinal);
                _store.Prune(e => libraryIds.Contains(e.LibraryId) && (e.Level == SafeArtStore.TextLevel || levelKeys.Contains(e.Level)));
            }

            foreach (var library in libraries.Where(l => onlyLibrary == null || l.Id == onlyLibrary))
            {
                if (force)
                {
                    _store.Forget(library.Id);
                }

                foreach (var level in levels)
                {
                    cancel.ThrowIfCancellationRequested();
                    var before = _store.Find(library.Id, level.Key);
                    var after = Ensure(library, level, false, afterScan);
                    if (after != null && (before == null || before.Hash != after.Hash || before.CreatedUtc != after.CreatedUtc)) made++;
                }
            }

            return made;
        }

        /// <summary>
        /// Remakes, now, every picture made from <paramref name="titleId"/> (the administrator
        /// ruled it out). Returns how many were remade.
        /// </summary>
        internal int RemakeFrom(Guid titleId)
        {
            var count = 0;
            var libraries = _library.Libraries();
            var levels = _library.Levels();
            foreach (var entry in _store.All().Where(e => e.SourceId == titleId))
            {
                var library = libraries.FirstOrDefault(l => l.Id == entry.LibraryId);
                var level = levels.FirstOrDefault(l => l.Key == entry.Level);
                if (library == null || level == null) continue;
                if (Ensure(library, level, force: true) != null) count++;
            }

            return count;
        }

        private void Queue(ArtLibrary library, ArtLevel level)
        {
            var key = library.Id.ToString("N") + "/" + level.Key;
            if (!_queued.TryAdd(key, 0)) return;
            Task.Run(() =>
            {
                try
                {
                    Ensure(library, level);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Homestead: couldn't make the safe picture for library {Library}.", library.Name);
                }
                finally
                {
                    _queued.TryRemove(key, out _);
                }
            });
        }

        private SafeArtEntry? Make(ArtLibrary library, ArtLevel level, ISet<Guid> neverUse)
        {
            var path = _store.PathFor(library.Id, level.Key);
            if (!TextOnlyTypes.Contains(library.CollectionType ?? string.Empty) && _maker.Supported)
            {
                try
                {
                    var candidates = _library.Candidates(library, level, neverUse, CandidateLimit);
                    var chosen = SafeArtRules.Choose(candidates.Select(c => c.Facts).ToList(), level.MaxScore);
                    var source = chosen.HasValue ? candidates.First(c => c.Facts.Id == chosen.Value) : null;
                    if (source?.PicturePath != null && File.Exists(source.PicturePath))
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                        _maker.Make(new[] { source.PicturePath }, path, library.Name);
                        if (File.Exists(path)) return _store.Record(library.Id, level.Key, source.Facts.Id, false);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Homestead: couldn't make the safe picture for library {Library}; it shows its name instead.", library.Name);
                }
            }

            // No title qualifies, the library's kind has no rated titles, or drawing failed: the text tile.
            var text = EnsureText(library);
            if (text == null) return null;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.Copy(_store.FileOf(text), path, true);
            return _store.Record(library.Id, level.Key, null, true);
        }
    }
}
