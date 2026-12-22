using HisobNavo.Application.Abstractions;
using HisobNavo.Application.Common;
using HisobNavo.Contracts;
using HisobNavo.Contracts.Sales;
using HisobNavo.Domain.Common;
using HisobNavo.Domain.Identity;
using HisobNavo.Domain.Ledger;
using HisobNavo.Domain.Platform;
using HisobNavo.Domain.Sales;
using HisobNavo.Domain.Shops;
using Microsoft.EntityFrameworkCore;

namespace HisobNavo.Application.Sales;

/// <summary>Cash shifts: open with float, expected cash from the journal, close with counted cash (discrepancy needs a comment).</summary>
public sealed class ShiftService(IAppDbContext db, ICurrentUser current, IClock clock, IAuditWriter audit)
{
    public async Task<ShiftDto> OpenAsync(OpenShiftRequest req, CancellationToken ct)
    {
        current.Require(Permission.ShiftOperate);
        if (await db.CashShifts.AnyAsync(s => s.UserId == current.UserId && s.Status == CashShiftStatus.Open, ct))
        {
            throw DomainException.Conflict(ErrorCodes.ShiftAlreadyOpen);
        }

        var branch = await db.GetBranchOrMainAsync(req.BranchId, ct);
        current.RequireBranch(branch.Id);
        var account = await db.MoneyAccounts.FirstOrDefaultAsync(a => a.Id == req.MoneyAccountId && a.IsActive, ct)
            ?? throw DomainException.NotFound(ErrorCodes.AccountNotFound);
        if (account.Kind != MoneyAccountKind.Cash)
        {
            throw new DomainException(ErrorCodes.CashAccountRequired);
        }

        var shift = new CashShift(current.ShopId, branch.Id, current.UserId, account.Id, req.OpeningCash, clock.UtcNow);
        db.CashShifts.Add(shift);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (db.IsUniqueViolation(ex))
        {
            // Partial unique index: one open shift per user.
            throw DomainException.Conflict(ErrorCodes.ShiftAlreadyOpen);
        }

        return await ToDtoAsync(shift, ct);
    }

    public async Task<ShiftDto?> CurrentAsync(CancellationToken ct)
    {
        current.Require(Permission.ShiftOperate);
        var shift = await db.CashShifts.AsNoTracking().FirstOrDefaultAsync(s => s.UserId == current.UserId && s.Status == CashShiftStatus.Open, ct);
        return shift is null ? null : await ToDtoAsync(shift, ct);
    }

    public async Task<ShiftDto> GetAsync(Guid id, CancellationToken ct)
    {
        current.Require(Permission.ShiftOperate);
        var shift = await FindAsync(id, ct);
        return await ToDtoAsync(shift, ct);
    }

    public async Task<ShiftDto> CloseAsync(Guid id, CloseShiftRequest req, CancellationToken ct)
    {
        current.Require(Permission.ShiftOperate);
        var shift = await db.CashShifts.FirstOrDefaultAsync(s => s.Id == id, ct) ?? throw DomainException.NotFound(ErrorCodes.ShiftNotFound);
        if (shift.UserId != current.UserId && !current.Has(Permission.ShiftsViewAll))
        {
            throw DomainException.NotFound(ErrorCodes.ShiftNotFound);
        }

        var movements = await CashMovementsAsync(shift, ct);
        shift.Close(movements, req.ActualCash, req.Comment, clock.UtcNow);
        audit.Write(AuditActions.ShiftClosed, nameof(CashShift), shift.Id, new { shift.ExpectedCash, shift.ActualCash, shift.Discrepancy, shift.CloseComment });
        await db.SaveChangesAsync(ct);
        return await ToDtoAsync(shift, ct);
    }

    public async Task<PagedResult<ShiftDto>> ListAsync(Guid? userId, int page, int pageSize, CancellationToken ct)
    {
        current.Require(Permission.ShiftOperate);
        var query = db.CashShifts.AsNoTracking();
        if (!current.Has(Permission.ShiftsViewAll))
        {
            query = query.Where(s => s.UserId == current.UserId);
        }
        else if (userId is { } uid)
        {
            query = query.Where(s => s.UserId == uid);
        }

        var paged = await query.OrderByDescending(s => s.OpenedAt).ToPagedAsync(page, pageSize, ct);
        var items = new List<ShiftDto>(paged.Items.Count);
        foreach (var shift in paged.Items)
        {
            items.Add(await ToDtoAsync(shift, ct));
        }

        return new PagedResult<ShiftDto>(items, paged.Total, paged.Page, paged.PageSize);
    }

    private async Task<CashShift> FindAsync(Guid id, CancellationToken ct)
    {
        var shift = await db.CashShifts.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct) ?? throw DomainException.NotFound(ErrorCodes.ShiftNotFound);
        if (shift.UserId != current.UserId && !current.Has(Permission.ShiftsViewAll))
        {
            throw DomainException.NotFound(ErrorCodes.ShiftNotFound);
        }

        return shift;
    }

    /// <summary>Sum of CashDelta of journal entries made inside the shift on the shift's cash account (reversals included).</summary>
    private Task<decimal> CashMovementsAsync(CashShift shift, CancellationToken ct) =>
        db.Operations.Where(o => o.CashShiftId == shift.Id && o.MoneyAccountId == shift.MoneyAccountId).SumAsync(o => o.CashDelta, ct);

    private async Task<ShiftDto> ToDtoAsync(CashShift s, CancellationToken ct)
    {
        var movements = await CashMovementsAsync(s, ct);
        var salesTotal = await db.Sales.Where(x => x.CashShiftId == s.Id).SumAsync(x => x.Total, ct);
        var cashIn = await db.Operations.Where(o => o.CashShiftId == s.Id && o.Type == OperationType.CashIn).SumAsync(o => o.Amount, ct);
        var cashOut = await db.Operations.Where(o => o.CashShiftId == s.Id && o.Type == OperationType.CashOut).SumAsync(o => o.Amount, ct);
        var userName = await db.Users.Where(u => u.Id == s.UserId).Select(u => u.FullName).FirstOrDefaultAsync(ct);
        return new ShiftDto(s.Id, s.BranchId, s.UserId, userName, s.MoneyAccountId, s.Status.ToString(), s.OpeningCash, s.OpeningCash + movements,
            s.ExpectedCash, s.ActualCash, s.Discrepancy, s.CloseComment, salesTotal, cashIn, cashOut, s.OpenedAt, s.ClosedAt);
    }
}
