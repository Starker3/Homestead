using System;

namespace Jellyfin.Plugin.Homestead.Models
{
    public class DeleteProfileRequest
    {
        public Guid ProfileId { get; set; }
        public string? MasterPin { get; set; }
    }
}
