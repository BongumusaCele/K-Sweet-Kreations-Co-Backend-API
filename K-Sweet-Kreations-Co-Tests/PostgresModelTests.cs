using K_Sweet_Kreations_Co_Backend_API.Data;
using K_Sweet_Kreations_Co_Backend_API.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace K_Sweet_Kreations_Co_Tests;

public class PostgresModelTests
{
    [Fact]
    public void PostgresSchemaHasIndependentMigrationsAndConcurrencyProtection()
    {
        using var db = new PostgresDbContext(new DbContextOptionsBuilder<PostgresDbContext>().UseNpgsql("Host=localhost;Database=MetadataOnly").Options);
        Assert.False(db.Database.HasPendingModelChanges());
        var script = db.GetService<IMigrator>().GenerateScript();
        Assert.Contains("CREATE TABLE \"EmailDeliveries\"", script);
        Assert.Contains("CREATE TABLE \"DataProtectionKeys\"", script);
        Assert.Contains("CREATE TABLE \"WebsiteSubmissions\"", script);
        Assert.DoesNotContain("[OrderId]", script);
        var entity = db.Model.FindEntityType(typeof(CustomerOrder))!;
        Assert.Null(entity.FindProperty(nameof(CustomerOrder.Version)));
        Assert.True(entity.FindProperty("PgVersion")!.IsConcurrencyToken);
    }
}
