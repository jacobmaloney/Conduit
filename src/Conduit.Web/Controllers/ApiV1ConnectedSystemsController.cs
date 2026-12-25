using System;
using System.Threading;
using System.Threading.Tasks;
using Conduit.Core.Services;
using Conduit.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Conduit.Web.Controllers;

/// <summary>
/// CONDUIT-CREDENTIAL-EXPIRY-01: GET /api/v1/connected-systems. The connected systems with when each stored
/// credential was last saved and, for an Entra connection, when its client secret stops working. Read only, and
/// only for a token with authority over every connection: the list names all of them.
/// </summary>
[ApiController]
[Route("api/v1")]
[Authorize]
[EnableRateLimiting("scim")]
public sealed class ApiV1ConnectedSystemsController(ConnectedSystemStandingService standing, ITenantContext tenantContext) : ControllerBase
{
    [HttpGet("connected-systems")]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        // An API token only, as the source browser's list: a signed-in browser session is not what this is for.
        if (User.Identity?.AuthenticationType != "ApiToken") return Forbid();
        if (!tenantContext.IsAdmin)
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "This list needs a token with authority over every connection." });
        return Ok(await standing.ListAsync(DateTimeOffset.UtcNow, ct));
    }
}
