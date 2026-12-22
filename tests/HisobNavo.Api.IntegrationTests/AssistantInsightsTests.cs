using System.Net;
using System.Net.Http.Json;
using HisobNavo.Contracts;
using HisobNavo.Contracts.Inventory;
using HisobNavo.Contracts.Platform;
using HisobNavo.Contracts.Sales;
using HisobNavo.Contracts.Shops;
using Npgsql;

namespace HisobNavo.Api.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class AssistantInsightsTests(ApiFactory factory)
{
    private static HttpRequestMessage Post<T>(string url, T body) => new(HttpMethod.Post, url)
    {
        Content = JsonContent.Create(body),
        Headers = { { Headers.IdempotencyKey, Guid.NewGuid().ToString() } },
    };

    private static async Task<AssistantAnswerDto> AskAsync(HttpClient client, string question)
    {
        var res = await client.PostAsJsonAsync("/api/v1/assistant/ask", new AssistantAskRequest(question, "ru"));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return (await res.Content.ReadFromJsonAsync<AssistantAnswerDto>())!;
    }

    [Fact]
    public async Task New_shop_gets_honest_insufficient_data_answers()
    {
        var (client, _) = await factory.RegisterShopAsync();

        var forecast = await AskAsync(client, "прогноз спроса");
        Assert.Equal("forecast", forecast.Intent);
        Assert.True(forecast.InsufficientData);
        Assert.Contains("14", forecast.Formula, StringComparison.Ordinal);
        Assert.Null(forecast.ProposedAction); // forecasts never propose writes

        var anomalies = await AskAsync(client, "были аномалии?");
        Assert.Equal("anomalies", anomalies.Intent);
        Assert.True(anomalies.InsufficientData);
        Assert.NotNull(anomalies.Formula);
    }

    [Fact]
    public async Task Forecast_uses_sales_history_and_stays_in_tenant()
    {
        var (client, _) = await factory.RegisterShopAsync();
        var warehouse = (await client.GetFromJsonAsync<List<WarehouseDto>>("/api/v1/shop/warehouses"))!.Single(w => w.IsDefault);
        var cash = (await client.GetFromJsonAsync<List<PaymentMethodDto>>("/api/v1/shop/payment-methods"))!.Single(m => m.Code == "Cash");
        var product = (await (await client.SendAsync(Post("/api/v1/catalog/products",
            new SaveProductRequest("Forecast tea", null, null, "pcs", null, 10m, null, 0m, false, true)))).Content.ReadFromJsonAsync<ProductDto>())!;
        (await client.SendAsync(Post("/api/v1/inventory/receipts", new CreateGoodsReceiptRequest(
            warehouse.Id, null, null, null, [new ReceiptLineRequest(product.Id, 10m, 6m, null, null, null)], 0m, null, null)))).EnsureSuccessStatusCode();
        (await client.PostAsJsonAsync("/api/v1/shifts", new OpenShiftRequest(null, cash.MoneyAccountId, 0m))).EnsureSuccessStatusCode();
        var sale = (await (await client.SendAsync(Post("/api/v1/sales", new CreateSaleRequest(null, warehouse.Id, null,
            [new SaleLineRequest(product.Id, 3m, null, 0m)], 0m, null, [new SalePaymentRequest(cash.Id, false, 30m)], null, false, false))))
            .Content.ReadFromJsonAsync<SaleDto>())!;

        // Move the sale 20 days back so the shop has 21 days of history.
        await using (var conn = new NpgsqlConnection(factory.Database.GetConnectionString()))
        {
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand("UPDATE sales SET created_at = created_at - interval '20 days' WHERE id = @id", conn);
            cmd.Parameters.AddWithValue("id", sale.Id);
            Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
        }

        var forecast = await AskAsync(client, "на сколько дней хватит товара");
        Assert.Equal("forecast", forecast.Intent);
        Assert.False(forecast.InsufficientData);
        var row = Assert.Single(forecast.Rows);
        Assert.Contains("Forecast tea", row.Label, StringComparison.Ordinal);
        Assert.Equal(49.0m, row.Value); // stock 7 / (3 sold / 21 days = 0.143 per day)

        var (other, _) = await factory.RegisterShopAsync("Other shop");
        var foreign = await AskAsync(other, "прогноз спроса");
        Assert.True(foreign.InsufficientData);
        Assert.Empty(foreign.Rows);
    }
}
