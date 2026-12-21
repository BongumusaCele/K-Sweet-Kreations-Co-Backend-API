using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace K_Sweet_Kreations_Co_Backend_API.Data;

public class PostgresDesignFactory : IDesignTimeDbContextFactory<PostgresDbContext>
{
    public PostgresDbContext CreateDbContext(string[] args) => new(new DbContextOptionsBuilder<PostgresDbContext>()
        .UseNpgsql("Host=localhost;Database=SchemaOnly").Options);
}
