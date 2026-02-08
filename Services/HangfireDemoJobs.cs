using Microsoft.Extensions.Logging;

namespace logger.Services;

public sealed class HangfireDemoJobs
{
    private readonly ILogger<HangfireDemoJobs> _logger;

    public HangfireDemoJobs(ILogger<HangfireDemoJobs> logger)
    {
        _logger = logger;
    }

    public Task LogHeartbeatAsync()
    {
        _logger.LogInformation("Hangfire heartbeat executed at {TimestampUtc}", DateTimeOffset.UtcNow);
        return Task.CompletedTask;
    }
}
