using HisobNavo.Api.Endpoints;
using HisobNavo.Api.Hosting;
using HisobNavo.Application;
using HisobNavo.Infrastructure;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.HttpOverrides;

var builder = WebApplication.CreateBuilder(args);

// Largest legitimate body is a 5 MB Excel import; reject anything bigger before it is buffered.
builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = builder.Configuration.GetValue("Limits:MaxRequestBodyBytes", 8L * 1024 * 1024));

builder.Services.AddApplication();
builder.Services.AddInfrastructure(builder.Configuration, builder.Configuration.GetValue("BackgroundJobs:Enabled", true));
builder.Services.AddJwtAuth(builder.Configuration);
builder.Services.AddAppRateLimiting(builder.Configuration);
builder.Services.AddObservability(builder.Configuration);
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<DomainExceptionHandler>();
builder.Services.AddOpenApi();
builder.Services.Configure<ForwardedHeadersOptions>(o => o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto);

var app = builder.Build();

if (app.Environment.IsDevelopment() && app.Configuration.GetValue("Database:MigrateOnStartup", false))
{
    await app.MigrateDatabaseAsync();
}

app.UseForwardedHeaders();
app.UseExceptionHandler();
app.UseStatusCodePages();
if (!app.Environment.IsDevelopment())
{
    app.UseHsts();
}

app.UseHttpsRedirection();
app.UseSecurityHeaders();

app.UseBlazorFrameworkFiles();
app.UseStaticFiles();

app.UseRouting();
// After authentication so per-user partitions see the JWT subject; before the tenant lookup so throttled
// requests never reach the database.
app.UseAuthentication();
app.UseRateLimiter();
app.UseMiddleware<CurrentUserMiddleware>();
app.UseAuthorization();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = c => c.Tags.Contains("ready") });

var api = app.MapGroup("/api/v1").RequireAuthorization();
api.MapAuth().MapShop().MapLedger().MapSales().MapInventory().MapSuppliers().MapReports().MapPlatform().MapTelegramWebhook();
app.MapPartnerApi();
app.Map("/api/{**rest}", () => Results.NotFound()).AllowAnonymous().ExcludeFromDescription();

app.MapFallbackToFile("index.html");

app.Run();

public partial class Program;
