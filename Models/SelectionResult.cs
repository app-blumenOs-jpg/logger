namespace logger.Models;

public sealed class SelectionResult
{
    public required string CsvPath { get; init; }
    public int? SeedUsed { get; init; }
    public decimal TotalAmount { get; init; }
    public decimal Threshold { get; init; }
    public decimal SelectedAmount { get; init; }
    public decimal DeltaFromThreshold { get; init; }
    public bool IsExactMatch { get; init; }
    public int SelectedCount { get; init; }
    public int TotalRows { get; init; }
    public int SelectedVendorCount { get; init; }
    public int TotalVendorCount { get; init; }
    public decimal MaxVendorSharePercentInSelection { get; init; }
    public IReadOnlyList<VendorContribution> VendorContributions { get; init; } = [];
    public IReadOnlyList<SelectedPayment> SelectedRows { get; init; } = [];
}

public sealed record VendorContribution(
    string VendorId,
    int RowCount,
    decimal Amount,
    decimal SharePercent);

public sealed record SelectedPayment(
    string PaymentId,
    string CustomerId,
    decimal Amount,
    string Status,
    string Channel,
    string VendorId,
    DateTimeOffset CreatedAt,
    string Token,
    decimal? VendorCommissionAmount);
