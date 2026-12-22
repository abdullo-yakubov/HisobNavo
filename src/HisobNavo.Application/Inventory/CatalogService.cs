using HisobNavo.Application.Abstractions;
using HisobNavo.Application.Common;
using HisobNavo.Contracts;
using HisobNavo.Contracts.Inventory;
using HisobNavo.Domain.Common;
using HisobNavo.Domain.Identity;
using HisobNavo.Domain.Inventory;
using HisobNavo.Domain.Platform;
using Microsoft.EntityFrameworkCore;

namespace HisobNavo.Application.Inventory;

/// <summary>Categories and products (SKU, barcode, units, prices with history).</summary>
public sealed class CatalogService(IAppDbContext db, ICurrentUser current, IClock clock, IAuditWriter audit, IFeatureGate features)
{
    public async Task<IReadOnlyList<CategoryDto>> CategoriesAsync(CancellationToken ct)
    {
        current.Require(Permission.ProductsView);
        return await db.Categories.AsNoTracking().OrderBy(c => c.Name)
            .Select(c => new CategoryDto(c.Id, c.Name, c.ParentId, c.IsActive)).ToListAsync(ct);
    }

    public async Task<CategoryDto> SaveCategoryAsync(Guid? id, SaveCategoryRequest req, CancellationToken ct)
    {
        current.Require(Permission.ProductsManage);
        if (req.ParentId is { } parentId && (parentId == id || !await db.Categories.AnyAsync(c => c.Id == parentId, ct)))
        {
            throw DomainException.NotFound(ErrorCodes.CategoryNotFound);
        }

        Category category;
        if (id is { } existingId)
        {
            category = await db.Categories.FirstOrDefaultAsync(c => c.Id == existingId, ct) ?? throw DomainException.NotFound(ErrorCodes.CategoryNotFound);
            category.Update(req.Name, req.ParentId, req.IsActive);
        }
        else
        {
            category = new Category(current.ShopId, req.Name, req.ParentId);
            db.Categories.Add(category);
        }

        await db.SaveChangesAsync(ct);
        return new CategoryDto(category.Id, category.Name, category.ParentId, category.IsActive);
    }

    public async Task<PagedResult<ProductDto>> ListAsync(string? search, Guid? categoryId, bool? active, bool lowOnly, int page, int pageSize, CancellationToken ct)
    {
        current.Require(Permission.ProductsView);
        var query = db.Products.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim().ToLower();
            query = query.Where(p => p.Name.ToLower().Contains(term) || (p.Sku != null && p.Sku.ToLower().Contains(term)) || p.Barcode == search.Trim());
        }

        if (categoryId is { } cid)
        {
            query = query.Where(p => p.CategoryId == cid);
        }

        if (active is { } isActive)
        {
            query = query.Where(p => p.IsActive == isActive);
        }

        if (lowOnly)
        {
            // Filter and order on the entity: EF cannot translate predicates over a constructor-projected DTO.
            query = query.Where(p => p.IsActive && p.MinStock > 0
                && (db.StockLevels.Where(s => s.ProductId == p.Id).Sum(s => (decimal?)s.Quantity) ?? 0m) <= p.MinStock);
        }

