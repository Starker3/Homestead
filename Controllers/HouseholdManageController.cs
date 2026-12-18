using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Plugin.Homestead.Auth;
using Jellyfin.Plugin.Homestead.Configuration;
using Jellyfin.Plugin.Homestead.Models;
using MediaBrowser.Common.Net;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller.Devices;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Homestead.Controllers
{
    /// <summary>
    /// Homestead 1.1.1: "Change Kids' settings" and, for administrators, which
    /// plugins a Restricted profile may make changes through.
    /// </summary>
    [Route("plugins/homestead")]
    public class HouseholdManageController : ProfilesBaseController
    {
        internal const string NotRestrictedMessage = "Only a Restricted profile's settings are changed this way. A Full profile changes its own.";
        internal const string ManagerMessage = "Only the household's main account or a Full profile can change a profile's settings.";
        internal const string NotManagedMessage = "This isn't a session for changing a profile's settings.";
        internal const string ManageRefusalCode = "manage-not-allowed";

        private readonly IPluginManager? _plugins;

        public HouseholdManageController(
            IUserManager userManager,
            ISessionManager sessionManager,
            IDeviceManager deviceManager,
            ILibraryManager libraryManager,
            INetworkManager networkManager,
            ILogger<HouseholdManageController> logger,
            IPluginManager? plugins = null)
            : base(userManager, sessionManager, deviceManager, libraryManager, networkManager, logger)
        {
            _plugins = plugins;
        }

        private string? CallerToken()
        {
            var token = User?.FindFirst("Jellyfin-Token")?.Value;
            return string.IsNullOrEmpty(token) ? GetAuthorizationParameter("Token") : token;
        }

        /// <summary>
        /// Opens a managed session as a Restricted profile. The caller is the household's
        /// main account or one of its Full profiles; the household PIN is checked when the
        /// household has one, with its usual limits. Answers the session's token, which may change
        /// what any ordinary account can until it ends: on <c>manage/end</c>, after 15 minutes
        /// unused or 60 in any case.
        /// </summary>
        [HttpPost("manage/start")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
        public async Task<ActionResult<object>> StartManagedSession([FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] ManageSettingsRequest? request)
        {
            var callerVal = GetCurrentUserId();
            if (callerVal == null) return Unauthorized();
            var caller = callerVal.Value;

            var config = Plugin.Instance?.Configuration;
            if (config == null) return BadRequest("Plugin configuration missing.");

            Guid mainId;
            ProfileMapping? target;
            ProfileMapping? mainRow;
            lock (ConfigLock)
            {
                var rows = config.Mappings ?? new List<ProfileMapping>();
                var retired = config.RetiredProfileUserIds ?? new List<Guid>();
                var callerMain = HouseholdSwitch.MainOf(rows, retired, caller);
                if (callerMain is Guid profileMain)
                {
                    // A profile may do this only when it is Full.
                    if (rows.Where(m => m.ProfileUserId == caller).Any(m => ProfileTypes.Of(m) != ProfileTypes.Full))
                    {
                        return Refuse(ManagerMessage, ManageRefusalCode);
                    }

                    mainId = profileMain;
                }
                else if (HouseholdSwitch.IsHouseholdMember(rows, retired, caller))
                {
                    mainId = caller;
                }
                else
                {
                    return Refuse(ManagerMessage, ManageRefusalCode);
                }

                var targetId = request?.ProfileId ?? Guid.Empty;
                target = rows.FirstOrDefault(m => m.ProfileUserId == targetId && m.MasterUserId == mainId && targetId != mainId);
                if (target == null || retired.Contains(targetId))
                {
                    return NotFound("Profile not found.");
                }

                if (ProfileTypes.Of(target) != ProfileTypes.Restricted)
                {
                    return Refuse(NotRestrictedMessage, ManageRefusalCode);
                }

                mainRow = rows.FirstOrDefault(m => m.ProfileUserId == mainId && m.MasterUserId == mainId)
                    ?? rows.FirstOrDefault(m => m.ProfileUserId == mainId);
            }

            if (DisabledMainAccounts.IsOff(mainId) || MainAccountDisabled(_userManager, target))
            {
                return Refuse(DisabledMainAccounts.Refusal, DisabledMainAccounts.RefusalCode);
            }

            var key = "manage_" + caller.ToString("N");
            if (!RateLimiter.ManageSettings.TryBegin(key))
            {
                return TooManyAttempts(RateLimiter.ManageSettings, key, "Too many requests.");
            }

            // The household PIN, with the same allowance and answers as every other door to it.
            if (mainRow != null && !string.IsNullOrEmpty(mainRow.PinHash)
                && !VerifyMasterPinLimited(request?.HouseholdPin, mainRow, config, out var pinRefusal))
            {
                return pinRefusal!;
            }

            var user = _userManager.GetUserById(target.ProfileUserId);
            if (user == null) return NotFound("Profile not found.");
            if (_userManager.GetUserDto(user, string.Empty).Policy?.IsDisabled == true)
            {
                return BadRequest("This profile's account is turned off on the server.");
            }

            var deviceId = ManagedSessions.NewDeviceId();
            var client = GetAuthorizationParameter("Client");
            MediaBrowser.Controller.Authentication.AuthenticationResult session;
            try
            {
                session = await _sessionManager.AuthenticateDirect(new AuthenticationRequest
                {
                    UserId = user.Id,
                    Username = user.Username,
                    RemoteEndPoint = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "127.0.0.1",
                    App = string.IsNullOrEmpty(client) ? "Homestead" : client,
                    AppVersion = GetAuthorizationParameter("Version") ?? "1.0.0",
                    DeviceId = deviceId,
                    DeviceName = "Changing settings (Homestead)",
                }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Homestead: could not open a session to change profile {ProfileId}'s settings.", user.Id);
                return BadRequest("Couldn't open that profile's settings. Check the server log.");
            }

            var now = DateTime.UtcNow;
            ManagedSessions.Add(session.AccessToken, new ManagedSessions.Entry
            {
                ProfileId = user.Id,
                MainId = mainId,
                DeviceId = deviceId,
                Started = now,
                LastUsed = now,
                ReturnTokenKey = string.IsNullOrEmpty(CallerToken()) ? null : ManagedSessions.Key(CallerToken()!),
            });
            RateLimiter.ManageSettings.Reset(key);
            _logger.LogInformation(
                "Homestead: {Caller} opened a session to change Restricted profile {ProfileId}'s settings (ends after {Idle} minutes unused).",
                caller,
                user.Id,
                (int)ManagedSessions.IdleLimit.TotalMinutes);

            return Ok(new
            {
                AccessToken = session.AccessToken,
                UserId = user.Id.ToString("N"),
                ProfileName = target.ProfileName,
                IdleMinutes = (int)ManagedSessions.IdleLimit.TotalMinutes,
            });
        }

        /// <summary>Whether the caller's session is a managed one, and whose (for the web's bar).</summary>
        [HttpGet("manage/state")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        public ActionResult<object> GetManagedState()
        {
            var callerVal = GetCurrentUserId();
            if (callerVal == null) return Unauthorized();
            var entry = ManagedSessions.Peek(CallerToken());
            if (entry == null || entry.ProfileId != callerVal.Value || ManagedSessions.IsExpired(entry, DateTime.UtcNow))
            {
                return Ok(new { Managed = false });
            }

            var name = ReadConfigSnapshot()?.Mappings?.FirstOrDefault(m => m.ProfileUserId == entry.ProfileId)?.ProfileName;
            return Ok(new { Managed = true, ProfileName = name, ProfileId = entry.ProfileId.ToString("N") });
        }

        /// <summary>Ends the caller's managed session and signs its token out (Done).</summary>
        [HttpPost("manage/end")]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public async Task<ActionResult> EndManagedSession()
        {
            var callerVal = GetCurrentUserId();
            if (callerVal == null) return Unauthorized();
            var token = CallerToken();
            var entry = ManagedSessions.Peek(token);
            if (entry == null || entry.ProfileId != callerVal.Value) return NotFound(NotManagedMessage);

            ManagedSessions.Remove(token);
            await ManagedSessions.SignOutAsync(_sessionManager, _deviceManager, new[] { entry.DeviceId }, _logger).ConfigureAwait(false);

            // 1.1.11: Done goes back to the session that opened this one without a
            // PIN (owner, 8 Dec). 1.1.15 (code review): if the web had locked it, Done unlocks it for the
            // same window a PIN gives and keeps the lock, so the server locks it again by itself.
            if (!string.IsNullOrEmpty(entry.ReturnTokenKey)) MainSessionLocks.UnlockKey(entry.ReturnTokenKey, DateTime.UtcNow);
            _logger.LogInformation("Homestead: the session changing profile {ProfileId}'s settings ended (Done).", entry.ProfileId);
            return NoContent();
        }

        /// <summary>
        /// Every installed plugin (Homestead aside), and whether a Restricted profile may make
        /// changes through it. A plugin installed later is listed, switched off.
        /// </summary>
        [HttpGet("admin/restricted-plugins")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        public ActionResult<object> GetRestrictedPlugins()
        {
            var adminError = RequireAdministrator("change what Restricted profiles may do");
            if (adminError != null) return adminError;

            var allowed = ReadConfigSnapshot()?.RestrictedWritablePlugins ?? new List<Guid>();
            var self = Plugin.Instance?.Id ?? Guid.Empty;
            // Installed plugins only: Jellyfin's own built-in ones (TMDb, OMDb and the like) are
            // part of Jellyfin, and are classified as such by the guard.
            var pluginsPath = Plugin.Instance?.AppPaths?.PluginsPath;
            var list = (_plugins?.Plugins ?? Array.Empty<LocalPlugin>())
                .Where(p => p.Id != self)
                .Where(p => string.IsNullOrEmpty(pluginsPath) || (!string.IsNullOrEmpty(p.Path)
                    && System.IO.Path.GetFullPath(p.Path).StartsWith(System.IO.Path.GetFullPath(pluginsPath), StringComparison.OrdinalIgnoreCase)))
                .GroupBy(p => p.Id)
                .Select(g => g.OrderByDescending(p => p.Version).First())
                .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .Select(p => new { PluginId = p.Id, p.Name, Version = p.Version?.ToString(), Allowed = allowed.Contains(p.Id) })
                .ToList();
            return Ok(list);
        }

        /// <summary>
        /// 1.1.2: the installed plugins and whether a Restricted profile may make
        /// changes through each, for the household's main account or a Full profile (the Edit
        /// Profile form's "Extra menu items" says which items need changes allowed). Names only;
        /// changing the switches stays the administrator's.
        /// </summary>
        [HttpGet("household/plugins")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        public ActionResult<object> GetHouseholdPlugins()
        {
            var callerVal = GetCurrentUserId();
            if (callerVal == null) return Unauthorized();
            var caller = callerVal.Value;
            var snapshot = ReadConfigSnapshot();
            if (snapshot == null) return BadRequest("Plugin configuration missing.");
            var rows = snapshot.Mappings ?? new List<ProfileMapping>();
            var retired = snapshot.RetiredProfileUserIds ?? new List<Guid>();
            var isProfile = HouseholdSwitch.MainOf(rows, retired, caller) != null;
            var mayManage = isProfile
                ? rows.Where(m => m.ProfileUserId == caller).All(m => ProfileTypes.Of(m) == ProfileTypes.Full)
                : HouseholdSwitch.IsHouseholdMember(rows, retired, caller);
            if (!mayManage) return Refuse(ManagerMessage, ManageRefusalCode);

            var allowed = snapshot.RestrictedWritablePlugins ?? new List<Guid>();
            var self = Plugin.Instance?.Id ?? Guid.Empty;
            var pluginsPath = Plugin.Instance?.AppPaths?.PluginsPath;
            var list = (_plugins?.Plugins ?? Array.Empty<LocalPlugin>())
                .Where(p => p.Id != self)
                .Where(p => string.IsNullOrEmpty(pluginsPath) || (!string.IsNullOrEmpty(p.Path)
                    && System.IO.Path.GetFullPath(p.Path).StartsWith(System.IO.Path.GetFullPath(pluginsPath), StringComparison.OrdinalIgnoreCase)))
                .GroupBy(p => p.Id)
                .Select(g => g.OrderByDescending(p => p.Version).First())
                .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .Select(p => new { p.Name, ChangesAllowed = allowed.Contains(p.Id) })
                .ToList();
            return Ok(list);
        }

        /// <summary>Most items kept per household (1.1.3), the newest kept.</summary>
        internal const int MenuItemsPerHousehold = 60;

        /// <summary>1.1.7: Edit Profile lists only items a browser of the household saw in this many days.</summary>
        internal const int MenuItemsListedDays = 30;

        /// <summary>1.1.7: an item no browser of the household saw in this many days is removed.</summary>
        internal const int MenuItemsKeptDays = 90;

        /// <summary>1.1.7: a report of an item already stored saves its new LastSeen only when the
        /// stored one is at least this old, so a browser's page loads don't each rewrite the
        /// configuration.</summary>
        internal static readonly TimeSpan MenuItemSeenRefresh = TimeSpan.FromHours(12);

        /// <summary>
        /// 1.1.7 removes every household's items no browser has seen for
        /// <see cref="MenuItemsKeptDays"/> days. 1.1.9 (1.1.8 live, 8 Dec): never one with no
        /// LastSeen, which a server before 1.1.7 stored; <see cref="StampUnseenLearntMenuItems"/>
        /// gives those the time they were found instead (1.1.8 removed them all on its first start).
        /// A profile's allowed items are left alone: one whose item is gone stays allowed,
        /// harmless if its plugin comes back. Called with the configuration lock held; the caller
        /// saves. Returns how many went.
        /// </summary>
        internal static int PruneLearntMenuItems(PluginConfiguration config, DateTime nowUtc)
        {
            if (config.LearntMenuItems == null) return 0;
            var cutoff = nowUtc.AddDays(-MenuItemsKeptDays);
            return config.LearntMenuItems.RemoveAll(i => i == null || (i.LastSeen != default && i.LastSeen < cutoff));
        }

        /// <summary>
        /// 1.1.9: an item stored before 1.1.7 has no LastSeen. It is stamped with
        /// <paramref name="nowUtc"/> (when this server first found it) and kept, so an upgrade
        /// keeps the household's list: listed for 30 days, then pruned 90 days on unless a
        /// browser sees it again. Called with the configuration lock held; the caller saves.
        /// Returns how many were stamped.
        /// </summary>
        internal static int StampUnseenLearntMenuItems(PluginConfiguration config, DateTime nowUtc)
        {
            var stamped = 0;
            foreach (var i in config.LearntMenuItems ?? new List<LearntMenuItem>())
            {
                if (i == null || i.LastSeen != default) continue;
                i.LastSeen = nowUtc;
                stamped++;
            }

            return stamped;
        }

        /// <summary>
        /// The caller's household's main account when the caller may choose a Restricted profile's
        /// extra menu items (the main account or a Full profile, as for <c>household/plugins</c>),
        /// else null. 1.1.5 an account in no household that isn't an
        /// administrator is the main account of a household of one, as for <c>me/picture</c>.
        /// </summary>
        private Guid? MenuItemsHousehold(PluginConfiguration snapshot, Guid caller)
        {
            var rows = snapshot.Mappings ?? new List<ProfileMapping>();
            var retired = snapshot.RetiredProfileUserIds ?? new List<Guid>();
            var main = HouseholdSwitch.MainOf(rows, retired, caller);
            if (main != null)
                return rows.Where(m => m.ProfileUserId == caller).All(m => ProfileTypes.Of(m) == ProfileTypes.Full) ? main : null;
            if (HouseholdSwitch.IsHouseholdMember(rows, retired, caller)) return caller;
            return IsHouseholdOfOne(snapshot, caller) ? caller : null;
        }

        /// <summary>
        /// An item as stored, or null when it isn't one: a key the web makes (where, then an id,
        /// class or address; 1.1.5: also <c>tab:N</c>, a plugin's home tab, and <c>header:</c>),
        /// never Homestead's own elements (<c>jpf-</c>, <c>profiles-</c>), and
        /// plain text of a bounded length.
        /// </summary>
        internal static LearntMenuItem? CleanMenuItem(MenuItemSeen? seen, Guid main)
        {
            if (seen == null) return null;
            var key = (seen.Key ?? string.Empty).Trim();
            var keys = CleanMenuItemKeys(new[] { key });
            if (keys.Count == 0) return null;
            key = keys[0];
            var m = System.Text.RegularExpressions.Regex.Match(key, "^(menu|drawer|dropdown|tab|header):([#.]?)(.+)$");
            if (!m.Success) return null;
            if (m.Groups[2].Value.Length > 0 && (m.Groups[3].Value.StartsWith("jpf-", StringComparison.OrdinalIgnoreCase)
                || m.Groups[3].Value.StartsWith("profiles-", StringComparison.OrdinalIgnoreCase))) return null;
            // 1.1.7: Jellyfin's own home link ("#/", its logo and server name), which 1.1.5 learnt.
            if (IsJellyfinHomeKey(key)) return null;
            static string Text(string? v, int max)
            {
                var t = new string((v ?? string.Empty).Where(c => !char.IsControl(c)).ToArray()).Trim();
                return t.Length > max ? t.Substring(0, max) : t;
            }

            var name = Text(seen.Name, 80);
            if (name.Length == 0) return null;
            return new LearntMenuItem { MasterUserId = main, Key = key, Name = name, Plugin = Text(seen.Plugin, 60), Where = m.Groups[1].Value };
        }

        /// <summary>1.1.7: a key 1.1.5 made from Jellyfin's own home link (<c>header:#/</c>, <c>drawer:#/</c>).</summary>
        internal static bool IsJellyfinHomeKey(string? key)
            => System.Text.RegularExpressions.Regex.IsMatch(key ?? string.Empty, "^(header|drawer):#!?/$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        /// <summary>
        /// The plugin items the caller's household's browsers have seen (1.1.3), for
        /// Edit Profile's Extra menu items on any device: <c>[{ Key, Name, Plugin, Where, LastSeen }]</c>.
        /// 1.1.7: only those seen in the last 30 days. The main account or a Full profile.
        /// </summary>
        [HttpGet("household/menu-items")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        public ActionResult<object> GetHouseholdMenuItems()
        {
            var callerVal = GetCurrentUserId();
            if (callerVal == null) return Unauthorized();
            var snapshot = ReadConfigSnapshot();
            if (snapshot == null) return BadRequest("Plugin configuration missing.");
            var main = MenuItemsHousehold(snapshot, callerVal.Value);
            if (main == null) return Refuse(ManagerMessage, ManageRefusalCode);
            // 1.1.7: only what a browser of the household saw in the last 30 days. 1.1.9: one with no
            // LastSeen yet (stored before 1.1.7, not stamped yet) is listed.
            var since = DateTime.UtcNow.AddDays(-MenuItemsListedDays);
            var list = (snapshot.LearntMenuItems ?? new List<LearntMenuItem>())
                .Where(i => i != null && i.MasterUserId == main.Value && !IsJellyfinHomeKey(i.Key) && (i.LastSeen == default || i.LastSeen >= since))
                .Select(i => new { i.Key, i.Name, i.Plugin, i.Where, LastSeen = DateTime.SpecifyKind(i.LastSeen, DateTimeKind.Utc) })
                .ToList();
            return Ok(list);
        }

        /// <summary>
        /// Adds what this browser has seen to the household's list (1.1.3): new keys are added,
        /// a changed name or plugin is updated, nothing is removed. At most 60 per household, the
        /// newest kept. The main account or a Full profile; Homestead's own elements and keys the
        /// web doesn't make are dropped. Saved only when something changed. 1.1.7: each item's
        /// LastSeen is set (refreshed at most every 12 hours), and items not seen for 90 days are
        /// removed. Only the list changes: a household of one (an ordinary account in no household)
        /// keeps its items under its own id and never gains a Homestead row by browsing.
        /// </summary>
        [HttpPost("household/menu-items")]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
        public ActionResult ReportHouseholdMenuItems([FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] MenuItemsReport? report)
        {
            var callerVal = GetCurrentUserId();
            if (callerVal == null) return Unauthorized();
            var config = Plugin.Instance?.Configuration;
            if (config == null) return BadRequest("Plugin configuration missing.");
            var limitKey = "menu-items_" + callerVal.Value.ToString("N");
            if (!RateLimiter.MenuItemReports.TryBegin(limitKey))
                return TooManyAttempts(RateLimiter.MenuItemReports, limitKey, "Too many reports.");
            lock (ConfigLock)
            {
                var main = MenuItemsHousehold(config, callerVal.Value);
                if (main == null) return Refuse(ManagerMessage, ManageRefusalCode);
                config.LearntMenuItems ??= new List<LearntMenuItem>();
                var now = DateTime.UtcNow;
                var changed = StampUnseenLearntMenuItems(config, now) > 0;
                changed |= PruneLearntMenuItems(config, now) > 0;
                foreach (var seen in (report?.Items ?? new List<MenuItemSeen>()).Take(MenuItemsPerHousehold))
                {
                    var item = CleanMenuItem(seen, main.Value);
                    if (item == null) continue;
                    item.LastSeen = now;
                    var was = config.LearntMenuItems.FindIndex(i => i != null && i.MasterUserId == main.Value && string.Equals(i.Key, item.Key, StringComparison.Ordinal));
                    if (was >= 0)
                    {
                        var old = config.LearntMenuItems[was];
                        if (old.Name == item.Name && old.Plugin == item.Plugin && old.Where == item.Where)
                        {
                            if (now - old.LastSeen < MenuItemSeenRefresh) continue;
                            old.LastSeen = now;
                            changed = true;
                            continue;
                        }

                        config.LearntMenuItems.RemoveAt(was);
                    }

                    config.LearntMenuItems.Add(item);
                    changed = true;
                }

                var mine = config.LearntMenuItems.Where(i => i != null && i.MasterUserId == main.Value).ToList();
                if (mine.Count > MenuItemsPerHousehold)
                {
                    foreach (var drop in mine.Take(mine.Count - MenuItemsPerHousehold)) config.LearntMenuItems.Remove(drop);
                    changed = true;
                }

                if (changed) Plugin.Instance?.SaveConfiguration();
            }

            return NoContent();
        }

        /// <summary>
        /// 1.1.7 takes one item off the household's list, from Edit Profile's
        /// Extra menu items (Forget), for an item whose plugin is gone. A profile that has it
        /// allowed keeps it allowed. A browser that still sees the item reports it again. The main
        /// account or a Full profile; an item not on the list is already forgotten (204).
        /// </summary>
        [HttpPost("household/menu-items/forget")]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
        public ActionResult ForgetHouseholdMenuItem([FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] MenuItemForgetRequest? request)
        {
            var callerVal = GetCurrentUserId();
            if (callerVal == null) return Unauthorized();
            var config = Plugin.Instance?.Configuration;
            if (config == null) return BadRequest("Plugin configuration missing.");
            var key = (request?.Key ?? string.Empty).Trim();
            if (key.Length == 0 || key.Length > 200) return BadRequest("Say which item to forget.");
            var limitKey = "menu-forget_" + callerVal.Value.ToString("N");
            if (!RateLimiter.MenuItemReports.TryBegin(limitKey))
                return TooManyAttempts(RateLimiter.MenuItemReports, limitKey, "Too many changes.");
            lock (ConfigLock)
            {
                var main = MenuItemsHousehold(config, callerVal.Value);
                if (main == null) return Refuse(ManagerMessage, ManageRefusalCode);
                var removed = config.LearntMenuItems?.RemoveAll(i => i != null && i.MasterUserId == main.Value && string.Equals(i.Key, key, StringComparison.Ordinal)) ?? 0;
                if (removed > 0) Plugin.Instance?.SaveConfiguration();
            }

            return NoContent();
        }

        /// <summary>Allows or stops a Restricted profile making changes through one plugin.</summary>
        [HttpPost("admin/restricted-plugins")]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        public ActionResult SetRestrictedPlugin([FromBody] RestrictedPluginRequest request)
        {
            var adminError = RequireAdministrator("change what Restricted profiles may do");
            if (adminError != null) return adminError;
            if (request == null || request.PluginId == Guid.Empty) return BadRequest("No plugin was named.");

            var config = Plugin.Instance?.Configuration;
            if (config == null) return BadRequest("Plugin configuration missing.");
            lock (ConfigLock)
            {
                config.RestrictedWritablePlugins ??= new List<Guid>();
                config.RestrictedWritablePlugins.RemoveAll(id => id == request.PluginId);
                if (request.Allowed) config.RestrictedWritablePlugins.Add(request.PluginId);
                Plugin.Instance?.SaveConfiguration();
            }

            _logger.LogInformation(
                "Homestead: Restricted profiles {Allowed} make changes through plugin {PluginId}.",
                request.Allowed ? "may now" : "may no longer",
                request.PluginId);
            return NoContent();
        }
    }
}
