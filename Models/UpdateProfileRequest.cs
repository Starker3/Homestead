using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.Homestead.Models
{
    public class UpdateProfileRequest
    {
        public Guid ProfileId { get; set; }
        public string ProfileName { get; set; } = string.Empty;
        public string? Pin { get; set; }
        /// <summary>Null: the default colour, or on update-partial, unchanged.</summary>
        public string? AvatarColor { get; set; }
        /// <summary>
        /// Hides the avatar colour behind the picture. Null = leave unchanged.
        /// </summary>
        public bool? TransparentAvatar { get; set; }

        /// <summary>
        /// "Full" or "Restricted" (1.1.0). Null or empty leaves it unchanged (on create:
        /// Restricted). Ignored for the main account, which is always Full.
        /// </summary>
        public string? ProfileType { get; set; }
        /// <summary>
        /// The age limit: a rating score as text ("13"). "none" or "" is no limit. Null is no limit,
        /// or on update-partial, unchanged. Anything else is refused (400), never read as
        /// no limit (1.1.22).
        /// </summary>
        public string? MaxParentalRating { get; set; }
        /// <summary>
        /// Library ids, as strings, parsed by the controller (ProfilesBaseController.ParseFolderIds).
        /// <para>
        /// Typed as Guid this failed the whole request on a single entry that was not one —
        /// Jellyfin's Guid converter throws a FormatException rather than a JsonException, so
        /// model binding reported "The supplied value is invalid" against no field at all and
        /// handed the action a null request (issue #33). A library with no item id, which
        /// /libraries used to list, put exactly such an entry in the form.
        /// </para>
        /// </summary>
        public List<string>? EnabledFolders { get; set; }

        /// <summary>
        /// 1.1.22: true gives every library the main account has, now and later: the
        /// explicit spelling of a null <see cref="EnabledFolders"/>. Not with a list as well (400).
        /// </summary>
        public bool? AllLibraries { get; set; }
        /// <summary>Tags this profile is blocked from seeing. Null = leave unchanged.</summary>
        public List<string>? BlockedTags { get; set; }
        /// <summary>When non-empty, restricts this profile to items carrying one of these tags. Null = leave unchanged.</summary>
        public List<string>? AllowedTags { get; set; }
        /// <summary>1.1.2: the plugin menu items a Restricted profile may see on the web (keys). Null = leave unchanged.</summary>
        public List<string>? AllowedMenuItems { get; set; }
        public string? MasterPin { get; set; }
        /// <summary>Minutes of inactivity before auto-lock. 0 = never. Null = leave unchanged.</summary>
        public int? LockoutMinutes { get; set; }
        public bool? BypassPinOnLocalNetwork { get; set; }
        public string? ProfileImage { get; set; }
        /// <summary>
        /// Small rendering of <see cref="ProfileImage"/>, produced by the client. Optional —
        /// the full-size image is served in its place when absent.
        /// </summary>
        public string? ProfileImageThumb { get; set; }
        /// <summary>
        /// Id of an avatar from the server's library. When set it wins over
        /// <see cref="ProfileImage"/> and the file is copied server-side, which is the only
        /// way to set a picture on a server that has disabled custom avatars.
        /// </summary>
        public string? AvatarLibraryId { get; set; }
    }
}
