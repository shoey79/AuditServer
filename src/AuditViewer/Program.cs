using AuditViewer.Services;
using Microsoft.AspNetCore.Authentication.Negotiate;
using Microsoft.AspNetCore.DataProtection;
using Serilog;

// Log folder: AuditServer:LogDirectory in appsettings.json, otherwise
// %ProgramData%\AuditServer\Logs. The application pool identity needs
// Modify permission on this folder.
Log.Logger = new LoggerConfiguration()
    .WriteTo.Console()
    .WriteTo.File(
        Path.Combine(ResolveDir(null, "AuditServer:LogDirectory", "Logs"), "viewer-.log"),
        rollingInterval: RollingInterval.Day,
        retainedFileCountLimit: 90)
    .CreateBootstrapLogger();

try
{
    var builder = WebApplication.CreateBuilder(args);

    // Windows group (DOMAIN\GroupName) whose members may use the viewer.
    var viewerGroup = builder.Configuration["Authorization:AllowedGroup"];
    if (string.IsNullOrWhiteSpace(viewerGroup) || viewerGroup.Contains("CHANGE_ME"))
        throw new InvalidOperationException(
            "Authorization:AllowedGroup is not configured in appsettings.json. " +
            "Set it to the Windows group allowed to use the viewer, e.g. DOMAIN\\AuditViewers.");

    // ── Serilog ───────────────────────────────────────────────────────────────
    builder.Host.UseSerilog((ctx, services, cfg) => cfg
        .ReadFrom.Configuration(ctx.Configuration)
        .ReadFrom.Services(services)
        .Enrich.FromLogContext()
        .WriteTo.Console()
        .WriteTo.File(
            Path.Combine(ResolveDir(ctx.Configuration, "AuditServer:LogDirectory", "Logs"), "viewer-.log"),
            rollingInterval: RollingInterval.Day,
            retainedFileCountLimit: 90));

    // ── Data Protection ───────────────────────────────────────────────────────
    // Persists the key ring to disk so keys survive App Pool recycles.
    // Resolves the "ephemeral key repository" and "in-memory repository" warnings
    // seen in the startup log.
    builder.Services.AddDataProtection()
        .PersistKeysToFileSystem(
            new DirectoryInfo(
                ResolveDir(builder.Configuration, "AuditServer:DataProtectionDirectory", "DataProtection")))
        .SetApplicationName("AuditViewer");

    // ── IIS Integration ───────────────────────────────────────────────────────
    // AutomaticAuthentication = true instructs IIS to populate the
    // WindowsIdentity — including all group memberships — before passing
    // the request to the application. This is what makes User.IsInRole work.
    builder.Services.Configure<IISOptions>(options =>
    {
        options.AutomaticAuthentication = true;
    });

    // ── Windows Authentication ────────────────────────────────────────────────
    builder.Services.AddAuthentication(NegotiateDefaults.AuthenticationScheme)
        .AddNegotiate();

    // ── Authorisation ─────────────────────────────────────────────────────────
    // AuditViewers policy: authenticated + member of the configured viewer group.
    // FallbackPolicy applies this to every endpoint including static files.
    // Nothing is served until Windows Auth succeeds and the group is satisfied.
    builder.Services.AddAuthorization(options =>
    {
        options.AddPolicy("AuditViewers", policy =>
        {
            policy.RequireAuthenticatedUser();
            policy.RequireRole(viewerGroup);
        });

        options.FallbackPolicy = options.GetPolicy("AuditViewers");
    });

    // ── Services ──────────────────────────────────────────────────────────────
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
    app.UseSerilogRequestLogging();

    // Authentication and authorisation run BEFORE static files.
    // The index.html page is not served until the user is authenticated
    // and confirmed to be in the configured viewer group.
    app.UseAuthentication();
    app.UseAuthorization();

    // ── Suppress credential prompt on auth failure ────────────────────────────
    // By default a 401 response causes browsers to show a username/password
    // prompt. Since only Kerberos is permitted (NTLM removed from IIS providers)
    // there is no valid use for a manual credential entry — the user either has
    // a valid Kerberos ticket or they do not.
    // This middleware intercepts any 401 or 403 before the response is sent and
    // replaces it with an HTML error page, preventing the browser prompt entirely.
    // The WWW-Authenticate header is also cleared so the browser has no auth
    // challenge to respond to.
    app.Use(async (context, next) =>
    {
        await next(context);

        if (context.Response.HasStarted) return;

        if (context.Response.StatusCode == 401)
        {
            context.Response.Headers.Remove("WWW-Authenticate");
            context.Response.ContentType = "text/html; charset=utf-8";
            await context.Response.WriteAsync(AccessDeniedPage(
                "Authentication Required",
                "Kerberos authentication failed or is not available.",
                "Ensure you are accessing this system from a domain-joined " +
                "machine using a valid domain account. " +
                "Contact your system administrator if this issue persists."));
        }
        else if (context.Response.StatusCode == 403)
        {
            context.Response.ContentType = "text/html; charset=utf-8";
            await context.Response.WriteAsync(AccessDeniedPage(
                "Access Denied",
                "Your account is not authorised to access this system.",
                "Membership of <strong>" +
                System.Net.WebUtility.HtmlEncode(viewerGroup) + "</strong> " +
                "is required. Contact your system administrator to request access."));
        }
    });

    app.UseDefaultFiles();
    app.UseStaticFiles();

    app.MapControllers();

    Log.Information("AuditViewer starting — environment: {Env}",
        app.Environment.EnvironmentName);

    app.Run();
}
catch (Exception ex)
{
    Log.Fatal(ex, "AuditViewer terminated unexpectedly");
}
finally
{
    Log.CloseAndFlush();
}

