using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Homestead.Configuration;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Homestead.Auth
{
    /// <summary>
    /// One picture everywhere (Homestead 1.1.1): a household account's built-in avatar
    /// is also its Jellyfin user picture, so Jellyfin's header button, its Profile page and every
    /// app that shows Jellyfin's picture show the same cartoon as Homestead.
    /// <para>
    /// The apps' rule (<c>ServerAvatarRules</c>): the Jellyfin picture is set only when there is
    /// none, or when it is a built-in avatar (told apart by the SHA-256 of its bytes, the values in
    /// <c>avatars.json</c>). Someone's own photo is never replaced. The bytes are the avatar's PNG
    /// exactly, so every app recognises it.
    /// </para>
    /// </summary>
    internal static class JellyfinPictureSync
    {
        /// <summary>What <see cref="ApplyAsync"/> did.</summary>
        internal enum Outcome
        {
            /// <summary>The bytes are not a built-in avatar: nothing to do.</summary>
            NotBuiltIn,

            /// <summary>The account had no Jellyfin picture; it has this one now.</summary>
            Set,

            /// <summary>The account's Jellyfin picture was another built-in avatar; replaced.</summary>
            Replaced,

            /// <summary>It already is this picture.</summary>
            AlreadyThere,

            /// <summary>The account's own photo: left alone.</summary>
            KeptOwnPhoto,

            /// <summary>No such account, nowhere to write, or a write that failed (logged).</summary>
            Failed,
        }

        private static IReadOnlyDictionary<string, string>? _known;

        /// <summary>SHA-256 (lower-case hex) → slug, for every built-in avatar, retired ones included.</summary>
        internal static IReadOnlyDictionary<string, string> KnownAvatars
        {
            get
            {
                if (_known != null) return _known;
                var map = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var (slug, _, _) in StarterAvatars.All)
                {
                    using var s = StarterAvatars.Open(slug);
                    if (s == null) continue;
                    using var ms = new MemoryStream();
                    s.CopyTo(ms);
                    map[Sha256(ms.ToArray())] = slug;
                }

                return _known = map;
            }
        }

        internal static string Sha256(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

        /// <summary>True when <paramref name="bytes"/> are a built-in avatar's PNG.</summary>
        internal static bool IsBuiltIn(byte[]? bytes) => bytes != null && KnownAvatars.ContainsKey(Sha256(bytes));

        /// <summary>The account's current Jellyfin picture's bytes, or null when it has none or it can't be read.</summary>
        internal static byte[]? CurrentBytes(User user, out bool hasPicture)
        {
            hasPicture = user.ProfileImage != null && !string.IsNullOrEmpty(user.ProfileImage.Path);
            if (!hasPicture) return null;
            try
            {
                return File.Exists(user.ProfileImage!.Path) ? File.ReadAllBytes(user.ProfileImage.Path) : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// Makes <paramref name="png"/> the Jellyfin picture of <paramref name="userId"/>, when the
        /// bytes are a built-in avatar and the rule allows it. Never throws.
        /// </summary>
        /// <param name="userDirectory">Jellyfin's per-user folder root (<c>UserConfigurationDirectoryPath</c>).</param>
        internal static async Task<Outcome> ApplyAsync(IUserManager users, string? userDirectory, Guid userId, byte[]? png, ILogger logger)
        {
            if (!IsBuiltIn(png)) return Outcome.NotBuiltIn;
            try
            {
                var user = userId == Guid.Empty ? null : users.GetUserById(userId);
                if (user == null || string.IsNullOrEmpty(userDirectory)) return Outcome.Failed;

                var current = CurrentBytes(user, out var hasPicture);
                if (hasPicture)
                {
                    if (current == null)
                    {
                        // There is a picture we can't read: it isn't ours to judge, so it stays.
                        return Outcome.KeptOwnPhoto;
                    }

                    var hash = Sha256(current);
                    if (hash == Sha256(png!)) return Outcome.AlreadyThere;
                    if (!KnownAvatars.ContainsKey(hash)) return Outcome.KeptOwnPhoto;
                }

                var root = Path.GetFullPath(userDirectory);
                var folder = Path.GetFullPath(Path.Combine(root, user.Username));
                if (!folder.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                {
                    logger.LogWarning("Homestead: account {UserId}'s picture folder is outside Jellyfin's user folder; its picture was left alone.", userId);
                    return Outcome.Failed;
                }

                if (hasPicture)
                {
                    await users.ClearProfileImageAsync(user).ConfigureAwait(false);
                }

                Directory.CreateDirectory(folder);
                var path = Path.Combine(folder, "profile.png");
                await File.WriteAllBytesAsync(path, png!).ConfigureAwait(false);
                user = users.GetUserById(userId) ?? user;
                user.ProfileImage = new ImageInfo(path);
                await users.UpdateUserAsync(user).ConfigureAwait(false);
                logger.LogInformation("Homestead: account {UserId}'s Jellyfin picture is now its built-in avatar.", userId);
                return hasPicture ? Outcome.Replaced : Outcome.Set;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Homestead: could not set account {UserId}'s Jellyfin picture to its avatar.", userId);
                return Outcome.Failed;
            }
        }

        /// <summary>
        /// Clears <paramref name="userId"/>'s Jellyfin picture when it is a built-in avatar (the
        /// Homestead picture was removed). Someone's own photo stays. Never throws.
        /// </summary>
        internal static async Task<bool> ClearIfBuiltInAsync(IUserManager users, Guid userId, ILogger logger)
        {
            try
            {
                var user = userId == Guid.Empty ? null : users.GetUserById(userId);
                if (user == null) return false;
                var current = CurrentBytes(user, out var hasPicture);
                if (!hasPicture || current == null || !KnownAvatars.ContainsKey(Sha256(current))) return false;
                var path = user.ProfileImage!.Path;
                await users.ClearProfileImageAsync(user).ConfigureAwait(false);
                try
                {
                    File.Delete(path);
                }
                catch (IOException)
                {
                    // The row is gone; a file left behind is harmless.
                }

                return true;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Homestead: could not clear account {UserId}'s Jellyfin picture.", userId);
                return false;
            }
        }

        /// <summary>
        /// Start-up: every household row whose Homestead picture is a built-in avatar gets it as its
        /// Jellyfin picture too, under the same rule. Returns how many accounts changed.
        /// </summary>
        internal static async Task<int> SyncAllAsync(
            IUserManager users,
            string? userDirectory,
            IEnumerable<ProfileMapping> rows,
            Func<Guid, byte[]?> storedPicture,
            ILogger logger)
        {
            var changed = 0;
            foreach (var id in rows.Where(r => r != null && !string.IsNullOrEmpty(r.ProfileImage)).Select(r => r.ProfileUserId).Distinct())
            {
                var outcome = await ApplyAsync(users, userDirectory, id, storedPicture(id), logger).ConfigureAwait(false);
                if (outcome == Outcome.Set || outcome == Outcome.Replaced) changed++;
            }

            return changed;
        }
    }
}
