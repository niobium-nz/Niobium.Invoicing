using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;

namespace Niobium.Invoicing.Server
{
    /// <summary>
    /// Declares Functions routes intercepted by Niobium access-token and resource-token middleware.
    /// </summary>
    public class Placeholder
    {
        /// <summary>
        /// Exposes the application-token route for the shared Identity exchange.
        /// </summary>
        /// <param name="req">Incoming Functions HTTP request.</param>
        /// <returns>A failure response if the token middleware did not handle the route.</returns>
        /// <remarks>
        /// Token issuance belongs to the shared Platform.Identity middleware, not this method.
        /// </remarks>
        [Function(nameof(Auth))]
        public IActionResult Auth([HttpTrigger(AuthorizationLevel.Anonymous, "get", "post", Route = Niobium.Identity.Constants.DefaultAccessTokenEndpoint)] HttpRequest req)
        {
            req.HttpContext.Response.Headers.CacheControl = "no-store";
            return new StatusCodeResult(StatusCodes.Status503ServiceUnavailable);
        }

        /// <summary>
        /// Exposes the default resource-token route for interception by Niobium middleware.
        /// </summary>
        /// <param name="req">Incoming Functions HTTP request.</param>
        /// <returns>An empty 200 fallback if middleware does not handle the request.</returns>
        /// <remarks>
        /// SAS issuance and authorization belong to ResourceTokenMiddleware and resource controls.
        /// </remarks>
        [Function(nameof(RSAS))]
        public IActionResult RSAS([HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = Niobium.Identity.Constants.DefaultResourceTokenEndpoint)] HttpRequest req)
        {
            return new OkResult();
        }
    }
}
