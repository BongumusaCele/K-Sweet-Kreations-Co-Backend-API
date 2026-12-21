using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace K_Sweet_Kreations_Co_Backend_API.Services;

// Express REST API only. The base URL is fixed; secrets never reach the browser.
public class StitchRejectedException(string message) : WebsiteException(502, message);

public class StitchClient(HttpClient http, IConfiguration configuration)
{
    private static readonly SemaphoreSlim TokenLock = new(1, 1);
    private static string? cachedToken;
    private static string? tokenClient;
    private static string? tokenSecret;
    private static DateTime tokenExpires;
    private static StringContent Json(object body)
    {
        var content = new StringContent(JsonSerializer.Serialize(body, JsonSerializerOptions.Web), System.Text.Encoding.UTF8);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return content;
    }
    private async Task<string> Token()
    {
        await TokenLock.WaitAsync();
        try
        {
            var id = configuration["Stitch:ClientId"];
            var secret = configuration["Stitch:ClientSecret"];
            if (cachedToken != null && id == tokenClient && secret == tokenSecret && tokenExpires > DateTime.UtcNow) return cachedToken;
            using var response = await http.PostAsync("/api/v1/token", Json(new { clientId = id, clientSecret = secret, scope = "client_paymentrequest" }));
            var root = await Read(response);
            cachedToken = root.GetProperty("data").GetProperty("accessToken").GetString() ?? throw new WebsiteException(502, "Stitch did not return a test token.");
            tokenClient = id; tokenSecret = secret; tokenExpires = DateTime.UtcNow.AddMinutes(14);
            return cachedToken;
        }
        finally { TokenLock.Release(); }
    }
    private static async Task<JsonElement> Read(HttpResponseMessage response)
    {
        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.UnprocessableEntity or HttpStatusCode.UnsupportedMediaType)
            throw new StitchRejectedException("Stitch rejected the test checkout. Check the test configuration before preparing a new payment.");
        if (response.StatusCode == HttpStatusCode.Conflict) throw new WebsiteException(409, "Payment may still be processing. Wait for confirmation before trying again.");
        if (response.StatusCode == HttpStatusCode.InternalServerError) {
            var error = await response.Content.ReadFromJsonAsync<JsonElement>();
            if (error.TryGetProperty("code", out var code)) throw new WebsiteException(502, "Stitch returned a server error (" + code.GetString() + "). Check payment status before retrying.");
        }
        if (!response.IsSuccessStatusCode) throw new WebsiteException(response.StatusCode == HttpStatusCode.TooManyRequests ? 429 : 502,
            response.StatusCode == HttpStatusCode.TooManyRequests ? "Stitch is busy. Wait a minute before trying again." : "Stitch could not complete the request. Check the payment status before retrying.");
        var root = await response.Content.ReadFromJsonAsync<JsonElement>();
        if (!root.TryGetProperty("success", out var success) || !success.GetBoolean()) throw new WebsiteException(502, "Stitch returned an unsuccessful response.");
        return root.Clone();
    }
    public async Task<JsonElement> Send(HttpMethod method, string path, object? body = null)
    {
        try
        {
            using var request = new HttpRequestMessage(method, path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await Token());
            if (body != null) request.Content = Json(body);
            using var response = await http.SendAsync(request);
            if (response.StatusCode == HttpStatusCode.Unauthorized) tokenExpires = DateTime.MinValue;
            return await Read(response);
        }
        catch (HttpRequestException) { throw new WebsiteException(502, "Unable to reach Stitch. Check payment status before retrying."); }
        catch (TaskCanceledException) { throw new WebsiteException(504, "Stitch timed out. Check payment status before retrying."); }
        catch (JsonException) { throw new WebsiteException(502, "Stitch returned an unexpected response."); }
    }
    public static JsonElement Payment(JsonElement root) => root.GetProperty("data").GetProperty("payment");
}
