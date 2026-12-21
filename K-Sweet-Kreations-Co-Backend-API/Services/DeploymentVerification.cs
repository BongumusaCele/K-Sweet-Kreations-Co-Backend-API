using K_Sweet_Kreations_Co_Backend_API.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace K_Sweet_Kreations_Co_Backend_API.Services;

public static class DeploymentVerification
{
    // Operator-only process command; no public diagnostics endpoint or secret output.
    public static async Task<int> Run(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        var config = scope.ServiceProvider.GetRequiredService<IConfiguration>();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var stage = "database";
        try
        {
            if (!await db.Database.CanConnectAsync()) throw new InvalidOperationException();
            Console.WriteLine($"Database verified: admins={await db.UserAccounts.CountAsync(u => u.Role == "Admin")}, products={await db.Products.CountAsync()}, orders={await db.CustomerOrders.CountAsync()}, requests={await db.CustomCakeRequests.CountAsync()}, payments={await db.Payments.CountAsync()}.");
            stage = "persistent recovery keys";
            var protector = services.GetRequiredService<IDataProtectionProvider>().CreateProtector("KSweet.DeploymentCheck");
            var original = Guid.NewGuid().ToString();
            if (protector.Unprotect(protector.Protect(original)) != original) throw new InvalidOperationException();
            if (config.GetValue<bool>("Hosting:PersistKeysToDatabase") && !await db.DataProtectionKeys.AnyAsync()) throw new InvalidOperationException();
            Console.WriteLine("Persistent recovery-key roundtrip verified.");
            stage = "private object storage";
            var storage = services.GetRequiredService<MediaStorage>();
            var name = Guid.NewGuid().ToString("N") + ".png";
            var bytes = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a5qkAAAAASUVORK5CYII=");
            try
            {
                await storage.Save("products", name, new MemoryStream(bytes));
                await using var input = await storage.Open("products", name) ?? throw new InvalidOperationException();
                using var output = new MemoryStream();
                await input.CopyToAsync(output);
                if (!bytes.SequenceEqual(output.ToArray())) throw new InvalidOperationException();
            }
            finally { await storage.Delete("products", name); }
            Console.WriteLine("Object storage upload/read/delete verified; no product record created.");
            stage = "Brevo verification";
            if (string.IsNullOrWhiteSpace(config["Brevo:ApiKey"])) { Console.WriteLine("Brevo API key is not configured."); return 2; }
            var verification = await scope.ServiceProvider.GetRequiredService<BrevoEmailClient>().VerifySender();
            var result = System.Text.Json.JsonSerializer.SerializeToElement(verification);
            Console.WriteLine("Brevo sender API verification: HTTP " + result.GetProperty("providerStatus").GetInt32() + ". No email was sent.");
            if (result.GetProperty("blockedIp").GetString() is string ip) Console.WriteLine("Brevo blocked deployment egress IP: " + ip);
            return result.GetProperty("ready").GetBoolean() ? 0 : 2;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine("Deployment verification failed at " + stage + " (" + e.GetType().Name + "). No credentials were printed.");
            return 1;
        }
    }
}
