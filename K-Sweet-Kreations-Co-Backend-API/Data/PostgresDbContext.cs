using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.DataProtection;

namespace K_Sweet_Kreations_Co_Backend_API.Data;

public partial class ApplicationDbContext : IDataProtectionKeyContext
{
    public DbSet<DataProtectionKey> DataProtectionKeys { get; set; } = null!;
}

// A separate context gives PostgreSQL its own initial migration and snapshot.
// Existing SQL Server migrations and local databases remain independent.
public class PostgresDbContext(DbContextOptions<PostgresDbContext> options, IConfiguration? configuration = null, IDataProtectionProvider? protection = null)
    : ApplicationDbContext(options, configuration, protection)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        foreach (var index in modelBuilder.Model.GetEntityTypes().SelectMany(e => e.GetIndexes()))
            if (index.GetFilter() is string filter) index.SetFilter(filter.Replace('[', '"').Replace(']', '"'));
        modelBuilder.Entity<Models.CustomerOrder>().Ignore(o => o.Version);
        modelBuilder.Entity<Models.CustomerOrder>().Property<uint>("PgVersion").IsRowVersion();
    }
}
