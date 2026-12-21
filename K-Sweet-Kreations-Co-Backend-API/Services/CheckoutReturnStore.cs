using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
namespace K_Sweet_Kreations_Co_Backend_API.Services;

public record CheckoutReturn(int OrderId, int? CustomerId, string? Code, DateTime Expires);
public class CheckoutReturnStore(IDataProtectionProvider protection, IWebHostEnvironment environment)
{
    private readonly IDataProtector protector = protection.CreateProtector("KSweet.CheckoutReturn.v1");
    public void Remember(HttpContext context, int orderId, int? customerId, string? code)
    {
        var expires = DateTime.UtcNow.AddDays(14);
        var value = protector.Protect(JsonSerializer.Serialize(new CheckoutReturn(orderId, customerId, code, expires)));
        context.Response.OnStarting(() => {
        context.Response.Cookies.Append("ksk_pay_" + orderId, value, new CookieOptions {
            HttpOnly = true, Secure = !environment.IsDevelopment() && !environment.IsEnvironment("Testing"),
            SameSite = SameSiteMode.Lax, Path = "/api/stitch", Expires = expires, IsEssential = true
        });
        return Task.CompletedTask;
        });
    }
    public IEnumerable<CheckoutReturn> Read(HttpContext context, int? orderId)
    {
        foreach (var cookie in context.Request.Cookies.Where(c => c.Key.StartsWith("ksk_pay_", StringComparison.Ordinal) && (!orderId.HasValue || c.Key == "ksk_pay_" + orderId)).OrderByDescending(c => c.Key.Length).ThenByDescending(c => c.Key).Take(10))
        {
            CheckoutReturn? data = null;
            try { data = JsonSerializer.Deserialize<CheckoutReturn>(protector.Unprotect(cookie.Value)); } catch { }
            if (data != null && data.Expires > DateTime.UtcNow && (!orderId.HasValue || data.OrderId == orderId)) yield return data;
        }
    }
}
