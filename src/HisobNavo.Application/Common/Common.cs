using System.Globalization;
using HisobNavo.Application.Abstractions;
using HisobNavo.Contracts;
using HisobNavo.Domain.Common;
using HisobNavo.Domain.Identity;
using HisobNavo.Domain.Shops;
using Microsoft.EntityFrameworkCore;

namespace HisobNavo.Application.Common;

public static class AccessExtensions
{
    public static void Require(this ICurrentUser user, Permission permission)
    {
        if (!user.IsAuthenticated && !user.IsSystem)
        {
            throw new DomainException(ErrorCodes.Forbidden, DomainErrorKind.Unauthorized);
        }

        if (!user.Has(permission))
        {
            throw DomainException.Forbidden();
        }
    }

    public static void RequireBranch(this ICurrentUser user, Guid branchId)
    {
        if (user.Role != ShopRole.Owner && user.BranchIds.Count > 0 && !user.BranchIds.Contains(branchId))
        {
            throw DomainException.Forbidden(ErrorCodes.BranchAccessDenied);
        }
    }

    public static void RequireKey(Guid idempotencyKey)
    {
        if (idempotencyKey == Guid.Empty)
        {
            throw new DomainException(ErrorCodes.IdempotencyKeyRequired);
        }
    }
}

public static class EnumParse
{
    public static T Parse<T>(string? value, string errorCode = ErrorCodes.ValidationFailed)
        where T : struct, Enum =>
        Enum.TryParse<T>(value, ignoreCase: true, out var result) && Enum.IsDefined(result) ? result : throw new DomainException(errorCode);
}

public static class Paging
{
    public static (int Page, int Size) Normalize(int page, int size) => (Math.Max(1, page), Math.Clamp(size, 1, 200));

    public static async Task<PagedResult<T>> ToPagedAsync<T>(this IQueryable<T> query, int page, int size, CancellationToken ct)
    {
        (page, size) = Normalize(page, size);
        var total = await query.CountAsync(ct);
        var items = await query.Skip((page - 1) * size).Take(size).ToListAsync(ct);
        return new PagedResult<T>(items, total, page, size);
    }
}

public static class ShopQueries
{
    public static async Task<Shop> GetShopAsync(this IAppDbContext db, Guid shopId, CancellationToken ct) =>
        await db.Shops.FirstOrDefaultAsync(s => s.Id == shopId, ct) ?? throw DomainException.NotFound(ErrorCodes.ShopNotFound);

    public static async Task<Branch> GetBranchOrMainAsync(this IAppDbContext db, Guid? branchId, CancellationToken ct)
    {
        var branch = branchId is { } id
            ? await db.Branches.FirstOrDefaultAsync(b => b.Id == id && b.IsActive, ct)
            : await db.Branches.FirstOrDefaultAsync(b => b.IsMain, ct);
        return branch ?? throw DomainException.NotFound(ErrorCodes.BranchNotFound);
    }

    public static async Task<Warehouse> GetWarehouseAsync(this IAppDbContext db, Guid? warehouseId, Guid branchId, CancellationToken ct)
    {
        var warehouse = warehouseId is { } id
            ? await db.Warehouses.FirstOrDefaultAsync(w => w.Id == id && w.IsActive, ct)
            : await db.Warehouses.Where(w => w.BranchId == branchId && w.IsActive).OrderByDescending(w => w.IsDefault).FirstOrDefaultAsync(ct);
        return warehouse ?? throw DomainException.NotFound(ErrorCodes.WarehouseNotFound);
    }
}

/// <summary>Display formatting: "1 234,50 сомони", "20.12.2026".</summary>
public static class Format
{
    private static readonly NumberFormatInfo Number = new()
    {
        NumberDecimalSeparator = ",",
        NumberGroupSeparator = "\u00A0",
        NumberGroupSizes = [3],
    };

    public static string Money(decimal amount, string language) => $"{amount.ToString("#,0.00", Number)} {Currency(language)}";

    public static string Currency(string language) => language switch
    {
        Languages.Tajik => "сомонӣ",
        Languages.Russian => "сомони",
        Languages.Uzbek => "somoni",
        _ => "TJS",
    };

    public static string Date(DateTimeOffset utc, TimeZoneInfo tz) => TimeZoneInfo.ConvertTime(utc, tz).ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);

    public static string DateTime(DateTimeOffset utc, TimeZoneInfo tz) => TimeZoneInfo.ConvertTime(utc, tz).ToString("dd.MM.yyyy HH:mm", CultureInfo.InvariantCulture);
}
