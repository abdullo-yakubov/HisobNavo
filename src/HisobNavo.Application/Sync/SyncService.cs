using System.Text.Json;
using HisobNavo.Application.Abstractions;
using HisobNavo.Application.Ledger;
using HisobNavo.Application.Sales;
using HisobNavo.Contracts.Ledger;
using HisobNavo.Contracts.Platform;
using HisobNavo.Contracts.Sales;
using HisobNavo.Domain.Common;
using HisobNavo.Domain.Platform;
using Microsoft.EntityFrameworkCore;

namespace HisobNavo.Application.Sync;

/// <summary>
/// Applies offline commands from the PWA queue. Each command is idempotent by (shop, device, client command id),
/// and its client command id is also used as the business idempotency key, so a resend never duplicates a record.
/// Server rules (limits, stock, permissions, plan) are re-checked: confirmations become Conflict, invalid data Failed.
/// </summary>
public sealed class SyncService(
    IAppDbContext db,
    ICurrentUser current,
    IClock clock,
    IFeatureGate features,
    LedgerService ledger,
    SalesService sales,
    CustomerService customers)
{
    public const int MaxBatch = 100;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<SyncBatchResponse> ApplyAsync(SyncBatchRequest req, CancellationToken ct)
    {
        if (!current.IsAuthenticated)
        {
            throw new DomainException(ErrorCodes.Forbidden, DomainErrorKind.Unauthorized);
        }

        await features.EnsureFeatureAsync(PlanFeature.Offline, ct);
        var deviceId = Guard.Required(req.DeviceId, ErrorCodes.ValidationFailed, 100);
        if (req.Commands is null || req.Commands.Count == 0 || req.Commands.Count > MaxBatch)
        {
            throw new DomainException(ErrorCodes.ValidationFailed);
        }

        var results = new List<SyncResultItem>(req.Commands.Count);

        // Commands are applied strictly in client creation order (e.g. a customer before a debt for that customer).
        foreach (var cmd in req.Commands.OrderBy(c => c.ClientCreatedAt))
        {
            results.Add(await ApplyOneAsync(deviceId, cmd, ct));
        }

        return new SyncBatchResponse(results, clock.UtcNow);
    }

    private async Task<SyncResultItem> ApplyOneAsync(string deviceId, SyncCommandDto cmd, CancellationToken ct)
    {
        if (cmd.ClientCommandId == Guid.Empty)
        {
            return new SyncResultItem(cmd.ClientCommandId, nameof(SyncStatus.Failed), null, ErrorCodes.IdempotencyKeyRequired);
        }

        var existing = await db.SyncCommands.AsNoTracking()
            .FirstOrDefaultAsync(c => c.DeviceId == deviceId && c.ClientCommandId == cmd.ClientCommandId, ct);
        if (existing is { Status: SyncStatus.Synced })
        {
            return new SyncResultItem(cmd.ClientCommandId, nameof(SyncStatus.Synced), existing.ResultEntityId, null);
        }

        SyncStatus status;
        Guid? entityId = null;
        string? error = null;
        try
        {
            entityId = await DispatchAsync(cmd, ct);
            status = SyncStatus.Synced;
        }
        catch (DomainException ex)
        {
            db.ClearTracking();
            status = ex.Kind is DomainErrorKind.NeedsConfirmation or DomainErrorKind.Conflict ? SyncStatus.Conflict : SyncStatus.Failed;
            error = ex.Code;
        }
        catch (JsonException)
        {
            db.ClearTracking();
            status = SyncStatus.Failed;
            error = ErrorCodes.ValidationFailed;
        }

        var record = await db.SyncCommands.FirstOrDefaultAsync(c => c.DeviceId == deviceId && c.ClientCommandId == cmd.ClientCommandId, ct);
        if (record is null)
        {
            record = new SyncCommand(current.ShopId, current.UserId, deviceId, cmd.ClientCommandId, cmd.Type, cmd.ClientCreatedAt, clock.UtcNow);
            db.SyncCommands.Add(record);
        }

        record.Complete(status, entityId, error, clock.UtcNow);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (db.IsUniqueViolation(ex))
        {
            // The same command arrived concurrently from another request; the business record is already idempotent.
            db.ClearTracking();
        }

        return new SyncResultItem(cmd.ClientCommandId, status.ToString(), entityId, error);
    }

    private async Task<Guid?> DispatchAsync(SyncCommandDto cmd, CancellationToken ct)
    {
        var key = cmd.ClientCommandId;
        switch (cmd.Type)
        {
            case SyncCommandTypes.CreateOperation:
                {
                    var req = Deserialize<CreateOperationRequest>(cmd.Payload);
                    var (response, _) = await ledger.CreateOperationAsync(req, key, ct);
                    return response.Operation.Id;
                }

            case SyncCommandTypes.CreateSale:
                {
                    var req = Deserialize<CreateSaleRequest>(cmd.Payload);
                    var (sale, _) = await sales.CreateAsync(req, key, ct);
                    return sale.Id;
                }

            case SyncCommandTypes.CreateCustomer:
                {
                    var req = Deserialize<SaveCustomerRequest>(cmd.Payload);
                    var (customer, _) = await customers.CreateAsync(req, key, ct);
                    return customer.Id;
                }

            case SyncCommandTypes.CreateExpense:
                {
                    var req = Deserialize<ExpenseRequest>(cmd.Payload);
                    var (operation, _) = await ledger.ExpenseAsync(req, key, ct);
                    return operation.Id;
                }

            default:
                throw new DomainException(ErrorCodes.SyncCommandUnknown);
        }
    }

    private static T Deserialize<T>(string payload) =>
        JsonSerializer.Deserialize<T>(payload, Json) ?? throw new DomainException(ErrorCodes.ValidationFailed);
}
