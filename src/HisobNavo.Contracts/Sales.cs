namespace HisobNavo.Contracts.Sales;

public sealed record SaleLineRequest(Guid ProductId, decimal Quantity, decimal? UnitPrice, decimal Discount);

/// <summary>PaymentMethodId null + IsCredit = sold on credit (nasiya) to the customer.</summary>
public sealed record SalePaymentRequest(Guid? PaymentMethodId, bool IsCredit, decimal Amount);

public sealed record CreateSaleRequest(
    Guid? BranchId,
    Guid? WarehouseId,
    Guid? CustomerId,
    IReadOnlyList<SaleLineRequest> Lines,
    decimal ReceiptDiscount,
    string? DiscountReason,
    IReadOnlyList<SalePaymentRequest> Payments,
    string? Comment,
    bool ConfirmLimit,
    bool ConfirmNegativeStock);

public sealed record SaleLineDto(Guid Id, Guid ProductId, string ProductName, decimal Quantity, decimal UnitPrice, decimal Discount, decimal Total, decimal ReturnedQuantity);

public sealed record SalePaymentDto(Guid? PaymentMethodId, string? PaymentMethodName, bool IsCredit, decimal Amount, decimal Deduction, decimal Net);

public sealed record SaleDto(
    Guid Id,
    string Number,
    Guid BranchId,
    Guid? CustomerId,
    string? CustomerName,
    string Status,
    decimal Subtotal,
    decimal DiscountTotal,
    string? DiscountReason,
    decimal Total,
    decimal ReturnedTotal,
    decimal? GrossProfit,
    string? Comment,
    Guid CreatedBy,
    string? CreatedByName,
    DateTimeOffset CreatedAt,
    IReadOnlyList<SaleLineDto> Lines,
    IReadOnlyList<SalePaymentDto> Payments);

public sealed record SaleListItem(Guid Id, string Number, string? CustomerName, decimal Total, decimal ReturnedTotal, string Status, string? CreatedByName, DateTimeOffset CreatedAt);

public sealed record ReturnLineRequest(Guid SaleLineId, decimal Quantity, bool Restock);

public sealed record CreateReturnRequest(IReadOnlyList<ReturnLineRequest> Lines, Guid? RefundPaymentMethodId, bool ToCustomerDebt, string Reason);

public sealed record SaleReturnDto(Guid Id, string Number, Guid SaleId, decimal Total, string Reason, DateTimeOffset CreatedAt);

/// <summary>Non-fiscal receipt. The printed text must state that it is not a fiscal document.</summary>
public sealed record ReceiptDto(string ShopName, string? ShopAddress, string Number, DateTimeOffset CreatedAt, string? Seller, string? Customer, IReadOnlyList<SaleLineDto> Lines, decimal Subtotal, decimal Discount, decimal Total, IReadOnlyList<SalePaymentDto> Payments, bool NonFiscal);

public sealed record OpenShiftRequest(Guid? BranchId, Guid MoneyAccountId, decimal OpeningCash);

public sealed record CloseShiftRequest(decimal ActualCash, string? Comment);

public sealed record ShiftDto(
    Guid Id,
    Guid BranchId,
    Guid UserId,
    string? UserName,
    Guid MoneyAccountId,
    string Status,
    decimal OpeningCash,
    decimal CurrentExpectedCash,
    decimal? ExpectedCash,
    decimal? ActualCash,
    decimal? Discrepancy,
    string? CloseComment,
    decimal SalesTotal,
    decimal CashIn,
    decimal CashOut,
    DateTimeOffset OpenedAt,
    DateTimeOffset? ClosedAt);
