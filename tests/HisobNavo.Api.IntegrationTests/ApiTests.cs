using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using HisobNavo.Contracts;
using HisobNavo.Contracts.Auth;
using HisobNavo.Contracts.Inventory;
using HisobNavo.Contracts.Ledger;
using HisobNavo.Contracts.Sales;
using HisobNavo.Contracts.Shops;

namespace HisobNavo.Api.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class ApiTests(ApiFactory factory)
{
    private static HttpRequestMessage Post<T>(string url, T body, Guid? key = null)
    {
        var msg = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        msg.Headers.Add(Headers.IdempotencyKey, (key ?? Guid.NewGuid()).ToString());
        return msg;
    }

    private static async Task<CustomerDto> CreateCustomerAsync(HttpClient client, string name = "Customer")
    {
        var res = await client.SendAsync(Post("/api/v1/customers", new SaveCustomerRequest(name, null, null, null, false, null, null)));
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        return (await res.Content.ReadFromJsonAsync<CustomerDto>())!;
    }

    [Fact]
    public async Task Health_live_is_anonymous()
    {
        var res = await factory.CreateClient().GetAsync(new Uri("/health/live", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
    }

    [Fact]
    public async Task Api_requires_authentication()
    {
        var res = await factory.CreateClient().GetAsync(new Uri("/api/v1/customers", UriKind.Relative));
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    [Fact]
    public async Task Register_then_login_and_me()
    {
        var (client, phone) = await factory.RegisterShopAsync("Login shop");

        var me = await client.GetFromJsonAsync<MeResponse>("/api/v1/auth/me");
        Assert.Equal("Owner", me!.Role);
        Assert.Equal("Login shop", me.ShopName);

        var anon = factory.CreateClient();
        var ok = await anon.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest(phone, ApiFactory.TestPassword, null));
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);

        var bad = await anon.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest(phone, "wrong-password-1", null));
        Assert.True(bad.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.BadRequest, $"Got {bad.StatusCode}");
        Assert.Equal("application/problem+json", bad.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Repeated_idempotency_key_returns_200_with_same_resource()
    {
        var (client, _) = await factory.RegisterShopAsync();
        var key = Guid.NewGuid();
        var body = new SaveCustomerRequest("Idem", null, null, null, false, null, null);

        var first = await client.SendAsync(Post("/api/v1/customers", body, key));
        var second = await client.SendAsync(Post("/api/v1/customers", body, key));

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal((await first.Content.ReadFromJsonAsync<CustomerDto>())!.Id, (await second.Content.ReadFromJsonAsync<CustomerDto>())!.Id);
    }

    [Fact]
    public async Task Archived_customer_releases_phone_and_restore_rechecks_it()
    {
        var (client, _) = await factory.RegisterShopAsync();
        var body = new SaveCustomerRequest("First", "901112233", null, null, false, null, null);
        var first = await client.SendAsync(Post("/api/v1/customers", body));
        var firstId = (await first.Content.ReadFromJsonAsync<CustomerDto>())!.Id;

        var duplicate = await client.SendAsync(Post("/api/v1/customers", body with { Name = "Dup" }));
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);

        (await client.PostAsync(new Uri($"/api/v1/customers/{firstId}/archive", UriKind.Relative), null)).EnsureSuccessStatusCode();
        var second = await client.SendAsync(Post("/api/v1/customers", body with { Name = "Second" }));
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);

        var restore = await client.PostAsync(new Uri($"/api/v1/customers/{firstId}/restore", UriKind.Relative), null);
        Assert.Equal(HttpStatusCode.Conflict, restore.StatusCode);
    }

    [Fact]
    public async Task Other_shop_data_is_invisible_404()
    {
        var (ownerA, _) = await factory.RegisterShopAsync("Shop A");
        var (ownerB, _) = await factory.RegisterShopAsync("Shop B");
        var customer = await CreateCustomerAsync(ownerA);

        var res = await ownerB.GetAsync(new Uri($"/api/v1/customers/{customer.Id}", UriKind.Relative));
        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);

        var list = await ownerB.GetStringAsync(new Uri("/api/v1/customers", UriKind.Relative));
        Assert.DoesNotContain(customer.Id.ToString(), list, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Card_repayment_applies_deduction_and_closes_debt_by_gross()
    {
        var (client, _) = await factory.RegisterShopAsync();
        var customer = await CreateCustomerAsync(client);

        var methods = await client.GetFromJsonAsync<List<PaymentMethodDto>>("/api/v1/shop/payment-methods");
        var card = methods!.Single(m => m.Code == "Card");
        var validFrom = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-1));
        var rule = await client.PostAsJsonAsync("/api/v1/shop/deduction-rules",
            new CreateDeductionRuleRequest(card.Id, "Commission", 0.03m, validFrom, "test"));
        rule.EnsureSuccessStatusCode();

