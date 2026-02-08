namespace logger.Models;

public sealed class SelectionRequest
{
    public DateOnly? Date { get; init; }
    public decimal? MaxVendorSharePercent { get; init; }
    public int? Attempts { get; init; }
    public int? MinVendorCount { get; init; }
    public int? Seed { get; init; }
}
