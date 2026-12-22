using ASync.Api;
using ASync.Api.Auth;
using ASync.Api.Hubs;
using ASync.Api.Services;
using ASync.Api.Services.Push;
using ASync.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);
// Optional local overrides (not committed to Git); appsettings.Local.example.json lists every setting.
builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: true);

var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")
    ?? "Host=localhost;Port=5432;Database=async;Username=async;Password=async";

// `dotnet ASync.Api.dll secrets show`: print the database-stored secrets as environment variables, then exit.
if (SecretsCommand.Matches(args))
    return await SecretsCommand.RunAsync(args, connectionString, builder.Configuration);

builder.Services
    .AddDatabase(connectionString)
    .AddCore()
    .AddUsageAndHealth()
    .AddPurges()
    .AddPushAndAlerts(builder.Configuration)
    .AddAsyncAuth(builder.Configuration)
    .AddRateLimits()
    .AddRealtime()
    .AddApi(builder.Configuration);

var app = builder.Build();

// Migrations on startup, then the token signing key (which may be stored in the database).
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    app.Logger.LogInformation("Applying database migrations…");
    await db.Database.MigrateAsync();
    app.Logger.LogInformation("Database migrations applied.");
    await app.Services.GetRequiredService<JwtKeyService>().InitializeAsync(app.Configuration, db, app.Logger);
}

if (app.Configuration.GetValue<bool>("TrustForwardedHeaders"))
    app.UseForwardedHeaders();
app.UseDefaultFiles();
app.UseStaticFiles();
app.Services.GetRequiredService<ClientRequirements>(); // a wrong setting stops the start, not the first device
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();
app.MapControllers();
app.MapHub<SyncHub>("/hubs/sync");
app.MapHealthChecks("/health").AllowAnonymous();
app.MapFallbackToFile("index.html"); // the React app, for every non-API route

var push = app.Services.GetRequiredService<PushSettings>();
app.Logger.LogInformation("ASync server starting. Single sign-on is {Oidc}. Push mode: {Push}.",
    app.Services.GetRequiredService<OidcSettings>().Enabled ? "on" : "off", push.Mode);
if (push.Warning is { } pushWarning) app.Logger.LogWarning("{Warning}", pushWarning);
app.Run();
return 0;

/// <summary>Visible to integration tests (WebApplicationFactory).</summary>
public partial class Program;
