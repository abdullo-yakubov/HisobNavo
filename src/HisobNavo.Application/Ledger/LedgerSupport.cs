using HisobNavo.Application.Abstractions;
using HisobNavo.Contracts.Ledger;
using HisobNavo.Domain.Common;
using HisobNavo.Domain.Identity;
using HisobNavo.Domain.Ledger;
using HisobNavo.Domain.Sales;
using Microsoft.EntityFrameworkCore;

namespace HisobNavo.Application.Ledger;

/// <summary>Builds <see cref="OperationContext"/> for the current actor: branch and open cash shift.</summary>
public sealed class OperationContextFactory(IAppDbContext db, ICurrentUser current, IClock clock)
{
    public async Task<OperationContext> CreateAsync(Guid idempotencyKey, Guid? branchId, string? comment, CancellationToken ct)
    {
        var shift = await OpenShiftAsync(ct);
        var branch = branchId ?? shift?.BranchId ?? await DefaultBranchAsync(ct);
        return new OperationContext(current.ShopId, branch, current.UserId, clock.UtcNow, idempotencyKey, comment, shift?.Id);
    }

    public Task<CashShift?> OpenShiftAsync(CancellationToken ct) =>
        current.IsAuthenticated
            ? db.CashShifts.FirstOrDefaultAsync(s => s.UserId == current.UserId && s.Status == CashShiftStatus.Open, ct)
            : Task.FromResult<CashShift?>(null);

    private async Task<Guid?> DefaultBranchAsync(CancellationToken ct)
    {
        if (current.BranchIds.Count > 0)
        {
            return current.BranchIds[0];
        }

        return await db.Branches.Where(b => b.IsMain).Select(b => (Guid?)b.Id).FirstOrDefaultAsync(ct);
    }

    /// <summary>Resolves the deduction for a payment method at the business date (copied into the operation).</summary>
    public async Task<DeductionResult> DeductionAsync(PaymentMethod method, decimal gross, decimal? manualNet, string timeZoneId, CancellationToken ct)
    {
        if (!method.AutoDeduction)
        {
            return manualNet is null ? DeductionResult.None(gross) : DeductionCalculator.Calculate(gross, 0m, null, manualNet);
        }

        var date = BusinessClock.LocalDate(clock.UtcNow, BusinessClock.Resolve(timeZoneId));
        var rules = await db.DeductionRules.Where(r => r.PaymentMethodId == method.Id && r.ValidFrom <= date).ToListAsync(ct);
        var rule = DeductionRule.Resolve(rules, date);
        return DeductionCalculator.Calculate(gross, rule?.Rate ?? 0m, rule?.Kind, manualNet);
    }

    public async Task<PaymentMethod> ActiveMethodAsync(Guid? id, CancellationToken ct)
    {
        if (id is null)
        {
            throw new DomainException(ErrorCodes.PaymentMethodRequired);
        }

        return await db.PaymentMethods.FirstOrDefaultAsync(p => p.Id == id && p.IsActive, ct) ?? throw DomainException.NotFound(ErrorCodes.PaymentMethodNotFound);
    }
}

public static class OperationMapper
{
    public static async Task<List<OperationDto>> ToDtosAsync(IAppDbContext db, ICurrentUser current, IReadOnlyList<Operation> ops, int reversalWindowHours, DateTimeOffset now, CancellationToken ct, IReadOnlyDictionary<Guid, decimal>? balances = null)
    {
        var ids = ops.Select(o => o.Id).ToList();
        var reversedBy = await db.Operations.Where(o => o.ReversedOperationId != null && ids.Contains(o.ReversedOperationId.Value))
            .Select(o => new { Original = o.ReversedOperationId!.Value, o.Id })
            .ToDictionaryAsync(x => x.Original, x => x.Id, ct);
        var customerIds = ops.Where(o => o.CustomerId != null).Select(o => o.CustomerId!.Value).Distinct().ToList();
        var supplierIds = ops.Where(o => o.SupplierId != null).Select(o => o.SupplierId!.Value).Distinct().ToList();
        var userIds = ops.Select(o => o.CreatedBy).Distinct().ToList();
        var methodIds = ops.Where(o => o.PaymentMethodId != null).Select(o => o.PaymentMethodId!.Value).Distinct().ToList();
        var customers = await db.Customers.Where(c => customerIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, c => c.Name, ct);
        var suppliers = await db.Suppliers.Where(s => supplierIds.Contains(s.Id)).ToDictionaryAsync(s => s.Id, s => s.Name, ct);
        var users = await db.Users.Where(u => userIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.FullName, ct);
        var methods = await db.PaymentMethods.Where(p => methodIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, p => p.Name, ct);

        return ops.Select(o =>
        {
            var reversed = reversedBy.TryGetValue(o.Id, out var rid) ? rid : (Guid?)null;
            var canReverse = reversed is null && o.Type != OperationType.Reversal && !o.IsDocumentBound &&
                (current.Has(Permission.OperationsReverseAny) ||
                 (current.Has(Permission.OperationsReverseOwn) && o.CreatedBy == current.UserId && now - o.CreatedAt <= TimeSpan.FromHours(reversalWindowHours)));
            return new OperationDto(
                o.Id, o.Type.ToString(), o.CustomerId, o.CustomerId is { } c ? customers.GetValueOrDefault(c) : null,
                o.SupplierId, o.SupplierId is { } s ? suppliers.GetValueOrDefault(s) : null,
                o.Amount, o.DebtDelta, o.SupplierDebtDelta, o.CashDelta, o.MoneyAccountId, o.PaymentMethodId,
                o.PaymentMethodId is { } p ? methods.GetValueOrDefault(p) : null,
                o.GrossAmount, o.DeductionAmount, o.NetAmount, o.DeductionRate, o.DeductionKind?.ToString(), o.NetEditedManually,
                o.ReversedOperationId, reversed, o.ReversalReason, o.SaleId, o.ExpenseCategoryId, o.Comment, o.LimitOverride,
                o.CreatedBy, users.GetValueOrDefault(o.CreatedBy), o.CreatedAt,
                balances is not null && balances.TryGetValue(o.Id, out var b) ? b : null, canReverse);
        }).ToList();
    }
}
