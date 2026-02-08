namespace logger.Models;

public sealed class PostgresPingResult
{
    public required string Database { get; init; }
    public required string ServerVersion { get; init; }
    public DateTimeOffset ServerUtcNow { get; init; }
    public DateTimeOffset CheckedAtUtc { get; init; }
}
