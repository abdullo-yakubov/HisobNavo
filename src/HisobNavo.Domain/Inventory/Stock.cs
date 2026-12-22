using HisobNavo.Domain.Common;

namespace HisobNavo.Domain.Inventory;

/// <summary>Cached on-hand quantity per warehouse/product. Row is locked (FOR UPDATE) while changing.</summary>
public sealed class StockLevel : ITenantEntity
{
    private StockLevel() { }

    public StockLevel(Guid shopId, Guid warehouseId, Guid productId)
    {
        ShopId = shopId;
        WarehouseId = warehouseId;
        ProductId = productId;
    }

    public Guid ShopId { get; private set; }
    public Guid WarehouseId { get; private set; }
    public Guid ProductId { get; private set; }
    public decimal Quantity { get; private set; }
    public uint Version { get; private set; }

    public void Increase(decimal qty) => Quantity += Common.Quantity.EnsurePositive(qty);

    public void Decrease(decimal qty, bool allowNegative)
    {
        Common.Quantity.EnsurePositive(qty);
        if (!allowNegative && Quantity < qty)
        {
            throw new DomainException(ErrorCodes.InsufficientStock, DomainErrorKind.Conflict, new Dictionary<string, object?>
            {
                ["productId"] = ProductId,
                ["available"] = Quantity,
                ["requested"] = qty,
            });
        }

        Quantity -= qty;
    }

    public void Adjust(decimal delta)
    {
        if (delta > 0)
        {
            Increase(delta);
        }
        else if (delta < 0)
        {
            Decrease(-delta, allowNegative: true);
        }
    }
}

/// <summary>Batch with optional expiry date; consumed by FEFO.</summary>
public sealed class StockLot : Entity, ITenantEntity
{
    private StockLot() { }

    public StockLot(Guid shopId, Guid warehouseId, Guid productId, decimal quantity, decimal unitCost, DateOnly? expiryDate, string? lotNumber, Guid? sourceDocumentId, DateTimeOffset receivedAt)
    {
        ShopId = shopId;
        WarehouseId = warehouseId;
        ProductId = productId;
        InitialQuantity = Common.Quantity.EnsurePositive(quantity);
        Remaining = quantity;
        UnitCost = unitCost;
        ExpiryDate = expiryDate;
        LotNumber = Guard.Optional(lotNumber, 64);
        SourceDocumentId = sourceDocumentId;
        ReceivedAt = receivedAt;
    }

    public Guid ShopId { get; private set; }
    public Guid WarehouseId { get; private set; }
    public Guid ProductId { get; private set; }
    public decimal InitialQuantity { get; private set; }
    public decimal Remaining { get; private set; }
    public decimal UnitCost { get; private set; }
    public DateOnly? ExpiryDate { get; private set; }
    public string? LotNumber { get; private set; }
    public Guid? SourceDocumentId { get; private set; }
    public DateTimeOffset ReceivedAt { get; private set; }

    internal void Take(decimal qty) => Remaining -= qty;

    public void Restore(decimal qty) => Remaining += Common.Quantity.EnsurePositive(qty);
}

public readonly record struct LotAllocation(Guid LotId, decimal Quantity, decimal UnitCost);

public static class FefoAllocator
{
    /// <summary>
    /// Allocates quantity from lots: earliest expiry first, then oldest receipt (FIFO for lots without expiry).
    /// Remaining unallocated quantity (allowed negative stock) is returned as shortage.
    /// </summary>
    public static (IReadOnlyList<LotAllocation> Allocations, decimal Shortage) Allocate(IEnumerable<StockLot> lots, decimal qty)
    {
        Quantity.EnsurePositive(qty);
        var result = new List<LotAllocation>();
        var left = qty;
        foreach (var lot in lots.Where(l => l.Remaining > 0)
                     .OrderBy(l => l.ExpiryDate ?? DateOnly.MaxValue)
                     .ThenBy(l => l.ReceivedAt))
        {
            if (left <= 0)
            {
                break;
            }

            var take = Math.Min(lot.Remaining, left);
            lot.Take(take);
            result.Add(new LotAllocation(lot.Id, take, lot.UnitCost));
            left -= take;
        }

        return (result, left);
    }
}

public enum StockMovementType
{
    Receipt = 1,
    Sale = 2,
    SaleReturn = 3,
    WriteOff = 4,
    InventoryAdjustment = 5,
    TransferOut = 6,
    TransferIn = 7,
    SupplierReturn = 8,
    Opening = 9,
}

/// <summary>Append-only stock journal.</summary>
public sealed class StockMovement : Entity, ITenantEntity
{
    private StockMovement() { }

