using System.Net;
using System.Security.Claims;
using System.Text.Json;
using K_Sweet_Kreations_Co_Backend_API.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Svix;

namespace K_Sweet_Kreations_Co_Backend_API.Controllers;
[ApiController, Route("api/stitch")]
public class StitchController(StitchPayments payments, WebsiteService website, IConfiguration configuration, CheckoutReturnStore? returns = null, K_Sweet_Kreations_Co_Backend_API.Data.ApplicationDbContext? db = null, Microsoft.AspNetCore.DataProtection.IDataProtectionProvider? protection = null) : ControllerBase
{
    [HttpGet("availability"), AllowAnonymous]
    public IActionResult Availability() => Ok(new { enabled = payments.Enabled, testMode = true, methods = payments.AvailableMethods });

    private async Task Access(int id)
    {
        if (User.Identity?.IsAuthenticated == true && (!User.IsInRole("Customer") || string.IsNullOrEmpty(Request.Headers["X-Tracking-Code"])))
        {
            if (!User.IsInRole("Customer")) throw new WebsiteException(403, "Only customers can pay for orders.");
            await website.Order(id, int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!), false);
        }
        else
        {
            if (Request.Cookies.ContainsKey("ksk_session")) throw new WebsiteException(401, "Your session expired. Sign in again.");
            var hash = GuestEmailAccess.Resolve(Request.Headers["X-Tracking-Code"].ToString(), protection) ?? throw new WebsiteException(404, "Order not found.");
            await website.GuestOrder(id, hash);
        }
    }
    [HttpPost("orders/{id:int}/checkout"), AllowAnonymous, EnableRateLimiting("identity")]
    public async Task<IActionResult> Checkout(int id, [FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] StitchMethodDto? dto = null)
    {
        await Access(id);
        var customer = User.Identity?.IsAuthenticated == true && string.IsNullOrEmpty(Request.Headers["X-Tracking-Code"]) ? int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!) : (int?)null;
        var code = customer.HasValue ? null : Request.Headers["X-Tracking-Code"].ToString();
        returns?.Remember(HttpContext, id, customer, code);
        return Ok(await payments.Start(id, dto?.Method ?? "CARD"));
    }
    [HttpGet("orders/{id:int}"), AllowAnonymous, EnableRateLimiting("identity")]
    public async Task<IActionResult> Order(int id) {
        await Access(id);
        var customer = User.Identity?.IsAuthenticated == true && string.IsNullOrEmpty(Request.Headers["X-Tracking-Code"]) ? int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!) : (int?)null;
        returns?.Remember(HttpContext, id, customer, customer.HasValue ? null : Request.Headers["X-Tracking-Code"].ToString());
        return Ok(await website.PaymentOrder(id));
    }

    [HttpGet("return-context"), AllowAnonymous]
    public async Task<IActionResult> ReturnContext([FromQuery] int? orderId)
    {
        var choices = new List<object>();
        foreach (var saved in returns?.Read(HttpContext, orderId) ?? [])
        {
            try
            {
                K_Sweet_Kreations_Co_Backend_API.Models.CustomerOrder order;
                if (saved.CustomerId.HasValue)
                {
                    if (User.Identity?.IsAuthenticated != true || !User.IsInRole("Customer") || User.FindFirstValue(ClaimTypes.NameIdentifier) != saved.CustomerId.ToString()) continue;
                    order = await website.Order(saved.OrderId, saved.CustomerId.Value, false);
                }
                else
                {
                    var hash = GuestEmailAccess.Resolve(saved.Code, protection);
                    if (hash == null) continue;
                    order = await website.GuestOrder(saved.OrderId, hash);
                }
                var segment = saved.Code == null ? "account" : Uri.EscapeDataString(saved.Code);
                choices.Add(new { orderId = order.OrderId, reference = WebsiteService.Reference(order.OrderId),
                    paymentPath = $"pay/{order.OrderId}/{segment}/return", orderPath = saved.Code == null ? "tracking" : $"track/{Uri.EscapeDataString(saved.Code)}" });
            }
            catch (WebsiteException e) when (e.Status == 404) { }
        }
        return Ok(new { choices });
    }
    [HttpGet("requests/{id:int}/order"), AllowAnonymous]
    public async Task<IActionResult> QuoteOrder(int id)
    {
        if (User.Identity?.IsAuthenticated == true && (!User.IsInRole("Customer") || string.IsNullOrEmpty(Request.Headers["X-Tracking-Code"])))
        {
            if (!User.IsInRole("Customer")) return Forbid();
            await website.Request(id, int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!), false);
        }
        else
        {
            if (Request.Cookies.ContainsKey("ksk_session")) return Unauthorized();
            var hash = GuestEmailAccess.Resolve(Request.Headers["X-Tracking-Code"].ToString(), protection) ?? throw new WebsiteException(404, "Request not found.");
            await website.GuestRequest(id, hash);
        }
        var order = db == null ? null : await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.FirstOrDefaultAsync(db.CustomerOrders.Where(o => o.RequestId == id));
        return order == null ? NotFound() : Ok(new { orderId = order.OrderId });
    }
    [HttpPost("orders/{id:int}/check"), AllowAnonymous, EnableRateLimiting("identity")]
    public async Task<IActionResult> Check(int id) { await Access(id); return Ok(await payments.Check(id)); }
    [HttpPost("orders/{id:int}/cancel"), AllowAnonymous, EnableRateLimiting("identity")]
    public async Task<IActionResult> Cancel(int id) { await Access(id); return Ok(await payments.Check(id, cancel: true)); }

    [HttpPost("team/orders/{id:int}/cancel"), Authorize(Roles = "Admin")]
    public async Task<IActionResult> TeamCancel(int id) => Ok(await payments.Check(id, cancel: true));

    [HttpPost("webhook"), AllowAnonymous, RequestSizeLimit(65536)]
    public async Task<IActionResult> Webhook()
    {
        var secret = configuration["Stitch:WebhookSecret"];
        if (!payments.Enabled || string.IsNullOrWhiteSpace(secret)) return StatusCode(503);
        using var reader = new StreamReader(Request.Body);
        var raw = await reader.ReadToEndAsync();
        var headers = new WebHeaderCollection();
        foreach (var key in new[] { "svix-id", "svix-timestamp", "svix-signature" }) headers.Set(key, Request.Headers[key].ToString());
        try { new Webhook(secret).Verify(raw, headers); }
        catch (Exception) { return Unauthorized(); }
        try { await payments.Webhook(JsonSerializer.Deserialize<JsonElement>(raw), Request.Headers["svix-id"].ToString()); }
        catch (JsonException) { return BadRequest(); }
        catch (KeyNotFoundException) { return BadRequest(); }
        return NoContent();
    }
}

public class StitchMethodDto { [System.ComponentModel.DataAnnotations.Required] public string Method { get; set; } = "CARD"; }
