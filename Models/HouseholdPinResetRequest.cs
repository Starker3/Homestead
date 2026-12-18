namespace Jellyfin.Plugin.Homestead.Models
{
    /// <summary>Body of <c>POST /plugins/homestead/household-pin/reset</c> (1.1.2).</summary>
    public class HouseholdPinResetRequest
    {
        /// <summary>The household's main account's password, typed now.</summary>
        public string? Password { get; set; }

        /// <summary>The new household PIN: 4 digits.</summary>
        public string? NewPin { get; set; }
    }

    /// <summary>Answer of <c>GET /plugins/homestead/household-pin/reset</c>.</summary>
    public class HouseholdPinResetState
    {
        /// <summary>Whether this caller may reset the household PIN with the main account's password.</summary>
        public bool Available { get; set; }

        /// <summary>The main account's name, to say whose password is asked for.</summary>
        public string? MainAccountName { get; set; }
    }
}
