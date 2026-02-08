namespace logger.Models;

public sealed class HangfireOptions
{
    public bool Enabled { get; set; } = true;
    public string DashboardPath { get; set; } = "/hangfire";
    public int WorkerCount { get; set; } = 10;
    public bool EnableRecurringHeartbeatJob { get; set; } = true;
    public string HeartbeatCronExpression { get; set; } = "*/5 * * * *";
}
