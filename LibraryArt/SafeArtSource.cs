using System;
using System.Security.Claims;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.Homestead.LibraryArt
{
    /// <summary>What the two filters ask of safe artwork (<see cref="SafeArtHost"/>; a fake in tests).</summary>
    internal interface ISafeArtSource
    {
        /// <summary>The start-up check passed: <c>hs-</c> tags may be handed out.</summary>
        bool Enabled { get; }

        /// <summary>The account's level, or null when it has none (no limits beyond libraries).</summary>
        string? LevelOf(User user);

        /// <summary>The library with this id, or null when the item isn't a library.</summary>
        ArtLibrary? Library(Guid itemId);

        /// <summary>The picture to use now for a level (the text tile while one is made); null when none can be.</summary>
        SafeArtEntry? ForLevel(ArtLibrary library, string level);

        /// <summary>The picture with this hash, or null.</summary>
        SafeArtEntry? ByHash(string hash);

        /// <summary>The library's text tile, or null when it can't be made.</summary>
        SafeArtEntry? Text(ArtLibrary library);

        /// <summary>The file a picture is in.</summary>
        string FileOf(SafeArtEntry entry);

        /// <summary>Whether the account may see the library, as Jellyfin's ImageController checks before answering.</summary>
        bool CanSee(Guid libraryId, User user);

        /// <summary>Whether <paramref name="tag"/> is Jellyfin's real tag for that picture of that item.</summary>
        bool IsJellyfinTag(Guid itemId, MediaBrowser.Model.Entities.ImageType type, int index, string tag);
    }

    /// <summary>Who sent a request, as safe artwork sorts callers.</summary>
    internal static class SafeArtCallers
    {
        /// <summary>
        /// API key; no account claim (None); an account Homestead can't find (Unknown, treated as
        /// restricted); no content limits (Unrestricted); only library limits (LibraryOnly); or
        /// any content limit at all: a rating, unrated blocks, blocked or allowed tags (Restricted).
        /// </summary>
        internal static (ArtCaller Caller, User? User, string? Level) Classify(ClaimsPrincipal? principal, IUserManager users, Func<User, string?> levelOf)
        {
            if (string.Equals(principal?.FindFirst("Jellyfin-IsApiKey")?.Value, "true", StringComparison.OrdinalIgnoreCase)) return (ArtCaller.ApiKey, null, null);
            var value = principal?.FindFirst("Jellyfin-UserId")?.Value;
            if (!Guid.TryParse(value, out var id) || id == Guid.Empty) return (ArtCaller.None, null, null);
            try
            {
                var user = users.GetUserById(id);
                if (user == null) return (ArtCaller.Unknown, null, null);
                if (!user.HasContentRestrictions()) return (ArtCaller.Unrestricted, user, null);
                var level = levelOf(user);
                return level == null ? (ArtCaller.LibraryOnly, user, null) : (ArtCaller.Restricted, user, level);
            }
            catch (Exception)
            {
                return (ArtCaller.Unknown, null, null);
            }
        }
    }
}
