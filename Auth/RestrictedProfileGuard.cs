using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using Jellyfin.Plugin.Homestead.Configuration;
using Jellyfin.Plugin.Homestead.Controllers;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Homestead.Auth
{
    /// <summary>
    /// Homestead 1.1.1: a Restricted profile uses only what's allowed, on the
    /// server, in every app.
    /// <para>
    /// One global MVC filter. It looks only at requests made with a Restricted household
    /// profile's token (never the main account's, a Full profile's or anyone else's), and not at
    /// a managed session's (<see cref="ManagedSessions"/>, "Change Kids' settings"). It decides
    /// by <b>whose code handles the request</b>, from the assembly of the action's controller:
    /// </para>
    /// <list type="bullet">
    /// <item><description><b>Homestead</b>: its own routes keep their own rules (a TV signed in
    /// as a profile still holds a play or switches).</description></item>
    /// <item><description><b>Jellyfin</b> (any assembly not loaded from the plugins folder):
    /// reading passes; a change passes only if it is on <see cref="CoreWrites"/>, the things a
    /// Restricted profile does in the apps.</description></item>
    /// <item><description><b>Any other plugin</b> (an assembly under the plugins folder):
    /// reading passes; a change passes only when the administrator allowed that plugin
    /// (<see cref="PluginConfiguration.RestrictedWritablePlugins"/>). A plugin nobody has
    /// looked at, one installed later included, is read-only.</description></item>
    /// </list>
    /// <para>
    /// It is an allowlist, never a list of plugins or routes to block: anything it doesn't know
    /// is refused for a Restricted profile, and reads are left to the account's own limits,
    /// which Jellyfin enforces.
    /// </para>
    /// </summary>
    public sealed class RestrictedProfileGuard : IAsyncActionFilter
    {
        /// <summary>What a refused change says.</summary>
        internal const string Refusal = "Ask the main account to change this.";

        /// <summary>The <c>X-Homestead-Refusal</c> value.</summary>
        internal const string RefusalCode = "restricted-profile";

        internal const string CoreControllers = "Jellyfin.Api.Controllers.";

        /// <summary>
        /// The changes a Restricted profile may make through Jellyfin's own routes, by controller
        /// and action (Jellyfin 12.4's names; checked at start-up by <see cref="MissingCoreWrites"/>).
        /// <c>*</c> is every action of that controller.
        /// </summary>
        internal static readonly IReadOnlyDictionary<string, IReadOnlyCollection<string>> CoreWrites =
            new Dictionary<string, IReadOnlyCollection<string>>(StringComparer.Ordinal)
            {
                // Playing, and saying what is playing, where and how far in.
                [CoreControllers + "PlaystateController"] = new[] { "*" },
                [CoreControllers + "MediaInfoController"] = new[] { "GetPostedPlaybackInfo", "OpenLiveStream", "CloseLiveStream" },
                [CoreControllers + "HlsSegmentController"] = new[] { "StopEncodingProcess" },
                // Favourites, ratings, resume points and played state.
                [CoreControllers + "UserLibraryController"] = new[]
                {
                    "MarkFavoriteItem", "MarkFavoriteItemLegacy", "UnmarkFavoriteItem", "UnmarkFavoriteItemLegacy",
                    "DeleteUserItemRating", "DeleteUserItemRatingLegacy", "UpdateUserItemRating", "UpdateUserItemRatingLegacy",
                },
                [CoreControllers + "ItemsController"] = new[] { "UpdateItemUserData", "UpdateItemUserDataLegacy" },
                // The session itself.
                [CoreControllers + "SessionController"] = new[]
                {
                    "PostCapabilities", "PostFullCapabilities", "ReportViewing", "ReportSessionEnded",
                    // Remote control, only of the profile's own sessions (an iPhone as the remote
                    // for a TV on the same profile): see RemoteControlCommands.
                    "DisplayContent", "Play", "SendPlaystateCommand", "SendSystemCommand",
                    "SendGeneralCommand", "SendFullGeneralCommand", "SendMessageCommand",
                },
                [CoreControllers + "SystemController"] = new[] { "PingSystem" },
                [CoreControllers + "ClientLogController"] = new[] { "LogFile" },
                // Signing in to an account (the sign-in guard still refuses a profile account's own).
                [CoreControllers + "UserController"] = new[]
                {
                    "AuthenticateUser", "AuthenticateUserByName", "AuthenticateWithQuickConnect",
                    "ForgotPassword", "ForgotPasswordPin",
                    // Only its subtitle, audio and auto-play fields: see MergeConfiguration.
                    "UpdateUserConfiguration", "UpdateUserConfigurationLegacy",
                },
                [CoreControllers + "QuickConnectController"] = new[] { "InitiateQuickConnect" },
                // Only the apps' own ids: see DisplayPreferencesAllowed.
                [CoreControllers + "DisplayPreferencesController"] = new[] { "UpdateDisplayPreferences" },
            };

        /// <summary>
        /// The user settings a Restricted profile may change: subtitles, audio, and playing the
        /// next episode (a playback preference; ruling 7 Dec).
        /// </summary>
        internal static readonly IReadOnlyCollection<string> ConfigurationFields = new[]
        {
            nameof(UserConfiguration.EnableNextEpisodeAutoPlay),
            nameof(UserConfiguration.AudioLanguagePreference),
            nameof(UserConfiguration.PlayDefaultAudioTrack),
            nameof(UserConfiguration.SubtitleLanguagePreference),
            nameof(UserConfiguration.SubtitleMode),
            nameof(UserConfiguration.RememberAudioSelections),
            nameof(UserConfiguration.RememberSubtitleSelections),
        };

        /// <summary>
        /// SessionController's remote-control actions: allowed only when the session they're
        /// sent to is the profile's own (ruling 7 Dec).
        /// </summary>
        internal static readonly IReadOnlyCollection<string> RemoteControlCommands = new[]
        {
            "DisplayContent", "Play", "SendPlaystateCommand", "SendSystemCommand",
            "SendGeneralCommand", "SendFullGeneralCommand", "SendMessageCommand",
        };

        /// <summary>
        /// The display preferences a Restricted profile may write: the apps' avatar choice
        /// (<c>starkfin-profile</c>) and the Starkfin app's subtitle-mode marker (<c>starkfin</c>).
        /// </summary>
        internal static readonly IReadOnlyCollection<string> DisplayPreferenceIds = new[] { "starkfin-profile", "starkfin" };

        /// <summary>Where a request's code comes from.</summary>
        internal enum Origin
        {
            Jellyfin,
            Homestead,
            Plugin,
        }

        private readonly IApplicationPaths? _paths;
        private readonly IPluginManager? _plugins;
        private readonly IUserManager _users;
        private readonly MediaBrowser.Controller.Session.ISessionManager? _sessions;
        private readonly MediaBrowser.Controller.Devices.IDeviceManager? _devices;
        private readonly ILogger<RestrictedProfileGuard> _logger;

        public RestrictedProfileGuard(
            IUserManager users,
            ILogger<RestrictedProfileGuard> logger,
            IApplicationPaths? paths = null,
            IPluginManager? plugins = null,
            MediaBrowser.Controller.Session.ISessionManager? sessions = null,
            MediaBrowser.Controller.Devices.IDeviceManager? devices = null)
        {
            _users = users;
            _logger = logger;
            _paths = paths;
            _plugins = plugins;
            _sessions = sessions;
            _devices = devices;
        }

        /// <summary>
        /// Where <paramref name="assembly"/>'s code comes from: Homestead itself, a plugin (loaded
        /// from under <paramref name="pluginsPath"/>, or from nowhere on disk, which only plugins
        /// are), or Jellyfin.
        /// </summary>
        internal static Origin Classify(Assembly? assembly, string? pluginsPath)
        {
            if (assembly == null) return Origin.Plugin;
            if (assembly == typeof(RestrictedProfileGuard).Assembly) return Origin.Homestead;
            string location;
            try
            {
                location = assembly.Location;
            }
            catch (NotSupportedException)
            {
                location = string.Empty;
            }

            if (string.IsNullOrEmpty(location)) return Origin.Plugin;
            if (!string.IsNullOrEmpty(pluginsPath) && IsUnder(location, pluginsPath)) return Origin.Plugin;
            return Origin.Jellyfin;
        }

        private static bool IsUnder(string file, string folder)
        {
            var f = Path.GetFullPath(file);
            var d = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return f.StartsWith(d, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>True for a request that only reads.</summary>
        internal static bool IsRead(string? method)
            => HttpMethods.IsGet(method ?? string.Empty) || HttpMethods.IsHead(method ?? string.Empty) || HttpMethods.IsOptions(method ?? string.Empty);

        /// <summary>The Restricted household profile row of <paramref name="caller"/>, or null.</summary>
        internal static ProfileMapping? RestrictedRow(IEnumerable<ProfileMapping>? rows, Guid caller)
        {
            if (rows == null || caller == Guid.Empty) return null;
            var mine = rows.Where(m => m != null && m.ProfileUserId == caller && m.MasterUserId != Guid.Empty && m.MasterUserId != caller).ToList();
            if (mine.Count == 0) return null;
            // A profile with several rows is Restricted if any of them says so: the stricter reading.
            return mine.FirstOrDefault(m => ProfileTypes.Of(m) == ProfileTypes.Restricted);
        }

        /// <summary>True when Jellyfin's <paramref name="controller"/>.<paramref name="action"/> is on <see cref="CoreWrites"/>.</summary>
        internal static bool IsCoreWrite(string? controller, string? action)
            => controller != null && action != null && CoreWrites.TryGetValue(controller, out var actions)
               && (actions.Contains("*") || actions.Contains(action));

        /// <summary>
        /// A Restricted profile's configuration save (ruling 7 Dec): the account's configuration
        /// as the server has it, with only <see cref="ConfigurationFields"/> taken from
        /// <paramref name="incoming"/>. The apps send the whole object, often stale or filled with
        /// their SDK's defaults, so the other fields are ignored rather than refused; their
        /// names are returned in <paramref name="ignored"/> (those that differed).
        /// </summary>
        internal static UserConfiguration? MergeConfiguration(UserConfiguration? current, UserConfiguration? incoming, out List<string> ignored)
        {
            ignored = new List<string>();
            if (current == null || incoming == null) return null;
            var merged = JsonSerializer.Deserialize<UserConfiguration>(JsonSerializer.Serialize(current)) ?? new UserConfiguration();
            foreach (var p in typeof(UserConfiguration).GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!p.CanRead || !p.CanWrite || p.GetIndexParameters().Length > 0) continue;
                if (ConfigurationFields.Contains(p.Name))
                {
                    p.SetValue(merged, p.GetValue(incoming));
                }
                else if (Normalized(p.GetValue(current)) != Normalized(p.GetValue(incoming)))
                {
                    ignored.Add(p.Name);
                }
            }

            return merged;
        }

        private static string Normalized(object? value)
        {
            if (value == null) return string.Empty;
            if (value is string s) return s;
            if (value is IEnumerable e && !e.Cast<object?>().Any()) return string.Empty;
            return JsonSerializer.Serialize(value);
        }

        /// <summary>Jellyfin Enhanced's Seerr request route (<c>POST JellyfinEnhanced/jellyseerr/request</c>), exactly.</summary>
        internal static bool IsSeerrRequest(string? method, string? path)
            => HttpMethods.IsPost(method ?? string.Empty)
               && string.Equals((path ?? string.Empty).TrimEnd('/'), "/JellyfinEnhanced/jellyseerr/request", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Plugin routes that read but are made as a POST (1.1.3): a Restricted
        /// profile may use them without the plugin's write switch. Each is matched exactly, by its
        /// path up to a user id that must be the caller's own. Jellyfin Enhanced's
        /// <c>POST /JellyfinEnhanced/tag-data/{userId}</c> (a batch of item ids in, the titles'
        /// quality tags out), refused before on every title page. Nothing else of the plugin's passes.
        /// </summary>
        internal static readonly IReadOnlyList<string> ReadOnlyPluginPostsForOwnUser = new[]
        {
            "/JellyfinEnhanced/tag-data/",
        };

        /// <summary>True for a POST to one of <see cref="ReadOnlyPluginPostsForOwnUser"/> naming <paramref name="caller"/>.</summary>
        internal static bool IsReadOnlyPluginPost(string? method, string? path, Guid caller)
        {
            if (!HttpMethods.IsPost(method ?? string.Empty) || caller == Guid.Empty) return false;
            var p = (path ?? string.Empty).TrimEnd('/');
            foreach (var prefix in ReadOnlyPluginPostsForOwnUser)
            {
                if (!p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                var rest = p.Substring(prefix.Length);
                if (rest.Length > 0 && rest.IndexOf('/') < 0 && Guid.TryParse(rest, out var id) && id == caller) return true;
            }

            return false;
        }

        internal static bool DisplayPreferencesAllowed(object? id)
            => id is string s && DisplayPreferenceIds.Contains(s, StringComparer.OrdinalIgnoreCase);

        /// <summary>The plugin that loaded <paramref name="assembly"/>, from its folder, or null.</summary>
        internal static LocalPlugin? PluginOf(Assembly? assembly, IEnumerable<LocalPlugin>? plugins)
        {
            string? location = null;
            try
            {
                location = assembly?.Location;
            }
            catch (NotSupportedException)
            {
            }

            if (string.IsNullOrEmpty(location) || plugins == null) return null;
            return plugins.FirstOrDefault(p => !string.IsNullOrEmpty(p.Path) && IsUnder(location, p.Path));
        }

        /// <summary>
        /// The decision for one request from a Restricted profile: null to let it through, or the
        /// owner to name in the refusal ("Jellyfin" or a plugin's name). A configuration save it
        /// lets through has its body replaced with the merged configuration (<see cref="MergeConfiguration"/>).
        /// </summary>
        internal string? Decide(ActionExecutingContext context, Guid caller, PluginConfiguration? config)
        {
            if (IsRead(context.HttpContext.Request.Method)) return null;
            var descriptor = context.ActionDescriptor as ControllerActionDescriptor;
            var assembly = descriptor?.ControllerTypeInfo?.Assembly;
            switch (Classify(assembly, _paths?.PluginsPath))
            {
                case Origin.Homestead:
                    return null;

                case Origin.Plugin:
                {
                    var plugin = PluginOf(assembly, _plugins?.Plugins);
                    if (plugin != null && (config?.RestrictedWritablePlugins ?? new List<Guid>()).Contains(plugin.Id)) return null;
                    // 1.1.2: a Seerr request through Jellyfin Enhanced, and only
                    // that, when the administrator allows Restricted profiles to request.
                    if (config?.RestrictedMayRequest == true && IsSeerrRequest(context.HttpContext.Request.Method, context.HttpContext.Request.Path.Value)) return null;
                    // 1.1.3: a read made as a POST, on the caller's own id.
                    if (IsReadOnlyPluginPost(context.HttpContext.Request.Method, context.HttpContext.Request.Path.Value, caller)) return null;
                    return plugin?.Name ?? assembly?.GetName().Name ?? "a plugin";
                }

                default:
                {
                    var controller = descriptor?.ControllerTypeInfo?.FullName;
                    var action = descriptor?.ActionName;
                    if (!IsCoreWrite(controller, action)) return "Jellyfin";
                    if (action == "UpdateDisplayPreferences")
                    {
                        context.ActionArguments.TryGetValue("displayPreferencesId", out var id);
                        return DisplayPreferencesAllowed(id) ? null : "Jellyfin";
                    }

                    if (action == "UpdateUserConfiguration" || action == "UpdateUserConfigurationLegacy")
                    {
                        context.ActionArguments.TryGetValue("userConfig", out var incoming);
                        var target = context.ActionArguments.TryGetValue("userId", out var u) && u is Guid g && g != Guid.Empty ? g : caller;
                        if (target != caller) return "Jellyfin";
                        UserConfiguration? current = null;
                        try
                        {
                            var user = _users.GetUserById(target);
                            current = user == null ? null : _users.GetUserDto(user, string.Empty)?.Configuration;
                        }
                        catch (Exception)
                        {
                            current = null;
                        }

                        var merged = MergeConfiguration(current, incoming as UserConfiguration, out var ignored);
                        if (merged == null) return "Jellyfin";
                        context.ActionArguments["userConfig"] = merged;
                        if (ignored.Count > 0)
                        {
                            _logger.LogDebug(
                                "Homestead: a Restricted profile's settings save kept only its subtitle, audio and auto-play fields; ignored {Fields}.",
                                string.Join(", ", ignored));
                        }

                        return null;
                    }

                    if (RemoteControlCommands.Contains(action))
                    {
                        return RemoteTargetIsOwn(context, caller) ? null : "Jellyfin";
                    }

                    return null;
                }
            }
        }

        /// <summary>
        /// True when <paramref name="context"/> is one of Jellyfin's remote-control actions
        /// (<see cref="RemoteControlCommands"/>).
        /// </summary>
        internal static bool IsRemoteControl(ActionExecutingContext context)
        {
            var descriptor = context.ActionDescriptor as ControllerActionDescriptor;
            return descriptor?.ControllerTypeInfo?.FullName == CoreControllers + "SessionController"
                && descriptor.ActionName != null && RemoteControlCommands.Contains(descriptor.ActionName)
                && Classify(descriptor.ControllerTypeInfo.Assembly, null) == Origin.Jellyfin;
        }

        /// <summary>True when the session a remote-control action names belongs to <paramref name="caller"/>.</summary>
        internal bool RemoteTargetIsOwn(ActionExecutingContext context, Guid caller)
        {
            context.ActionArguments.TryGetValue("sessionId", out var sid);
            var session = sid is string id && _sessions != null
                ? _sessions.Sessions?.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.Ordinal))
                : null;
            return session != null && session.UserId == caller;
        }

        /// <inheritdoc />
        public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
        {
            // Reads never come here: the cheap check first, on every request. A managed session
            // in use counts as used, reads included (only while any is open).
            if (IsRead(context.HttpContext.Request.Method))
            {
                if (ManagedSessions.Count > 0)
                {
                    ManagedSessions.Touch(context.HttpContext.User?.FindFirst("Jellyfin-Token")?.Value, DateTime.UtcNow);
                }

                await next().ConfigureAwait(false);
                return;
            }

            var value = context.HttpContext.User?.FindFirst("Jellyfin-UserId")?.Value;
            if (!Guid.TryParse(value, out var caller) || caller == Guid.Empty)
            {
                await next().ConfigureAwait(false);
                return;
            }

            var config = ProfilesBaseController.ReadConfigSnapshot();
            var row = RestrictedRow(config?.Mappings, caller);
            if (row == null)
            {
                await next().ConfigureAwait(false);
                return;
            }

            // "Change Kids' settings": a managed session of this profile changes what any
            // ordinary account can. An expired one is just the profile again.
            var token = context.HttpContext.User?.FindFirst("Jellyfin-Token")?.Value;
            var managed = ManagedSessions.Use(token, caller, DateTime.UtcNow, out var ended);
            if (ended != null && _sessions != null)
            {
                // Expired, or not this profile's: signed out, and this request is the profile's.
                _ = ManagedSessions.SignOutAsync(_sessions, _devices, new[] { ended.DeviceId }, _logger);
            }

            string? owner;
            if (managed != null && managed.MainId == row.MasterUserId)
            {
                // A managed session changes settings; it never gains remote control of anyone
                // else's sessions (owner, 7 Dec): those stay the profile's own only.
                if (!IsRemoteControl(context) || RemoteTargetIsOwn(context, caller))
                {
                    await next().ConfigureAwait(false);
                    return;
                }

                owner = "Jellyfin";
            }
            else
            {
                owner = Decide(context, caller, config);
            }

            if (owner == null)
            {
                await next().ConfigureAwait(false);
                return;
            }

            var descriptor = context.ActionDescriptor as ControllerActionDescriptor;
            _logger.LogWarning(
                "Homestead: refused {Method} {Path} for Restricted profile {UserId} ({Owner}: {Controller}.{Action}). Ask the main account, or allow the plugin on Homestead's settings page.",
                context.HttpContext.Request.Method,
                context.HttpContext.Request.Path.Value,
                caller,
                owner,
                descriptor?.ControllerTypeInfo?.Name,
                descriptor?.ActionName);
            context.HttpContext.Response.Headers["X-Homestead-Refusal"] = RefusalCode;
            context.Result = new ObjectResult(new Models.RestrictedRefusal { Error = RefusalCode, Message = Refusal })
            {
                StatusCode = StatusCodes.Status403Forbidden,
            };
        }

        /// <summary>
        /// Start-up check: every action on <see cref="CoreWrites"/> still exists in the running
        /// Jellyfin. A missing one is refused for Restricted profiles (it fails closed), which
        /// would stop playback or reporting, so it is logged loudly.
        /// </summary>
        internal static IReadOnlyList<string> MissingCoreWrites(Assembly? api)
        {
            var missing = new List<string>();
            if (api == null)
            {
                missing.Add("assembly Jellyfin.Api");
                return missing;
            }

            foreach (var (controller, actions) in CoreWrites)
            {
                var type = api.GetType(controller, false);
                if (type == null)
                {
                    missing.Add(controller);
                    continue;
                }

                foreach (var action in actions.Where(a => a != "*"))
                {
                    if (!type.GetMethods(BindingFlags.Public | BindingFlags.Instance).Any(m => m.Name == action))
                    {
                        missing.Add(type.Name + "." + action);
                    }
                }
            }

            return missing;
        }
    }
}
