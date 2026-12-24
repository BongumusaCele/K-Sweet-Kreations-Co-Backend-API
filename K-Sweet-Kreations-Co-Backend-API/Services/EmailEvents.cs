using System.Globalization;
using System.Net.Mail;
using K_Sweet_Kreations_Co_Backend_API.Data;
using K_Sweet_Kreations_Co_Backend_API.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace K_Sweet_Kreations_Co_Backend_API.Services;

public static class EmailEvents
{
    public static bool ValidAddress(string? value) => !string.IsNullOrWhiteSpace(value) &&
        MailAddress.TryCreate(value, out var address) && address.Address == value && value.Length <= 150;

    // Snapshot changes before EF accepts them; generate content after identity keys are assigned.
    public static List<Func<Task>> Capture(ApplicationDbContext db, IConfiguration config, Microsoft.AspNetCore.DataProtection.IDataProtectionProvider? protection = null)
    {
        var events = new List<Func<Task>>();
        var origin = config["Brevo:WebsiteUrl"]?.TrimEnd('/');
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
            !string.IsNullOrEmpty(uri.Fragment) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.UserInfo))
            throw new InvalidOperationException("Configure Brevo:WebsiteUrl before enabling email.");
        var business = config["Brevo:BusinessEmail"];
        if (!ValidAddress(business)) throw new InvalidOperationException("Configure Brevo:BusinessEmail before enabling email.");
        var za = CultureInfo.GetCultureInfo("en-ZA");
        string Money(decimal amount) => amount.ToString("C2", za);
        string Date(DateTime date) => date.AddHours(2).ToString("ddd, dd MMM yyyy 'at' HH:mm", CultureInfo.InvariantCulture) + " SAST";
        async Task<string?> Address(int? id, string? guest) => id.HasValue
            ? await db.UserAccounts.Where(u => u.UserId == id).Select(u => u.Email).FirstOrDefaultAsync() : guest;
        async Task Queue(string key, string? recipient, string subject, string body, bool team = false, string? guestHash = null)
        {
            if (!ValidAddress(recipient)) return;
            key += team ? "/business" : "/customer";
            if (await db.EmailDeliveries.AnyAsync(e => e.EventKey == key)) return;
            if (db.EmailDeliveries.Local.Any(e => e.EventKey == key)) return;
            var path = team ? "#account" : "#tracking";
            var privateUrl = !team ? GuestEmailAccess.Url(origin!, guestHash, protection) : null;
            string? manualCode = null;
            if (!team && guestHash != null) {
                db.GuestCodesForEmail.TryGetValue(guestHash, out manualCode);
                if (manualCode == null) {
                    var previous = await db.EmailDeliveries.AsNoTracking()
                        .Where(e => e.Recipient == recipient && (e.TextBody.Contains("Guest access code: ") || e.TextBody.Contains("Tracking code: ")))
                        .Select(e => e.TextBody).ToListAsync();
                    foreach (var text in previous) {
                        var line = text.Split('\n').FirstOrDefault(l => l.StartsWith("Guest access code: ", StringComparison.Ordinal) || l.StartsWith("Tracking code: ", StringComparison.Ordinal));
                        var normalized = GuestTracking.Normalize(line == null ? null : line[(line.IndexOf(':') + 1)..].Trim());
                        if (normalized != null && GuestTracking.Hash(normalized) == guestHash) {
                            manualCode = GuestTracking.Format(normalized); break;
                        }
                    }
                }
            }
            var codeNote = manualCode == null ? "" : "\n\nGuest access code: " + manualCode +
                "\nEnter your order or request reference and this code on the website's Track order page. Keep this email private: your private link and guest access code provide access to your order.";
            db.EmailDeliveries.Add(new EmailDelivery {
                EventKey = key, Recipient = recipient!, Subject = (config.GetValue<bool>("Website:TestMode") ? "[TEST STORE] " : "") + subject,
                TextBody = "K Sweet Kreations Co.\n\n" + (config.GetValue<bool>("Website:TestMode") ? "TEST STORE - sandbox only. No real money is collected and no cake order will be fulfilled.\n\n" : "") + body + "\n\n" +
                    (privateUrl != null ? "View your order securely: " : team ? "Sign in to the bakery dashboard: " : "View your orders (sign in, or enter your guest access code): ") +
                    (privateUrl ?? origin + "/" + path) + codeNote + "\n\nThis is a service update about your order or enquiry."
            });
        }
        async Task OrderMessage(CustomerOrder order, string key, string title, string detail, bool team = false)
        {
            var reference = WebsiteService.Reference(order.OrderId);
            await Queue(key, team ? business : await Address(order.CustomerId, order.GuestEmail),
                $"{title} - {reference}",
                $"{reference}\nCustomer: {order.ContactName}\n{detail}\nOrder total: {Money(order.TotalAmount)}\nRequested collection: {Date(order.CollectionDateTime)}\n" +
                $"Current status: {order.OrderStatus}\n" + (order.SlotApproved ? "Collection slot approved by the bakery." : "Collection is subject to bakery approval."), team, order.CustomerId == null ? order.TrackingCodeHash : null);
        }
        bool Changed<T>(EntityEntry<T> e, string property) where T : class => e.State == EntityState.Modified && e.Property(property).IsModified &&
            !Equals(e.Property(property).OriginalValue, e.Property(property).CurrentValue);
        foreach (var e in db.ChangeTracker.Entries<CustomerOrder>().ToList())
        {
            var order = e.Entity;
            if (e.State == EntityState.Added) events.Add(() => OrderMessage(order, $"order/{order.OrderId}/saved", "Order saved - payment required",
                "Your order has been saved. Continue to your order to pay securely. This email is not a payment receipt or booking confirmation. Keep the guest access code shown at checkout."));
            else
            {
                if (Changed(e, nameof(order.OrderStatus))) events.Add(() => OrderMessage(order, $"order/{order.OrderId}/status/{order.OrderStatus}",
                    "Order update", "Your order status is now: " + order.OrderStatus + (order.OrderStatus == "Cancelled" ? ". Contact the bakery about any applicable refund; cancellation does not automatically refund a payment." : ".")));
                if (Changed(e, nameof(order.SlotApproved)) && order.SlotApproved && !Changed(e, nameof(order.OrderStatus)))
                    events.Add(() => OrderMessage(order, $"order/{order.OrderId}/collection-approved", "Collection slot approved", "The bakery approved your collection slot. Any outstanding payment is still due."));
                if (Changed(e, nameof(order.CancelRequested)) && order.CancelRequested) events.Add(async () => {
                    var key = $"order/{order.OrderId}/cancel-request";
                    await OrderMessage(order, key, "Cancellation request received", "Your cancellation request is awaiting bakery review. Your order has not yet been cancelled.");
                    await OrderMessage(order, key, "Cancellation needs review", "A customer requested cancellation. Review this order in the dashboard.", true);
                });
            }
        }
        foreach (var e in db.ChangeTracker.Entries<Payment>().ToList())
        {
            var payment = e.Entity;
            if (payment.PaymentStatus != "Completed" || !(e.State == EntityState.Added || Changed(e, nameof(payment.PaymentStatus)))) continue;
            events.Add(async () => {
                var order = await db.CustomerOrders.Include(o => o.Payments).FirstAsync(o => o.OrderId == payment.OrderId);
                var balance = Math.Max(0, order.TotalAmount - WebsiteRules.Paid(order));
                var key = $"payment/{payment.PaymentId}/verified";
                var detail = $"Payment received: {Money(payment.Amount)}\nBalance outstanding: {Money(balance)}\n" +
                    (payment.PaymentMethod.Contains("test", StringComparison.OrdinalIgnoreCase) ? "TEST PAYMENT: no real funds were collected.\n" : "") +
                    "Payment receipt only. Your order status below indicates whether your booking is confirmed.";
                await OrderMessage(order, key, "Payment received", detail);
                await OrderMessage(order, key, "Customer payment received", detail, true);
            });
        }
        foreach (var e in db.ChangeTracker.Entries<CustomCakeRequest>().ToList())
        {
            var request = e.Entity;
            if (e.State == EntityState.Added) events.Add(async () => {
                var key = $"request/{request.CustomCakeRequestId}/saved";
                var details = $"Custom cake request #{request.CustomCakeRequestId}\nReference: REQ-{request.CustomCakeRequestId:D6}\nSize: {request.CakeSize}\nFlavour: {request.Flavour}{(string.IsNullOrWhiteSpace(request.Filling) ? "" : $"\nFilling: {request.Filling}")}\nRequested collection: {Date(request.CollectionDateTime)}";
                await Queue(key, await Address(request.CustomerId, request.GuestEmail), "Custom cake request received", details + "\nThe bakery will review your inspiration and prepare a quote. This is not a confirmed booking. Keep your reference and guest access code. Inspiration guides the design; exact replicas are not promised.", guestHash: request.CustomerId == null ? request.TrackingCodeHash : null);
                await Queue(key, business, "New custom cake request", details + "\nSign in to review the customer's design information and prepare a quote.", true);
            });
            else if (Changed(e, nameof(request.Status)) && request.Status is "Under review" or "Declined" or "Accepted")
                events.Add(async () => {
                    var key = $"request/{request.CustomCakeRequestId}/status/{request.Status}";
                    var body = $"Custom cake request #{request.CustomCakeRequestId} is now {request.Status}.";
                    await Queue(key, await Address(request.CustomerId, request.GuestEmail), "Custom cake request update", body, guestHash: request.CustomerId == null ? request.TrackingCodeHash : null);
                    if (request.Status == "Accepted") await Queue(key, business, "Customer accepted a quote", body + " The deposit must still be verified before confirming the booking.", true);
                });
        }
        foreach (var e in db.ChangeTracker.Entries<Quotation>().ToList())
        {
            var quote = e.Entity;
            if (quote.Status != "Quoted" || !(e.State == EntityState.Added || Changed(e, nameof(quote.Status)))) continue;
            events.Add(async () => {
                var request = await db.CustomCakeRequests.FindAsync(quote.CustomCakeRequestId);
                if (request == null) return;
                await Queue($"quote/{quote.QuotationId}/issued", await Address(request.CustomerId, request.GuestEmail), "Your custom cake quote is ready",
                    $"Custom cake request #{request.CustomCakeRequestId}\nReference: REQ-{request.CustomCakeRequestId:D6}\nQuoted price: {Money(quote.QuotedAmount)}\n" +
                    (quote.ExpiresAt.HasValue ? $"Accept before: {Date(quote.ExpiresAt.Value)}\n" : "") +
                    "Open your request to review the quote and its notes. Accept the quote, then pay the 50% deposit securely. The balance is due one day before collection.", guestHash: request.CustomerId == null ? request.TrackingCodeHash : null);
            });
        }
        foreach (var e in db.ChangeTracker.Entries<Enquiry>().Where(e => e.State == EntityState.Added).ToList())
        {
            var enquiry = e.Entity;
            events.Add(async () => {
                var key = $"enquiry/{enquiry.EnquiryId}/saved";
                await Queue(key, enquiry.Email, "Your enquiry has been received", $"Thank you, {enquiry.Name}. The bakery has received your enquiry and will get back to you.");
                await Queue(key, business, "New website enquiry", $"Enquiry #{enquiry.EnquiryId} from {enquiry.Name}. Sign in to read the enquiry and respond.", true);
            });
        }
        return events;
    }
}
