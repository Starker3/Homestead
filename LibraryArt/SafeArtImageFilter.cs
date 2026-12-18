using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Drawing;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Homestead.LibraryArt
{
    /// <summary>
    /// answers a request for a library's picture (Jellyfin's ImageController:
    /// <c>GetItemImage</c>, <c>GetItemImageByIndex</c>, <c>GetItemImage2</c>; GET and HEAD share
    /// those actions) as <see cref="SafeArtServing.Decide"/> says: a restricted account gets its
    /// level's safe picture, an <c>hs-</c> tag gets that picture, and a request that says nothing
    /// about who it is for gets the library's name on a dark tile. Everyone else, and every
    /// other item, gets Jellyfin's answer. Sizes and formats go through Jellyfin's own
    /// <see cref="IImageProcessor.ProcessImage"/>.
    /// </summary>
    public sealed class SafeArtImageFilter : IAsyncActionFilter
    {
        internal const string ImageControllerType = "Jellyfin.Api.Controllers.ImageController";

        internal static readonly IReadOnlyCollection<string> Actions = new[] { "GetItemImage", "GetItemImageByIndex", "GetItemImage2" };

        private readonly IUserManager _users;
        private readonly IImageProcessor _images;
        private readonly ILogger<SafeArtImageFilter> _logger;
        private readonly ISafeArtSource _art;

        public SafeArtImageFilter(IUserManager users, IImageProcessor images, ILogger<SafeArtImageFilter> logger, SafeArtHost safeArt)
            : this(users, images, logger, (ISafeArtSource)safeArt)
        {
        }

        internal SafeArtImageFilter(IUserManager users, IImageProcessor images, ILogger<SafeArtImageFilter> logger, ISafeArtSource art)
        {
            _users = users;
            _images = images;
            _logger = logger;
            _art = art;
        }

        /// <summary>
        /// The start-up check: Jellyfin's ImageController and its three item-image actions, with
        /// the arguments this filter reads, as in Jellyfin 12.4. Null when all is there; otherwise
        /// why not, and safe artwork stays off (no <c>hs-</c> tag is handed out that nothing
        /// would answer: Jellyfin would serve the real picture under it, cached for a year).
        /// </summary>
        internal static string? CheckImageRoutes()
        {
            var controller = AppDomain.CurrentDomain.GetAssemblies()
                .Select(a => a.GetType(ImageControllerType, false))
                .FirstOrDefault(t => t != null);
            if (controller == null) return "Jellyfin's ImageController isn't loaded";
            foreach (var name in Actions)
            {
                var method = controller.GetMethod(name);
                if (method == null) return "ImageController." + name + " is missing";
                var parameters = method.GetParameters().Select(p => p.Name).ToList();
                foreach (var needed in new[] { "itemId", "imageType", "tag" })
                {
                    if (!parameters.Contains(needed)) return "ImageController." + name + " has no " + needed;
                }
            }

            return null;
        }

        /// <inheritdoc />
        public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
        {
            if (!IsItemImageAction(context))
            {
                await next().ConfigureAwait(false);
                return;
            }

            TryArg(context, "tag", out string? tag);
            if (!_art.Enabled)
            {
                // an hs- address handed out before (safe artwork turned off
                // since) would get Jellyfin's real picture, cached for a year. Jellyfin's own
                // tags are never hs-. Read straight from the request too, ahead of the item id:
                // the check may have failed because Jellyfin renamed an argument.
                tag ??= context.RouteData.Values.TryGetValue("tag", out var routeTag) ? routeTag?.ToString() : null;
                if (string.IsNullOrEmpty(tag)) tag = context.HttpContext.Request.Query["tag"].ToString();
                if (SafeArtServing.HashOf(tag) != null)
                {
                    context.Result = new NotFoundResult();
                    return;
                }

                await next().ConfigureAwait(false);
                return;
            }

            if (!TryArg(context, "itemId", out Guid itemId))
            {
                await next().ConfigureAwait(false);
                return;
            }

            ArtLibrary? library;
            try
            {
                library = _art.Library(itemId);
            }
            catch (Exception ex)
            {
                // fail closed. Not knowing whether this is a library must not
                // hand out a library's real picture.
                _logger.LogWarning(ex, "Homestead: couldn't look up an image request's item; not answered.");
                context.Result = new NotFoundResult();
                return;
            }

            if (library == null)
            {
                await next().ConfigureAwait(false);
                return;
            }

            var (caller, user, level) = SafeArtCallers.Classify(context.HttpContext.User, _users, u => _art.LevelOf(u));

            // ImageController answers 404 for an item the account can't
            // see; a restricted account gets the same, not its safe picture of that library.
            if (caller == ArtCaller.Restricted && user != null)
            {
                bool visible;
                try
                {
                    visible = _art.CanSee(itemId, user);
                }
                catch (Exception)
                {
                    visible = false;
                }

                if (!visible)
                {
                    context.Result = new NotFoundResult();
                    return;
                }
            }

            var imageType = TryArg(context, "imageType", out ImageType type) ? type : ImageType.Primary;
            var index = TryArg(context, "imageIndex", out int boxedIndex) ? boxedIndex : TryArg(context, "imageIndex", out int? nullableIndex) && nullableIndex.HasValue ? nullableIndex.Value : 0;
            Func<string, bool> isJellyfinTag = t =>
            {
                try
                {
                    return _art.IsJellyfinTag(itemId, imageType, index, t);
                }
                catch (Exception)
                {
                    return false;
                }
            };

            if (imageType != ImageType.Primary)
            {
                // A library's other pictures: Jellyfin's for whoever gets Jellyfin's primary;
                // none for anyone else (the safe picture is a primary only).
                var asIs = SafeArtServing.Decide(tag, caller, level, h => _art.ByHash(h) != null, isJellyfinTag).Answer == ArtAnswer.Jellyfin;
                if (asIs)
                {
                    await next().ConfigureAwait(false);
                }
                else
                {
                    context.Result = new NotFoundResult();
                }

                return;
            }

            var decision = SafeArtServing.Decide(tag, caller, level, h => _art.ByHash(h) != null, isJellyfinTag);
            if (decision.Answer == ArtAnswer.Jellyfin)
            {
                await next().ConfigureAwait(false);
                return;
            }

            SafeArtEntry? entry = null;
            try
            {
                entry = decision.Answer switch
                {
                    ArtAnswer.Level => _art.ForLevel(library, decision.Level!),
                    ArtAnswer.Picture => _art.ByHash(decision.Hash!),
                    _ => _art.Text(library),
                };
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Homestead: couldn't find a safe picture for library {Library}.", library.Name);
            }

            var path = entry == null ? null : _art.FileOf(entry);
            if (entry == null || path == null || !File.Exists(path))
            {
                // Never Jellyfin's picture for someone it isn't for: a blank tile, as before 1.1.20.
                context.Result = new NotFoundResult();
                return;
            }

            context.Result = await Serve(context, library, itemId, entry, path, decision.Answer == ArtAnswer.Picture).ConfigureAwait(false);
        }

        private static bool IsItemImageAction(ActionExecutingContext context)
        {
            if (context.ActionDescriptor is not ControllerActionDescriptor action) return false;
            if (!string.Equals(action.ControllerName, "Image", StringComparison.Ordinal) || !Actions.Contains(action.ActionName)) return false;
            return action.ControllerTypeInfo == null || string.Equals(action.ControllerTypeInfo.FullName, ImageControllerType, StringComparison.Ordinal);
        }

        private async Task<IActionResult> Serve(ActionExecutingContext context, ArtLibrary library, Guid itemId, SafeArtEntry entry, string path, bool byTag)
        {
            var response = context.HttpContext.Response;
            var request = context.HttpContext.Request;
            var etag = "\"" + SafeArtServing.TagPrefix + entry.Hash + "\"";

            // An hs- address names one picture for good: a new picture is a new hash, a new URL.
            // A picture chosen by who asked has to be asked for again. Set only on an answer that
            // has the picture: a failure must not be cached for a year.
            void Caching()
            {
                response.Headers["Cache-Control"] = byTag ? "public, max-age=31536000, immutable" : "private, no-cache";
                response.Headers["ETag"] = etag;
                response.Headers["Vary"] = "Accept";
            }

            var ifNoneMatch = request.Headers["If-None-Match"].ToString();
            if (!string.IsNullOrEmpty(ifNoneMatch) && (ifNoneMatch == etag || ifNoneMatch == SafeArtServing.TagPrefix + entry.Hash))
            {
                Caching();
                return new StatusCodeResult(304);
            }

            TryArg(context, "maxWidth", out int? maxWidth);
            TryArg(context, "maxHeight", out int? maxHeight);
            TryArg(context, "width", out int? width);
            TryArg(context, "height", out int? height);
            TryArg(context, "fillWidth", out int? fillWidth);
            TryArg(context, "fillHeight", out int? fillHeight);
            TryArg(context, "quality", out int? quality);
            TryArg(context, "format", out ImageFormat? format);

            var item = (BaseItem?)null;
            try
            {
                item = (_art as SafeArtHost)?.LibraryManager.GetItemById(itemId);
            }
            catch (Exception)
            {
            }

            var options = new ImageProcessingOptions
            {
                Item = item,
                ItemId = itemId,
                ImageIndex = 0,
                Image = new ItemImageInfo { Path = path, Type = ImageType.Primary, DateModified = File.GetLastWriteTimeUtc(path), Width = JellyfinCollageMaker.Width, Height = JellyfinCollageMaker.Height },
                MaxWidth = maxWidth,
                MaxHeight = maxHeight,
                Width = width,
                Height = height,
                FillWidth = fillWidth,
                FillHeight = fillHeight,
                Quality = quality ?? 90,
                SupportedOutputFormats = format.HasValue ? new[] { format.Value } : Formats(request.Headers["Accept"].ToString()),
            };

            string file;
            string? mime;
            DateTime modified;
            try
            {
                (file, mime, modified) = await _images.ProcessImage(options).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidOperationException || ex is ArgumentException)
            {
                // A picture replaced (and its file removed) while it was being sent.
                _logger.LogDebug(ex, "Homestead: a safe library picture went while it was being sent.");
                response.Headers["Cache-Control"] = "no-store";
                return new NotFoundResult();
            }

            Caching();

            response.Headers["Last-Modified"] = modified.ToUniversalTime().ToString("r", CultureInfo.InvariantCulture);
            return new PhysicalFileResult(file, mime ?? "image/png");
        }

        /// <summary>As ImageController picks them: WebP when the client says it takes it, then JPEG and PNG.</summary>
        private static ImageFormat[] Formats(string accept)
        {
            var list = new List<ImageFormat>();
            if (accept.Contains("image/webp", StringComparison.OrdinalIgnoreCase)) list.Add(ImageFormat.Webp);
            list.Add(ImageFormat.Jpg);
            list.Add(ImageFormat.Png);
            return list.ToArray();
        }

        private static bool TryArg<T>(ActionExecutingContext context, string name, out T value)
        {
            if (context.ActionArguments.TryGetValue(name, out var raw) && raw is T typed)
            {
                value = typed;
                return true;
            }

            value = default!;
            return false;
        }
    }
}
