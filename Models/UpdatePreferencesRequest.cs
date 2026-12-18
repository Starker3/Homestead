namespace Jellyfin.Plugin.Homestead.Models
{
    public class UpdatePreferencesRequest
    {
        /// <summary>
        /// Whether the "Who's Watching?" screen appears when the client loads. Null leaves it
        /// unchanged, so a caller can set one preference without having to know the other.
        /// </summary>
        public bool? AskOnStartup { get; set; }
    }
}
