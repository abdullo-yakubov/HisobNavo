using System.Globalization;
using HisobNavo.Application.Abstractions;
using HisobNavo.Application.Common;
using HisobNavo.Application.Inventory;
using HisobNavo.Application.Ledger;
using HisobNavo.Contracts.Inventory;
using HisobNavo.Contracts.Ledger;
using HisobNavo.Contracts.Platform;
using HisobNavo.Domain.Common;
using HisobNavo.Domain.Identity;
using HisobNavo.Domain.Ledger;
using HisobNavo.Domain.Platform;
using Microsoft.EntityFrameworkCore;

namespace HisobNavo.Application.Data;

/// <summary>
/// Excel import (customers, products) and export (customers, operations, products, stock).
/// Import goes through the regular application services so all business rules, limits and audit apply;
/// each row is processed independently and errors are reported with row number, code and column.
/// </summary>
public sealed class ImportExportService(
    IAppDbContext db,
    ICurrentUser current,
    IClock clock,
    IAuditWriter audit,
    IFeatureGate features,
    IExcelService excel,
    CustomerService customers,
    CatalogService catalog)
{
    public const int MaxImportRows = 2000;
    public const int MaxExportRows = 50_000;

    public async Task<ImportResultDto> ImportCustomersAsync(Stream file, CancellationToken ct)
    {
        current.Require(Permission.ImportData);
        current.Require(Permission.CustomersManage);
        await features.EnsureFeatureAsync(PlanFeature.Import, ct);
        var rows = ReadRows(file);
        var errors = new List<ImportErrorDto>();
        int created = 0, skipped = 0;
        var phones = await db.Customers.Where(c => c.Phone != null).Select(c => c.Phone!).ToListAsync(ct);
        var known = phones.ToHashSet();

        for (var i = 0; i < rows.Count; i++)
        {
            var rowNo = i + 2;
            var row = rows[i];
            var name = Cell(row, "name", "имя", "ном");
            if (string.IsNullOrWhiteSpace(name))
            {
                errors.Add(new ImportErrorDto(rowNo, ErrorCodes.NameRequired, "name"));
                continue;
            }

            var phoneRaw = Cell(row, "phone", "телефон", "телефон");
            string? phone = null;
            if (!string.IsNullOrWhiteSpace(phoneRaw))
            {
                try
                {
                    phone = Phone.Normalize(phoneRaw);
                }
                catch (DomainException)
                {
                    errors.Add(new ImportErrorDto(rowNo, ErrorCodes.PhoneInvalid, "phone"));
                    continue;
                }

                if (known.Contains(phone))
                {
                    skipped++;
                    continue;
                }
            }

            if (!TryDecimal(Cell(row, "debt_limit", "лимит", "ҳад"), out var limit) || !TryDecimal(Cell(row, "opening_balance", "долг", "қарз"), out var opening))
            {
                errors.Add(new ImportErrorDto(rowNo, ErrorCodes.AmountInvalid, "amount"));
                continue;
            }

            try
            {
                await customers.CreateAsync(new SaveCustomerRequest(name.Trim(), phone, limit, Cell(row, "note", "заметка", "эзоҳ"), false, null, opening is > 0 ? opening : null), Guid.CreateVersion7(), ct);
                created++;
                if (phone is not null)
                {
                    known.Add(phone);
                }
            }
            catch (DomainException ex)
            {
                db.ClearTracking();
                errors.Add(new ImportErrorDto(rowNo, ex.Code, null));
            }
        }

        audit.Write(AuditActions.Import, nameof(Customer), null, new { kind = "customers", rows = rows.Count, created, skipped, errors = errors.Count });
        await db.SaveChangesAsync(ct);
        return new ImportResultDto(rows.Count, created, 0, skipped, errors);
    }

    public async Task<ImportResultDto> ImportProductsAsync(Stream file, CancellationToken ct)
    {
        current.Require(Permission.ImportData);
        current.Require(Permission.ProductsManage);
        await features.EnsureFeatureAsync(PlanFeature.Import, ct);
        var rows = ReadRows(file);
        var errors = new List<ImportErrorDto>();
        int created = 0, updated = 0;
        var categories = await db.Categories.ToDictionaryAsync(c => c.Name.ToLower(), c => c.Id, ct);

        for (var i = 0; i < rows.Count; i++)
        {
            var rowNo = i + 2;
            var row = rows[i];
            var name = Cell(row, "name", "название", "ном");
            if (string.IsNullOrWhiteSpace(name))
            {
                errors.Add(new ImportErrorDto(rowNo, ErrorCodes.NameRequired, "name"));
                continue;
            }

            if (!TryDecimal(Cell(row, "sale_price", "цена", "нарх"), out var salePrice) || salePrice is null or < 0)
            {
                errors.Add(new ImportErrorDto(rowNo, ErrorCodes.AmountInvalid, "sale_price"));
                continue;
            }

            if (!TryDecimal(Cell(row, "purchase_price", "закупка", "нархи харид"), out var purchase) || !TryDecimal(Cell(row, "min_stock", "минимум", "ҳадди ақал"), out var minStock))
            {
                errors.Add(new ImportErrorDto(rowNo, ErrorCodes.AmountInvalid, null));
                continue;
            }

            var sku = Clean(Cell(row, "sku", "артикул", "артикул"));
            var barcode = Clean(Cell(row, "barcode", "штрихкод", "штрихкод"));
            var unit = Clean(Cell(row, "unit", "ед", "воҳид")) ?? "pcs";
            Guid? categoryId = null;
            if (Clean(Cell(row, "category", "категория", "категория")) is { } categoryName)
            {
                if (!categories.TryGetValue(categoryName.ToLower(), out var cid))
                {
                    var dto = await catalog.SaveCategoryAsync(null, new SaveCategoryRequest(categoryName, null, true), ct);
                    cid = dto.Id;
                    categories[categoryName.ToLower()] = cid;
                }

                categoryId = cid;
            }

            try
            {
                var existingId = await db.Products
                    .Where(p => (sku != null && p.Sku == sku) || (barcode != null && p.Barcode == barcode))
                    .Select(p => (Guid?)p.Id)
                    .FirstOrDefaultAsync(ct);
                var req = new SaveProductRequest(name.Trim(), sku, barcode, unit, categoryId, salePrice.Value, purchase, minStock ?? 0, false, true);
                if (existingId is { } id)
                {
                    await catalog.UpdateAsync(id, req, ct);
                    updated++;
                }
                else
                {
                    await catalog.CreateAsync(req, ct);
                    created++;
                }
            }
            catch (DomainException ex)
            {
                db.ClearTracking();
                errors.Add(new ImportErrorDto(rowNo, ex.Code, null));
                if (ex.Code == ErrorCodes.PlanLimitReached)
                {
                    break;
                }
            }
        }

        audit.Write(AuditActions.Import, "Product", null, new { kind = "products", rows = rows.Count, created, updated, errors = errors.Count });
        await db.SaveChangesAsync(ct);
        return new ImportResultDto(rows.Count, created, updated, rows.Count - created - updated - errors.Count, errors);
    }

    /// <summary>Exports a dataset to .xlsx. Kinds: customers, operations, products, stock.</summary>
    public async Task<(byte[] Content, string FileName)> ExportAsync(string kind, DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        current.Require(Permission.ReportsExport);
        await features.EnsureFeatureAsync(PlanFeature.Export, ct);
        var shop = await db.GetShopAsync(current.ShopId, ct);
        var tz = BusinessClock.Resolve(shop.TimeZoneId);
        var today = BusinessClock.LocalDate(clock.UtcNow, tz);
        ExcelSheet sheet = kind switch
        {
            "customers" => await CustomersSheetAsync(ct),
            "operations" => await OperationsSheetAsync(from ?? today.AddDays(-30), to ?? today, tz, ct),
            "products" => await ProductsSheetAsync(ct),
            "stock" => await StockSheetAsync(ct),
            _ => throw new DomainException(ErrorCodes.ValidationFailed),
        };

        audit.Write(AuditActions.Export, kind, null, new { kind, rows = sheet.Rows.Count, from, to });
        await db.SaveChangesAsync(ct);
        return (excel.Write([sheet]), $"hisobnavo-{kind}-{today:yyyyMMdd}.xlsx");
    }

    /// <summary>Import templates with expected headers.</summary>
    public byte[] Template(string kind) => kind switch
    {
        "customers" => excel.Write([new ExcelSheet("customers", ["name", "phone", "debt_limit", "opening_balance", "note"], [["Али Валиев", "+992900000000", 1000m, 250.5m, null]])]),
        "products" => excel.Write([new ExcelSheet("products", ["name", "sku", "barcode", "unit", "category", "sale_price", "purchase_price", "min_stock"], [["Чой 100 г", "TEA-100", "4600000000000", "pcs", "Чой", 15m, 11.5m, 10m]])]),
        _ => throw new DomainException(ErrorCodes.ValidationFailed),
    };

    private async Task<ExcelSheet> CustomersSheetAsync(CancellationToken ct)
    {
        var list = await db.Customers.AsNoTracking().OrderBy(c => c.Name).Take(MaxExportRows).ToListAsync(ct);
        return new ExcelSheet("customers", ["name", "phone", "balance", "debt_limit", "archived", "telegram_consent"],
            list.Select(c => (IReadOnlyList<object?>)[c.Name, c.Phone, c.Balance, c.DebtLimit, c.IsArchived, c.NotificationsConsent]).ToList());
    }

    private async Task<ExcelSheet> OperationsSheetAsync(DateOnly from, DateOnly to, TimeZoneInfo tz, CancellationToken ct)
    {
        if ((to.DayNumber - from.DayNumber) > 366 || to < from)
        {
            throw new DomainException(ErrorCodes.ValidationFailed);
        }

        var (fromUtc, toUtc) = BusinessClock.ToUtcRange(from, to, tz);
        var ops = await (from o in db.Operations.AsNoTracking()
                         where o.OccurredAt >= fromUtc && o.OccurredAt < toUtc
                         join c in db.Customers on o.CustomerId equals c.Id into cj
                         from c in cj.DefaultIfEmpty()
                         join s in db.Suppliers on o.SupplierId equals s.Id into sj
                         from s in sj.DefaultIfEmpty()
                         join u in db.Users on o.CreatedBy equals u.Id into uj
                         from u in uj.DefaultIfEmpty()
                         orderby o.OccurredAt
                         select new { o, CustomerName = c != null ? c.Name : null, SupplierName = s != null ? s.Name : null, UserName = u != null ? u.FullName : null })
            .Take(MaxExportRows).ToListAsync(ct);
        return new ExcelSheet("operations", ["date", "type", "customer", "supplier", "amount", "gross", "deduction", "net", "debt_delta", "cash_delta", "comment", "created_by", "reversal_of"],
            ops.Select(x => (IReadOnlyList<object?>)[Format.DateTime(x.o.OccurredAt, tz), x.o.Type.ToString(), x.CustomerName, x.SupplierName, x.o.Amount, x.o.GrossAmount, x.o.DeductionAmount,
                x.o.NetAmount, x.o.DebtDelta, x.o.CashDelta, x.o.Comment, x.UserName, x.o.ReversedOperationId?.ToString()]).ToList());
    }

    private async Task<ExcelSheet> ProductsSheetAsync(CancellationToken ct)
    {
        var showCost = current.Has(Permission.ReportsFull) || current.Has(Permission.PurchasesManage);
        var list = await (from p in db.Products.AsNoTracking()
                          join c in db.Categories on p.CategoryId equals c.Id into cj
                          from c in cj.DefaultIfEmpty()
                          orderby p.Name
                          select new { p, Category = c != null ? c.Name : null })
            .Take(MaxExportRows).ToListAsync(ct);
        return new ExcelSheet("products", ["name", "sku", "barcode", "unit", "category", "sale_price", "purchase_price", "min_stock", "active"],
            list.Select(x => (IReadOnlyList<object?>)[x.p.Name, x.p.Sku, x.p.Barcode, x.p.Unit, x.Category, x.p.SalePrice, showCost ? x.p.LastPurchasePrice : null, x.p.MinStock, x.p.IsActive]).ToList());
    }

    private async Task<ExcelSheet> StockSheetAsync(CancellationToken ct)
    {
        current.Require(Permission.StockView);
        var showCost = current.Has(Permission.ReportsFull) || current.Has(Permission.PurchasesManage);
        var list = await (from s in db.StockLevels.AsNoTracking()
                          join p in db.Products on s.ProductId equals p.Id
                          join w in db.Warehouses on s.WarehouseId equals w.Id
                          orderby w.Name, p.Name
                          select new { Warehouse = w.Name, p.Name, p.Sku, p.Unit, s.Quantity, p.MinStock, p.AverageCost })
            .Take(MaxExportRows).ToListAsync(ct);
        return new ExcelSheet("stock", ["warehouse", "product", "sku", "unit", "quantity", "min_stock", "average_cost", "value"],
            list.Select(x => (IReadOnlyList<object?>)[x.Warehouse, x.Name, x.Sku, x.Unit, x.Quantity, x.MinStock,
                showCost ? Math.Round(x.AverageCost, 2) : null, showCost ? Math.Round(x.AverageCost * x.Quantity, 2) : null]).ToList());
    }

    private IReadOnlyList<IReadOnlyDictionary<string, string?>> ReadRows(Stream file)
    {
        try
        {
            var rows = excel.Read(file, MaxImportRows + 1);
            if (rows.Count == 0 || rows.Count > MaxImportRows)
            {
                throw new DomainException(ErrorCodes.ImportInvalid);
            }

            return rows;
        }
        catch (DomainException)
        {
            throw;
        }
        catch (Exception)
        {
            throw new DomainException(ErrorCodes.ImportInvalid);
        }
    }

    private static string? Cell(IReadOnlyDictionary<string, string?> row, params string[] names)
    {
        foreach (var name in names)
        {
            if (row.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return null;
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>Accepts "1 234,50", "1234.50" and empty cells (null).</summary>
    public static bool TryDecimal(string? raw, out decimal? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        var normalized = raw.Replace("\u00A0", string.Empty, StringComparison.Ordinal).Replace(" ", string.Empty, StringComparison.Ordinal).Replace(',', '.');
        if (decimal.TryParse(normalized, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) && parsed >= 0 && parsed <= Money.MaxAmount)
        {
            value = Math.Round(parsed, 2, MidpointRounding.AwayFromZero);
            return true;
        }

        return false;
    }
}
