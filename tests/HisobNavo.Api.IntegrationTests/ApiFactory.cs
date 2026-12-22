using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using HisobNavo.Contracts.Auth;
using HisobNavo.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;

namespace HisobNavo.Api.IntegrationTests;

/// <summary>Boots the real API against a throwaway PostgreSQL container (requires Docker).</summary>
public sealed class ApiFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    private readonly PostgreSqlContainer _db = new PostgreSqlBuilder("postgres:17-alpine")
        .Build();

    /// <summary>Underlying PostgreSQL container (used by backup/restore tests).</summary>
    public PostgreSqlContainer Database => _db;

    // Ephemeral per-run key; never a real secret.
    private readonly string _signingKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("ConnectionStrings:Default", _db.GetConnectionString());
        builder.UseSetting("Jwt:SigningKey", _signingKey);
        builder.UseSetting("BackgroundJobs:Enabled", "false");
        builder.UseSetting("Telegram:Mode", "Disabled");
        builder.UseSetting("RateLimiting:AuthPerMinute", "1000");
        // All test clients share one remote address, so the per-IP baseline would throttle the suite.
        builder.UseSetting("RateLimiting:ApiPerMinute", "100000");
    }

    public async Task InitializeAsync()
    {
        await _db.StartAsync();
        using var scope = Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.MigrateAsync();
    }

    public new async Task DisposeAsync()
    {
        await base.DisposeAsync();
        await _db.DisposeAsync();
    }

    private static int _phoneSeq = Random.Shared.Next(1_000_000, 8_000_000);

    public static string NewPhone() => "+99290" + Interlocked.Increment(ref _phoneSeq).ToString("0000000", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Registers a fresh shop owner and returns an authenticated client.</summary>
    public async Task<(HttpClient Client, string Phone)> RegisterShopAsync(string shopName = "Test shop")
    {
        var phone = NewPhone();
        var client = CreateClient();
        var res = await client.PostAsJsonAsync("/api/v1/auth/register",
            new RegisterRequest(shopName, null, "Owner", phone, TestPassword, "ru"));
        res.EnsureSuccessStatusCode();
        var token = await res.Content.ReadFromJsonAsync<TokenResponse>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token!.AccessToken);
        return (client, phone);
    }

    public const string TestPassword = "Test-Passw0rd-123";
}

[CollectionDefinition(Name)]
public sealed class ApiCollection : ICollectionFixture<ApiFactory>
{
    public const string Name = "api";
}
