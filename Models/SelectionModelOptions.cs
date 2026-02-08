namespace logger.Models;

public sealed class SelectionModelOptions
{
    public int SourceQueryTimeoutSeconds { get; set; } = 60;
    public decimal MaxVendorSharePercent { get; set; } = 45m;
    public decimal MinimumTotalAmountToRunEngine { get; set; } = 5_000_000m;
    public int MinVendorCount { get; set; } = 2;
    public int Attempts { get; set; } = 400;
    public int MaxSolverAttempts { get; set; } = 40;
    public int SearchTimeoutSeconds { get; set; } = 20;
    public int? Seed { get; set; }
    public int MaxScaledTarget { get; set; } = 1_500_000;
    public int MaxSparseStates { get; set; } = 2_000_000;
    public List<ThresholdBandOptions> ThresholdBands { get; set; } =
    [
        new ThresholdBandOptions { MinTotalAmount = 0m, Threshold = 1_000_000m },
        new ThresholdBandOptions { MinTotalAmount = 10_000_000m, Threshold = 2_000_000m },
        new ThresholdBandOptions { MinTotalAmount = 20_000_000m, Threshold = 3_000_000m },
        new ThresholdBandOptions { MinTotalAmount = 50_000_000m, Threshold = 4_000_000m }
    ];
}

public sealed class ThresholdBandOptions
{
    public decimal MinTotalAmount { get; set; }
    public decimal Threshold { get; set; }
}
