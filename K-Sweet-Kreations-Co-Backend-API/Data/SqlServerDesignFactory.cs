using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace K_Sweet_Kreations_Co_Backend_API.Data;

// Schema generation must not depend on the current developer's provider or secrets.
public class SqlServerDesignFactory : IDesignTimeDbContextFactory<ApplicationDbContext>
{
    public ApplicationDbContext CreateDbContext(string[] args) => new(new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseSqlServer("Server=(localdb)\\MSSQLLocalDB;Database=SchemaOnly;Trusted_Connection=True").Options);
}
