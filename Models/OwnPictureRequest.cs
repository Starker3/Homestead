using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.Homestead.Models
{
    /// <summary>
    /// Body of <c>POST /plugins/homestead/me/picture</c>: the caller's own new picture, as
    /// <c>/update</c> takes it. There is no profile id: the route only ever changes the
    /// signed-in account's own picture.
    /// </summary>
    public class OwnPictureRequest
    {
        /// <summary>The picture, as a <c>data:image/...;base64,</c> URL.</summary>
        public string? ProfileImage { get; set; }

        /// <summary>An optional smaller copy for tiles, as <c>/update</c> takes it.</summary>
        public string? ProfileImageThumb { get; set; }

        /// <summary>
        /// 1.1.1: a built-in avatar (<c>starter-…</c>) or an avatar-library picture by id, as
        /// <c>/update</c> takes it, instead of <see cref="ProfileImage"/>. The server copies the
        /// file byte for byte.
        /// </summary>
        public string? AvatarLibraryId { get; set; }
    }

    /// <summary>
    /// The answer of <c>GET</c> and <c>POST /plugins/homestead/me/picture</c>. The property is
    /// always written, as <c>null</c> when there is no picture: Jellyfin's JSON options leave
    /// null properties out, and the apps read <c>{ "ProfileImage": null }</c>.
    /// </summary>
    public class OwnPictureAnswer
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
        public string? ProfileImage { get; set; }

        /// <summary>1.1.18: the colour Homestead gave a built-in cartoon; null when it kept the profile's.</summary>
        public string? AvatarColor { get; set; }
    }

    /// <summary>Body of <c>POST /plugins/homestead/me/first-avatar</c> (1.1.1).</summary>
    public class FirstAvatarRequest
    {
        /// <summary>"Keep my letter" (or Back) on the first-use step: <c>avatar</c> = "" is written, stamped now.</summary>
        public bool KeepLetter { get; set; }
    }

    /// <summary>
    /// Answer of <c>me/first-avatar</c>: whether to ask, why, and the avatar to offer.
    /// <c>Reason</c> is <c>chosen</c> (a synced choice exists), <c>adopted</c> (its picture is a
    /// built-in avatar, now its choice), <c>photo</c> (its own photo: "use my picture"),
    /// <c>kept</c> (KeepLetter written) or <c>ask</c>.
    /// </summary>
    public class FirstAvatarAnswer
    {
        public bool Ask { get; set; }

        public string Reason { get; set; } = string.Empty;

        /// <summary>The adopted avatar's id (<c>starter-…</c>), for <c>adopted</c>.</summary>
        public string? AvatarId { get; set; }

        /// <summary>The avatar to preselect (<c>starter-…</c>), for <c>ask</c>.</summary>
        public string? Suggested { get; set; }
    }

    /// <summary>Answer of <c>GET /plugins/homestead/me/avatar-suggestion</c>.</summary>
    public class AvatarSuggestion
    {
        /// <summary>A built-in avatar (<c>starter-…</c>) no one else in the household uses, if any are left.</summary>
        public string? AvatarId { get; set; }
    }
}