    public StockMovement(Guid shopId, Guid warehouseId, Guid productId, StockMovementType type, decimal quantityDelta, decimal unitCost, Guid documentId, Guid? lotId, Guid createdBy, DateTimeOffset createdAt)
    {
        ShopId = shopId;
        WarehouseId = warehouseId;
        ProductId = productId;
        Type = type;
        QuantityDelta = quantityDelta;
        UnitCost = unitCost;
        DocumentId = documentId;
        LotId = lotId;
        CreatedBy = createdBy;
        CreatedAt = createdAt;
    }

    public Guid ShopId { get; private set; }
    public Guid WarehouseId { get; private set; }
    public Guid ProductId { get; private set; }
    public StockMovementType Type { get; private set; }
    public decimal QuantityDelta { get; private set; }
    public decimal UnitCost { get; private set; }
    public Guid DocumentId { get; private set; }
    public Guid? LotId { get; private set; }
    public Guid CreatedBy { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
}

public enum PurchaseOrderStatus
{
    Draft = 1,
    Confirmed = 2,
    PartiallyReceived = 3,
    Received = 4,
    Cancelled = 5,
}

/// <summary>Purchase order. Never sent to supplier automatically.</summary>
public sealed class PurchaseOrder : Entity, ITenantEntity
{
    private readonly List<PurchaseOrderLine> _lines = [];

    private PurchaseOrder() { }

    public PurchaseOrder(Guid shopId, string number, Guid supplierId, Guid warehouseId, DateOnly? expectedDate, string? note, bool createdByAssistant, Guid createdBy, DateTimeOffset now)
    {
        ShopId = shopId;
        Number = number;
        SupplierId = supplierId;
        WarehouseId = warehouseId;
        ExpectedDate = expectedDate;
        Note = Guard.Optional(note);
        CreatedByAssistant = createdByAssistant;
        CreatedBy = createdBy;
        CreatedAt = now;
    }

    public Guid ShopId { get; private set; }
    public string Number { get; private set; } = string.Empty;
    public Guid SupplierId { get; private set; }
    public Guid WarehouseId { get; private set; }
    public PurchaseOrderStatus Status { get; private set; } = PurchaseOrderStatus.Draft;
    public DateOnly? ExpectedDate { get; private set; }
    public string? Note { get; private set; }
    public bool CreatedByAssistant { get; private set; }
    public Guid CreatedBy { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public IReadOnlyList<PurchaseOrderLine> Lines => _lines;
    public decimal Total => _lines.Sum(l => Money.Round(l.Quantity * l.UnitCost));

    public void SetLines(IEnumerable<(Guid ProductId, decimal Quantity, decimal UnitCost)> lines)
    {
        if (Status != PurchaseOrderStatus.Draft)
        {
            throw DomainException.Conflict(ErrorCodes.PurchaseOrderStateInvalid);
        }

        _lines.Clear();
        foreach (var (productId, qty, cost) in lines)
        {
            _lines.Add(new PurchaseOrderLine(Id, productId, Quantity.EnsurePositive(qty), Money.EnsureNonNegative(cost)));
        }

        if (_lines.Count == 0)
        {
            throw new DomainException(ErrorCodes.StockDocumentEmpty);
        }
    }

    public void Confirm() => Transition(PurchaseOrderStatus.Draft, PurchaseOrderStatus.Confirmed);

    public void Cancel()
    {
        if (Status is PurchaseOrderStatus.Received or PurchaseOrderStatus.Cancelled or PurchaseOrderStatus.PartiallyReceived)
        {
            throw DomainException.Conflict(ErrorCodes.PurchaseOrderStateInvalid);
        }

        Status = PurchaseOrderStatus.Cancelled;
    }

    public void RegisterReceipt(Guid productId, decimal qty)
    {
        if (Status is not (PurchaseOrderStatus.Confirmed or PurchaseOrderStatus.PartiallyReceived))
        {
            throw DomainException.Conflict(ErrorCodes.PurchaseOrderStateInvalid);
        }

        var line = _lines.FirstOrDefault(l => l.ProductId == productId && l.ReceivedQuantity < l.Quantity)
                   ?? throw DomainException.Conflict(ErrorCodes.ReceiveExceedsOrder);
        if (line.ReceivedQuantity + qty > line.Quantity)
        {
            throw DomainException.Conflict(ErrorCodes.ReceiveExceedsOrder);
        }

        line.ReceivedQuantity += qty;
        Status = _lines.All(l => l.ReceivedQuantity >= l.Quantity) ? PurchaseOrderStatus.Received : PurchaseOrderStatus.PartiallyReceived;
    }

    private void Transition(PurchaseOrderStatus from, PurchaseOrderStatus to)
    {
        if (Status != from)
        {
            throw DomainException.Conflict(ErrorCodes.PurchaseOrderStateInvalid);
        }

        Status = to;
    }
}

public sealed class PurchaseOrderLine : Entity
{
    private PurchaseOrderLine() { }

