using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using K_Sweet_Kreations_Co_Backend_API.Controllers;
using K_Sweet_Kreations_Co_Backend_API.Data;
using K_Sweet_Kreations_Co_Backend_API.Models;
using K_Sweet_Kreations_Co_Backend_API.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;

namespace K_Sweet_Kreations_Co_Tests;

public class StitchPaymentsTests
{
    private class EnvironmentStub : IWebHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Testing";
        public string ApplicationName { get; set; } = "Test";
        public string WebRootPath { get; set; } = "";
        public string ContentRootPath { get; set; } = "";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
    private class ProviderStub : HttpMessageHandler
    {
        public int Creates;
        public string[] Methods = [];
        public long Amount;
        public string Reference = "";
        public string Status = "PENDING";
        public bool Timeout;
        public bool WrongAmount;
        public bool Reject;
        private object Link() => new { id = "link-" + Creates, amount = Amount + (WrongAmount ? 1 : 0), merchantReference = Reference,
            status = Status, paymentId = Status == "PAID" ? "payment-" + Creates : null, link = "https://express.stitch.money/test-checkout" };
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Content != null) Assert.Equal("application/json", request.Content.Headers.ContentType!.ToString());
            var path = request.RequestUri!.AbsolutePath;
            object data;
            if (path.EndsWith("/token")) data = new { accessToken = "test-token" };
            else if (path == "/api/v1/payment-links" && request.Method == HttpMethod.Post)
            {
                Creates++;
                var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
                Methods = body.GetProperty("allowedPaymentMethods").EnumerateArray().Select(m => m.GetString()!).ToArray();
                Amount = body.GetProperty("amount").GetInt64(); Reference = body.GetProperty("merchantReference").GetString()!; Status = "PENDING";
                if (Timeout) throw new TaskCanceledException();
                if (Reject) return new HttpResponseMessage(HttpStatusCode.BadRequest);
                data = new { payment = Link() };
            }
            else if (path.EndsWith("/cancel")) { Status = "CANCELLED"; data = new { payment = Link() }; }
            else if (path == "/api/v1/payment-links") data = new { payments = new[] { Link() } };
            else if (path.StartsWith("/api/v1/payment-links/")) data = new { payment = Link() };
            else data = new { payment = new { id = "payment-" + Creates, amount = Amount, merchantReference = Reference, status = Status, type = "LINK" } };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { success = true, data }) };
        }
    }
    private class Fixture : IAsyncDisposable
    {
        public readonly SqliteConnection Connection = new("Data Source=:memory:");
        public ApplicationDbContext Db = null!;
        public ProviderStub Provider = new();
        public IConfiguration Config = null!;
        public EnvironmentStub Environment = new();
        public StitchPayments Payments = null!;
        public int OrderId;
        public async Task Initialize(bool custom = false)
        {
            await Connection.OpenAsync();
            Db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(Connection).Options);
            await Db.Database.EnsureCreatedAsync();
            var order = new CustomerOrder { ContactName = "Test Buyer", TotalAmount = 100.01m, OrderStatus = "Awaiting confirmation", CollectionDateTime = DateTime.UtcNow.AddDays(10) };
            if (custom) order.Quotation = new Quotation { CustomCakeRequest = new CustomCakeRequest { CakeSize = "20 cm", Flavour = "Vanilla", Filling = "Berry" }, Consultant = new UserAccount { FullName = "Admin", Email = "admin@test.example", Role = "Admin" }, QuotedAmount = order.TotalAmount };
            Db.CustomerOrders.Add(order); await Db.SaveChangesAsync(); OrderId = order.OrderId;
            Config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?> {
                ["Stitch:Enabled"] = "true", ["Stitch:ClientId"] = "test-" + Guid.NewGuid(), ["Stitch:ClientSecret"] = "fixture-secret",
                ["Stitch:WebhookSecret"] = "whsec_" + Convert.ToBase64String(new byte[32]),
                ["ConnectionStrings:DefaultConnection"] = "Server=localhost\\SQLEXPRESS;Database=Tests;Integrated Security=true;"
            }).Build();
            Payments = new StitchPayments(Db, new StitchClient(new HttpClient(Provider) { BaseAddress = new Uri("https://express.stitch.money") }, Config), Config, Environment);
        }
        public async ValueTask DisposeAsync() { await Db.DisposeAsync(); await Connection.DisposeAsync(); }
    }
    [Fact]
    public async Task StandardPaymentUsesServerAmountReusesLinkAndConfirmsOnlyOnce()
    {
        await using var f = new Fixture(); await f.Initialize();
        await f.Payments.Start(f.OrderId); await f.Payments.Start(f.OrderId);
        Assert.Equal(1, f.Provider.Creates); Assert.Equal(10001, f.Provider.Amount);
        await f.Payments.Check(f.OrderId); Assert.Empty(await f.Db.Payments.ToListAsync());
        f.Provider.Status = "PAID";
        await f.Payments.Check(f.OrderId); await f.Payments.Check(f.OrderId);
        var payment = Assert.Single(await f.Db.Payments.ToListAsync());
        Assert.Equal(100.01m, payment.Amount); Assert.Equal("Stitch test", payment.PaymentMethod);
        Assert.Equal("Completed", (await f.Db.StitchCheckouts.SingleAsync()).State);
    }
    [Fact]
    public async Task CustomPaymentCollectsRoundedDepositThenExactBalance()
    {
        await using var f = new Fixture(); await f.Initialize(custom: true);
        await f.Payments.Start(f.OrderId); Assert.Equal(5001, f.Provider.Amount);
        f.Provider.Status = "PAID"; await f.Payments.Check(f.OrderId);
        await f.Payments.Start(f.OrderId); Assert.Equal(5000, f.Provider.Amount);
        f.Provider.Status = "PAID"; await f.Payments.Check(f.OrderId);
        Assert.Equal(100.01m, (await f.Db.Payments.ToListAsync()).Sum(p => p.Amount));
    }
    [Fact]
    public async Task TimedOutCreationIsRecoveredWithoutCreatingAnotherPayment()
    {
        await using var f = new Fixture(); await f.Initialize(); f.Provider.Timeout = true;
        await Assert.ThrowsAsync<WebsiteException>(() => f.Payments.Start(f.OrderId));
        await f.Payments.Start(f.OrderId); Assert.Equal(1, f.Provider.Creates);
        await f.Payments.Check(f.OrderId);
        Assert.Equal("Pending", (await f.Db.StitchCheckouts.SingleAsync()).State);
    }
    [Fact]
    public async Task MismatchedAmountCannotCreditOrderAndCancellationDoesNotCreditIt()
    {
        await using var f = new Fixture(); await f.Initialize(); await f.Payments.Start(f.OrderId);
        f.Provider.Status = "PAID"; f.Provider.WrongAmount = true;
        await Assert.ThrowsAsync<WebsiteException>(() => f.Payments.Check(f.OrderId)); Assert.Empty(await f.Db.Payments.ToListAsync());
        f.Provider.Status = "PENDING"; f.Provider.WrongAmount = false;
        await f.Payments.Check(f.OrderId, cancel: true); Assert.Empty(await f.Db.Payments.ToListAsync());
        Assert.Equal("Cancelled", (await f.Db.StitchCheckouts.SingleAsync()).State);
    }
    [Fact]
    public async Task ProductionAndLiveCredentialsAreDisabledAndUnsignedWebhookIsRejected()
    {
        await using var f = new Fixture(); await f.Initialize();
        f.Environment.EnvironmentName = "Production"; Assert.False(f.Payments.Enabled);
        f.Environment.EnvironmentName = "Testing"; f.Config["Stitch:ClientId"] = "live-client"; Assert.False(f.Payments.Enabled);
        f.Config["Stitch:ClientId"] = "test-client";
        var controller = new StitchController(f.Payments, new WebsiteService(f.Db), f.Config) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
        controller.Request.Body = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("{}"));
        Assert.IsType<UnauthorizedResult>(await controller.Webhook());
        Assert.Empty(await f.Db.Payments.ToListAsync());
    }
    [Fact]
    public async Task DefinitiveRejectionReleasesReservationAndEftPendingBlocksCheckout()
    {
        await using var f = new Fixture(); await f.Initialize(); f.Provider.Reject = true;
        await Assert.ThrowsAsync<StitchRejectedException>(() => f.Payments.Start(f.OrderId));
        Assert.Equal("Failed", (await f.Db.StitchCheckouts.SingleAsync()).State);
        f.Db.Payments.Add(new Payment { OrderId = f.OrderId, Amount = 100.01m, PaymentMethod = "EFT", PaymentStatus = "Pending" }); await f.Db.SaveChangesAsync();
        await Assert.ThrowsAsync<WebsiteException>(() => f.Payments.Start(f.OrderId)); Assert.Equal(1, f.Provider.Creates);
    }
    [Fact]
    public async Task CheckoutRequiresOwnerOrMatchingGuestCodeAndRejectsExpiredCookies()
    {
        await using var f = new Fixture(); await f.Initialize();
        var order = await f.Db.CustomerOrders.FindAsync(f.OrderId);
        order!.TrackingCodeHash = GuestTracking.Hash("ABCDEFGHJKMN"); await f.Db.SaveChangesAsync();
        var controller = new StitchController(f.Payments, new WebsiteService(f.Db), f.Config) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
        Assert.Equal(404, (await Assert.ThrowsAsync<WebsiteException>(() => controller.Checkout(f.OrderId))).Status);
        controller.HttpContext.User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(new[] {
            new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, "999"),
            new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Role, "Customer") }, "test"));
        Assert.Equal(404, (await Assert.ThrowsAsync<WebsiteException>(() => controller.Checkout(f.OrderId))).Status);
        controller.HttpContext.User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(new[] {
            new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, "1"),
            new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Role, "Admin") }, "test"));
        Assert.Equal(403, (await Assert.ThrowsAsync<WebsiteException>(() => controller.Checkout(f.OrderId))).Status);
        controller.HttpContext.User = new System.Security.Claims.ClaimsPrincipal();
        controller.Request.Headers.Cookie = "ksk_session=expired";
        Assert.Equal(401, (await Assert.ThrowsAsync<WebsiteException>(() => controller.Checkout(f.OrderId))).Status);
        controller.ControllerContext.HttpContext = new DefaultHttpContext();
        controller.Request.Headers["X-Tracking-Code"] = "ABCD-EFGH-JKMN";
        Assert.IsType<OkObjectResult>(await controller.Checkout(f.OrderId));
        Assert.Equal(1, f.Provider.Creates);
    }    [Fact]
    public async Task PaidAndApprovedOrdersConfirmExactlyOnce()
    {
        await using var f = new Fixture(); await f.Initialize(custom: true);
        var order = await f.Db.CustomerOrders.FindAsync(f.OrderId);
        order!.SlotApproved = true; await f.Db.SaveChangesAsync();
        await f.Payments.Start(f.OrderId);
        f.Provider.Status = "PAID";
        await f.Payments.Check(f.OrderId); await f.Payments.Check(f.OrderId);
        order = await f.Db.CustomerOrders.Include(o => o.OrderStatusHistory).FirstAsync(o => o.OrderId == f.OrderId);
        Assert.Equal("Confirmed", order.OrderStatus);
        Assert.Single(order.OrderStatusHistory, h => h.Status == "Confirmed");
        Assert.Single(await f.Db.Payments.ToListAsync());
    }
    [Fact]
    public async Task ClosedOrderCannotResumeAnExistingCheckoutAndLegacyProofIsDisabled()
    {
        await using var f = new Fixture(); await f.Initialize();
        await f.Payments.Start(f.OrderId);
        var order = await f.Db.CustomerOrders.FindAsync(f.OrderId);
        order!.OrderStatus = "Cancelled"; await f.Db.SaveChangesAsync();
        Assert.Equal(409, (await Assert.ThrowsAsync<WebsiteException>(() => f.Payments.Start(f.OrderId))).Status);
        Assert.Equal(1, f.Provider.Creates);
        var controller = new WebsiteController(f.Db, new WebsiteService(f.Db), new PrivateImageStore(new MediaStorage(f.Environment, f.Config)), f.Config);
        var file = new FormFile(new MemoryStream(new byte[] {1}), 0, 1, "file", "proof.png");
        Assert.Equal(410, (await Assert.ThrowsAsync<WebsiteException>(() => controller.Proof(f.OrderId, file, "DISABLED"))).Status);
    }    [Fact]
    public async Task BackgroundReconciliationConfirmsPaymentAfterBrowserClosesWithoutDuplicatingCredit()
    {
        await using var f = new Fixture(); await f.Initialize();
        await f.Payments.Start(f.OrderId);
        var checkout = await f.Db.StitchCheckouts.SingleAsync();
        checkout.CreatedAt = DateTime.UtcNow.AddMinutes(-1); await f.Db.SaveChangesAsync();
        f.Provider.Status = "PAID";
        var batch = new StitchReconciliationBatch(f.Db, f.Payments);
        var cursor = await batch.Run(0);
        await batch.Run(cursor);
        Assert.Single(await f.Db.Payments.ToListAsync());
        Assert.Equal("Completed", (await f.Db.StitchCheckouts.SingleAsync()).State);
    }    [Theory]
    [InlineData(true, true, "test-hosted", "https://bakery.example.test/payment-return", true)]
    [InlineData(false, true, "test-hosted", "https://bakery.example.test/payment-return", false)]
    [InlineData(true, false, "test-hosted", "https://bakery.example.test/payment-return", false)]
    [InlineData(true, true, "live-hosted", "https://bakery.example.test/payment-return", false)]
    [InlineData(true, true, "test-hosted", "https://other.example.test/payment-return", false)]
    [InlineData(true, true, "test-hosted", "http://bakery.example.test/payment-return", false)]
    public async Task HostedSandboxRequiresExplicitTestStoreAndMatchingHttpsReturn(bool allow, bool preview, string clientId, string callback, bool enabled)
    {
        await using var f = new Fixture(); await f.Initialize();
        f.Environment.EnvironmentName = "Production";
        f.Config["Stitch:AllowHostedSandbox"] = allow.ToString();
        f.Config["Website:TestMode"] = preview.ToString();
        f.Config["Website:PublicUrl"] = "https://bakery.example.test";
        f.Config["Stitch:ReturnUrl"] = callback;
        f.Config["Stitch:ClientId"] = clientId;
        Assert.Equal(enabled, f.Payments.Enabled);
        if (enabled)
        {
            await f.Payments.Start(f.OrderId); f.Provider.Status = "PAID";
            await f.Payments.Check(f.OrderId); await f.Payments.Check(f.OrderId);
            var payment = await f.Db.Payments.SingleAsync();
            Assert.Equal("Stitch test", payment.PaymentMethod);
        }
    }
    [Theory]
    [InlineData("APPLE_PAY")]
    [InlineData("GOOGLE_PAY")]
    public async Task WalletPreferenceHasCardFallbackAndCannotReplaceAnActivePayment(string method)
    {
        await using var f = new Fixture(); await f.Initialize();
        f.Config["Stitch:PaymentMethods:0"]="CARD"; f.Config["Stitch:PaymentMethods:1"]=method;
        await f.Payments.Start(f.OrderId, method);
        Assert.Equal(new[] { method, "CARD" }, f.Provider.Methods);
        Assert.Equal(method, StitchPayments.Method((await f.Db.StitchCheckouts.SingleAsync()).Reference));
        var error = await Assert.ThrowsAsync<WebsiteException>(() => f.Payments.Start(f.OrderId, "CARD"));
        Assert.Equal(409, error.Status);
        Assert.Equal(1, f.Provider.Creates);
    }
}
