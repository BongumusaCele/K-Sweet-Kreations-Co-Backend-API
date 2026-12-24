using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using K_Sweet_Kreations_Co_Backend_API.Models;

namespace K_Sweet_Kreations_Co_Backend_API.Services;

public record EmailSendResult(string State, string? MessageId = null, string? Error = null, TimeSpan? RetryAfter = null);

public class BrevoEmailClient(HttpClient client, IConfiguration configuration)
{
    public bool Ready => (!configuration.GetValue<bool>("LocalPreview:Enabled") || configuration.GetValue<bool>("LocalPreview:SendEmails")) && configuration.GetValue<bool>("Brevo:Enabled") &&
        !string.IsNullOrWhiteSpace(configuration["Brevo:ApiKey"]) && EmailEvents.ValidAddress(configuration["Brevo:SenderEmail"]) &&
        EmailEvents.ValidAddress(configuration["Brevo:BusinessEmail"]);

    public async Task<object> VerifySender(CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(configuration["Brevo:ApiKey"]))
            return new { ready = false, providerStatus = 0, blockedIp = (string?)null, error = "Email credentials are not configured" };
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.brevo.com/v3/senders");
        request.Headers.Add("api-key", configuration["Brevo:ApiKey"]);
        try
        {
            using var response = await client.SendAsync(request, cancellationToken);
            var json = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
            var ready = response.IsSuccessStatusCode && json.TryGetProperty("senders", out var senders) && senders.EnumerateArray().Any(sender =>
                sender.TryGetProperty("email", out var email) && string.Equals(email.GetString(), configuration["Brevo:SenderEmail"], StringComparison.OrdinalIgnoreCase) &&
                sender.TryGetProperty("active", out var active) && active.ValueKind == JsonValueKind.True);
            string? blockedIp = null;
            if (!response.IsSuccessStatusCode && json.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String)
            {
                var ip = System.Text.RegularExpressions.Regex.Match(message.GetString() ?? "", @"\b(?:\d{1,3}\.){3}\d{1,3}\b");
                if (ip.Success) blockedIp = ip.Value;
            }
            return new { ready, providerStatus = (int)response.StatusCode, blockedIp,
                error = ready ? null : response.IsSuccessStatusCode ? "Sender is not active" : "Provider rejected this server connection" };
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or TaskCanceledException)
        { return new { ready = false, providerStatus = 0, blockedIp = (string?)null, error = "Email provider could not be verified" }; }
    }
    public async Task<EmailSendResult> Send(EmailDelivery email, CancellationToken cancellationToken)
    {
        if (!Ready) return new("Failed", Error: "Email configuration incomplete");
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.brevo.com/v3/smtp/email");
        request.Headers.Add("api-key", configuration["Brevo:ApiKey"]);
        // Stable across retries. Both representations are supported by Brevo integrations.
        request.Headers.Add("idempotencyKey", email.Id.ToString());
        var html = BakeryEmailTemplate.Render(email, configuration);
        request.Content = JsonContent.Create(new {
            sender = new { email = configuration["Brevo:SenderEmail"], name = configuration["Brevo:SenderName"] ?? "K Sweet Kreations Co." },
            to = new[] { new { email = email.Recipient } },
            replyTo = new { email = configuration["Brevo:BusinessEmail"] },
            subject = email.Subject, textContent = email.TextBody, htmlContent = html,
            headers = new Dictionary<string, string> { ["IdempotencyKey"] = email.Id.ToString() },
            tags = new[] { "bakery-transactional" }
        });
        try
        {
            using var response = await client.SendAsync(request, cancellationToken);
            JsonElement body = default;
            try { body = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken); }
            catch (JsonException) { }
            string? Field(string key) => body.ValueKind == JsonValueKind.Object && body.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            if (response.IsSuccessStatusCode)
                return Field("messageId") is string id ? new("Accepted", id) : new("Uncertain", Error: "Provider acceptance response incomplete");
            if (Field("code") == "duplicate_parameter" && Field("message")?.Contains("idempotency", StringComparison.OrdinalIgnoreCase) == true)
                return new("Accepted", Error: "Provider already accepted this idempotency key");
            if (response.StatusCode == HttpStatusCode.TooManyRequests ||
                (Field("message")?.Contains("credit", StringComparison.OrdinalIgnoreCase) == true && (int)response.StatusCode == 400))
            {
                var delay = response.Headers.RetryAfter?.Delta ?? (response.Headers.RetryAfter?.Date - DateTimeOffset.UtcNow) ?? TimeSpan.FromHours(1);
                return new("Retry", Error: "Provider quota or rate limit", RetryAfter: delay < TimeSpan.FromMinutes(1) ? TimeSpan.FromMinutes(1) : delay);
            }
            if ((int)response.StatusCode >= 500 || response.StatusCode == HttpStatusCode.RequestTimeout)
                return new("Ambiguous", Error: "Provider temporarily unavailable");
            return new("Failed", Error: "Provider rejected request: HTTP " + (int)response.StatusCode);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return new("Ambiguous", Error: "Provider timeout"); }
        catch (HttpRequestException) { return new("Ambiguous", Error: "Provider connection interrupted"); }
    }
}
