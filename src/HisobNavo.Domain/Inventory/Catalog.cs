using HisobNavo.Domain.Common;

namespace HisobNavo.Domain.Inventory;

public sealed class Category : Entity, ITenantEntity
{
    private Category() { }

    public Category(Guid shopId, string name, Guid? parentId)
    {
        ShopId = shopId;
        Name = Guard.Required(name);
        ParentId = parentId;
    }

    public Guid ShopId { get; private set; }
    public string Name { get; private set; } = string.Empty;
    public Guid? ParentId { get; private set; }
    public bool IsActive { get; private set; } = true;

    public void Update(string name, Guid? parentId, bool isActive)
    {
        if (parentId == Id)
        {
            throw new DomainException(ErrorCodes.ValidationFailed);
        }

        Name = Guard.Required(name);
        ParentId = parentId;
        IsActive = isActive;
    }
}

public static class Units
{
    public static readonly string[] All = ["pcs", "kg", "g", "l", "m", "pack", "box"];

    public static string Normalize(string? unit) => All.Contains(unit) ? unit! : "pcs";
}

public sealed class Product : Entity, ITenantEntity
{
    private Product() { }

    public Product(Guid shopId, string name, string? sku, string? barcode, string unit, decimal salePrice, decimal? purchasePrice, Guid? categoryId, decimal minStock, bool trackExpiry, DateTimeOffset now)
    {
        ShopId = shopId;
        CreatedAt = now;
        Update(name, sku, barcode, unit, categoryId, minStock, trackExpiry, true);
        SalePrice = Money.EnsureNonNegative(salePrice);
        if (purchasePrice is { } cost)
        {
            LastPurchasePrice = Money.EnsureNonNegative(cost);
            AverageCost = cost;
            CostReliable = true;
        }
    }

    public Guid ShopId { get; private set; }
    public Guid? CategoryId { get; private set; }
    public string Name { get; private set; } = string.Empty;
    public string? Sku { get; private set; }
    public string? Barcode { get; private set; }
    public string Unit { get; private set; } = "pcs";
    public decimal SalePrice { get; private set; }
    public decimal? LastPurchasePrice { get; private set; }

    /// <summary>Moving weighted average cost (4 decimals).</summary>
    public decimal AverageCost { get; private set; }

    /// <summary>False until at least one receipt or a confirmed purchase price exists: gross profit is not shown for such products.</summary>
    public bool CostReliable { get; private set; }

    public decimal MinStock { get; private set; }
    public bool TrackExpiry { get; private set; }
    public bool IsActive { get; private set; } = true;
    public DateTimeOffset CreatedAt { get; private set; }

    public void Update(string name, string? sku, string? barcode, string unit, Guid? categoryId, decimal minStock, bool trackExpiry, bool isActive)
    {
        Name = Guard.Required(name);
        Sku = Guard.Optional(sku, 64);
        Barcode = Guard.Optional(barcode, 64);
        Unit = Units.Normalize(unit);
        CategoryId = categoryId;
        MinStock = minStock < 0 ? throw new DomainException(ErrorCodes.QuantityInvalid) : Quantity.Round(minStock);
        TrackExpiry = trackExpiry;
        IsActive = isActive;
    }

    /// <summary>Changes the sale price and returns the history entry (never overwrite silently).</summary>
    public ProductPriceHistory? ChangeSalePrice(decimal newPrice, Guid actorId, DateTimeOffset now)
    {
        Money.EnsureNonNegative(newPrice);
        if (newPrice == SalePrice)
        {
            return null;
        }

        var history = new ProductPriceHistory(ShopId, Id, PriceKind.Sale, SalePrice, newPrice, actorId, now);
        SalePrice = newPrice;
        return history;
    }

    /// <summary>Recalculates moving average after a receipt. <paramref name="onHandBefore"/> is the total stock before receipt.</summary>
    public ProductPriceHistory? ApplyReceipt(decimal onHandBefore, decimal qty, decimal unitCost, Guid actorId, DateTimeOffset now)
    {
        Quantity.EnsurePositive(qty);
        Money.EnsureNonNegative(unitCost);
        var baseQty = Math.Max(onHandBefore, 0m);
        var baseCost = CostReliable ? AverageCost : unitCost;
        AverageCost = Math.Round(((baseQty * baseCost) + (qty * unitCost)) / (baseQty + qty), 4, MidpointRounding.AwayFromZero);
        CostReliable = true;
        ProductPriceHistory? history = null;
        if (LastPurchasePrice != unitCost)
        {
            history = new ProductPriceHistory(ShopId, Id, PriceKind.Purchase, LastPurchasePrice ?? 0m, unitCost, actorId, now);
        }

        LastPurchasePrice = unitCost;
        return history;
    }
}

public enum PriceKind
{
    Sale = 1,
    Purchase = 2,
}

public sealed class ProductPriceHistory : Entity, ITenantEntity
{
    private ProductPriceHistory() { }

    public ProductPriceHistory(Guid shopId, Guid productId, PriceKind kind, decimal oldPrice, decimal newPrice, Guid changedBy, DateTimeOffset changedAt)
    {
        ShopId = shopId;
        ProductId = productId;
        Kind = kind;
        OldPrice = oldPrice;
        NewPrice = newPrice;
        ChangedBy = changedBy;
        ChangedAt = changedAt;
    }

    public Guid ShopId { get; private set; }
    public Guid ProductId { get; private set; }
    public PriceKind Kind { get; private set; }
    public decimal OldPrice { get; private set; }
    public decimal NewPrice { get; private set; }
    public Guid ChangedBy { get; private set; }
    public DateTimeOffset ChangedAt { get; private set; }
}

/// <summary>Product photo (one per product). Stored in the database so backups stay complete.</summary>
public sealed class ProductPhoto : Entity, ITenantEntity
{
    /// <summary>Upper bound after client-side resizing; keeps rows and backups small.</summary>
    public const int MaxBytes = 1024 * 1024;

    private ProductPhoto() { }

    public ProductPhoto(Guid shopId, Guid productId, byte[] data, DateTimeOffset now)
    {
        ShopId = shopId;
        ProductId = productId;
        Replace(data, now);
    }

    public Guid ShopId { get; private set; }
    public Guid ProductId { get; private set; }
    public string ContentType { get; private set; } = string.Empty;
    public byte[] Data { get; private set; } = [];
    public int SizeBytes { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    public void Replace(byte[] data, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Length is 0 or > MaxBytes)
        {
            throw new DomainException(ErrorCodes.PhotoInvalid);
        }

        // Trust the bytes, not the client-declared content type.
        ContentType = ImageFormats.Detect(data) ?? throw new DomainException(ErrorCodes.PhotoInvalid);
        Data = data;
        SizeBytes = data.Length;
        UpdatedAt = now;
    }
}

/// <summary>Allow-list of raster formats recognised by their magic bytes (SVG is rejected: it can carry scripts).</summary>
public static class ImageFormats
{
    public static string? Detect(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
        {
            return "image/jpeg";
        }

        if (data.Length >= 8 && data[..8].SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }))
        {
            return "image/png";
        }

        if (data.Length >= 12 && data[..4].SequenceEqual("RIFF"u8) && data[8..12].SequenceEqual("WEBP"u8))
        {
            return "image/webp";
        }

        return null;
    }
}
