using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Jellyfin.Plugin.Homestead.Controllers
{
    /// <summary>
    /// Answers a body over <see cref="ProfilesBaseController.PictureRequestLimit"/> with
    /// <c>413</c>.
    /// <para>
    /// <c>[RequestSizeLimit]</c> stops the read, but the exception it raises reaches Jellyfin's
    /// exception middleware, which answers <c>500</c>. A body that says its length is refused
    /// here before anything reads it; one that doesn't (chunked) is caught when the limit
    /// stops it. Either way the client gets <c>413</c> and a sentence.
    /// </para>
    /// </summary>
    [AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
    internal sealed class PictureBodyLimitAttribute : Attribute, IAsyncResourceFilter
    {
        internal const string Message = "That request is too large.";

        /// <summary>
        /// 1.1.10: a picture route (a profile's form, me/picture; library
        /// artwork until 1.1.19): a body that says its length is held to the picture budget at the
        /// administrator's picture quality (<see cref="ProfilesBaseController.CurrentPictureRequestBudget"/>),
        /// not 16 MB. The import and the avatar library keep 16 MB.
        /// </summary>
        public bool Picture { get; set; }

        /// <inheritdoc />
        public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
        {
            var limit = Picture ? System.Math.Min(ProfilesBaseController.CurrentPictureRequestBudget, ProfilesBaseController.PictureRequestLimit)
                : ProfilesBaseController.PictureRequestLimit;
            if (context.HttpContext.Request.ContentLength > limit)
            {
                context.Result = TooLarge();
                return;
            }

            ResourceExecutedContext executed;
            try
            {
                executed = await next().ConfigureAwait(false);
            }
            catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
            {
                // Too late to set a result through the pipeline: write the answer directly.
                if (!context.HttpContext.Response.HasStarted)
                {
                    context.HttpContext.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                    await context.HttpContext.Response.WriteAsync(Message).ConfigureAwait(false);
                }

                return;
            }

            if (!executed.ExceptionHandled
                && executed.Exception is BadHttpRequestException { StatusCode: StatusCodes.Status413PayloadTooLarge })
            {
                executed.Result = TooLarge();
                executed.ExceptionHandled = true;
            }
        }

        private static ObjectResult TooLarge() => new(Message) { StatusCode = StatusCodes.Status413PayloadTooLarge };
    }
}
