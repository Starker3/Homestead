using System;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Homestead.LibraryArt
{
    /// <summary>Who is asking for a library's picture.</summary>
    internal enum ArtCaller
    {
        /// <summary>No token: a browser's &lt;img&gt;, or an app that sends none.</summary>
        None,

        /// <summary>A token whose account Homestead can't find. Treated as restricted with no level (fails closed).</summary>
        Unknown,

        /// <summary>An API key: an integration, which Jellyfin treats as an administrator.</summary>
        ApiKey,

        /// <summary>An account with no content limits.</summary>
        Unrestricted,

        /// <summary>An account limited only by which libraries it sees (owner).</summary>
        LibraryOnly,

        /// <summary>An account with a level.</summary>
        Restricted,
    }

    /// <summary>What a library picture request is answered with.</summary>
    internal enum ArtAnswer
    {
        /// <summary>Jellyfin answers as it always does.</summary>
        Jellyfin,

        /// <summary>The caller's level's picture (or the text tile while there is none).</summary>
        Level,

        /// <summary>The picture with this content hash.</summary>
        Picture,

        /// <summary>The library's name on a dark background.</summary>
        TextTile,
    }

    internal sealed class ArtDecision
    {
        public ArtAnswer Answer { get; init; }

        public string? Level { get; init; }

        public string? Hash { get; init; }

        public override string ToString() => Answer + (Level != null ? ":" + Level : string.Empty) + (Hash != null ? "#" + Hash : string.Empty);
    }

    /// <summary>
    /// the answer to an image request for a library's picture, from the request's
    /// tag and who sent it. Restricted answers carry an <c>hs-</c> tag (the picture's content
    /// hash), so a browser that sends no identity still gets the right picture.
    /// </summary>
    internal static class SafeArtServing
    {
        internal const string TagPrefix = "hs-";

        private static readonly Regex HashShape = new("^[0-9a-f]{16}$", RegexOptions.CultureInvariant);

        /// <summary>The hash in a Homestead tag, or null for any other tag.</summary>
        internal static string? HashOf(string? tag)
        {
            if (string.IsNullOrEmpty(tag) || !tag.StartsWith(TagPrefix, StringComparison.Ordinal)) return null;
            var hash = tag.Substring(TagPrefix.Length);
            return HashShape.IsMatch(hash) ? hash : string.Empty;
        }

        /// <param name="tag">The request's <c>tag</c>, if any.</param>
        /// <param name="caller">Who is asking.</param>
        /// <param name="level">The caller's level, for <see cref="ArtCaller.Restricted"/>.</param>
        /// <param name="knownHash">Whether Homestead has a picture with this hash.</param>
        /// <param name="isJellyfinTag">Whether the tag is Jellyfin's real tag for the picture asked for.</param>
        internal static ArtDecision Decide(string? tag, ArtCaller caller, string? level, Func<string, bool> knownHash, Func<string, bool>? isJellyfinTag)
        {
            // A restricted account gets its own level, whatever tag it sends: an hs- tag from
            // another level, or Jellyfin's real tag from an old cache, must not decide for it.
            if (caller == ArtCaller.Restricted && !string.IsNullOrEmpty(level))
            {
                return new ArtDecision { Answer = ArtAnswer.Level, Level = level };
            }

            if (caller == ArtCaller.Restricted || caller == ArtCaller.Unknown)
            {
                return new ArtDecision { Answer = ArtAnswer.TextTile };
            }

            var hash = HashOf(tag);
            if (hash != null)
            {
                // Never Jellyfin's picture under a Homestead tag: a tag it didn't make, or one
                // whose picture has gone, is the text tile (owner).
                return hash.Length > 0 && knownHash != null && knownHash(hash)
                    ? new ArtDecision { Answer = ArtAnswer.Picture, Hash = hash }
                    : new ArtDecision { Answer = ArtAnswer.TextTile };
            }

            if (caller == ArtCaller.None && string.IsNullOrEmpty(tag))
            {
                // No tag and no identity: nothing says who this is for (owner).
                return new ArtDecision { Answer = ArtAnswer.TextTile };
            }

            if (caller == ArtCaller.None && !(isJellyfinTag != null && isJellyfinTag(tag!)))
            {
                // Jellyfin never checks a tag (a non-empty one only turns on the
                // year-long cache), so a made-up tag with no identity would get the real picture.
                // Only Jellyfin's own tag, which only unrestricted answers carry, does.
                return new ArtDecision { Answer = ArtAnswer.TextTile };
            }

            // An adult, an account limited only by libraries, an API key, or Jellyfin's own tag
            // with no identity.
            return new ArtDecision { Answer = ArtAnswer.Jellyfin };
        }
    }
}
