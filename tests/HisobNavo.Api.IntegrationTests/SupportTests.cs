using System.Net;
using System.Net.Http.Json;
using HisobNavo.Contracts.Platform;
using Npgsql;

namespace HisobNavo.Api.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class SupportTests(ApiFactory factory)
{
    private async Task PromoteToPlatformAdminAsync(string phone)
    {
        await using var conn = new NpgsqlConnection(factory.Database.GetConnectionString());
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("UPDATE users SET is_platform_admin = true WHERE phone = @p", conn);
        cmd.Parameters.AddWithValue("p", phone);
        Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
    }

    private static async Task<SupportTicketDto> CreateAsync(HttpClient client, string subject)
    {
        var res = await client.PostAsJsonAsync("/api/v1/support", new CreateSupportTicketRequest(subject, "Cannot print the receipt"));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return (await res.Content.ReadFromJsonAsync<SupportTicketDto>())!;
    }

    [Fact]
    public async Task Tickets_are_isolated_per_shop_and_validated()
    {
        var (a, _) = await factory.RegisterShopAsync("Support A");
        var (b, _) = await factory.RegisterShopAsync("Support B");
        var ticket = await CreateAsync(a, "Printer");
        Assert.Equal("Open", ticket.Status);

        Assert.Single((await a.GetFromJsonAsync<List<SupportTicketDto>>("/api/v1/support"))!, t => t.Id == ticket.Id);
        Assert.DoesNotContain((await b.GetFromJsonAsync<List<SupportTicketDto>>("/api/v1/support"))!, t => t.Id == ticket.Id);

        // Another shop cannot close it.
        Assert.Equal(HttpStatusCode.NotFound, (await b.PostAsync($"/api/v1/support/{ticket.Id}/close", null)).StatusCode);

        var empty = await a.PostAsJsonAsync("/api/v1/support", new CreateSupportTicketRequest(" ", "text"));
        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
    }

    [Fact]
    public async Task Only_platform_admin_can_list_and_reply()
    {
        var (shop, _) = await factory.RegisterShopAsync("Support shop");
        var (admin, adminPhone) = await factory.RegisterShopAsync("Platform");
        var ticket = await CreateAsync(shop, "Help with stock");

        Assert.Equal(HttpStatusCode.Forbidden, (await shop.GetAsync("/api/v1/support/admin")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await shop.PostAsJsonAsync($"/api/v1/support/admin/{ticket.Id}/reply", new SupportReplyRequest("self-answer"))).StatusCode);

        await PromoteToPlatformAdminAsync(adminPhone);
        var all = (await admin.GetFromJsonAsync<List<SupportTicketDto>>("/api/v1/support/admin"))!;
        var listed = Assert.Single(all, t => t.Id == ticket.Id);
        Assert.Equal("Support shop", listed.ShopName);

        var replied = await admin.PostAsJsonAsync($"/api/v1/support/admin/{ticket.Id}/reply", new SupportReplyRequest("Open Inventory → Receipts"));
        Assert.Equal(HttpStatusCode.OK, replied.StatusCode);

        var seen = Assert.Single((await shop.GetFromJsonAsync<List<SupportTicketDto>>("/api/v1/support"))!, t => t.Id == ticket.Id);
        Assert.Equal("Answered", seen.Status);
        Assert.Equal("Open Inventory → Receipts", seen.Reply);

        // The shop closes it; a closed ticket is read-only and hidden from the default admin queue.
        Assert.Equal(HttpStatusCode.NoContent, (await shop.PostAsync($"/api/v1/support/{ticket.Id}/close", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict,
            (await admin.PostAsJsonAsync($"/api/v1/support/admin/{ticket.Id}/reply", new SupportReplyRequest("again"))).StatusCode);
        Assert.DoesNotContain((await admin.GetFromJsonAsync<List<SupportTicketDto>>("/api/v1/support/admin"))!, t => t.Id == ticket.Id);
        Assert.Contains((await admin.GetFromJsonAsync<List<SupportTicketDto>>("/api/v1/support/admin?includeClosed=true"))!, t => t.Id == ticket.Id);

        // The admin's reply is audited in the ticket's shop, not the admin's own.
        await using var conn = new NpgsqlConnection(factory.Database.GetConnectionString());
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT count(*) FROM audit_logs a JOIN support_tickets t ON t.shop_id = a.shop_id WHERE a.action = 'support.ticket_replied' AND a.entity_id = @id AND t.id = @id", conn);
        cmd.Parameters.AddWithValue("id", ticket.Id);
        Assert.Equal(1L, await cmd.ExecuteScalarAsync());
    }
}
