using K_Sweet_Kreations_Co_Backend_API.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace K_Sweet_Kreations_Co_Backend_API.Controllers;

[ApiController, Route("api/admin/deployment"), Authorize(Roles = "Admin")]
public class DeploymentController(BrevoEmailClient email) : ControllerBase
{
    // Verifies only the fixed provider sender-list endpoint. Never sends a message.
    [HttpPost("verify-email"), EnableRateLimiting("identity")]
    public async Task<IActionResult> VerifyEmail(CancellationToken cancellationToken) =>
        Ok(await email.VerifySender(cancellationToken));
}
