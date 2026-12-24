using K_Sweet_Kreations_Co_Backend_API.Data;
using K_Sweet_Kreations_Co_Backend_API.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace K_Sweet_Kreations_Co_Backend_API.Controllers;

[ApiController, Route("api/admin/local-emails"), Authorize(Roles = "Admin")]
public class LocalEmailPreviewController(ApplicationDbContext db, IConfiguration configuration, IWebHostEnvironment environment, BrevoEmailClient client) : ControllerBase
{
    [HttpGet("status")]
    public IActionResult Status()
    {
        if (!environment.IsDevelopment() || !configuration.GetValue<bool>("LocalPreview:Enabled")) return NotFound();
        return Ok(new { ready = client.Ready, sending = configuration.GetValue<bool>("LocalPreview:SendEmails"), from = configuration["LocalPreview:EmailSendingFrom"] });
    }
    [HttpGet]
    public async Task<IActionResult> List()
    {
        if (!environment.IsDevelopment() || !configuration.GetValue<bool>("LocalPreview:Enabled")) return NotFound();
        var emails = await db.EmailDeliveries.AsNoTracking().OrderByDescending(e => e.CreatedAt).Take(50).ToListAsync();
        return Ok(emails.Select(e => new { e.Id, e.Recipient, e.Subject, e.TextBody, e.CreatedAt, e.State, e.Attempts, e.LastError, html = BakeryEmailTemplate.Render(e, configuration) }));
    }
}
