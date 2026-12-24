using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using K_Sweet_Kreations_Co_Backend_API.Data;
using K_Sweet_Kreations_Co_Backend_API.Models;
using K_Sweet_Kreations_Co_Backend_API.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace K_Sweet_Kreations_Co_Backend_API.Controllers;

public class GuestRecoveryDto
{
    [Required, EmailAddress, StringLength(150)] public string Email { get; set; } = "";
    [Required, StringLength(30)] public string Reference { get; set; } = "";
}
[ApiController, Route("api/website/guest/recover")]
public class GuestRecoveryController(ApplicationDbContext db, IConfiguration configuration, IDataProtectionProvider protection) : ControllerBase
{
    // Always use the same response for missing, account-owned and guest records.
    [HttpPost, AllowAnonymous, EnableRateLimiting("identity")]
    public async Task<IActionResult> Recover(GuestRecoveryDto dto)
    {
        var reply = new { message = "If these details match a guest order or request, a new private link will be emailed. Check your inbox and spam folder. You can request another link after ten minutes." };
        if (!configuration.GetValue<bool>("Brevo:Enabled")) return Ok(reply);
        var email = dto.Email.Trim().ToLowerInvariant();
        var match = Regex.Match(dto.Reference.Trim().ToUpperInvariant(), @"^(KSK|REQ)-([0-9]{1,10})$");
        if (!match.Success || !int.TryParse(match.Groups[2].Value, out var id)) return Ok(reply);
        string? hash = null;
        if (match.Groups[1].Value == "KSK") hash = await db.CustomerOrders.Where(o => o.OrderId == id && o.CustomerId == null && o.GuestEmail == email).Select(o => o.TrackingCodeHash).FirstOrDefaultAsync();
        else hash = await db.CustomCakeRequests.Where(r => r.CustomCakeRequestId == id && r.CustomerId == null && r.GuestEmail == email).Select(r => r.TrackingCodeHash).FirstOrDefaultAsync();
        if (hash == null) return Ok(reply);
        var origin = configuration["Brevo:WebsiteUrl"] ?? "";
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var site) || site.Scheme is not ("https" or "http") || site.UserInfo.Length > 0 || site.Fragment.Length > 0 || site.Query.Length > 0) return Ok(reply);
        var bucket = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 600;
        var key = "recovery/" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(email + "/" + match.Value))) + "/" + bucket + "/customer";
        if (await db.EmailDeliveries.AnyAsync(e => e.EventKey == key)) return Ok(reply);
        db.EmailDeliveries.Add(new EmailDelivery {
            EventKey = key, Recipient = email, Subject = (configuration.GetValue<bool>("Website:TestMode") ? "[TEST STORE] " : "") + "Your private order link",
            TextBody = "K Sweet Kreations Co.\n\nReference: " + match.Value + "\nUse this private link to view your order or quote and resume any outstanding payment. No account is needed. This link expires in 14 days; keep it private.\n\nView your order securely: " + GuestEmailAccess.Url(origin, hash, protection)
        });
        try { await db.SaveChangesAsync(); } catch (DbUpdateException) { /* Concurrent identical requests share one outbox event. */ }
        return Ok(reply);
    }
}