    internal PurchaseOrderLine(Guid purchaseOrderId, Guid productId, decimal quantity, decimal unitCost)
    {
        PurchaseOrderId = purchaseOrderId;
        ProductId = productId;
        Quantity = quantity;
        UnitCost = unitCost;
    }

    public Guid PurchaseOrderId { get; private set; }
    public Guid ProductId { get; private set; }
    public decimal Quantity { get; private set; }
    public decimal UnitCost { get; private set; }
    public decimal ReceivedQuantity { get; internal set; }
}

/// <summary>Goods receipt (prihod): increases stock, creates lots, updates average cost, may create supplier debt.</summary>
public sealed class GoodsReceipt : Entity, ITenantEntity
{
    private readonly List<GoodsReceiptLine> _lines = [];

    private GoodsReceipt() { }

    public GoodsReceipt(Guid shopId, string number, Guid warehouseId, Guid? supplierId, Guid? purchaseOrderId, string? supplierInvoiceNo, string? note, Guid createdBy, DateTimeOffset now, Guid idempotencyKey)
    {
        ShopId = shopId;
        Number = number;
        WarehouseId = warehouseId;
        SupplierId = supplierId;
        PurchaseOrderId = purchaseOrderId;
        SupplierInvoiceNo = Guard.Optional(supplierInvoiceNo, 64);
        Note = Guard.Optional(note);
        CreatedBy = createdBy;
        CreatedAt = now;
        IdempotencyKey = idempotencyKey;
    }

    public Guid ShopId { get; private set; }
    public string Number { get; private set; } = string.Empty;
    public Guid WarehouseId { get; private set; }
    public Guid? SupplierId { get; private set; }
    public Guid? PurchaseOrderId { get; private set; }
    public string? SupplierInvoiceNo { get; private set; }
    public string? Note { get; private set; }
    public decimal Total { get; private set; }
    public decimal PaidAmount { get; private set; }
    public Guid CreatedBy { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public Guid IdempotencyKey { get; private set; }
    public IReadOnlyList<GoodsReceiptLine> Lines => _lines;

    public GoodsReceiptLine AddLine(Guid productId, decimal qty, decimal unitCost, DateOnly? expiryDate, string? lotNumber)
    {
        var line = new GoodsReceiptLine(Id, productId, Quantity.EnsurePositive(qty), Money.EnsureNonNegative(unitCost), expiryDate, Guard.Optional(lotNumber, 64));
        _lines.Add(line);
        Total += Money.Round(qty * unitCost);
        return line;
    }

    public void SetPaid(decimal amount)
    {
        if (amount < 0 || amount > Total)
        {
            throw new DomainException(ErrorCodes.AmountInvalid);
        }

        PaidAmount = amount;
    }
}

public sealed class GoodsReceiptLine : Entity
{
    private GoodsReceiptLine() { }

    internal GoodsReceiptLine(Guid goodsReceiptId, Guid productId, decimal quantity, decimal unitCost, DateOnly? expiryDate, string? lotNumber)
    {
        GoodsReceiptId = goodsReceiptId;
        ProductId = productId;
        Quantity = quantity;
        UnitCost = unitCost;
        ExpiryDate = expiryDate;
        LotNumber = lotNumber;
    }

    public Guid GoodsReceiptId { get; private set; }
    public Guid ProductId { get; private set; }
    public decimal Quantity { get; private set; }
    public decimal UnitCost { get; private set; }
    public DateOnly? ExpiryDate { get; private set; }
    public string? LotNumber { get; private set; }
}

public enum StockDocumentKind
{
    WriteOff = 1,
    InventoryCount = 2,
    SupplierReturn = 3,
    Opening = 4,
}

/// <summary>Write-off, inventory count, supplier return, opening stock.</summary>
public sealed class StockDocument : Entity, ITenantEntity
{
    private readonly List<StockDocumentLine> _lines = [];

    private StockDocument() { }

    public StockDocument(Guid shopId, string number, StockDocumentKind kind, Guid warehouseId, Guid? supplierId, string? reason, Guid createdBy, DateTimeOffset now, Guid idempotencyKey)
    {
        if (kind is StockDocumentKind.WriteOff or StockDocumentKind.SupplierReturn)
        {
            reason = Guard.Reason(reason);
        }

        ShopId = shopId;
        Number = number;
        Kind = kind;
        WarehouseId = warehouseId;
        SupplierId = supplierId;
        Reason = Guard.Optional(reason);
        CreatedBy = createdBy;
        CreatedAt = now;
        IdempotencyKey = idempotencyKey;
    }

