using System;
using System.Collections.Generic;
using Jellyfin.Plugin.Homestead.Configuration;

namespace Jellyfin.Plugin.Homestead.Auth
{
    /// <summary>
    /// 1.1.18 (lead, 12 Dec): Homestead owns a built-in cartoon's colour. Whenever a profile's
    /// stored picture is one of the cartoons (recognised by its SHA-256, as the apps recognise
    /// it), its avatar colour is <see cref="StarterAvatars.Colors"/>' colour for it, whatever a
    /// client sent: on /create, /update and me/picture, and once at start-up for profiles
    /// saved before. A cartoon is opaque, so its <see cref="ProfileMapping.TransparentAvatar"/>
    /// is cleared too (lead, 12 Dec). Letters and uploads are left alone.
    /// </summary>
    internal static class CartoonColors
    {
        /// <summary>The catalogue colour of the cartoon these bytes are, or null (a photo, nothing).</summary>
        internal static string? Of(byte[]? bytes)
        {
            if (bytes == null || bytes.Length == 0) return null;
            return JellyfinPictureSync.KnownAvatars.TryGetValue(JellyfinPictureSync.Sha256(bytes), out var slug)
                ? StarterAvatars.ColorFor(slug)
                : null;
        }

        /// <summary>
        /// Gives every row whose stored picture is a cartoon that cartoon's colour, where it
        /// differs (any case counts as the same), and clears its cut-out flag. Returns how many
        /// rows changed; a second run changes none. <paramref name="read"/> is the stored picture's bytes for a profile id.
        /// </summary>
        internal static int CorrectAll(IEnumerable<ProfileMapping> rows, Func<Guid, byte[]?> read)
        {
            var changed = 0;
            foreach (var row in rows)
            {
                if (row == null || string.IsNullOrEmpty(row.ProfileImage)) continue;
                var color = Of(read(row.ProfileUserId));
                if (color == null) continue;
                var sameColor = string.Equals(row.AvatarColor, color, StringComparison.OrdinalIgnoreCase);
                if (sameColor && !row.TransparentAvatar) continue;
                if (!sameColor) row.AvatarColor = color;
                row.TransparentAvatar = false;
                changed++;
            }

            return changed;
        }
    }
}
