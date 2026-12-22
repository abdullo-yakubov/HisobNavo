using System.Text.Json.Nodes;

namespace HisobNavo.Web.Services;

public static class QueueStatus
{
    public const string Pending = "Pending";
    public const string Syncing = "Syncing";
    public const string Synced = "Synced";
    public const string Conflict = "Conflict";
    public const string Failed = "Failed";
}

public sealed record QueuedCommand(
    Guid ClientCommandId,
    string Type,
    DateTimeOffset ClientCreatedAt,
    string Payload,
    string Label,
    decimal? Amount,
    string Status,
    string? ErrorCode,
    Guid? EntityId);

/// <summary>
/// Offline command queue (V5). Commands are persisted in localStorage per user+shop and sent to
/// POST /api/v1/sync in creation order. ClientCommandId is the idempotency key, so a resend after a
/// lost response never duplicates an operation. Conflicts (limit/overpayment confirmation, already
/// reversed, etc.) are never resolved silently: the user must confirm or discard them.
/// </summary>
public sealed class OfflineQueue(Storage storage, ApiClient api, AuthState auth, NetworkState network)
{
    private const string DeviceKey = "hn.device";
    private readonly SemaphoreSlim gate = new(1, 1);
    private List<QueuedCommand> items = [];
    private string? loadedFor;

    public IReadOnlyList<QueuedCommand> Items => items;

    public int PendingCount => items.Count(i => i.Status is QueueStatus.Pending or QueueStatus.Syncing);

    public int AttentionCount => items.Count(i => i.Status is QueueStatus.Conflict or QueueStatus.Failed);

    public event Action? Changed;

    private string StorageKey => $"hn.queue.{auth.Me?.UserId}.{auth.Me?.ShopId}";

    public async Task LoadAsync()
    {
        if (auth.Me is null || loadedFor == StorageKey)
        {
            return;
        }

        var raw = await storage.GetAsync(StorageKey);
        items = (raw is null ? null : Json.Deserialize<List<QueuedCommand>>(raw)) ?? [];

        // A crash during sending leaves items in Syncing; they are safe to resend (idempotent).
        items = items.Select(i => i.Status == QueueStatus.Syncing ? i with { Status = QueueStatus.Pending } : i).ToList();
        loadedFor = StorageKey;
        Changed?.Invoke();
    }

    public async Task<QueuedCommand> EnqueueAsync<T>(string type, T payload, string label, decimal? amount, Guid? clientCommandId = null)
    {
        await LoadAsync();
        var cmd = new QueuedCommand(clientCommandId ?? Guid.NewGuid(), type, DateTimeOffset.UtcNow, Json.Serialize(payload), label, amount, QueueStatus.Pending, null, null);
        items.Add(cmd);
        await SaveAsync();
        return cmd;
    }

    /// <summary>Sends pending commands. Returns the number of commands synced.</summary>
    public async Task<int> FlushAsync()
    {
        if (!network.IsOnline || auth.Me is null || !auth.HasFeature("Offline"))
        {
            return 0;
        }

        await LoadAsync();
        if (!await gate.WaitAsync(0))
        {
            return 0;
        }

        try
        {
            var batch = items.Where(i => i.Status == QueueStatus.Pending).OrderBy(i => i.ClientCreatedAt).Take(100).ToList();
            if (batch.Count == 0)
            {
                return 0;
            }

            Replace(batch.Select(b => b with { Status = QueueStatus.Syncing }));
            await SaveAsync();

            SyncBatchResponse response;
            try
            {
                var deviceId = await GetDeviceIdAsync();
                response = await api.PostAsync<SyncBatchResponse>("sync", new SyncBatchRequest(
                    deviceId,
                    batch.Select(b => new SyncCommandDto(b.ClientCommandId, b.Type, b.ClientCreatedAt, b.Payload)).ToList()));
            }
            catch (ApiException)
            {
                Replace(batch.Select(b => b with { Status = QueueStatus.Pending }));
                await SaveAsync();
                return 0;
            }

            var byId = response.Results.ToDictionary(r => r.ClientCommandId);
            Replace(batch.Select(b => byId.TryGetValue(b.ClientCommandId, out var r)
                ? b with { Status = r.Status, ErrorCode = r.ErrorCode, EntityId = r.EntityId }
                : b with { Status = QueueStatus.Pending }));
            await SaveAsync();
            return response.Results.Count(r => r.Status == QueueStatus.Synced);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Re-queues a conflict after the user explicitly confirmed it (sets Confirm* flags in the payload).</summary>
    public async Task ConfirmAndRetryAsync(Guid id)
    {
        var item = items.FirstOrDefault(i => i.ClientCommandId == id);
        if (item is null)
        {
            return;
        }

        var node = JsonNode.Parse(item.Payload) as JsonObject ?? [];
        switch (item.ErrorCode)
        {
            case "limit_exceeded_needs_confirm":
                node["confirmLimit"] = true;
                break;
            case "overpayment_needs_confirm":
                node["confirmOverpayment"] = true;
                break;
            case "insufficient_stock":
                node["confirmNegativeStock"] = true;
                break;
        }

        // The server stored the conflict under this id; a new id makes the confirmed version a new command.
        Replace([item with { ClientCommandId = Guid.NewGuid(), Payload = node.ToJsonString(), Status = QueueStatus.Pending, ErrorCode = null }], item.ClientCommandId);
        await SaveAsync();
    }

    public async Task RetryAsync(Guid id)
    {
        var item = items.FirstOrDefault(i => i.ClientCommandId == id);
        if (item is not null)
        {
            Replace([item with { Status = QueueStatus.Pending, ErrorCode = null }]);
            await SaveAsync();
        }
    }

    public async Task RemoveAsync(Guid id)
    {
        items.RemoveAll(i => i.ClientCommandId == id);
        await SaveAsync();
    }

    public async Task ClearSyncedAsync()
    {
        items.RemoveAll(i => i.Status == QueueStatus.Synced);
        await SaveAsync();
    }

    private void Replace(IEnumerable<QueuedCommand> updated, Guid? replacedId = null)
    {
        foreach (var u in updated)
        {
            var key = replacedId ?? u.ClientCommandId;
            var idx = items.FindIndex(i => i.ClientCommandId == key);
            if (idx >= 0)
            {
                items[idx] = u;
            }
        }
    }

    private async Task SaveAsync()
    {
        if (auth.Me is not null)
        {
            await storage.SetAsync(StorageKey, Json.Serialize(items));
        }

        Changed?.Invoke();
    }

    private async Task<string> GetDeviceIdAsync()
    {
        var id = await storage.GetAsync(DeviceKey);
        if (string.IsNullOrEmpty(id))
        {
            id = Guid.NewGuid().ToString("N");
            await storage.SetAsync(DeviceKey, id);
        }

        return id;
    }
}