    public Guid ShopId { get; private set; }
    public string Number { get; private set; } = string.Empty;
    public StockDocumentKind Kind { get; private set; }
    public Guid WarehouseId { get; private set; }
    public Guid? SupplierId { get; private set; }
    public string? Reason { get; private set; }
    public decimal TotalCost { get; private set; }
    public Guid CreatedBy { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public Guid IdempotencyKey { get; private set; }
    public IReadOnlyList<StockDocumentLine> Lines => _lines;

    /// <summary>For inventory counts <paramref name="systemQty"/> and <paramref name="countedQty"/> define the delta.</summary>
    public StockDocumentLine AddLine(Guid productId, decimal quantityDelta, decimal unitCost, decimal? systemQty = null, decimal? countedQty = null)
    {
        var line = new StockDocumentLine(Id, productId, quantityDelta, unitCost, systemQty, countedQty);
        _lines.Add(line);
        TotalCost += Money.Round(quantityDelta * unitCost);
        return line;
    }

    public static decimal CountDelta(decimal systemQty, decimal countedQty)
    {
        if (countedQty < 0 || Quantity.Round(countedQty) != countedQty)
        {
            throw new DomainException(ErrorCodes.QuantityInvalid);
        }

        return countedQty - systemQty;
    }
}

public sealed class StockDocumentLine : Entity
{
    private StockDocumentLine() { }

    internal StockDocumentLine(Guid stockDocumentId, Guid productId, decimal quantityDelta, decimal unitCost, decimal? systemQty, decimal? countedQty)
    {
        StockDocumentId = stockDocumentId;
        ProductId = productId;
        QuantityDelta = quantityDelta;
        UnitCost = unitCost;
        SystemQuantity = systemQty;
        CountedQuantity = countedQty;
    }

    public Guid StockDocumentId { get; private set; }
    public Guid ProductId { get; private set; }
    public decimal QuantityDelta { get; private set; }
    public decimal UnitCost { get; private set; }
    public decimal? SystemQuantity { get; private set; }
    public decimal? CountedQuantity { get; private set; }
}

public enum StockTransferStatus
{
    Sent = 1,
    Received = 2,
}

/// <summary>Transfer between warehouses: stock leaves on send, arrives on receive (in-transit in between).</summary>
public sealed class StockTransfer : Entity, ITenantEntity
{
    private readonly List<StockTransferLine> _lines = [];

    private StockTransfer() { }

    public StockTransfer(Guid shopId, string number, Guid fromWarehouseId, Guid toWarehouseId, string? note, Guid createdBy, DateTimeOffset now, Guid idempotencyKey)
    {
        if (fromWarehouseId == toWarehouseId)
        {
            throw new DomainException(ErrorCodes.SameWarehouse);
        }

        ShopId = shopId;
        Number = number;
        FromWarehouseId = fromWarehouseId;
        ToWarehouseId = toWarehouseId;
        Note = Guard.Optional(note);
        CreatedBy = createdBy;
        SentAt = now;
        IdempotencyKey = idempotencyKey;
    }

    public Guid ShopId { get; private set; }
    public string Number { get; private set; } = string.Empty;
    public Guid FromWarehouseId { get; private set; }
    public Guid ToWarehouseId { get; private set; }
    public StockTransferStatus Status { get; private set; } = StockTransferStatus.Sent;
    public string? Note { get; private set; }
    public Guid CreatedBy { get; private set; }
    public DateTimeOffset SentAt { get; private set; }
    public Guid? ReceivedBy { get; private set; }
    public DateTimeOffset? ReceivedAt { get; private set; }
    public Guid IdempotencyKey { get; private set; }
    public IReadOnlyList<StockTransferLine> Lines => _lines;

    public void AddLine(Guid productId, decimal qty, decimal unitCost, DateOnly? expiryDate = null) =>
        _lines.Add(new StockTransferLine(Id, productId, Quantity.EnsurePositive(qty), unitCost, expiryDate));

    public void MarkReceived(Guid actorId, DateTimeOffset now)
    {
        if (Status != StockTransferStatus.Sent)
        {
            throw DomainException.Conflict(ErrorCodes.TransferNotPending);
        }

        Status = StockTransferStatus.Received;
        ReceivedBy = actorId;
        ReceivedAt = now;
    }
}

public sealed class StockTransferLine : Entity
{
    private StockTransferLine() { }

    internal StockTransferLine(Guid stockTransferId, Guid productId, decimal quantity, decimal unitCost, DateOnly? expiryDate)
    {
        StockTransferId = stockTransferId;
        ProductId = productId;
        Quantity = quantity;
        UnitCost = unitCost;
        ExpiryDate = expiryDate;
    }

    public Guid StockTransferId { get; private set; }
    public Guid ProductId { get; private set; }
    public decimal Quantity { get; private set; }
    public decimal UnitCost { get; private set; }
    public DateOnly? ExpiryDate { get; private set; }
}
