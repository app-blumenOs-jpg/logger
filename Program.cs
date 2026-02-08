using Hangfire;
using Hangfire.PostgreSql;
using logger.Models;
using logger.Services;
using Microsoft.Extensions.Options;
using Npgsql;

DotEnvLoader.Load(Directory.GetCurrentDirectory());

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();
builder.Services.Configure<SelectionModelOptions>(
    builder.Configuration.GetSection("SelectionModel"));
builder.Services.Configure<PostgresOptions>(
    builder.Configuration.GetSection("Postgres"));
builder.Services.Configure<SourceDatabaseOptions>(
    builder.Configuration.GetSection("SourceDatabase"));
builder.Services.Configure<HangfireOptions>(
    builder.Configuration.GetSection("Hangfire"));
var hangfireEnabled = builder.Configuration.GetValue<bool?>("Hangfire:Enabled") ?? true;
builder.Services.AddSingleton<NpgsqlDataSource>(sp =>
{
    var options = sp.GetRequiredService<IOptions<SourceDatabaseOptions>>().Value;
    return PostgresDataSourceFactory.CreateSourceDataSource(options);
});
if (hangfireEnabled)
{
    builder.Services.AddHangfire((sp, configuration) =>
    {
        var postgresOptions = sp.GetRequiredService<IOptions<PostgresOptions>>().Value;
        var connectionString = PostgresDataSourceFactory.ResolveHangfireConnectionString(postgresOptions);
        configuration
            .SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
            .UseSimpleAssemblyNameTypeSerializer()
            .UseRecommendedSerializerSettings()
            .UsePostgreSqlStorage(options =>
                options.UseNpgsqlConnection(connectionString));
    });
    builder.Services.AddHangfireServer(options =>
    {
        var workerCount = builder.Configuration.GetValue<int?>("Hangfire:WorkerCount") ?? 10;
        options.WorkerCount = workerCount > 0 ? workerCount : 10;
    });
    builder.Services.AddSingleton<HangfireDemoJobs>();
}
builder.Services.AddSingleton<PostgresConnectionService>();
builder.Services.AddSingleton<VendorThresholdSelectionService>();
builder.Services.AddSingleton<SelectionCsvExporter>();

var app = builder.Build();
var hangfireOptions = app.Services.GetRequiredService<IOptions<HangfireOptions>>().Value;

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseHttpsRedirection();

if (hangfireOptions.Enabled)
{
    app.UseHangfireDashboard(hangfireOptions.DashboardPath);
}

app.MapPost("/api/selections/vendor-threshold", async (
    SelectionRequest? request,
    VendorThresholdSelectionService service,
    SelectionCsvExporter csvExporter,
    CancellationToken cancellationToken) =>
{
    try
    {
        var result = await service.SelectAsync(request, cancellationToken);
        var csvBytes = csvExporter.ExportSelectedRows(result);
        var fileName = $"vendor-threshold-selection-{DateTime.UtcNow:yyyyMMdd-HHmmss}.csv";
        return Results.File(csvBytes, "text/csv", fileName);
    }
    catch (FileNotFoundException ex)
    {
        return Results.NotFound(new { error = ex.Message });
    }
    catch (InvalidDataException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
})
.Accepts<SelectionRequest>("application/json")
.Produces(StatusCodes.Status200OK, contentType: "text/csv")
.WithName("SelectVendorThresholdRows");

app.MapGet("/api/postgres/ping", async (
    PostgresConnectionService postgresConnectionService,
    CancellationToken cancellationToken) =>
{
    try
    {
        var result = await postgresConnectionService.PingAsync(cancellationToken);
        return Results.Ok(result);
    }
    catch (PostgresException ex)
    {
        return Results.Problem(
            title: "Postgres query failed.",
            detail: ex.MessageText,
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }
    catch (NpgsqlException ex)
    {
        return Results.Problem(
            title: "Postgres connection failed.",
            detail: ex.Message,
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }
})
.Produces<PostgresPingResult>(StatusCodes.Status200OK, contentType: "application/json")
.Produces(StatusCodes.Status503ServiceUnavailable)
.WithName("PingPostgres");

if (hangfireOptions.Enabled)
{
    app.MapPost("/api/jobs/enqueue-heartbeat", (
        IBackgroundJobClient backgroundJobs) =>
    {
        var jobId = backgroundJobs.Enqueue<HangfireDemoJobs>(job => job.LogHeartbeatAsync());
        return Results.Ok(new { jobId });
    })
    .Produces(StatusCodes.Status200OK, contentType: "application/json")
    .WithName("EnqueueHeartbeatJob");

    if (hangfireOptions.EnableRecurringHeartbeatJob)
    {
        RecurringJob.AddOrUpdate<HangfireDemoJobs>(
            recurringJobId: "heartbeat-job",
            methodCall: job => job.LogHeartbeatAsync(),
            cronExpression: hangfireOptions.HeartbeatCronExpression);
    }
}

app.Run();