        var issue = await client.SendAsync(Post("/api/v1/operations",
            new CreateOperationRequest(customer.Id, "DebtIssue", 100m, null, null, null, false, false)));
        Assert.Equal(HttpStatusCode.Created, issue.StatusCode);
        Assert.Equal(100m, (await issue.Content.ReadFromJsonAsync<CreateOperationResponse>())!.CustomerBalance);

        var repay = await client.SendAsync(Post("/api/v1/operations",
            new CreateOperationRequest(customer.Id, "DebtRepayment", 100m, card.Id, null, null, false, false)));
        Assert.Equal(HttpStatusCode.Created, repay.StatusCode);
        var result = (await repay.Content.ReadFromJsonAsync<CreateOperationResponse>())!;

        Assert.Equal(100m, result.Operation.GrossAmount);
        Assert.Equal(3m, result.Operation.DeductionAmount);
        Assert.Equal(97m, result.Operation.NetAmount);
        Assert.Equal(0m, result.CustomerBalance);
    }

    [Fact]
    public async Task Invalid_amount_is_rejected_with_problem_details()
    {
        var (client, _) = await factory.RegisterShopAsync();
        var customer = await CreateCustomerAsync(client);

        var res = await client.SendAsync(Post("/api/v1/operations",
            new CreateOperationRequest(customer.Id, "DebtIssue", 1_000_000.01m, null, null, null, false, false)));

        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.Equal("application/problem+json", res.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Overpayment_requires_confirmation()
    {
        var (client, _) = await factory.RegisterShopAsync();
        var customer = await CreateCustomerAsync(client);
        var methods = await client.GetFromJsonAsync<List<PaymentMethodDto>>("/api/v1/shop/payment-methods");
        var cash = methods!.Single(m => m.IsCash);

        await client.SendAsync(Post("/api/v1/operations", new CreateOperationRequest(customer.Id, "DebtIssue", 50m, null, null, null, false, false)));
        var unconfirmed = await client.SendAsync(Post("/api/v1/operations",
            new CreateOperationRequest(customer.Id, "DebtRepayment", 80m, cash.Id, null, null, false, false)));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unconfirmed.StatusCode); // NeedsConfirmation contract used by the PWA

        var confirmed = await client.SendAsync(Post("/api/v1/operations",
            new CreateOperationRequest(customer.Id, "DebtRepayment", 80m, cash.Id, null, null, false, true)));
        Assert.Equal(HttpStatusCode.Created, confirmed.StatusCode);
        var balance = (await confirmed.Content.ReadFromJsonAsync<CreateOperationResponse>())!.CustomerBalance;
        Assert.Equal(decimal.Parse("-30", CultureInfo.InvariantCulture), balance);
    }

    [Fact]
    public async Task Credit_score_ignores_reversed_entries_and_is_tenant_isolated()
    {
        var (client, _) = await factory.RegisterShopAsync();
        var customer = await CreateCustomerAsync(client);
        var url = new Uri($"/api/v1/customers/{customer.Id}/credit", UriKind.Relative);

        var fresh = await client.GetFromJsonAsync<CustomerCreditDto>(url);
        Assert.Equal("New", fresh!.Grade);

        var issue = await client.SendAsync(Post("/api/v1/operations", new CreateOperationRequest(customer.Id, "DebtIssue", 500m, null, null, null, false, false)));
        var op = (await issue.Content.ReadFromJsonAsync<CreateOperationResponse>())!.Operation;
        (await client.SendAsync(Post($"/api/v1/operations/{op.Id}/reverse", new ReverseOperationRequest("mistake")))).EnsureSuccessStatusCode();
        Assert.Equal("New", (await client.GetFromJsonAsync<CustomerCreditDto>(url))!.Grade);

        await client.SendAsync(Post("/api/v1/operations", new CreateOperationRequest(customer.Id, "DebtIssue", 100m, null, null, null, false, false)));
        var scored = await client.GetFromJsonAsync<CustomerCreditDto>(url);
        Assert.Equal(100m, scored!.TotalBorrowed);
        Assert.Contains(scored.Grade, new[] { "A", "B", "C", "D" });
        Assert.InRange(scored.Score, 0, 100);

        var (other, _) = await factory.RegisterShopAsync("Other");
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync(url)).StatusCode);
    }

    [Fact]
    public async Task Owner_can_reverse_and_double_reverse_is_rejected()
    {
        var (client, _) = await factory.RegisterShopAsync();
        var customer = await CreateCustomerAsync(client);
        var issue = await client.SendAsync(Post("/api/v1/operations", new CreateOperationRequest(customer.Id, "DebtIssue", 40m, null, null, null, false, false)));
        var op = (await issue.Content.ReadFromJsonAsync<CreateOperationResponse>())!.Operation;

        var rev = await client.SendAsync(Post($"/api/v1/operations/{op.Id}/reverse", new ReverseOperationRequest("mistake")));
        Assert.Equal(HttpStatusCode.Created, rev.StatusCode);
        Assert.Equal(0m, (await rev.Content.ReadFromJsonAsync<CreateOperationResponse>())!.CustomerBalance);

        var again = await client.SendAsync(Post($"/api/v1/operations/{op.Id}/reverse", new ReverseOperationRequest("again")));
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
    }

    [Fact]
    public async Task Product_list_supports_search_ordering_and_low_stock_filter()
    {
        var (client, _) = await factory.RegisterShopAsync();
        foreach (var (name, min) in new[] { ("Shakar", 5m), ("Ard", 0m), ("Choy", 2m) })
        {
            var res = await client.SendAsync(Post("/api/v1/catalog/products",
                new SaveProductRequest(name, null, null, "pcs", null, 10m, null, min, false, true)));
            Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        }

        var all = (await client.GetFromJsonAsync<PagedResult<ProductDto>>("/api/v1/catalog/products?page=1&pageSize=50&search="))!;
        Assert.Equal(["Ard", "Choy", "Shakar"], all.Items.Select(p => p.Name));
        Assert.Equal(3, all.Total);

        var found = (await client.GetFromJsonAsync<PagedResult<ProductDto>>("/api/v1/catalog/products?search=ch"))!;
        Assert.Equal("Choy", Assert.Single(found.Items).Name);

        // No stock yet: only products with a positive minimum are "low".
        var low = (await client.GetFromJsonAsync<PagedResult<ProductDto>>("/api/v1/catalog/products?lowOnly=true"))!;
        Assert.Equal(["Choy", "Shakar"], low.Items.Select(p => p.Name));
    }

    [Fact]
    public async Task Receipt_then_pos_sale_moves_stock_and_sale_is_idempotent()
    {
        var (client, _) = await factory.RegisterShopAsync();
        var warehouse = (await client.GetFromJsonAsync<List<WarehouseDto>>("/api/v1/shop/warehouses"))!.Single(w => w.IsDefault);
        var cash = (await client.GetFromJsonAsync<List<PaymentMethodDto>>("/api/v1/shop/payment-methods"))!.Single(m => m.Code == "Cash");
        var product = await (await client.SendAsync(Post("/api/v1/catalog/products",
            new SaveProductRequest("Non", null, null, "pcs", null, 10m, null, 0m, false, true)))).Content.ReadFromJsonAsync<ProductDto>();

        var receipt = await client.SendAsync(Post("/api/v1/inventory/receipts", new CreateGoodsReceiptRequest(
            warehouse.Id, null, null, null, [new ReceiptLineRequest(product!.Id, 10m, 6m, null, null, null)], 0m, null, null)));
        Assert.Equal(HttpStatusCode.Created, receipt.StatusCode);

        (await client.PostAsJsonAsync("/api/v1/shifts", new OpenShiftRequest(null, cash.MoneyAccountId, 0m))).EnsureSuccessStatusCode();

        var sale = new CreateSaleRequest(null, warehouse.Id, null, [new SaleLineRequest(product.Id, 3m, null, 0m)], 0m, null,
            [new SalePaymentRequest(cash.Id, false, 30m)], null, false, false);
        var key = Guid.NewGuid();
        var first = await client.SendAsync(Post("/api/v1/sales", sale, key));
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        var created = (await first.Content.ReadFromJsonAsync<SaleDto>())!;
        Assert.Equal(30m, created.Total);
        Assert.Equal(12m, created.GrossProfit); // 3 × (10 − 6)

        var replay = await client.SendAsync(Post("/api/v1/sales", sale, key));
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(created.Id, (await replay.Content.ReadFromJsonAsync<SaleDto>())!.Id);

        var stock = (await client.GetFromJsonAsync<PagedResult<StockItemDto>>("/api/v1/inventory/stock"))!;
        Assert.Equal(7m, Assert.Single(stock.Items).Quantity);
    }
}
