using System.Data;
using System.Text.Json;
using K_Sweet_Kreations_Co_Backend_API.Data;
using K_Sweet_Kreations_Co_Backend_API.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Data.SqlClient;

namespace K_Sweet_Kreations_Co_Backend_API.Services;

public class StitchPayments(ApplicationDbContext db, StitchClient client, IConfiguration config, IWebHostEnvironment environment, IHttpContextAccessor? contextAccessor = null)
{
    public bool Enabled
    {
        get
        {
            if (!config.GetValue<bool>("Stitch:Enabled") || !(config["Stitch:ClientId"] ?? "").StartsWith("test-", StringComparison.Ordinal)
                || string.IsNullOrWhiteSpace(config["Stitch:ClientSecret"])) return false;
            if (environment.IsEnvironment("Testing")) return true;
            if (config.GetValue<bool>("Stitch:AllowHostedSandbox") && config.GetValue<bool>("Website:TestMode"))
            {
                // A publicly hosted test store must opt in explicitly and return to its own HTTPS origin.
                if (!Uri.TryCreate(config["Website:PublicUrl"], UriKind.Absolute, out var site) || site.Scheme != "https" || site.IsLoopback ||
                    !Uri.TryCreate(config["Stitch:ReturnUrl"], UriKind.Absolute, out var callback) || callback.Scheme != "https" ||
                    !string.IsNullOrEmpty(site.UserInfo) || !string.IsNullOrEmpty(callback.UserInfo) ||
                    site.GetLeftPart(UriPartial.Authority) != callback.GetLeftPart(UriPartial.Authority) ||
                    callback.AbsolutePath != "/payment-return" || callback.Query.Length > 0 || callback.Fragment.Length > 0)
                    return false;
                return true;
            }
            if (!environment.IsDevelopment()) return false;
            if (config.GetValue<bool>("LocalPreview:Enabled") && config["Database:Provider"] == "SQLite" && config.GetValue<bool>("Website:TestMode"))
                return Uri.TryCreate(config["Stitch:ReturnUrl"], UriKind.Absolute, out var localReturn) && localReturn.IsLoopback && localReturn.AbsolutePath == "/payment-return" && localReturn.Query.Length == 0 && localReturn.Fragment.Length == 0;
            var source = new SqlConnectionStringBuilder(config.GetConnectionString("DefaultConnection")).DataSource;
            return source.Equals("localhost", StringComparison.OrdinalIgnoreCase) || source.StartsWith("localhost\\", StringComparison.OrdinalIgnoreCase)
                || source.StartsWith(".\\", StringComparison.OrdinalIgnoreCase) || source.StartsWith("(localdb)\\", StringComparison.OrdinalIgnoreCase);
        }
    }
    public string[] AvailableMethods => (config.GetSection("Stitch:PaymentMethods").Get<string[]>() ?? ["CARD"])
        .Where(m => m is "CARD" or "APPLE_PAY" or "GOOGLE_PAY").Distinct().ToArray();
    public static string Method(string reference)
    {
        var part = reference.Split('-').Last();
        return part.Length == 33 ? part[0] switch { 'C' => "CARD", 'A' => "APPLE_PAY", 'G' => "GOOGLE_PAY", _ => "AUTO" } : "AUTO";
    }
    private void RequireEnabled() { if (!Enabled) throw new WebsiteException(503, "Stitch sandbox payments are not configured for this store."); }
    public static long Cents(decimal amount) => checked((long)decimal.Round(amount * 100, 0, MidpointRounding.AwayFromZero));
    public static bool Active(string state) => state is "Creating" or "Pending" or "Uncertain";
    private string? CheckoutUrl(StitchCheckout checkout)
    {
        if (checkout.State != "Pending" || checkout.Url == null) return null;
        if (!Uri.TryCreate(config["Stitch:ReturnUrl"], UriKind.Absolute, out var callback)) return checkout.Url;
        var request = contextAccessor?.HttpContext?.Request;
        if (callback.IsLoopback && request != null && request.Host.Port == callback.Port && (request.Host.Host == "localhost" || request.Host.Host == "127.0.0.1"))
            callback = new UriBuilder(callback) { Host = request.Host.Host }.Uri;
        return Microsoft.AspNetCore.WebUtilities.QueryHelpers.AddQueryString(checkout.Url, "redirect_url", callback.AbsoluteUri);
    }
    private object View(StitchCheckout c) => new { id = c.Id, state = c.State, amount = c.Amount, checkoutUrl = CheckoutUrl(c), testMode = true, method = Method(c.Reference) };
    private static void CheckLink(StitchCheckout c, JsonElement link)
    {
        if (link.GetProperty("amount").GetInt64() != Cents(c.Amount) || link.GetProperty("merchantReference").GetString() != c.Reference)
            throw new WebsiteException(409, "Stitch payment details do not match this checkout. Contact the bakery.");
    }
    private static string ValidUrl(string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var url) || url.Scheme != "https" || url.Host != "express.stitch.money" || !string.IsNullOrEmpty(url.UserInfo))
            throw new WebsiteException(502, "Stitch returned an invalid checkout address.");
        return url.AbsoluteUri;
    }
    public async Task<object> Start(int orderId, string method = "CARD")
    {
        RequireEnabled();
        if (!AvailableMethods.Contains(method)) throw new WebsiteException(400, "Choose an available payment option.");
        StitchCheckout checkout;
        string payer;
        await using (var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable))
        {
            var order = await db.CustomerOrders.Include(o => o.Payments).FirstAsync(o => o.OrderId == orderId);
            if (order.OrderStatus is "Cancelled" or "Collected" || order.CollectionDateTime <= DateTime.UtcNow || order.CancelRequested) throw new WebsiteException(409, "This order needs bakery review before payment.");
            if (WebsiteRules.Paid(order) >= order.TotalAmount) throw new WebsiteException(409, "This order is already paid.");
            var existing = await db.StitchCheckouts.Where(c => c.OrderId == orderId && (c.State == "Creating" || c.State == "Pending" || c.State == "Uncertain")).FirstOrDefaultAsync();
            if (existing != null)
            {
                var previous = Method(existing.Reference);
                if (previous != "AUTO" && previous != method) throw new WebsiteException(409, "A payment is already open with another option. Check or cancel that checkout before changing payment options.");
                return View(existing);
            }
            if (order.CollectionDateTime <= DateTime.UtcNow || order.CancelRequested) throw new WebsiteException(409, "Contact the bakery to review collection or cancellation before paying.");
            var paid = WebsiteRules.Paid(order);
            if (order.OrderStatus is "Cancelled" or "Collected" || paid >= order.TotalAmount) throw new WebsiteException(409, "This order does not accept payments.");
            if (order.Payments.Any(p => p.PaymentStatus == "Pending")) throw new WebsiteException(409, "An EFT payment is awaiting verification.");
            var amount = order.QuotationId.HasValue && paid == 0 ? WebsiteRules.Deposit(order.TotalAmount) : order.TotalAmount - paid;
            if (amount < 1) throw new WebsiteException(400, "Stitch requires at least R1.00. Contact the bakery to settle this balance.");
            checkout = new StitchCheckout { OrderId = orderId, Amount = amount, Reference = $"KSK-{orderId}-{(method == "APPLE_PAY" ? "A" : method == "GOOGLE_PAY" ? "G" : "C")}{Guid.NewGuid():N}" };
            payer = string.IsNullOrWhiteSpace(order.ContactName) ? "Bakery customer" : order.ContactName.Trim();
            payer = payer.Length < 3 ? payer.PadRight(3, '.') : payer[..Math.Min(40, payer.Length)];
            db.StitchCheckouts.Add(checkout);
            try { await db.SaveChangesAsync(); } catch (DbUpdateException) { throw new WebsiteException(409, "A checkout is already being prepared. Refresh the order."); }
            await tx.CommitAsync();
        }
        try
        {
            var root = await client.Send(HttpMethod.Post, "/api/v1/payment-links", new { amount = Cents(checkout.Amount), payerName = payer,
                merchantReference = checkout.Reference, allowedPaymentMethods = method == "CARD" ? new[] { "CARD" } : new[] { method, "CARD" } });
            var link = StitchClient.Payment(root);
            CheckLink(checkout, link);
            checkout.LinkId = link.GetProperty("id").GetString();
            checkout.Url = ValidUrl(link.GetProperty("link").GetString());
            checkout.State = "Pending";
            await db.SaveChangesAsync();
            return View(checkout);
        }
        catch (WebsiteException e) when (e is StitchRejectedException || e.Status == 429)
        {
            checkout.State = "Failed";
            await db.SaveChangesAsync();
            throw;
        }
        catch
        {
            checkout.State = "Uncertain";
            await db.SaveChangesAsync();
            throw;
        }
    }
    public async Task<object> Check(int orderId, bool cancel = false)
    {
        RequireEnabled();
        var checkout = await db.StitchCheckouts.Where(c => c.OrderId == orderId).OrderByDescending(c => c.Id).FirstOrDefaultAsync()
            ?? throw new WebsiteException(404, "No Stitch checkout exists for this order.");
        if (checkout.State == "Completed" || checkout.State == "Failed" && checkout.LinkId == null) return View(checkout);
        JsonElement link;
        if (checkout.LinkId == null)
        {
            var root = await client.Send(HttpMethod.Get, "/api/v1/payment-links?merchantReference=" + Uri.EscapeDataString(checkout.Reference));
            var matches = root.GetProperty("data").GetProperty("payments").EnumerateArray().Where(p => p.GetProperty("merchantReference").GetString() == checkout.Reference).ToList();
            if (matches.Count != 1) throw new WebsiteException(409, "The checkout is not yet reconciled. Try checking again shortly; do not create another payment.");
            link = matches[0];
            CheckLink(checkout, link);
            checkout.LinkId = link.GetProperty("id").GetString();
            checkout.Url = ValidUrl(link.GetProperty("link").GetString());
            await db.SaveChangesAsync();
        }
        else link = StitchClient.Payment(await client.Send(HttpMethod.Get, "/api/v1/payment-links/" + Uri.EscapeDataString(checkout.LinkId)));
        if (cancel && link.GetProperty("status").GetString() == "PENDING")
            link = StitchClient.Payment(await client.Send(HttpMethod.Post, "/api/v1/payment-links/" + Uri.EscapeDataString(checkout.LinkId!) + "/cancel", new { }));
        await Apply(checkout, link, null);
        return View(checkout);
    }
    public async Task Webhook(JsonElement payload, string messageId)
    {
        RequireEnabled();
        if (payload.GetProperty("type").GetString() != "LINK" || payload.GetProperty("status").GetString() != "PAID") return;
        var linkId = payload.GetProperty("linkId").GetString();
        var checkout = await db.StitchCheckouts.FirstOrDefaultAsync(c => c.LinkId == linkId);
        if (checkout == null)
        {
            // Link creation may have timed out before its response reached us.
            var link = StitchClient.Payment(await client.Send(HttpMethod.Get, "/api/v1/payment-links/" + Uri.EscapeDataString(linkId ?? "")));
            var reference = link.GetProperty("merchantReference").GetString();
            checkout = await db.StitchCheckouts.FirstOrDefaultAsync(c => c.Reference == reference);
            if (checkout == null) return; // Another integration's test payment.
            checkout.LinkId = linkId;
        }
        if (checkout.State == "Completed") return;
        if (payload.GetProperty("amount").GetInt64() != Cents(checkout.Amount)) throw new WebsiteException(409, "Webhook amount does not match.");
        var verified = StitchClient.Payment(await client.Send(HttpMethod.Get, "/api/v1/payment-links/" + Uri.EscapeDataString(checkout.LinkId!)));
        if (verified.GetProperty("paymentId").GetString() != payload.GetProperty("id").GetString()) throw new WebsiteException(409, "Webhook payment does not match.");
        await Apply(checkout, verified, messageId);
    }
    private async Task Apply(StitchCheckout checkout, JsonElement link, string? messageId)
    {
        CheckLink(checkout, link);
        var status = link.GetProperty("status").GetString();
        if (status == "PAID")
        {
            var paymentId = link.GetProperty("paymentId").GetString() ?? throw new WebsiteException(502, "Stitch payment is not yet available.");
            var payment = StitchClient.Payment(await client.Send(HttpMethod.Get, "/api/v1/payment/" + Uri.EscapeDataString(paymentId)));
            if (payment.GetProperty("id").GetString() != paymentId || payment.GetProperty("amount").GetInt64() != Cents(checkout.Amount)
                || payment.GetProperty("status").GetString() is not ("PAID" or "SETTLED") || payment.GetProperty("type").GetString() != "LINK"
                || payment.GetProperty("merchantReference").GetString() != checkout.Reference)
                throw new WebsiteException(409, "Stitch has not confirmed the expected payment.");
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
            await db.Entry(checkout).ReloadAsync();
            if (checkout.State == "Completed") return;
            var order = await db.CustomerOrders.Include(o => o.Payments).Include(o => o.OrderStatusHistory).FirstAsync(o => o.OrderId == checkout.OrderId);
            if (order.OrderStatus == "Cancelled" || WebsiteRules.Paid(order) + checkout.Amount > order.TotalAmount)
                throw new WebsiteException(409, "Payment needs bakery review; the order is closed or its balance changed.");
            if (await db.StitchCheckouts.AnyAsync(c => c.ProviderPaymentId == paymentId && c.Id != checkout.Id)) throw new WebsiteException(409, "Stitch payment already allocated.");
            order.Payments.Add(new Payment { Amount = checkout.Amount, PaymentMethod = "Stitch test", PaymentStatus = "Completed",
                PaymentReference = checkout.Reference, PaidAt = DateTime.UtcNow });
            checkout.State = "Completed"; checkout.ProviderPaymentId = paymentId; checkout.MessageId = messageId;
            WebsiteService.History(order, "Stitch test payment confirmed", null);
            WebsiteService.ConfirmPaidOrder(order);
            await db.SaveChangesAsync(); await tx.CommitAsync();
        }
        else if (status is "CANCELLED" or "EXPIRED" or "PENDING")
        {
            // Never regress a payment completed by a concurrent webhook.
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
            await db.Entry(checkout).ReloadAsync();
            if (checkout.State != "Completed") { checkout.State = status == "PENDING" ? "Pending" : status == "CANCELLED" ? "Cancelled" : "Expired"; await db.SaveChangesAsync(); }
            await tx.CommitAsync();
        }
        else throw new WebsiteException(502, "Stitch returned an unknown payment status.");
    }
}
