using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Homestead.LibraryArt
{
    /// <summary>One stored picture: a library's picture for a level, or its text tile.</summary>
    internal sealed class SafeArtEntry
    {
        public Guid LibraryId { get; set; }

        /// <summary>The level key, or <see cref="SafeArtStore.TextLevel"/> for the text tile.</summary>
        public string Level { get; set; } = string.Empty;

        /// <summary>16 hex characters of the file's SHA-256: the <c>hs-</c> tag.</summary>
        public string Hash { get; set; } = string.Empty;

        /// <summary>The title it was made from; null for the text tile.</summary>
        public Guid? SourceId { get; set; }

        public DateTime CreatedUtc { get; set; }

        /// <summary>It is the library's name on a dark background, with no title's picture.</summary>
        public bool Text { get; set; }
    }

    /// <summary>
    /// where safe library pictures live, and what each one is.
    /// <c>&lt;data&gt;/plugins/Homestead/library-art-safe/&lt;library&gt;/&lt;level&gt;.png</c>, plus
    /// <c>text.png</c> per library, and <c>index.json</c> describing them. Kept 7 days, like
    /// Jellyfin's own library pictures (owner).
    /// </summary>
    internal sealed class SafeArtStore
    {
        internal const string FolderName = "library-art-safe";
        internal const string TextLevel = "text";
        internal static readonly TimeSpan KeepFor = TimeSpan.FromDays(7);

        private static readonly Regex LevelShape = new("^([0-9a-f]{16}|text)$", RegexOptions.CultureInvariant);
        private static readonly Regex HashShape = new("^[0-9a-f]{16}$", RegexOptions.CultureInvariant);

        private readonly string _root;
        private readonly Func<DateTime> _now;
        private readonly object IndexLock = new();
        private List<SafeArtEntry> _entries;

        internal SafeArtStore(string dataFolder, Func<DateTime>? now = null)
        {
            _root = Path.Combine(dataFolder, FolderName);
            _now = now ?? (() => DateTime.UtcNow);
            _entries = Load();
        }

        internal string Root => _root;

        private string IndexPath => Path.Combine(_root, "index.json");

        /// <summary>
        /// Where a level's picture of a library is drawn. <see cref="Record"/> then keeps it as
        /// <see cref="FileOf"/>: named by its hash, so an <c>hs-</c> address always gets the bytes
        /// it names, even while the level's next picture is being drawn.
        /// </summary>
        internal string PathFor(Guid libraryId, string level)
        {
            if (!LevelShape.IsMatch(level ?? string.Empty)) throw new ArgumentException("Not a level key.", nameof(level));
            return Path.Combine(_root, libraryId.ToString("N"), level + ".png");
        }

        /// <summary>Where a library's text tile is drawn.</summary>
        internal string TextPathFor(Guid libraryId) => PathFor(libraryId, TextLevel);

        /// <summary>The file a recorded picture is served from: <c>&lt;library&gt;/&lt;hash&gt;.png</c>.</summary>
        internal string FileOf(SafeArtEntry entry)
        {
            if (!HashShape.IsMatch(entry?.Hash ?? string.Empty)) throw new ArgumentException("Not a picture hash.", nameof(entry));
            return Path.Combine(_root, entry!.LibraryId.ToString("N"), entry.Hash + ".png");
        }

        /// <summary>
        /// Records the picture just drawn at <see cref="PathFor"/>: hashes it, keeps it as
        /// <see cref="FileOf"/> (moving it; the drawing file is gone after), and removes the
        /// level's previous file when no other entry uses it.
        /// </summary>
        internal SafeArtEntry Record(Guid libraryId, string level, Guid? sourceId, bool text)
        {
            var path = PathFor(libraryId, level);
            string hash;
            using (var stream = File.OpenRead(path))
            {
                hash = Convert.ToHexString(SHA256.HashData(stream), 0, 8).ToLowerInvariant();
            }

            var entry = new SafeArtEntry
            {
                LibraryId = libraryId,
                Level = level,
                Hash = hash,
                SourceId = text ? null : sourceId,
                CreatedUtc = _now(),
                Text = text,
            };

            lock (IndexLock)
            {
                var kept = FileOf(entry);
                if (File.Exists(kept)) File.Delete(path);
                else File.Move(path, kept);
                var previous = _entries.FirstOrDefault(e => e.LibraryId == libraryId && e.Level == level);
                _entries = _entries.Where(e => !(e.LibraryId == libraryId && e.Level == level)).Append(entry).ToList();
                Save();
                if (previous != null) RemoveIfUnused(previous);
            }

            return entry;
        }

        internal SafeArtEntry? Find(Guid libraryId, string level)
        {
            lock (IndexLock)
            {
                return _entries.FirstOrDefault(e => e.LibraryId == libraryId && e.Level == level);
            }
        }

        /// <summary>The picture with this hash, or null. Never a path built from the hash.</summary>
        internal SafeArtEntry? FindByHash(string? hash)
        {
            if (hash == null || !HashShape.IsMatch(hash)) return null;
            lock (IndexLock)
            {
                return _entries.FirstOrDefault(e => e.Hash == hash);
            }
        }

        internal IReadOnlyList<SafeArtEntry> All()
        {
            lock (IndexLock)
            {
                return _entries.ToList();
            }
        }

        /// <summary>Drops the entries <paramref name="keep"/> says no to (a library or level no longer in use), and their files.</summary>
        internal int Prune(Func<SafeArtEntry, bool> keep)
        {
            lock (IndexLock)
            {
                var drop = _entries.Where(e => !keep(e)).ToList();
                if (drop.Count == 0) return 0;
                _entries = _entries.Except(drop).ToList();
                Save();
                foreach (var e in drop) RemoveIfUnused(e);
                return drop.Count;
            }
        }

        /// <summary>Younger than 7 days.</summary>
        internal bool IsFresh(SafeArtEntry entry) => entry != null && _now() - entry.CreatedUtc < KeepFor;

        /// <summary>Drops a library's entries (its files go too).</summary>
        internal void Forget(Guid libraryId)
        {
            lock (IndexLock)
            {
                _entries = _entries.Where(e => e.LibraryId != libraryId).ToList();
                Save();
            }

            try
            {
                var folder = Path.Combine(_root, libraryId.ToString("N"));
                if (Directory.Exists(folder)) Directory.Delete(folder, true);
            }
            catch (IOException)
            {
                // A file in use stays; its entry is gone, so it is never served.
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        /// <summary>Removes an old entry's file unless another entry (same library, same bytes) still uses it. Under <see cref="IndexLock"/>.</summary>
        private void RemoveIfUnused(SafeArtEntry old)
        {
            if (_entries.Any(e => e.LibraryId == old.LibraryId && e.Hash == old.Hash)) return;
            try
            {
                var file = FileOf(old);
                if (File.Exists(file)) File.Delete(file);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException)
            {
                // Left behind; never served, as no entry names it.
            }
        }

        private List<SafeArtEntry> Load()
        {
            try
            {
                if (!File.Exists(IndexPath)) return new List<SafeArtEntry>();
                var list = JsonSerializer.Deserialize<List<SafeArtEntry>>(File.ReadAllText(IndexPath));
                return (list ?? new List<SafeArtEntry>())
                    .Where(e => e != null && LevelShape.IsMatch(e.Level ?? string.Empty) && HashShape.IsMatch(e.Hash ?? string.Empty))
                    .ToList();
            }
            catch (Exception ex) when (ex is JsonException || ex is IOException || ex is UnauthorizedAccessException || ex is NotSupportedException)
            {
                // Pictures are remade from the library; an unreadable index only costs that.
                return new List<SafeArtEntry>();
            }
        }

        private void Save()
        {
            Directory.CreateDirectory(_root);
            var temp = IndexPath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(_entries));
            File.Move(temp, IndexPath, true);
        }
    }
}
