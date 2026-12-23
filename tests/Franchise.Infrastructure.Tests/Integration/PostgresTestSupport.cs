using Franchise.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Franchise.Infrastructure.Tests.Integration;

/// <summary>Opt-in switch for the tests that need a real PostgreSQL: they run
/// only when TEST_DATABASE_URL is set (CI integration job, or a local
/// container) and are reported as skipped otherwise, so a plain
/// <c>dotnet test</c> keeps working without any database.</summary>
public static class IntegrationEnvironment
{
    public const string DatabaseUrlVariable = "TEST_DATABASE_URL";

    public const string Category = "Integration";

    public static string? DatabaseUrl => Environment.GetEnvironmentVariable(DatabaseUrlVariable);

    /// <summary>Accepts the URL the CI provides (postgres://user:pass@host:port/db?sslmode=disable)
    /// or an Npgsql connection string.</summary>
    public static string ToConnectionString(string url)
    {
        if (!url.Contains("://", StringComparison.Ordinal))
        {
            return url;
        }

        var uri = new Uri(url);
        var userInfo = uri.UserInfo.Split(':', 2);
        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = uri.Host,
            Port = uri.IsDefaultPort || uri.Port < 0 ? 5432 : uri.Port,
            Database = Uri.UnescapeDataString(uri.AbsolutePath.Trim('/')),
            Username = Uri.UnescapeDataString(userInfo[0]),
            Password = userInfo.Length > 1 ? Uri.UnescapeDataString(userInfo[1]) : null,
            SslMode = SslModeFrom(uri.Query),
        };
        return builder.ConnectionString;
    }

    private static SslMode SslModeFrom(string query)
    {
        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = pair.Split('=', 2);
            if (kv[0] == "sslmode" && kv.Length == 2 && Enum.TryParse<SslMode>(kv[1], true, out var mode))
            {
                return mode;
            }
        }

        return SslMode.Prefer;
    }
}

/// <summary>A fact that is skipped when no test database is configured.</summary>
public sealed class IntegrationFactAttribute : FactAttribute
{
    public IntegrationFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(IntegrationEnvironment.DatabaseUrl))
        {
            Skip = $"{IntegrationEnvironment.DatabaseUrlVariable} is not set: no PostgreSQL to run against.";
        }
    }
}

/// <summary>A disposable PostgreSQL database created next to the configured
/// one: every test gets its own, so tests are independent, re-runnable and
/// never touch existing data. (A schema would not do: the Npgsql migrations
/// history lookup only looks in the default schema.)</summary>
public sealed class PostgresSchema : IAsyncDisposable
{
    private readonly string _adminConnectionString;

    private PostgresSchema(string adminConnectionString, string name)
    {
        _adminConnectionString = adminConnectionString;
        Name = name;
        ConnectionString = new NpgsqlConnectionStringBuilder(adminConnectionString) { Database = name, Pooling = false }.ConnectionString;
    }

    /// <summary>Name of the database.</summary>
    public string Name { get; }

    public string ConnectionString { get; }

    public static async Task<PostgresSchema> CreateAsync()
    {
        var admin = IntegrationEnvironment.ToConnectionString(IntegrationEnvironment.DatabaseUrl!);
        var schema = new PostgresSchema(admin, "it_" + Guid.NewGuid().ToString("N"));
        await schema.ExecuteAdminAsync($"CREATE DATABASE \"{schema.Name}\"");
        return schema;
    }

    public FranchiseDbContext NewContext() =>
        new(new DbContextOptionsBuilder<FranchiseDbContext>().UseNpgsql(ConnectionString).Options);

    public async Task MigrateAsync()
    {
        await using var db = NewContext();
        await LockedMigrator.MigrateAsync(db);
    }

    public async Task<T?> ScalarAsync<T>(string sql)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        var value = await command.ExecuteScalarAsync();
        return value is null or DBNull ? default : (T)value;
    }

    public async ValueTask DisposeAsync()
    {
        await ExecuteAdminAsync($"DROP DATABASE IF EXISTS \"{Name}\" WITH (FORCE)");
    }

    private async Task ExecuteAdminAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(_adminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
