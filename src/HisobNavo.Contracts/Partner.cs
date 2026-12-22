namespace HisobNavo.Contracts.Partner;

public sealed record CreateApiKeyRequest(string Name);

public sealed record ApiKeyDto(Guid Id, string Name, string Prefix, DateTimeOffset CreatedAt, DateTimeOffset? LastUsedAt, DateTimeOffset? RevokedAt);

/// <summary>Returned once at creation: <see cref="Secret"/> is never retrievable again.</summary>
public sealed record CreatedApiKeyDto(ApiKeyDto Key, string Secret);

public sealed record PartnerProductDto(Guid Id, string Name, string? Sku, string? Barcode, string Unit, decimal SalePrice, bool IsActive, decimal Stock);

public sealed record PartnerPageDto<T>(int Page, int PageSize, int Total, IReadOnlyList<T> Items);

public sealed record PartnerStockDto(Guid ProductId, Guid WarehouseId, decimal Quantity);

public sealed record PartnerSalesSummaryDto(DateOnly From, DateOnly To, int SalesCount, decimal Revenue, decimal Returned, decimal Net);
