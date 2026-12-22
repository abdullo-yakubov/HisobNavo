using HisobNavo.Application.Abstractions;
using HisobNavo.Application.Common;
using HisobNavo.Application.Notifications;
using HisobNavo.Contracts;
using HisobNavo.Contracts.Ledger;
using HisobNavo.Domain.Common;
using HisobNavo.Domain.Identity;
using HisobNavo.Domain.Ledger;
using HisobNavo.Domain.Platform;
using HisobNavo.Domain.Shops;
using Microsoft.EntityFrameworkCore;

namespace HisobNavo.Application.Ledger;

/// <summary>Debt journal: nasiya, repayments, reversals, cash movements, transfers and expenses.</summary>
public sealed class LedgerService(
    IAppDbContext db,
    ICurrentUser current,
    IClock clock,
    IAuditWriter audit,
    ILockService locks,
    OperationContextFactory contexts,
    NotificationComposer notifications)
{
    public async Task<(CreateOperationResponse Response, bool Created)> CreateOperationAsync(CreateOperationRequest req, Guid idempotencyKey, CancellationToken ct)
    {
        current.Require(Permission.OperationsCreate);
        AccessExtensions.RequireKey(idempotencyKey);
        var type = EnumParse.Parse<OperationType>(req.Kind);
        if (type is not (OperationType.DebtIssue or OperationType.DebtRepayment or OperationType.OpeningBalance))
        {
            throw new DomainException(ErrorCodes.ValidationFailed);
        }

        if (type == OperationType.OpeningBalance)
        {
            current.Require(Permission.CustomersManage);
        }

        var replay = await ReplayAsync(idempotencyKey, req.CustomerId, type, ct);
        if (replay is not null)
        {
            return (replay, false);
        }

        Money.EnsureValid(req.Amount);
        var shop = await db.GetShopAsync(current.ShopId, ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        try
        {
            var customer = await locks.CustomerForUpdateAsync(current.ShopId, req.CustomerId, ct) ?? throw DomainException.NotFound(ErrorCodes.CustomerNotFound);
            DebtPolicy.EnsureActive(customer);
            var ctx = await contexts.CreateAsync(idempotencyKey, null, req.Comment, ct);

            Operation op;
            switch (type)
            {
                case OperationType.DebtIssue:
                    var overLimit = DebtPolicy.CheckLimit(customer, req.Amount, shop.DefaultDebtLimit, req.ConfirmLimit);
                    op = Operation.DebtIssue(ctx, customer.Id, req.Amount, overLimit);
                    if (overLimit)
                    {
                        audit.Write(AuditActions.LimitOverride, nameof(Operation), op.Id, new { customer.Balance, req.Amount, Limit = customer.EffectiveLimit(shop.DefaultDebtLimit) });
                    }

                    break;
                case OperationType.DebtRepayment:
                    var method = await contexts.ActiveMethodAsync(req.PaymentMethodId, ct);
                    var deduction = await contexts.DeductionAsync(method, req.Amount, req.ManualNetAmount, shop.TimeZoneId, ct);
                    var overpaid = DebtPolicy.CheckOverpayment(customer, req.Amount, req.ConfirmOverpayment);
                    op = Operation.DebtRepayment(ctx, customer.Id, method.MoneyAccountId, method.Id, deduction, overpaid);
                    if (overpaid)
                    {
                        audit.Write(AuditActions.OverpaymentConfirmed, nameof(Operation), op.Id, new { customer.Balance, req.Amount });
                    }

                    if (deduction.NetEditedManually)
                    {
                        audit.Write(AuditActions.NetEdited, nameof(Operation), op.Id, new { deduction.Gross, deduction.Net, deduction.Deduction });
                    }

                    break;
                default:
                    op = Operation.OpeningBalance(ctx, customer.Id, req.Amount);
                    break;
            }

            customer.ApplyDebtDelta(op.DebtDelta, op.CreatedAt);
            db.Operations.Add(op);
            audit.Write(AuditActions.OperationCreated, nameof(Operation), op.Id, new { Type = op.Type.ToString(), op.Amount, op.CustomerId });
            await notifications.EnqueueForOperationAsync(shop, customer, op, ct);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);

            var dto = (await OperationMapper.ToDtosAsync(db, current, [op], shop.SellerReversalWindowHours, clock.UtcNow, ct,
                new Dictionary<Guid, decimal> { [op.Id] = customer.Balance }))[0];
            return (new CreateOperationResponse(dto, customer.Balance, false), true);
        }
        catch (DbUpdateException ex) when (db.IsUniqueViolation(ex))
        {
            await tx.RollbackAsync(ct);
            db.ClearTracking();
            return (await ReplayAsync(idempotencyKey, req.CustomerId, type, ct) ?? throw DomainException.Conflict(ErrorCodes.IdempotencyKeyReused), false);
        }
    }

    /// <summary>Reversal: a compensating entry. Paired transfer legs are reversed together.</summary>
    public async Task<(CreateOperationResponse Response, bool Created)> ReverseAsync(Guid operationId, ReverseOperationRequest req, Guid idempotencyKey, CancellationToken ct)
    {
        if (!current.Has(Permission.OperationsReverseAny) && !current.Has(Permission.OperationsReverseOwn))
        {
            current.Require(Permission.OperationsReverseAny);
        }

        AccessExtensions.RequireKey(idempotencyKey);
        var existing = await db.Operations.AsNoTracking().FirstOrDefaultAsync(o => o.IdempotencyKey == idempotencyKey, ct);
        if (existing is not null)
        {
            if (existing.ReversedOperationId != operationId)
            {
                throw DomainException.Conflict(ErrorCodes.IdempotencyKeyReused);
            }

            return (await ResponseAsync(existing, true, ct), false);
        }

        var shop = await db.GetShopAsync(current.ShopId, ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        try
        {
            var original = await db.Operations.FirstOrDefaultAsync(o => o.Id == operationId, ct) ?? throw DomainException.NotFound(ErrorCodes.OperationNotFound);
            Customer? customer = null;
            Supplier? supplier = null;
            if (original.CustomerId is { } cid)
            {
                customer = await locks.CustomerForUpdateAsync(current.ShopId, cid, ct);
            }

            if (original.SupplierId is { } sid)
            {
                supplier = await locks.SupplierForUpdateAsync(current.ShopId, sid, ct);
            }

            var alreadyReversed = await db.Operations.AnyAsync(o => o.ReversedOperationId == operationId, ct);
            ReversalPolicy.EnsureCanReverse(original, alreadyReversed, current.UserId, current.Has(Permission.OperationsReverseAny),
                current.Has(Permission.OperationsReverseOwn), clock.UtcNow, shop.SellerReversalWindowHours);

            var ctx = await contexts.CreateAsync(idempotencyKey, original.BranchId, null, ct);
            var reversal = original.Reverse(ctx, req.Reason);
            db.Operations.Add(reversal);
            customer?.ApplyDebtDelta(reversal.DebtDelta, reversal.CreatedAt);
            supplier?.ApplyDebtDelta(reversal.SupplierDebtDelta, reversal.CreatedAt);

            if (original.TransferGroupId is { } group)
            {
                var pair = await db.Operations.FirstOrDefaultAsync(o => o.TransferGroupId == group && o.Id != original.Id && o.Type != OperationType.Reversal, ct);
                if (pair is not null && !await db.Operations.AnyAsync(o => o.ReversedOperationId == pair.Id, ct))
                {
                    db.Operations.Add(pair.Reverse(ctx, req.Reason, Operation.DeriveKey(idempotencyKey)));
                }
            }

            audit.Write(AuditActions.OperationReversed, nameof(Operation), original.Id, new { ReversalId = reversal.Id, req.Reason });
            if (customer is not null)
            {
                await notifications.EnqueueForOperationAsync(shop, customer, reversal, ct);
            }

            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return (await ResponseAsync(reversal, false, ct, customer?.Balance), true);
        }
        catch (DbUpdateException ex) when (db.IsUniqueViolation(ex))
        {
            await tx.RollbackAsync(ct);
            db.ClearTracking();
            var replay = await db.Operations.AsNoTracking().FirstOrDefaultAsync(o => o.IdempotencyKey == idempotencyKey, ct);
            if (replay is not null && replay.ReversedOperationId == operationId)
            {
                return (await ResponseAsync(replay, true, ct), false);
            }

            throw DomainException.Conflict(ErrorCodes.AlreadyReversed);
        }
    }

    public async Task<PagedResult<OperationDto>> ListAsync(OperationFilter filter, CancellationToken ct)
    {
        current.Require(Permission.CustomersView);
        var shop = await db.GetShopAsync(current.ShopId, ct);
        var tz = BusinessClock.Resolve(shop.TimeZoneId);
        var query = db.Operations.AsNoTracking();
        if (!current.Has(Permission.ReportsFull))
        {
            query = query.Where(o => o.CreatedBy == current.UserId);
        }

        if (filter.From is not null || filter.To is not null)
        {
            var today = BusinessClock.LocalDate(clock.UtcNow, tz);
            var (fromUtc, toUtc) = BusinessClock.ToUtcRange(filter.From ?? new DateOnly(2000, 1, 1), filter.To ?? today, tz);
            query = query.Where(o => o.CreatedAt >= fromUtc && o.CreatedAt < toUtc);
        }

        if (!string.IsNullOrWhiteSpace(filter.Type))
        {
            var type = EnumParse.Parse<OperationType>(filter.Type);
            query = query.Where(o => o.Type == type);
        }

        if (filter.CustomerId is { } cid)
        {
            query = query.Where(o => o.CustomerId == cid);
        }

        if (filter.SupplierId is { } sid)
        {
            query = query.Where(o => o.SupplierId == sid);
        }

        if (filter.MoneyAccountId is { } aid)
        {
            query = query.Where(o => o.MoneyAccountId == aid);
        }

        if (filter.CreatedBy is { } uid)
        {
            query = query.Where(o => o.CreatedBy == uid);
        }

        var paged = await query.OrderByDescending(o => o.CreatedAt).ThenByDescending(o => o.Id).ToPagedAsync(filter.Page, filter.PageSize, ct);
        var items = await OperationMapper.ToDtosAsync(db, current, paged.Items, shop.SellerReversalWindowHours, clock.UtcNow, ct);
        return new PagedResult<OperationDto>(items, paged.Total, paged.Page, paged.PageSize);
    }

    public async Task<OperationDto> GetAsync(Guid id, CancellationToken ct)
    {
        current.Require(Permission.CustomersView);
        var op = await db.Operations.AsNoTracking().FirstOrDefaultAsync(o => o.Id == id, ct) ?? throw DomainException.NotFound(ErrorCodes.OperationNotFound);
        if (!current.Has(Permission.ReportsFull) && op.CreatedBy != current.UserId)
        {
            throw DomainException.NotFound(ErrorCodes.OperationNotFound);
        }

        var shop = await db.GetShopAsync(current.ShopId, ct);
        return (await OperationMapper.ToDtosAsync(db, current, [op], shop.SellerReversalWindowHours, clock.UtcNow, ct))[0];
    }

    /// <summary>Cash in/out of a money account (inside the current shift if open). Reason is mandatory.</summary>
    public async Task<(OperationDto Operation, bool Created)> CashMovementAsync(CashMovementRequest req, Guid idempotencyKey, CancellationToken ct)
    {
        current.Require(Permission.ShiftOperate);
        var reason = Guard.Reason(req.Reason);
        return await SimpleAsync(idempotencyKey, async () =>
        {
            var account = await ActiveAccountAsync(req.MoneyAccountId, ct);
            var ctx = await contexts.CreateAsync(idempotencyKey, account.BranchId, reason, ct);
            return [Operation.CashMovement(ctx, req.IsIn, account.Id, req.Amount)];
        }, ct);
    }

    public async Task<(OperationDto Operation, bool Created)> TransferAsync(TransferRequest req, Guid idempotencyKey, CancellationToken ct)
    {
        current.Require(Permission.AccountsManage);
        if (req.FromAccountId == req.ToAccountId)
        {
            throw new DomainException(ErrorCodes.SameAccount);
        }

        return await SimpleAsync(idempotencyKey, async () =>
        {
            var from = await ActiveAccountAsync(req.FromAccountId, ct);
            var to = await ActiveAccountAsync(req.ToAccountId, ct);
            var ctx = await contexts.CreateAsync(idempotencyKey, from.BranchId, req.Comment, ct);
            var (outOp, inOp) = Operation.Transfer(ctx, from.Id, to.Id, req.Amount);
            return [outOp, inOp];
        }, ct);
    }

    public async Task<(OperationDto Operation, bool Created)> ExpenseAsync(ExpenseRequest req, Guid idempotencyKey, CancellationToken ct)
    {
        current.Require(Permission.ExpensesManage);
        return await SimpleAsync(idempotencyKey, async () =>
        {
            var category = await db.ExpenseCategories.FirstOrDefaultAsync(c => c.Id == req.ExpenseCategoryId && c.IsActive, ct)
                ?? throw DomainException.NotFound(ErrorCodes.ExpenseCategoryNotFound);
            var account = await ActiveAccountAsync(req.MoneyAccountId, ct);
            var ctx = await contexts.CreateAsync(idempotencyKey, account.BranchId, req.Comment, ct);
            return [Operation.Expense(ctx, category.Id, account.Id, req.Amount)];
        }, ct);
    }

    private async Task<(OperationDto Operation, bool Created)> SimpleAsync(Guid idempotencyKey, Func<Task<Operation[]>> build, CancellationToken ct)
    {
        AccessExtensions.RequireKey(idempotencyKey);
        var shop = await db.GetShopAsync(current.ShopId, ct);
        var replay = await db.Operations.AsNoTracking().FirstOrDefaultAsync(o => o.IdempotencyKey == idempotencyKey, ct);
        if (replay is not null)
        {
            return ((await OperationMapper.ToDtosAsync(db, current, [replay], shop.SellerReversalWindowHours, clock.UtcNow, ct))[0], false);
        }

        var ops = await build();
        db.Operations.AddRange(ops);
        audit.Write(AuditActions.OperationCreated, nameof(Operation), ops[0].Id, new { Type = ops[0].Type.ToString(), ops[0].Amount });
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (db.IsUniqueViolation(ex))
        {
            db.ClearTracking();
            replay = await db.Operations.AsNoTracking().FirstOrDefaultAsync(o => o.IdempotencyKey == idempotencyKey, ct) ?? throw DomainException.Conflict(ErrorCodes.IdempotencyKeyReused);
            return ((await OperationMapper.ToDtosAsync(db, current, [replay], shop.SellerReversalWindowHours, clock.UtcNow, ct))[0], false);
        }

        return ((await OperationMapper.ToDtosAsync(db, current, [ops[0]], shop.SellerReversalWindowHours, clock.UtcNow, ct))[0], true);
    }

    private async Task<MoneyAccount> ActiveAccountAsync(Guid id, CancellationToken ct)
    {
        var account = await db.MoneyAccounts.FirstOrDefaultAsync(a => a.Id == id && a.IsActive, ct) ?? throw DomainException.NotFound(ErrorCodes.AccountNotFound);
        current.RequireBranch(account.BranchId);
        return account;
    }

    private async Task<CreateOperationResponse?> ReplayAsync(Guid key, Guid customerId, OperationType type, CancellationToken ct)
    {
        var existing = await db.Operations.AsNoTracking().FirstOrDefaultAsync(o => o.IdempotencyKey == key, ct);
        if (existing is null)
        {
            return null;
        }

        if (existing.CustomerId != customerId || existing.Type != type)
        {
            throw DomainException.Conflict(ErrorCodes.IdempotencyKeyReused);
        }

        return await ResponseAsync(existing, true, ct);
    }

    private async Task<CreateOperationResponse> ResponseAsync(Operation op, bool replayed, CancellationToken ct, decimal? balance = null)
    {
        var shop = await db.GetShopAsync(current.ShopId, ct);
        if (balance is null && op.CustomerId is { } cid)
        {
            balance = await db.Customers.Where(c => c.Id == cid).Select(c => (decimal?)c.Balance).FirstOrDefaultAsync(ct);
        }

        var dto = (await OperationMapper.ToDtosAsync(db, current, [op], shop.SellerReversalWindowHours, clock.UtcNow, ct))[0];
        return new CreateOperationResponse(dto, balance ?? 0m, replayed);
    }
}
