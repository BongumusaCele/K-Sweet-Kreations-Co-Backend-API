using System.Net;
using System.Text.Json;
using K_Sweet_Kreations_Co_Backend_API.Controllers;
using K_Sweet_Kreations_Co_Backend_API.Data;
using K_Sweet_Kreations_Co_Backend_API.Models;
using K_Sweet_Kreations_Co_Backend_API.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace K_Sweet_Kreations_Co_Tests;

public class GuestCheckoutFlowTests
{
    private static IConfiguration Config(bool preview = false) => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?> {
        ["Brevo:Enabled"]="true", ["Brevo:WebsiteUrl"]="http://localhost:5173", ["Brevo:BusinessEmail"]="bakery@local.test",
        ["Brevo:SenderEmail"]="bakery@local.test", ["Brevo:ApiKey"]="test-preview-key", ["LocalPreview:Enabled"]=preview.ToString()
    }).Build();
    [Theory]
    [InlineData("KSK-000001", "ABCD-EFGH-JKMN", true)]
    [InlineData(" ksk-000001 ", "abcd efgh jkmn", true)]
    [InlineData("KSK-000002", "ABCD-EFGH-JKMN", false)]
    [InlineData("REQ-000001", "ABCD-EFGH-JKMN", false)]
    [InlineData("KSK-000001", "ZZZZ-ZZZZ-ZZZZ", false)]
    [InlineData("KSK-000001", "", false)]
    public async Task ManualLookupRequiresMatchingReferenceAndCode(string reference, string code, bool succeeds)
    {
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        db.CustomerOrders.Add(new CustomerOrder { OrderId=1, TrackingCodeHash=GuestTracking.Hash("ABCDEFGHJKMN"), GuestEmail="guest@example.test" });
        db.CustomerOrders.Add(new CustomerOrder { OrderId=2, TrackingCodeHash=GuestTracking.Hash("ZZZZZZZZZZZZ"), GuestEmail="other@example.test" });
        await db.SaveChangesAsync();
        var controller = new WebsiteController(db, new WebsiteService(db), null!, Config());
        var dto = new WebsiteController.GuestLookupDto(reference, code);
        if (succeeds) Assert.IsType<OkObjectResult>(await controller.GuestLookup(dto));
        else Assert.Contains("No order matches", (await Assert.ThrowsAsync<WebsiteException>(() => controller.GuestLookup(dto))).Message);
    }

    [Fact]
    public void ProtectedEmailLinksResolveAlongsideExistingCodes()
    {
        var provider = new EphemeralDataProtectionProvider();
        var hash = GuestTracking.Hash("ABCDEFGHJKMN");
        var token = GuestEmailAccess.Create(provider, hash);
        Assert.Equal(hash, GuestEmailAccess.Resolve(token, provider));
        Assert.Equal(hash, GuestEmailAccess.Resolve("ABCD-EFGH-JKMN", provider));
        Assert.Null(GuestEmailAccess.Resolve(token, new EphemeralDataProtectionProvider()));
        Assert.Null(GuestEmailAccess.Resolve("link.invalid", provider));
    }
    [Fact]
    public async Task GuestOrderEmailsContainAPrivateLinkAndRecoveryIsGenericAndDeduplicated()
    {
        var provider = new EphemeralDataProtectionProvider(); var config = Config();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options, config, provider);
        var order = new CustomerOrder { ContactName="Guest", GuestEmail="guest@local.test", TrackingCodeHash=GuestTracking.Hash("ABCDEFGHJKMN"), TotalAmount=100, OrderStatus="Awaiting confirmation", CollectionDateTime=DateTime.UtcNow.AddDays(4) };
        db.GuestCodesForEmail[order.TrackingCodeHash!] = GuestTracking.Format("ABCDEFGHJKMN");
        db.CustomerOrders.Add(order); await db.SaveChangesAsync();
        var initial = await db.EmailDeliveries.SingleAsync();
        Assert.Contains("/#track/link.", initial.TextBody);
        Assert.Contains("Guest access code: ABCD-EFGH-JKMN", initial.TextBody);
        Assert.Contains("Keep this email private", initial.TextBody);
        db.GuestCodesForEmail.Clear();
        order.OrderStatus = "Confirmed"; await db.SaveChangesAsync();
        var followup = await db.EmailDeliveries.SingleAsync(e => e.EventKey.Contains("/status/"));
        Assert.Contains("Guest access code: ABCD-EFGH-JKMN", followup.TextBody);
        var html = BakeryEmailTemplate.Render(initial, config);
        Assert.Contains("href=\"http://localhost:5173/#track/link.", html);
        var controller = new GuestRecoveryController(db, config, provider);
        var known = Assert.IsType<OkObjectResult>(await controller.Recover(new GuestRecoveryDto { Email="guest@local.test", Reference=WebsiteService.Reference(order.OrderId) }));
        var unknown = Assert.IsType<OkObjectResult>(await controller.Recover(new GuestRecoveryDto { Email="other@local.test", Reference=WebsiteService.Reference(order.OrderId) }));
        Assert.Equal(JsonSerializer.Serialize(known.Value), JsonSerializer.Serialize(unknown.Value));
        await controller.Recover(new GuestRecoveryDto { Email="guest@local.test", Reference=WebsiteService.Reference(order.OrderId) });
        Assert.Single(await db.EmailDeliveries.Where(e => e.EventKey.StartsWith("recovery/")).ToListAsync());
    }
    [Fact]
    public void LocalEmailSendingRequiresExplicitOptIn()
    {
        var config = Config(preview:true);
        var client = new BrevoEmailClient(new HttpClient(new NoNetwork()), config);
        Assert.False(client.Ready);
        config["LocalPreview:SendEmails"] = "true";
        Assert.True(client.Ready);
    }
    private class NoNetwork : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) { Calls++; throw new InvalidOperationException("Preview must never contact Brevo."); }
    }
    [Fact]
    public async Task LocalPreviewCannotSendEmailsEvenWithCredentialsConfigured()
    {
        var handler = new NoNetwork(); var client = new BrevoEmailClient(new HttpClient(handler), Config(preview:true));
        Assert.False(client.Ready);
        await client.Send(new EmailDelivery { Recipient="guest@local.test", TextBody="Preview", Subject="Preview" }, CancellationToken.None);
        Assert.Equal(0, handler.Calls);
    }
}