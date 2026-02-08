using logger.Models;
using Npgsql;

namespace logger.Services;

public static class PostgresDataSourceFactory
{
    private static readonly string[] SupportedHangfireConnectionStringEnvVars =
    [
        "POSTGRES_CONNECTION_STRING",
        "HANGFIRE_CONNECTION_STRING",
        "ConnectionStrings__Hangfire",
        "Postgres__ConnectionString"
    ];

    private static readonly string[] SupportedSourceConnectionStringEnvVars =
    [
        "SOURCE_DB_CONNECTION_STRING",
        "SOURCE_DATABASE_CONNECTION_STRING",
        "ConnectionStrings__SourceDatabase",
        "SourceDatabase__ConnectionString"
    ];

    public static NpgsqlDataSource CreateSourceDataSource(SourceDatabaseOptions options)
    {
        var connectionString = ResolveSourceConnectionString(options);
        var dataSourceBuilder = new NpgsqlDataSourceBuilder(connectionString);
        return dataSourceBuilder.Build();
    }

    public static string ResolveHangfireConnectionString(PostgresOptions options)
    {
        var environmentConnectionString = GetEnvironmentVariable(SupportedHangfireConnectionStringEnvVars);

        if (!string.IsNullOrWhiteSpace(environmentConnectionString))
        {
            return environmentConnectionString;
        }

        if (!string.IsNullOrWhiteSpace(options.ConnectionString))
        {
            return options.ConnectionString;
        }

        throw new InvalidDataException(
            $"Hangfire/Postgres connection string is missing. Set one of: {string.Join(", ", SupportedHangfireConnectionStringEnvVars)}.");
    }

    public static string ResolveSourceConnectionString(SourceDatabaseOptions options)
    {
        var environmentConnectionString = GetEnvironmentVariable(SupportedSourceConnectionStringEnvVars);

        if (!string.IsNullOrWhiteSpace(environmentConnectionString))
        {
            return environmentConnectionString;
        }

        if (!string.IsNullOrWhiteSpace(options.ConnectionString))
        {
            return options.ConnectionString;
        }

        throw new InvalidDataException(
            $"Source database connection string is missing. Set one of: {string.Join(", ", SupportedSourceConnectionStringEnvVars)}.");
    }

    private static string? GetEnvironmentVariable(IEnumerable<string> names)
    {
        foreach (var name in names)
        {
            var value = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        var allVariables = Environment.GetEnvironmentVariables();
        foreach (var name in names)
        {
            foreach (var key in allVariables.Keys)
            {
                if (key is string keyString &&
                    string.Equals(keyString, name, StringComparison.OrdinalIgnoreCase))
                {
                    var value = allVariables[key]?.ToString();
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        return value;
                    }
                }
            }
        }

        return null;
    }
}
