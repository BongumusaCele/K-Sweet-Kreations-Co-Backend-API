using K_Sweet_Kreations_Co_Backend_API.Models;
using K_Sweet_Kreations_Co_Backend_API.Services;
using Microsoft.Extensions.Configuration;

namespace K_Sweet_Kreations_Co_Tests;

public class BakeryEmailTemplateTests
{
    private static IConfiguration Config(string origin = "https://bakery-web-production-7d9b59b8.up.railway.app") =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?> { ["Brevo:WebsiteUrl"] = origin, ["Website:TestMode"] = "true" }).Build();

    [Theory]
    [InlineData("order/7/saved/customer", "#tracking")]
    [InlineData("request/8/saved/business", "#account")]
    [InlineData("enquiry/4/saved/customer", "#contact")]
    public void TemplateKeepsDetailsEscapedAndUsesTheCorrectAction(string key, string destination)
    {
        var email = new EmailDelivery { EventKey = key, Subject = "[TEST STORE] Payment <received>", TextBody = "K Sweet Kreations Co.\n\nKSK-000007\nCustomer: A & B <script>alert(1)</script>\nPayment received: R 450,00\nBalance outstanding: R 0,00\nCollection time approved by the bakery." };
        var html = BakeryEmailTemplate.Render(email, Config());
        Assert.Contains("Payment &lt;received&gt;", html);
        Assert.Contains("A &amp; B &lt;script&gt;", html);
        Assert.DoesNotContain("<script>", html);
        Assert.Contains("R 450,00", html);
        Assert.Contains("Collection time approved by the bakery.", html);
        Assert.Contains("/" + destination, html);
        Assert.Contains("No real money is collected", html);
        Assert.Contains("[if mso]", html);
        Assert.Contains("/images/ksweet-logo.jpeg", html);
        Assert.Contains("<script>", email.TextBody); // Rendering never mutates the plain-text fallback.
    }

    [Fact]
    public void TemplateRejectsUnsafeWebsiteOrigin() => Assert.Throws<InvalidOperationException>(() =>
        BakeryEmailTemplate.Render(new EmailDelivery(), Config("javascript:alert(1)")));

    [Fact]
    public void PreviewRepresentativeNotificationsWithoutSendingMail()
    {
        var examples = new[] {
            new EmailDelivery { EventKey="order/24/saved/customer", Subject="[TEST STORE] Order saved - payment required - KSK-000024", TextBody="K Sweet Kreations Co.\n\nKSK-000024\nYour order has been saved. Continue to your order to pay securely. This email is not a payment receipt or booking confirmation.\nCustomer: Thando\nOrder total: R 450,00\nRequested collection: Sat, 16 Jan 2027 at 10:00 SAST\nCurrent status: Awaiting confirmation\nCollection is subject to bakery approval." },
            new EmailDelivery { EventKey="payment/18/verified/customer", Subject="[TEST STORE] Payment received - KSK-000024", TextBody="K Sweet Kreations Co.\n\nKSK-000024\nPayment received: R 450,00\nBalance outstanding: R 0,00\nTEST PAYMENT: no real funds were collected.\nOrder total: R 450,00\nRequested collection: Sat, 16 Jan 2027 at 10:00 SAST\nCurrent status: Confirmed\nCollection slot approved by the bakery." },
            new EmailDelivery { EventKey="request/8/saved/business", Subject="[TEST STORE] New custom cake request", TextBody="K Sweet Kreations Co.\n\nCustom cake request #8\nSize: 20 cm\nFlavour: Vanilla\nFilling: Berry\nRequested collection: Sat, 16 Jan 2027 at 10:00 SAST\nSign in to review the customer's design information and prepare a quote." },
            new EmailDelivery { EventKey="quote/3/issued/customer", Subject="[TEST STORE] Your custom cake quote is ready", TextBody="K Sweet Kreations Co.\n\nCustom cake request #8\nQuoted price: R 680,00\nAccept before: Fri, 08 Jan 2027 at 16:00 SAST\nOpen your request to review the quote and its notes. Accept the quote, then pay the 50% deposit securely. The balance is due one day before collection." }
        };
        var directory = Environment.GetEnvironmentVariable("KSK_EMAIL_PREVIEW_DIR");
        for (var i = 0; i < examples.Length; i++)
        {
            var html = BakeryEmailTemplate.Render(examples[i], Config());
            Assert.Contains("TEST STORE", html);
            if (!string.IsNullOrWhiteSpace(directory)) { Directory.CreateDirectory(directory); File.WriteAllText(Path.Combine(directory, $"email-{i + 1}.html"), html); }
        }
    }
}
