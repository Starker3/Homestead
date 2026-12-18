namespace Jellyfin.Plugin.Homestead.Models
{
    /// <summary>Body of <c>POST /plugins/homestead/quickconnect/authorize</c>.</summary>
    public class QuickConnectAuthorizeRequest
    {
        /// <summary>The code the other device shows.</summary>
        public string? Code { get; set; }

        /// <summary>The household's PIN: the main account's.</summary>
        public string? HouseholdPin { get; set; }
    }
}
