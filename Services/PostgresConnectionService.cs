using logger.Models;
using Npgsql;

namespace logger.Services;

public sealed class PostgresConnectionService
{
    private readonly NpgsqlDataSource _dataSource;

    public PostgresConnectionService(NpgsqlDataSource dataSource)
    {
        _dataSource = dataSource;
    }

    public async Task<PostgresPingResult> PingAsync(CancellationToken cancellationToken)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "select current_database(), version(), now() at time zone 'utc';";

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new InvalidDataException("Postgres ping query returned no rows.");
        }

        return new PostgresPingResult
        {
            Database = reader.GetString(0),
            ServerVersion = reader.GetString(1),
            ServerUtcNow = new DateTimeOffset(reader.GetFieldValue<DateTime>(2), TimeSpan.Zero),
            CheckedAtUtc = DateTimeOffset.UtcNow
        };
    }
}
