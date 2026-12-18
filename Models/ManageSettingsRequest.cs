using System;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.Homestead.Models
{
    /// <summary>Body of <c>POST /plugins/homestead/manage/start</c> (1.1.1).</summary>
    public class ManageSettingsRequest
    {
        /// <summary>The Restricted profile whose settings are to be changed.</summary>
        public Guid ProfileId { get; set; }

        /// <summary>The household's PIN: the main account's. Needed when the household has one.</summary>
        public string? HouseholdPin { get; set; }
    }

    /// <summary>Body of <c>POST /plugins/homestead/admin/restricted-plugins</c> (1.1.1).</summary>
    public class RestrictedPluginRequest
    {
        /// <summary>The plugin's id.</summary>
        public Guid PluginId { get; set; }

        /// <summary>Whether a Restricted profile may make changes through it.</summary>
        public bool Allowed { get; set; }
    }

    /// <summary>Body of <c>POST /plugins/homestead/household/menu-items</c> (1.1.3): what this browser has seen.</summary>
    public class MenuItemsReport
    {
        /// <summary>The items, at most 60 taken.</summary>
        public System.Collections.Generic.List<MenuItemSeen>? Items { get; set; }
    }

    /// <summary>1.1.7: the item Edit Profile's Forget takes off the household's list.</summary>
    public class MenuItemForgetRequest
    {
        /// <summary>The item's key, as <c>household/menu-items</c> lists it.</summary>
        public string? Key { get; set; }
    }

    /// <summary>One plugin item seen in a household's browser (1.1.3).</summary>
    public class MenuItemSeen
    {
        /// <summary>The web's key for it: <c>menu:</c>, <c>drawer:</c> or <c>dropdown:</c> and the element's id, class or address.</summary>
        public string? Key { get; set; }

        /// <summary>Its name as shown.</summary>
        public string? Name { get; set; }

        /// <summary>The plugin that adds it, when known.</summary>
        public string? Plugin { get; set; }

        /// <summary>menu, drawer or dropdown.</summary>
        public string? Where { get; set; }
    }

    /// <summary>
    /// Body of a <c>403</c> from the Restricted profile rule (1.1.1), alongside
    /// <c>X-Homestead-Refusal: restricted-profile</c>, so an app can say it calmly.
    /// </summary>
    public class RestrictedRefusal
    {
        /// <summary>The refusal code, as in <c>X-Homestead-Refusal</c>.</summary>
        [JsonPropertyName("error")]
        public string Error { get; set; } = string.Empty;

        /// <summary>What to tell the person.</summary>
        [JsonPropertyName("message")]
        public string Message { get; set; } = string.Empty;
    }
}
