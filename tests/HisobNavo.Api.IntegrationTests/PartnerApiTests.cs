using System.Net;
using System.Net.Http.Json;
using HisobNavo.Contracts;
using HisobNavo.Contracts.Inventory;
using HisobNavo.Contracts.Partner;
using HisobNavo.Contracts.Shops;
using Npgsql;

namespace HisobNavo.Api.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class PartnerApiTests(ApiFactory factory)
{
    private HttpClient PartnerClient(string? secret)
    {
        var client = factory.CreateClient();
        if (secret is not null)
        {
            client.DefaultRequestHeaders.Add("X-Api-Key", secret);
        }

        return client;
    }

    private static async Task<CreatedApiKeyDto> CreateKeyAsync(HttpClient owner, string name = "Accounting")
    {
        var res = await owner.PostAsJsonAsync("/api/v1/partner-keys", new CreateApiKeyRequest(name));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return (await res.Content.ReadFromJsonAsync<CreatedApiKeyDto>())!;
    }

    private static async Task<ProductDto> CreateProductAsync(HttpClient owner, string name)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/catalog/products")
        {
            Content = JsonContent.Create(new SaveProductRequest(name, null, null, "pcs", null, 12.5m, null, 0m, false, true)),
            Headers = { { Headers.IdempotencyKey, Guid.NewGuid().ToString() } },
        };
        var res = await owner.SendAsync(req);
        res.EnsureSuccessStatusCode();
        return (await res.Content.ReadFromJsonAsync<ProductDto>())!;
    }

    private async Task SetPlanAsync(string phone, string plan)
    {
        await using var conn = new NpgsqlConnection(factory.Database.GetConnectionString());
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "UPDATE subscriptions SET plan = @plan WHERE shop_id = (SELECT shop_id FROM shop_members m JOIN users u ON u.id = m.user_id WHERE u.phone = @p)", conn);
        cmd.Parameters.AddWithValue("plan", plan);
        cmd.Parameters.AddWithValue("p", phone);
        Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
    }

    [Fact]
    public async Task Key_reads_only_its_own_shop_and_secret_is_shown_once()
    {
        var (a, _) = await factory.RegisterShopAsync("Partner A");
        var (b, _) = await factory.RegisterShopAsync("Partner B");
        var productA = await CreateProductAsync(a, "Partner tea A");
        var productB = await CreateProductAsync(b, "Partner tea B");
        var created = await CreateKeyAsync(a);
        Assert.StartsWith("hn_", created.Secret, StringComparison.Ordinal);
        Assert.StartsWith(created.Key.Prefix, created.Secret, StringComparison.Ordinal);

        // The list never exposes the secret.
        var listJson = await a.GetStringAsync("/api/v1/partner-keys");
        Assert.DoesNotContain(created.Secret, listJson, StringComparison.Ordinal);
        Assert.Contains(created.Key.Prefix, listJson, StringComparison.Ordinal);

        var partner = PartnerClient(created.Secret);
        var page = (await partner.GetFromJsonAsync<PartnerPageDto<PartnerProductDto>>("/api/partner/v1/products"))!;
        var item = Assert.Single(page.Items);
        Assert.Equal(productA.Id, item.Id);
        Assert.Equal(12.5m, item.SalePrice);
        Assert.DoesNotContain(page.Items, p => p.Id == productB.Id);

        var stockOfOther = (await partner.GetFromJsonAsync<List<PartnerStockDto>>($"/api/partner/v1/stock?productId={productB.Id}"))!;
        Assert.Empty(stockOfOther);

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var summary = (await partner.GetFromJsonAsync<PartnerSalesSummaryDto>($"/api/partner/v1/sales/summary?from={today.AddDays(-7):yyyy-MM-dd}&to={today.AddDays(1):yyyy-MM-dd}"))!;
        Assert.Equal(0, summary.SalesCount);

        var invalidRange = await partner.GetAsync($"/api/partner/v1/sales/summary?from={today:yyyy-MM-dd}&to={today.AddDays(-1):yyyy-MM-dd}");
        Assert.Equal(HttpStatusCode.BadRequest, invalidRange.StatusCode);

        var used = (await a.GetFromJsonAsync<List<ApiKeyDto>>("/api/v1/partner-keys"))!.Single(k => k.Id == created.Key.Id);
        Assert.NotNull(used.LastUsedAt);
    }

    [Fact]
    public async Task Key_cannot_write_or_reach_the_user_api()
    {
        var (owner, _) = await factory.RegisterShopAsync("Partner write");
        var created = await CreateKeyAsync(owner);
        var partner = PartnerClient(created.Secret);

        var write = await partner.PostAsJsonAsync("/api/partner/v1/products",
            new SaveProductRequest("Injected", null, null, "pcs", null, 1m, null, 0m, false, true));
        Assert.False(write.IsSuccessStatusCode);

        // The key is not a bearer token: the regular API stays closed.
        Assert.Equal(HttpStatusCode.Unauthorized, (await partner.GetAsync("/api/v1/catalog/products")).StatusCode);

        var page = (await partner.GetFromJsonAsync<PartnerPageDto<PartnerProductDto>>("/api/partner/v1/products"))!;
        Assert.Equal(0, page.Total);
    }

    [Fact]
    public async Task Missing_invalid_and_revoked_keys_get_401()
    {
        var (owner, _) = await factory.RegisterShopAsync("Partner revoke");
        var created = await CreateKeyAsync(owner);

        Assert.Equal(HttpStatusCode.Unauthorized, (await PartnerClient(null).GetAsync("/api/partner/v1/products")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await PartnerClient("hn_" + new string('0', 64)).GetAsync("/api/partner/v1/products")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await PartnerClient("garbage").GetAsync("/api/partner/v1/products")).StatusCode);

        var partner = PartnerClient(created.Secret);
        Assert.Equal(HttpStatusCode.OK, (await partner.GetAsync("/api/partner/v1/products")).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await owner.PostAsync($"/api/v1/partner-keys/{created.Key.Id}/revoke", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await owner.PostAsync($"/api/v1/partner-keys/{created.Key.Id}/revoke", null)).StatusCode);

        var after = await partner.GetAsync("/api/partner/v1/products");
        Assert.Equal(HttpStatusCode.Unauthorized, after.StatusCode);
        Assert.Contains("api_key_invalid", await after.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        await using var conn = new NpgsqlConnection(factory.Database.GetConnectionString());
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT count(*) FROM audit_logs WHERE entity_id = @id AND action IN ('partner.api_key_created', 'partner.api_key_revoked')", conn);
        cmd.Parameters.AddWithValue("id", created.Key.Id);
        Assert.Equal(2L, (long)(await cmd.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task Plan_without_partner_api_blocks_issuing_and_using_keys()
    {
        var (owner, phone) = await factory.RegisterShopAsync("Partner plan");
        var created = await CreateKeyAsync(owner);

        await SetPlanAsync(phone, "Pro");
        Assert.Equal(HttpStatusCode.PaymentRequired,
            (await owner.PostAsJsonAsync("/api/v1/partner-keys", new CreateApiKeyRequest("Second"))).StatusCode);
        Assert.Equal(HttpStatusCode.PaymentRequired, (await PartnerClient(created.Secret).GetAsync("/api/partner/v1/products")).StatusCode);

        // Existing keys stay visible and revocable after a downgrade.
        Assert.Single((await owner.GetFromJsonAsync<List<ApiKeyDto>>("/api/v1/partner-keys"))!);
        Assert.Equal(HttpStatusCode.NoContent, (await owner.PostAsync($"/api/v1/partner-keys/{created.Key.Id}/revoke", null)).StatusCode);
    }

    [Fact]
    public async Task Name_is_required_and_active_keys_are_limited()
    {
        var (owner, _) = await factory.RegisterShopAsync("Partner limit");
        var empty = await owner.PostAsJsonAsync("/api/v1/partner-keys", new CreateApiKeyRequest(" "));
        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);

        for (var i = 0; i < 5; i++)
        {
            await CreateKeyAsync(owner, $"Key {i}");
        }

        var sixth = await owner.PostAsJsonAsync("/api/v1/partner-keys", new CreateApiKeyRequest("Key 6"));
        Assert.Equal(HttpStatusCode.BadRequest, sixth.StatusCode);
        Assert.Contains("api_key_limit_reached", await sixth.Content.ReadAsStringAsync(), StringComparison.Ordinal);

    }
}
