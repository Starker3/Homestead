using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Plugin.Homestead.Configuration;
using Jellyfin.Plugin.Homestead.LibraryArt;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Devices;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Homestead.Controllers
{
    /// <summary>
    /// the settings page's "Library pictures" tab. Administrators only: each
    /// library's safe picture per level and its source title, Regenerate, and "never use this title".
    /// </summary>
    [Route("plugins/homestead")]
    public class LibraryArtController : ProfilesBaseController
    {
        private readonly SafeArtHost _art;

        public LibraryArtController(
            IUserManager userManager,
            ISessionManager sessionManager,
            IDeviceManager deviceManager,
            ILibraryManager libraryManager,
            INetworkManager networkManager,
            ILogger<LibraryArtController> logger,
            SafeArtHost art)
            : base(userManager, sessionManager, deviceManager, libraryManager, networkManager, logger)
        {
            _art = art;
        }

        /// <summary>Request body of <c>admin/library-art/regenerate</c>.</summary>
        public class RegenerateRequest
        {
            /// <summary>One library; null for all of them.</summary>
            public Guid? LibraryId { get; set; }
        }

        /// <summary>Request body of <c>admin/library-art/skip</c>.</summary>
        public class SkipRequest
        {
            public Guid TitleId { get; set; }

            /// <summary>True: never use it; false: use it again.</summary>
            public bool Skip { get; set; } = true;
        }

        [HttpGet("admin/library-art")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        public ActionResult GetLibraryArt()
        {
            var adminError = RequireAdministrator("view library pictures");
            if (adminError != null) return adminError;
            var config = Plugin.Instance?.Configuration;
            if (config == null) return BadRequest("Plugin configuration missing.");

            Dictionary<Guid, string> names;
            List<Guid> skipped;
            lock (ConfigLock)
            {
                names = config.Mappings.GroupBy(m => m.ProfileUserId).ToDictionary(g => g.Key, g => g.First().ProfileName ?? string.Empty);
                skipped = (config.SafeLibraryArtSkippedTitles ?? new List<Guid>()).ToList();
            }

            var levels = SafeArtAdmin.LevelSummaries(_userManager.GetUsers()
                .Select(u => (u, names.TryGetValue(u.Id, out var n) && !string.IsNullOrWhiteSpace(n) ? n : u.Username)));
            var service = _art.Service;
            var entries = service.Store.All();
            var libraries = _libraryManager.GetUserRootFolder().Children.OfType<MediaBrowser.Controller.Entities.CollectionFolder>()
                .Select(f => new
                {
                    id = f.Id.ToString("N"),
                    name = f.Name,
                    textOnly = SafeArtService.TextOnlyTypes.Contains(f.CollectionType?.ToString() ?? string.Empty),
                    pictures = levels.Select(l => entries.FirstOrDefault(e => e.LibraryId == f.Id && e.Level == l.Key))
                        .Where(e => e != null)
                        .Select(e => new
                        {
                            level = e!.Level,
                            hash = e.Hash,
                            text = e.Text,
                            sourceId = e.SourceId?.ToString("N"),
                            sourceName = e.SourceId.HasValue ? NameOf(e.SourceId.Value) : null,
                            createdUtc = e.CreatedUtc,
                        }).ToList(),
                }).ToList();

            return Ok(new
            {
                enabled = SafeArtHost.Enabled,
                reason = SafeArtHost.DisabledReason,
                levels = levels.Select(l => new { key = l.Key, ageLimit = l.AgeLimit, accounts = l.Accounts, blockedTags = l.BlockedTags, allowedTags = l.AllowedTags }),
                libraries,
                skipped = skipped.Select(id => new { id = id.ToString("N"), name = NameOf(id) ?? id.ToString("N") }),
            });
        }

        [HttpPost("admin/library-art/regenerate")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        public async Task<ActionResult> RegenerateLibraryArt([FromBody] RegenerateRequest? request)
        {
            var adminError = RequireAdministrator("remake library pictures");
            if (adminError != null) return adminError;
            if (!SafeArtHost.Enabled) return BadRequest("Safe library pictures are off: " + SafeArtHost.DisabledReason);
            var made = await Task.Run(() => _art.Service.Refresh(true, HttpContext.RequestAborted, request?.LibraryId)).ConfigureAwait(false);
            _logger.LogInformation("Homestead: an administrator remade {Count} safe library picture(s).", made);
            return Ok(new { made });
        }

        [HttpPost("admin/library-art/skip")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        public async Task<ActionResult> SkipLibraryArtTitle([FromBody] SkipRequest? request)
        {
            var adminError = RequireAdministrator("change which titles library pictures use");
            if (adminError != null) return adminError;
            if (request == null || request.TitleId == Guid.Empty) return BadRequest("Which title?");
            var config = Plugin.Instance?.Configuration;
            if (config == null) return BadRequest("Plugin configuration missing.");

            bool changed;
            lock (ConfigLock)
            {
                config.SafeLibraryArtSkippedTitles ??= new List<Guid>();
                changed = SafeArtAdmin.SetSkipped(config.SafeLibraryArtSkippedTitles, request.TitleId, request.Skip);
                if (changed) Plugin.Instance?.SaveConfiguration();
            }

            var remade = request.Skip && changed && SafeArtHost.Enabled
                ? await Task.Run(() => _art.Service.RemakeFrom(request.TitleId)).ConfigureAwait(false)
                : 0;
            return Ok(new { changed, remade });
        }

        private string? NameOf(Guid id)
        {
            try
            {
                return _libraryManager.GetItemById(id)?.Name;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}
