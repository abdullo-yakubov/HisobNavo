namespace HisobNavo.Contracts.Inventory;

public sealed record CategoryDto(Guid Id, string Name, Guid? ParentId, bool IsActive);

public sealed record SaveCategoryRequest(string Name, Guid? ParentId, bool IsActive);

public sealed record ProductDto(
    Guid Id,
    string Name,
    string? Sku,
    string? Barcode,
    string Unit,
    Guid? CategoryId,
    string? CategoryName,
    decimal SalePrice,
    decimal? LastPurchasePrice,
    decimal? AverageCost,
    bool CostReliable,
    decimal MinStock,
    bool TrackExpiry,
    bool IsActive,
    decimal OnHand,
    DateTimeOffset? PhotoUpdatedAt = null);

public sealed record SaveProductRequest(string Name, string? Sku, string? Barcode, string Unit, Guid? CategoryId, decimal SalePrice, decimal? PurchasePrice, decimal MinStock, bool TrackExpiry, bool IsActive);

public sealed record PriceHistoryDto(string Kind, decimal OldPrice, decimal NewPrice, string? ChangedByName, DateTimeOffset ChangedAt);

public sealed record StockItemDto(Guid ProductId, string ProductName, string? Sku, string Unit, Guid WarehouseId, string WarehouseName, decimal Quantity, decimal MinStock, decimal? AverageCost, decimal? StockValue, bool IsLow);

public sealed record ReceiptLineRequest(Guid ProductId, decimal Quantity, decimal UnitCost, DateOnly? ExpiryDate, string? LotNumber, decimal? NewSalePrice);

public sealed record CreateGoodsReceiptRequest(Guid WarehouseId, Guid? SupplierId, Guid? PurchaseOrderId, string? SupplierInvoiceNo, IReadOnlyList<ReceiptLineRequest> Lines, decimal PaidAmount, Guid? MoneyAccountId, string? Note);

public sealed record GoodsReceiptDto(Guid Id, string Number, Guid WarehouseId, Guid? SupplierId, string? SupplierName, decimal Total, decimal PaidAmount, DateTimeOffset CreatedAt, int LineCount);

public sealed record StockDocumentLineRequest(Guid ProductId, decimal Quantity);

/// <summary>Kind: WriteOff | InventoryCount | SupplierReturn | Opening. For InventoryCount Quantity is the counted quantity.</summary>
public sealed record CreateStockDocumentRequest(string Kind, Guid WarehouseId, Guid? SupplierId, string? Reason, IReadOnlyList<StockDocumentLineRequest> Lines);

public sealed record StockDocumentDto(Guid Id, string Number, string Kind, Guid WarehouseId, string? Reason, decimal TotalCost, DateTimeOffset CreatedAt, IReadOnlyList<StockDocumentLineDto> Lines);

public sealed record StockDocumentLineDto(Guid ProductId, string? ProductName, decimal QuantityDelta, decimal? SystemQuantity, decimal? CountedQuantity, decimal UnitCost);

public sealed record CreateTransferRequest(Guid FromWarehouseId, Guid ToWarehouseId, IReadOnlyList<StockDocumentLineRequest> Lines, string? Note);

public sealed record TransferDto(Guid Id, string Number, Guid FromWarehouseId, Guid ToWarehouseId, string Status, DateTimeOffset SentAt, DateTimeOffset? ReceivedAt, int LineCount);

public sealed record MovementDto(Guid Id, Guid ProductId, string? ProductName, Guid WarehouseId, string Type, decimal QuantityDelta, decimal UnitCost, Guid DocumentId, DateTimeOffset CreatedAt);

public sealed record ExpiringLotDto(Guid LotId, Guid ProductId, string ProductName, Guid WarehouseId, decimal Remaining, DateOnly ExpiryDate, int DaysLeft);

public sealed record PurchaseOrderLineRequest(Guid ProductId, decimal Quantity, decimal UnitCost);

public sealed record SavePurchaseOrderRequest(Guid SupplierId, Guid WarehouseId, DateOnly? ExpectedDate, string? Note, IReadOnlyList<PurchaseOrderLineRequest> Lines);

public sealed record PurchaseOrderLineDto(Guid ProductId, string? ProductName, decimal Quantity, decimal ReceivedQuantity, decimal UnitCost);

public sealed record PurchaseOrderDto(Guid Id, string Number, Guid SupplierId, string? SupplierName, Guid WarehouseId, string Status, DateOnly? ExpectedDate, string? Note, decimal Total, bool CreatedByAssistant, DateTimeOffset CreatedAt, IReadOnlyList<PurchaseOrderLineDto> Lines);
