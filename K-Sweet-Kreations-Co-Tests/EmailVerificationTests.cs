using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using K_Sweet_Kreations_Co_Backend_API.Services;
using Microsoft.Extensions.Configuration;

namespace K_Sweet_Kreations_Co_Tests;

public class EmailVerificationTests
{
    private sealed class Provider(HttpStatusCode status, object body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("https://api.brevo.com/v3/senders", request.RequestUri!.ToString());
            Assert.Null(request.Content);
            return Task.FromResult(new HttpResponseMessage(status) { Content = JsonContent.Create(body) });
        }
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProviderCheckReportsOnlyActiveSenderOrBlockedIpAndNeverSendsEmail(bool approved)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
            ["Brevo:ApiKey"] = "fixture-key", ["Brevo:SenderEmail"] = "bakery@example.test"
        }).Build();
        object body = approved ? new { senders = new[] { new { email = "bakery@example.test", active = true } } }
            : new { message = "Unrecognised IP address 192.0.2.40. Authorize this connection." };
        var client = new BrevoEmailClient(new HttpClient(new Provider(approved ? HttpStatusCode.OK : HttpStatusCode.Unauthorized, body)), config);
        var result = JsonSerializer.SerializeToElement(await client.VerifySender());
        Assert.Equal(approved, result.GetProperty("ready").GetBoolean());
        Assert.Equal(approved ? 200 : 401, result.GetProperty("providerStatus").GetInt32());
        Assert.Equal(approved ? null : "192.0.2.40", result.GetProperty("blockedIp").GetString());
        Assert.DoesNotContain("fixture-key", result.ToString());
    }
}
