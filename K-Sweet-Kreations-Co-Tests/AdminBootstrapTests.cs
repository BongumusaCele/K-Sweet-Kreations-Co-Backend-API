using K_Sweet_Kreations_Co_Backend_API.Data;
using K_Sweet_Kreations_Co_Backend_API.Models;
using K_Sweet_Kreations_Co_Backend_API.Seeders;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace K_Sweet_Kreations_Co_Tests;

public class AdminBootstrapTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BootstrapCreatesOnlyOneAdminAndNeverPromotesExistingCustomer(bool existingCustomer)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
            ["SeedAdmin:Email"] = "owner@example.test", ["SeedAdmin:Password"] = "BootstrapOnly-Password123!"
        }).Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddDbContext<ApplicationDbContext>(o => o.UseSqlite(connection));
        services.AddScoped<IPasswordHasher<UserAccount>, PasswordHasher<UserAccount>>();
        await using var provider = services.BuildServiceProvider();
        using (var scope = provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            await db.Database.EnsureCreatedAsync();
            if (existingCustomer) { db.UserAccounts.Add(new UserAccount { Email = "owner@example.test", FullName = "Customer", Role = "Customer" }); await db.SaveChangesAsync(); }
        }
        if (existingCustomer) await Assert.ThrowsAsync<InvalidOperationException>(() => AdminSeeder.SeedAdminAsync(provider));
        else { await AdminSeeder.SeedAdminAsync(provider); await AdminSeeder.SeedAdminAsync(provider); }
        using var verifyScope = provider.CreateScope();
        var verify = verifyScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var account = await verify.UserAccounts.SingleAsync();
        Assert.Equal(existingCustomer ? "Customer" : "Admin", account.Role);
        Assert.Empty(await verify.Products.ToListAsync());
        Assert.Empty(await verify.CustomerOrders.ToListAsync());
        Assert.Empty(await verify.Payments.ToListAsync());
        Assert.Empty(await verify.EmailDeliveries.ToListAsync());
        if (!existingCustomer)
            Assert.NotEqual(PasswordVerificationResult.Failed, verifyScope.ServiceProvider.GetRequiredService<IPasswordHasher<UserAccount>>()
                .VerifyHashedPassword(account, account.PasswordHash, "BootstrapOnly-Password123!"));
    }
}
