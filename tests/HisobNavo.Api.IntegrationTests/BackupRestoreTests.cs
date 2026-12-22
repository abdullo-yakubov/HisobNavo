using System.Net;
using System.Net.Http.Json;
using HisobNavo.Contracts;
using HisobNavo.Contracts.Ledger;
using HisobNavo.Contracts.Shops;
using Npgsql;

namespace HisobNavo.Api.IntegrationTests;

/// <summary>
/// Spec §22: "backup восстанавливается на отдельной базе". Uses the same pg_dump/pg_restore
/// flags as scripts/backup.sh and scripts/restore.sh.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class BackupRestoreTests(ApiFactory factory)
{
    private const string DumpPath = "/tmp/hisobnavo-test.dump";

    private static HttpRequestMessage Post<T>(string url, T body)
    {
        var msg = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        msg.Headers.Add(Headers.IdempotencyKey, Guid.NewGuid().ToString());
        return msg;
    }

    [Fact]
    public async Task Backup_restores_into_separate_database_with_identical_data()
    {
        // Arrange: real data through the API (debt 150 → repayment 50 → balance 100).
        var (client, _) = await factory.RegisterShopAsync("Backup shop");
        var created = await client.SendAsync(Post("/api/v1/customers", new SaveCustomerRequest("Backup customer", null, null, null, false, null, null)));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var customer = (await created.Content.ReadFromJsonAsync<CustomerDto>())!;
        var cash = (await client.GetFromJsonAsync<List<PaymentMethodDto>>("/api/v1/shop/payment-methods"))!.Single(m => m.Code == "Cash");
        Assert.Equal(HttpStatusCode.Created, (await client.SendAsync(Post("/api/v1/operations",
            new CreateOperationRequest(customer.Id, "DebtIssue", 150m, null, null, null, false, false)))).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await client.SendAsync(Post("/api/v1/operations",
            new CreateOperationRequest(customer.Id, "DebtRepayment", 50m, cash.Id, null, null, false, false)))).StatusCode);

        var source = new NpgsqlConnectionStringBuilder(factory.Database.GetConnectionString());
        var restoredDb = "restore_" + Guid.NewGuid().ToString("N")[..12];
        var restored = new NpgsqlConnectionStringBuilder(source.ConnectionString) { Database = restoredDb };

        // Act: dump → create a separate database → restore.
        await ExecAsync("pg_dump", "-U", source.Username!, "-d", source.Database!, "--format=custom", "--no-owner", "--no-privileges", "-f", DumpPath);
        await ExecAsync("createdb", "-U", source.Username!, restoredDb);
        try
        {
            await ExecAsync("pg_restore", "-U", source.Username!, "-d", restoredDb, "--no-owner", "--no-privileges", "--exit-on-error", DumpPath);

            // Assert: every table has the same row count, and the ledger is intact.
            var sourceCounts = await TableCountsAsync(source.ConnectionString);
            var restoredCounts = await TableCountsAsync(restored.ConnectionString);
            Assert.NotEmpty(sourceCounts);
            Assert.Equal(sourceCounts, restoredCounts);

            await using var conn = new NpgsqlConnection(restored.ConnectionString);
            await conn.OpenAsync();
            await using (var cmd = new NpgsqlCommand("SELECT balance FROM customers WHERE id = @id", conn))
            {
                cmd.Parameters.AddWithValue("id", customer.Id);
                Assert.Equal(100m, (decimal)(await cmd.ExecuteScalarAsync())!);
            }

            await using (var cmd = new NpgsqlCommand("SELECT count(*) FROM operations WHERE customer_id = @id", conn))
            {
                cmd.Parameters.AddWithValue("id", customer.Id);
                Assert.Equal(2L, (long)(await cmd.ExecuteScalarAsync())!);
            }
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await ExecAsync("dropdb", "-U", source.Username!, "--if-exists", restoredDb);
            await ExecAsync("rm", "-f", DumpPath);
        }
    }

    private async Task ExecAsync(params string[] command)
    {
        var result = await factory.Database.ExecAsync(command);
        Assert.True(result.ExitCode == 0, $"{command[0]} failed ({result.ExitCode}): {result.Stderr}");
    }

    private static async Task<SortedDictionary<string, long>> TableCountsAsync(string connectionString)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        var tables = new List<string>();
        await using (var cmd = new NpgsqlCommand(
            "SELECT table_name FROM information_schema.tables WHERE table_schema = 'public' AND table_type = 'BASE TABLE'", conn))
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
                tables.Add(reader.GetString(0));
        }

        var counts = new SortedDictionary<string, long>(StringComparer.Ordinal);
        foreach (var table in tables)
        {
            // Identifiers come from the catalog, not from user input; quoted to preserve case.
            await using var count = new NpgsqlCommand($"SELECT count(*) FROM public.\"{table.Replace("\"", "\"\"", StringComparison.Ordinal)}\"", conn);
            counts[table] = (long)(await count.ExecuteScalarAsync())!;
        }

        return counts;
    }
}
