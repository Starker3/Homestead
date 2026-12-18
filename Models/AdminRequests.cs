using System;

namespace Jellyfin.Plugin.Homestead.Models
{
    public class SetProfileLimitRequest
    {
        public Guid UserId { get; set; }
        public int? MaxProfiles { get; set; }
    }

    /// <summary>
    /// The six server-wide settings the plugin's settings page owns.
    /// <para>
    /// Every field is nullable and only the ones actually sent are applied. That is what
    /// makes this endpoint safe where the old path was not: the page used to GET the whole
    /// PluginConfiguration, change six fields on the copy, and PUT all of it back — so a
    /// profile created, a device seen, or an avatar uploaded between the GET and the PUT was
    /// silently overwritten with the state from before it happened. Sending only what the
    /// page owns means nothing else can be lost by saving it.
    /// </para>
    /// </summary>
    public class AdminSettingsRequest
    {
        public int? MaxProfilesPerUser { get; set; }
        /// <summary>Allow a profile's local-network PIN bypass to work at all. Null leaves it alone.</summary>
        public bool? AllowLanPinBypass { get; set; }
        public bool? DisallowCustomAvatarUploads { get; set; }
        public bool? EnableStarterAvatars { get; set; }
        public bool? DefaultAskOnStartup { get; set; }
        /// <summary>See <c>PluginConfiguration.AlwaysStarkfinLook</c>. Null leaves it alone.</summary>
        public bool? AlwaysStarkfinLook { get; set; }

        /// <summary>See <c>PluginConfiguration.RestrictedMayRequest</c> (1.1.2). Null leaves it alone.</summary>
        public bool? RestrictedMayRequest { get; set; }

        /// <summary>See <c>ImageQualities</c>: standard, high or maximum. Null leaves it alone.</summary>
        public string? ProfileImageQuality { get; set; }
    }

    /// <summary>Identifies one signed-in device belonging to one user.</summary>
    public class SignOutSessionRequest
    {
        public Guid UserId { get; set; }
        public string DeviceId { get; set; } = string.Empty;
    }
}
