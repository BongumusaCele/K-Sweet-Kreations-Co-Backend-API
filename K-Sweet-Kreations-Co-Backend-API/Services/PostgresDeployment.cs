using Npgsql;

namespace K_Sweet_Kreations_Co_Backend_API.Services;

public static class PostgresDeployment
{
    public static async Task ProvisionRuntimeUser(string connectionString, string password)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var format = new NpgsqlCommand("SELECT CASE WHEN EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'ksk_app') THEN format('ALTER ROLE ksk_app WITH LOGIN PASSWORD %L', @password) ELSE format('CREATE ROLE ksk_app WITH LOGIN PASSWORD %L', @password) END", connection);
        format.Parameters.AddWithValue("password", password);
        var statement = (string)(await format.ExecuteScalarAsync())!;
        // Use the driver directly: never send a password-bearing DDL statement to EF SQL logging.
        try
        {
            await using var create = new NpgsqlCommand(statement, connection);
            await create.ExecuteNonQueryAsync();
            await using var grant = new NpgsqlCommand("GRANT USAGE ON SCHEMA public TO ksk_app; GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA public TO ksk_app; GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA public TO ksk_app; ALTER DEFAULT PRIVILEGES IN SCHEMA public GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO ksk_app; ALTER DEFAULT PRIVILEGES IN SCHEMA public GRANT USAGE, SELECT ON SEQUENCES TO ksk_app;", connection);
            await grant.ExecuteNonQueryAsync();
        }
        catch (PostgresException) { throw new InvalidOperationException("Could not provision the PostgreSQL runtime account. Check migration-user permissions."); }
    }
}
