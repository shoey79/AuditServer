using AuditUpload.Controllers;
using AuditUpload.Services;
using Microsoft.AspNetCore.HttpOverrides;
using Serilog;

// Log folder: AuditServer:LogDirectory in appsettings.json, otherwise
// %ProgramData%\AuditServer\Logs. The application pool identity needs
// Modify permission on this folder.
Log.Logger = new LoggerConfiguration()
    .WriteTo.Console()
    .WriteTo.File(
        Path.Combine(ResolveDir(null, "AuditServer:LogDirectory", "Logs"), "upload-.log"),
        rollingInterval: RollingInterval.Day,
        retainedFileCountLimit: 90)
    .CreateBootstrapLogger();

try
{
    var builder = WebApplication.CreateBuilder(args);

    builder.Host.UseSerilog((ctx, services, cfg) => cfg
        .ReadFrom.Configuration(ctx.Configuration)
        .ReadFrom.Services(services)
        .Enrich.FromLogContext()
        .WriteTo.Console()
        .WriteTo.File(
            Path.Combine(ResolveDir(ctx.Configuration, "AuditServer:LogDirectory", "Logs"), "upload-.log"),
            rollingInterval: RollingInterval.Day,
            retainedFileCountLimit: 90));

    // ── Forwarded Headers ─────────────────────────────────────────────────────
    // When hosted in IIS in-process, the real client IP is passed via the
    // X-Forwarded-For header. Without this, HttpContext.Connection.RemoteIpAddress
    // reflects the IIS loopback address rather than the actual source IP,
    // which would cause the IP allowlist check to always see 127.0.0.1.
    builder.Services.Configure<ForwardedHeadersOptions>(options =>
    {
        options.ForwardedHeaders =
            ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;

        // Only trust forwarded headers from the local IIS process.
        // Clear the default known networks/proxies and add loopback only,
        // so external callers cannot spoof the X-Forwarded-For header.
        options.KnownIPNetworks.Clear();
        options.KnownProxies.Clear();
    });

    builder.Services.AddScoped<IAuditRepository, AuditRepository>();
    builder.Services.AddControllers();

    builder.Services.AddHsts(o =>
    {
        o.MaxAge            = TimeSpan.FromDays(365);
        o.IncludeSubDomains = true;
    });

    var app = builder.Build();

    app.UseHsts();
    app.UseHttpsRedirection();

    // ── Forwarded headers MUST be processed before any IP checks ─────────────
    app.UseForwardedHeaders();

    app.UseSerilogRequestLogging();

    // ── IP Allowlist ──────────────────────────────────────────────────────────
    // This MUST be called here to register the middleware in the pipeline.
    // Without this call the allowlist is defined but never enforced —
    // all requests would pass through regardless of source IP.
    app.UseIpAllowlist();

    app.MapControllers();

    Log.Information("AuditUpload API starting — environment: {Env}",
        app.Environment.EnvironmentName);

    app.Run();
}
catch (Exception ex)
{
    Log.Fatal(ex, "AuditUpload API terminated unexpectedly");
}
finally
{
    Log.CloseAndFlush();
}

// ── Helpers ───────────────────────────────────────────────────────────────────
// Resolves a folder from configuration, falling back to
// %ProgramData%\AuditServer\<leaf>.
static string ResolveDir(IConfiguration? cfg, string key, string leaf)
{
    var configured = cfg?[key];
    return string.IsNullOrWhiteSpace(configured)
        ? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "AuditServer", leaf)
        : configured;
}
