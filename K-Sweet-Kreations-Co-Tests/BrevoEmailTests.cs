using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using K_Sweet_Kreations_Co_Backend_API.Data;
using K_Sweet_Kreations_Co_Backend_API.Models;
using K_Sweet_Kreations_Co_Backend_API.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace K_Sweet_Kreations_Co_Tests;

public class BrevoEmailTests
{
    private sealed class Provider : HttpMessageHandler
    {
        public HttpStatusCode Status = HttpStatusCode.Created;
        public object Body = new { messageId = "provider-message" };
        public bool Timeout;
        public int Calls;
        public List<string> Keys = [];
        public string Html = "";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Assert.Equal("https://api.brevo.com/v3/smtp/email", request.RequestUri!.ToString());
            Assert.Equal("fixture-key", request.Headers.GetValues("api-key").Single());
            var json = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
            var key = json.GetProperty("headers").GetProperty("IdempotencyKey").GetString()!;
            Assert.True(Guid.TryParse(key, out _));
            Assert.Equal(key, request.Headers.GetValues("idempotencyKey").Single());
            Keys.Add(key); Html = json.GetProperty("htmlContent").GetString()!;
            if (Timeout) throw new TaskCanceledException();
            return new HttpResponseMessage(Status) { Content = JsonContent.Create(Body) };
        }
    }
    private sealed class Fixture : IAsyncDisposable
    {
        public SqliteConnection Connection = new("Data Source=:memory:");
        public ApplicationDbContext Db = null!;
        public IConfigurationRoot Config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
            ["Brevo:Enabled"] = "true", ["Brevo:ApiKey"] = "fixture-key", ["Brevo:SenderEmail"] = "bakery@example.test",
            ["Brevo:BusinessEmail"] = "owner@example.test", ["Brevo:WebsiteUrl"] = "https://bakery.example.test"
        }).Build();
        public Provider Provider = new();
        public EmailDeliveryBatch Batch = null!;
        public async Task Initialize()
        {
            await Connection.OpenAsync();
            Db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(Connection).Options, Config);
            await Db.Database.EnsureCreatedAsync();
            Batch = new EmailDeliveryBatch(Db, new BrevoEmailClient(new HttpClient(Provider), Config));
        }
        public async Task<CustomerOrder> Order(bool account = false)
        {
            var order = new CustomerOrder { GuestEmail = account ? null : "guest@example.test", ContactName = "Buyer",
                CollectionDateTime = DateTime.UtcNow.AddDays(10), TotalAmount = 500, OrderStatus = "Awaiting confirmation" };
            if (account) order.Customer = new UserAccount { Email = "customer@example.test", FullName = "Customer" };
            Db.CustomerOrders.Add(order); await Db.SaveChangesAsync(); return order;
        }
        public async ValueTask DisposeAsync() { await Db.DisposeAsync(); await Connection.DisposeAsync(); }
    }
    private static async Task<Fixture> Create() { var f = new Fixture(); await f.Initialize(); return f; }

    [Fact]
    public async Task LocalSendingCutoffUsesUtcAndLeavesEarlierPreviewEmailsUnsent()
    {
        await using var f = await Create();
        var before = await f.Order();
        var old = await f.Db.EmailDeliveries.SingleAsync();
        old.CreatedAt = DateTime.UtcNow.AddHours(-1);
        await f.Db.SaveChangesAsync();
        f.Config["LocalPreview:Enabled"] = "true";
        f.Config["LocalPreview:SendEmails"] = "true";
        f.Config["LocalPreview:EmailSendingFrom"] = DateTimeOffset.UtcNow.AddMinutes(-1).ToOffset(TimeSpan.FromHours(2)).ToString("o");
        await f.Order();
        var batch = new EmailDeliveryBatch(f.Db, new BrevoEmailClient(new HttpClient(f.Provider), f.Config), f.Config);
        Assert.Equal(1, await batch.Run());
        Assert.Equal(1, f.Provider.Calls);
        f.Db.ChangeTracker.Clear();
        Assert.Equal("Pending", (await f.Db.EmailDeliveries.SingleAsync(e => e.Id == old.Id)).State);
        Assert.Equal(1, await f.Db.EmailDeliveries.CountAsync(e => e.State == "Accepted"));
    }
    [Theory]
    [InlineData(false, "guest@example.test")]
    [InlineData(true, "customer@example.test")]
    public async Task SavedOrderNotifiesCorrectCustomerWithoutClaimingPayment(bool account, string recipient)
    {
        await using var f = await Create();
        var order = await f.Order(account);
        var email = await f.Db.EmailDeliveries.SingleAsync();
        Assert.Equal(recipient, email.Recipient);
        Assert.Contains("payment required", email.Subject);
        Assert.Contains("not a payment receipt", email.TextBody);
        Assert.Contains(WebsiteService.Reference(order.OrderId), email.Subject);
        Assert.Contains("#tracking", email.TextBody);
        await f.Db.SaveChangesAsync();
        Assert.Single(await f.Db.EmailDeliveries.ToListAsync());
        Assert.Empty(await f.Db.CustomerNotifications.ToListAsync());
    }
    [Fact]
    public async Task VerifiedPaymentNotifiesBothRecipientsOnlyOnce()
    {
        await using var f = await Create();
        var order = await f.Order();
        var payment = new Payment { Amount = 250, PaymentStatus = "Pending", PaymentMethod = "Stitch test" };
        order.Payments.Add(payment); await f.Db.SaveChangesAsync();
        Assert.Equal(1, await f.Db.EmailDeliveries.CountAsync());
        payment.PaymentStatus = "Completed"; await f.Db.SaveChangesAsync();
        var emails = await f.Db.EmailDeliveries.Where(e => e.EventKey.StartsWith("payment/")).ToListAsync();
        Assert.Equal(2, emails.Count);
        Assert.Contains(emails, e => e.Recipient == "owner@example.test");
        Assert.Contains(emails, e => e.Recipient == "guest@example.test");
        Assert.All(emails, e => Assert.Contains("TEST PAYMENT", e.TextBody));
        await f.Db.SaveChangesAsync();
        payment.PaidAt = DateTime.UtcNow; await f.Db.SaveChangesAsync();
        Assert.Equal(3, await f.Db.EmailDeliveries.CountAsync());
    }
    [Fact]
    public async Task RequestQuoteAndCancellationEventsAreCaptured()
    {
        await using var f = await Create();
        var request = new CustomCakeRequest { GuestEmail = "guest@example.test", CakeSize = "20cm", Flavour = "Vanilla", Status = "Submitted" };
        f.Db.CustomCakeRequests.Add(request); await f.Db.SaveChangesAsync();
        Assert.Equal(2, await f.Db.EmailDeliveries.CountAsync());
        request.Quotations.Add(new Quotation { Consultant = new UserAccount { Email = "staff@example.test", FullName = "Staff" },
            Status = "Quoted", QuotedAmount = 500, ExpiresAt = DateTime.UtcNow.AddDays(3) });
        request.Status = "Quoted"; await f.Db.SaveChangesAsync();
        Assert.Contains(await f.Db.EmailDeliveries.ToListAsync(), e => e.Subject == "Your custom cake quote is ready");
        var order = await f.Order(); order.CancelRequested = true; await f.Db.SaveChangesAsync();
        Assert.Equal(2, await f.Db.EmailDeliveries.CountAsync(e => e.EventKey.Contains("cancel-request")));
    }
    [Fact]
    public async Task RollbackRemovesOrderAndItsQueuedEmailsTogether()
    {
        await using var f = await Create();
        await using (var tx = await f.Db.Database.BeginTransactionAsync())
        {
            await f.Order();
            Assert.Equal(1, await f.Db.EmailDeliveries.CountAsync());
            await tx.RollbackAsync();
        }
        Assert.Empty(await f.Db.CustomerOrders.AsNoTracking().ToListAsync());
        Assert.Empty(await f.Db.EmailDeliveries.AsNoTracking().ToListAsync());
    }
    [Fact]
    public async Task DisabledEmailsDoNotCreateBacklogOrCallProvider()
    {
        await using var f = await Create(); f.Config["Brevo:Enabled"] = "false";
        await f.Order(); Assert.Empty(await f.Db.EmailDeliveries.ToListAsync());
        Assert.Equal(0, await f.Batch.Run()); Assert.Equal(0, f.Provider.Calls);
    }
    [Fact]
    public async Task SuccessfulSendIsAcceptedAndNotRepeated()
    {
        await using var f = await Create(); await f.Order();
        Assert.Equal(1, await f.Batch.Run());
        var email = await f.Db.EmailDeliveries.AsNoTracking().SingleAsync();
        Assert.Equal("Accepted", email.State); Assert.Equal("provider-message", email.ProviderMessageId);
        Assert.NotNull(email.AcceptedAt); Assert.Equal(1, email.Attempts);
        Assert.Equal(0, await f.Batch.Run()); Assert.Equal(1, f.Provider.Calls);
    }
    [Fact]
    public async Task TimeoutRetriesReuseKeyAndProviderDuplicateIsAccepted()
    {
        await using var f = await Create(); await f.Order(); f.Provider.Timeout = true;
        await f.Batch.Run();
        await f.Db.EmailDeliveries.ExecuteUpdateAsync(s => s.SetProperty(e => e.NextAttemptAt, DateTime.UtcNow.AddSeconds(-1)));
        f.Provider.Timeout = false; f.Provider.Status = HttpStatusCode.BadRequest;
        f.Provider.Body = new { code = "duplicate_parameter", message = "Email for the idempotency key has already been processed" };
        await f.Batch.Run();
        Assert.Equal(f.Provider.Keys[0], f.Provider.Keys[1]);
        Assert.Equal("Accepted", (await f.Db.EmailDeliveries.AsNoTracking().SingleAsync()).State);
    }
    [Fact]
    public async Task OldAmbiguousSendRequiresReviewInsteadOfRiskingDuplicate()
    {
        await using var f = await Create(); await f.Order();
        await f.Db.EmailDeliveries.ExecuteUpdateAsync(s => s.SetProperty(e => e.State, "Sending")
            .SetProperty(e => e.FirstAttemptAt, DateTime.UtcNow.AddMinutes(-11)));
        await f.Batch.Run();
        Assert.Equal(0, f.Provider.Calls);
        Assert.Equal("Uncertain", (await f.Db.EmailDeliveries.AsNoTracking().SingleAsync()).State);
    }
    [Fact]
    public async Task ActiveWorkerLeasePreventsSecondSend()
    {
        await using var f = await Create(); await f.Order();
        await f.Db.EmailDeliveries.ExecuteUpdateAsync(s => s.SetProperty(e => e.State, "Sending")
            .SetProperty(e => e.NextAttemptAt, DateTime.UtcNow.AddMinutes(1)));
        Assert.Equal(0, await f.Batch.Run()); Assert.Equal(0, f.Provider.Calls);
    }
    [Fact]
    public async Task QuotaFailureWaitsAndKeepsOrderIntact()
    {
        await using var f = await Create(); await f.Order(); f.Provider.Status = HttpStatusCode.TooManyRequests;
        await f.Batch.Run();
        var email = await f.Db.EmailDeliveries.AsNoTracking().SingleAsync();
        Assert.Equal("Pending", email.State); Assert.Null(email.FirstAttemptAt);
        Assert.True(email.NextAttemptAt > DateTime.UtcNow.AddMinutes(50));
        Assert.Single(await f.Db.CustomerOrders.ToListAsync());
    }
    [Fact]
    public async Task PermanentRejectionDoesNotLoopOrUndoOrder()
    {
        await using var f = await Create(); await f.Order(); f.Provider.Status = HttpStatusCode.Unauthorized;
        await f.Batch.Run(); Assert.Equal(0, await f.Batch.Run());
        Assert.Equal("Failed", (await f.Db.EmailDeliveries.AsNoTracking().SingleAsync()).State);
        Assert.Single(await f.Db.CustomerOrders.ToListAsync());
    }
    [Fact]
    public async Task HtmlEncodesCustomerControlledText()
    {
        await using var f = await Create();
        f.Db.Enquiries.Add(new Enquiry { Name = "<script>alert(1)</script>", Email = "guest@example.test", Subject = "Question", Message = "Hello" });
        await f.Db.SaveChangesAsync(); await f.Batch.Run();
        Assert.DoesNotContain("<script>", f.Provider.Html);
        Assert.Contains("&lt;script&gt;", f.Provider.Html);
    }
    [Fact]
    public async Task FailedOutboxInsertCannotCommitOrderWithoutItsEmail()
    {
        await using var f = await Create();
        await f.Db.Database.ExecuteSqlRawAsync("CREATE TRIGGER reject_email BEFORE INSERT ON EmailDeliveries BEGIN SELECT RAISE(ABORT, 'test outbox failure'); END;");
        await Assert.ThrowsAsync<DbUpdateException>(() => f.Order());
        Assert.Empty(await f.Db.CustomerOrders.AsNoTracking().ToListAsync());
        Assert.Empty(await f.Db.EmailDeliveries.AsNoTracking().ToListAsync());
    }
    [Fact]
    public async Task RateLimitAfterAmbiguousAttemptDoesNotForgetPossibleAcceptance()
    {
        await using var f = await Create(); await f.Order(); f.Provider.Timeout = true;
        await f.Batch.Run();
        await f.Db.EmailDeliveries.ExecuteUpdateAsync(s => s.SetProperty(e => e.NextAttemptAt, DateTime.UtcNow.AddSeconds(-1)));
        f.Provider.Timeout = false; f.Provider.Status = HttpStatusCode.TooManyRequests;
        await f.Batch.Run();
        var email = await f.Db.EmailDeliveries.AsNoTracking().SingleAsync();
        Assert.NotNull(email.FirstAttemptAt);
        await f.Db.EmailDeliveries.ExecuteUpdateAsync(s => s.SetProperty(e => e.NextAttemptAt, DateTime.UtcNow.AddSeconds(-1))
            .SetProperty(e => e.FirstAttemptAt, DateTime.UtcNow.AddMinutes(-11)));
        await f.Batch.Run();
        Assert.Equal(2, f.Provider.Calls);
        Assert.Equal("Uncertain", (await f.Db.EmailDeliveries.AsNoTracking().SingleAsync()).State);
    }
}