        return await Project(query.OrderBy(p => p.Name).ThenBy(p => p.Id)).ToPagedAsync(page, pageSize, ct);
    }

    public async Task<ProductDto> GetAsync(Guid id, CancellationToken ct)
    {
        current.Require(Permission.ProductsView);
        return await Project(db.Products.AsNoTracking().Where(p => p.Id == id)).FirstOrDefaultAsync(ct) ?? throw DomainException.NotFound(ErrorCodes.ProductNotFound);
    }

    /// <summary>POS scanner lookup: exact barcode, then exact SKU.</summary>
    public async Task<ProductDto> ByBarcodeAsync(string code, CancellationToken ct)
    {
        current.Require(Permission.ProductsView);
        var trimmed = code.Trim();
        return await Project(db.Products.AsNoTracking().Where(p => p.IsActive && (p.Barcode == trimmed || p.Sku == trimmed)))
            .OrderByDescending(p => p.Barcode == trimmed).FirstOrDefaultAsync(ct) ?? throw DomainException.NotFound(ErrorCodes.ProductNotFound);
    }

    public async Task<ProductDto> CreateAsync(SaveProductRequest req, CancellationToken ct)
    {
        current.Require(Permission.ProductsManage);
        await features.EnsureProductLimitAsync(1, ct);
        await EnsureUniqueAsync(null, req, ct);
        await EnsureCategoryAsync(req.CategoryId, ct);
        var product = new Product(current.ShopId, req.Name, req.Sku, req.Barcode, req.Unit, req.SalePrice, req.PurchasePrice, req.CategoryId, req.MinStock, req.TrackExpiry, clock.UtcNow);
        if (!req.IsActive)
        {
            product.Update(product.Name, product.Sku, product.Barcode, product.Unit, product.CategoryId, product.MinStock, product.TrackExpiry, false);
        }

        db.Products.Add(product);
        await SaveUniqueAsync(ct);
        return await GetAsync(product.Id, ct);
    }

    public async Task<ProductDto> UpdateAsync(Guid id, SaveProductRequest req, CancellationToken ct)
    {
        current.Require(Permission.ProductsManage);
        var product = await db.Products.FirstOrDefaultAsync(p => p.Id == id, ct) ?? throw DomainException.NotFound(ErrorCodes.ProductNotFound);
        await EnsureUniqueAsync(id, req, ct);
        await EnsureCategoryAsync(req.CategoryId, ct);
        product.Update(req.Name, req.Sku, req.Barcode, req.Unit, req.CategoryId, req.MinStock, req.TrackExpiry, req.IsActive);
        var history = product.ChangeSalePrice(req.SalePrice, current.UserId, clock.UtcNow);
        if (history is not null)
        {
            db.ProductPriceHistory.Add(history);
            audit.Write(AuditActions.PriceChanged, nameof(Product), product.Id, new { history.OldPrice, history.NewPrice });
        }

        await SaveUniqueAsync(ct);
        return await GetAsync(product.Id, ct);
    }

    public async Task<IReadOnlyList<PriceHistoryDto>> PriceHistoryAsync(Guid productId, CancellationToken ct)
    {
        current.Require(Permission.ProductsView);
        var rows = await (from h in db.ProductPriceHistory.AsNoTracking()
                          where h.ProductId == productId
                          join u in db.Users on h.ChangedBy equals u.Id into us
                          from u in us.DefaultIfEmpty()
                          orderby h.ChangedAt descending
                          select new { h.Kind, h.OldPrice, h.NewPrice, Name = u != null ? u.FullName : null, h.ChangedAt }).Take(200).ToListAsync(ct);
        var canSeeCost = current.Has(Permission.ReportsFull) || current.Has(Permission.PurchasesManage);
        return rows.Where(r => canSeeCost || r.Kind == PriceKind.Sale)
            .Select(r => new PriceHistoryDto(r.Kind.ToString(), r.OldPrice, r.NewPrice, r.Name, r.ChangedAt)).ToList();
    }

    public async Task<ProductPhotoFile> PhotoAsync(Guid productId, CancellationToken ct)
    {
        current.Require(Permission.ProductsView);
        return await db.ProductPhotos.AsNoTracking().Where(f => f.ProductId == productId)
            .Select(f => new ProductPhotoFile(f.Data, f.ContentType, f.UpdatedAt)).FirstOrDefaultAsync(ct)
            ?? throw DomainException.NotFound(ErrorCodes.PhotoNotFound);
    }

    public async Task<ProductDto> SavePhotoAsync(Guid productId, byte[] data, CancellationToken ct)
    {
        current.Require(Permission.ProductsManage);
        if (!await db.Products.AnyAsync(p => p.Id == productId, ct))
        {
            throw DomainException.NotFound(ErrorCodes.ProductNotFound);
        }

        var photo = await db.ProductPhotos.FirstOrDefaultAsync(f => f.ProductId == productId, ct);
        if (photo is null)
        {
            db.ProductPhotos.Add(new ProductPhoto(current.ShopId, productId, data, clock.UtcNow));
        }
        else
        {
            photo.Replace(data, clock.UtcNow);
        }

        audit.Write(AuditActions.ProductPhotoChanged, nameof(Product), productId, new { SizeBytes = data.Length });
        await db.SaveChangesAsync(ct);
        return await GetAsync(productId, ct);
    }

    public async Task DeletePhotoAsync(Guid productId, CancellationToken ct)
    {
        current.Require(Permission.ProductsManage);
        var photo = await db.ProductPhotos.FirstOrDefaultAsync(f => f.ProductId == productId, ct)
            ?? throw DomainException.NotFound(ErrorCodes.PhotoNotFound);
        db.ProductPhotos.Remove(photo);
        audit.Write(AuditActions.ProductPhotoChanged, nameof(Product), productId, new { Deleted = true });
        await db.SaveChangesAsync(ct);
    }

    private IQueryable<ProductDto> Project(IQueryable<Product> query)
    {
        var canSeeCost = current.Has(Permission.ReportsFull) || current.Has(Permission.PurchasesManage);
        return from p in query
               select new ProductDto(
                   p.Id, p.Name, p.Sku, p.Barcode, p.Unit, p.CategoryId,
                   db.Categories.Where(c => c.Id == p.CategoryId).Select(c => c.Name).FirstOrDefault(), p.SalePrice,
                   canSeeCost ? p.LastPurchasePrice : null, canSeeCost ? p.AverageCost : null, p.CostReliable, p.MinStock, p.TrackExpiry, p.IsActive,
                   db.StockLevels.Where(s => s.ProductId == p.Id).Sum(s => (decimal?)s.Quantity) ?? 0m,
                   db.ProductPhotos.Where(f => f.ProductId == p.Id).Select(f => (DateTimeOffset?)f.UpdatedAt).FirstOrDefault());
    }

    private async Task EnsureUniqueAsync(Guid? id, SaveProductRequest req, CancellationToken ct)
    {
        var barcode = Guard.Optional(req.Barcode, 64);
        if (barcode is not null && await db.Products.AnyAsync(p => p.Barcode == barcode && p.Id != id, ct))
        {
            throw DomainException.Conflict(ErrorCodes.BarcodeDuplicate);
        }

        var sku = Guard.Optional(req.Sku, 64);
        if (sku is not null && await db.Products.AnyAsync(p => p.Sku == sku && p.Id != id, ct))
        {
            throw DomainException.Conflict(ErrorCodes.SkuDuplicate);
        }
    }

    private async Task EnsureCategoryAsync(Guid? categoryId, CancellationToken ct)
    {
        if (categoryId is { } cid && !await db.Categories.AnyAsync(c => c.Id == cid, ct))
        {
            throw DomainException.NotFound(ErrorCodes.CategoryNotFound);
        }
    }

    private async Task SaveUniqueAsync(CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (db.IsUniqueViolation(ex))
        {
            db.ClearTracking();
            throw DomainException.Conflict(ErrorCodes.BarcodeDuplicate);
        }
    }
}

public sealed record ProductPhotoFile(byte[] Data, string ContentType, DateTimeOffset UpdatedAt);
