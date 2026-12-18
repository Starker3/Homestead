using System;

namespace Jellyfin.Plugin.Homestead.Models
{
    public class SwitchProfileRequest
    {
        public Guid ProfileId { get; set; }
        public string? Pin { get; set; }

        /// <summary>
        /// 1.1.19 (/verify-pin only): the household PIN prompt (Add profile, Manage Profiles).
        /// The main account's own PIN is then checked with no home-network bypass, under the
        /// household PIN's allowance, because /create, /update and /delete check it that way.
        /// </summary>
        public bool? Household { get; set; }
    }
}