// ── Access denied page helper ─────────────────────────────────────────────────
// Returns a self-contained HTML error page. No external resources are
// referenced — the page renders correctly without an internet connection.
static string AccessDeniedPage(string title, string heading, string detail)
{
    return
        "<!DOCTYPE html>" +
        "<html lang=\"en\">" +
        "<head>" +
        "<meta charset=\"UTF-8\"/>" +
        "<meta name=\"viewport\" content=\"width=device-width, initial-scale=1.0\"/>" +
        $"<title>Audit Log Viewer \u2014 {title}</title>" +
        "<style>" +
        "*, *::before, *::after { box-sizing: border-box; margin: 0; padding: 0; }" +
        "body {" +
        "  background: #0b0d12; color: #c8d3e8;" +
        "  font-family: 'Segoe UI', system-ui, -apple-system, sans-serif;" +
        "  display: flex; align-items: center; justify-content: center;" +
        "  min-height: 100vh; }" +
        ".card {" +
        "  background: #11141c; border: 1px solid #2d3549; border-radius: 8px;" +
        "  padding: 48px 56px; text-align: center; max-width: 480px; width: 90%; }" +
        ".icon { font-size: 44px; margin-bottom: 20px; line-height: 1; }" +
        "h1 { font-size: 18px; font-weight: 600; color: #f0f4ff; margin-bottom: 12px; }" +
        ".detail { font-size: 13px; color: #7a88a8; line-height: 1.7; }" +
        ".detail strong { color: #c8d3e8;" +
        "  font-family: 'Cascadia Code', Consolas, monospace; font-size: 12px; }" +
        ".rule { border: none; border-top: 1px solid #252c3c; margin: 24px 0; }" +
        ".footer { font-size: 11px; color: #4a5470;" +
        "  font-family: 'Cascadia Code', Consolas, monospace; }" +
        "</style>" +
        "</head>" +
        "<body>" +
        "<div class=\"card\">" +
        "<div class=\"icon\">&#x1F512;</div>" +
        $"<h1>{heading}</h1>" +
        $"<p class=\"detail\">{detail}</p>" +
        "<hr class=\"rule\"/>" +
        $"<p class=\"footer\">Audit Log Viewer &mdash; {title}</p>" +
        "</div>" +
        "</body>" +
        "</html>";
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
