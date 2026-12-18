using System;

namespace Jellyfin.Plugin.Homestead.Models
{
    // Switching a household TV to the main account's profile.
    // Ids and states arrive as strings and are checked in Auth/HouseholdSwitch, so a
    // bad value is a 400 that says what was wrong, not a model-binding failure that names no
    // field (issue #33). The answers' property names are the wire names: Jellyfin writes them
    // PascalCase, as the household remote's other routes.

    /// <summary><c>POST /plugins/homestead/remote/sessions/{sessionId}/switch</c>.</summary>
    public class RemoteSwitchRequest
    {
        /// <summary>The profile the TV is to switch to: in this version, always the caller's own user id.</summary>
        public string? ProfileId { get; set; }
    }

    /// <summary><c>POST /plugins/homestead/remote/switch/{requestId}/state</c>.</summary>
    public class RemoteSwitchStateRequest
    {
        /// <summary><c>WaitingForPin</c>, <c>Switched</c> or <c>Declined</c>.</summary>
        public string? State { get; set; }
    }

    /// <summary><c>POST /plugins/homestead/remote/switch/{requestId}/pin</c>.</summary>
    public class RemoteSwitchPinRequest
    {
        /// <summary>The household PIN: the main account's own PIN.</summary>
        public string? Pin { get; set; }
    }

    /// <summary>Step 1's <c>202</c> body.</summary>
    public class HouseholdSwitchCreated
    {
        /// <summary>32 lower-case hex digits, as in the <c>SendString</c> texts.</summary>
        public string RequestId { get; set; } = string.Empty;

        public DateTime ExpiresAt { get; set; }
    }

    /// <summary><c>GET /plugins/homestead/remote/switch/{requestId}</c>.</summary>
    public class HouseholdSwitchView
    {
        /// <summary><c>Sent</c>, <c>WaitingForPin</c>, <c>Approved</c>, <c>Switched</c>, <c>Declined</c> or <c>Expired</c>.</summary>
        public string State { get; set; } = string.Empty;

        /// <summary>32 lower-case hex digits, as Jellyfin writes ids.</summary>
        public string TargetProfileId { get; set; } = string.Empty;

        /// <summary>The main account's Jellyfin user name, as <c>GET /plugins/homestead/list</c> names it.</summary>
        public string TargetProfileName { get; set; } = string.Empty;

        /// <summary>The TV's device id: the device the request is for.</summary>
        public string DeviceId { get; set; } = string.Empty;

        public DateTime ExpiresAt { get; set; }
    }

    // Held plays: a TV on Who's Watching holds a phone's
    // Play until its profile's PIN is typed, on the TV or on the phone.

    /// <summary><c>POST /plugins/homestead/remote/held-play</c>.</summary>
    public class RemoteHeldPlayRequest
    {
        /// <summary><c>Household</c>, <c>Profile</c> or <c>TVOnly</c>.</summary>
        public string? PinKind { get; set; }
    }

    /// <summary>
    /// <c>GET /plugins/homestead/remote/sessions/{sessionId}/held-play</c>, and
    /// <c>GET /plugins/homestead/remote/switch/{requestId}</c> for a held play.
    /// </summary>
    public class HouseholdHeldPlayView
    {
        /// <summary>32 lower-case hex digits.</summary>
        public string RequestId { get; set; } = string.Empty;

        /// <summary><c>WaitingForPin</c>, <c>Approved</c>, <c>Switched</c>, <c>Declined</c> or <c>Expired</c>.</summary>
        public string State { get; set; } = string.Empty;

        /// <summary>The held play's profile (the TV's signed-in account), 32 lower-case hex digits.</summary>
        public string ProfileId { get; set; } = string.Empty;

        /// <summary>Its Homestead profile name, or its Jellyfin user name for a main account.</summary>
        public string ProfileName { get; set; } = string.Empty;

        /// <summary><c>Household</c>, <c>Profile</c> or <c>TVOnly</c>.</summary>
        public string PinKind { get; set; } = string.Empty;

        public DateTime ExpiresAt { get; set; }
    }
}
