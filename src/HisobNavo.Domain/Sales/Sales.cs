using HisobNavo.Domain.Common;

namespace HisobNavo.Domain.Sales;

public enum SaleStatus
{
    Completed = 1,
    PartiallyReturned = 2,
    Returned = 3,
}

/// <summary>POS sale. Immutable after completion; corrections only via returns.</summary>
public sealed class Sale : Entity, ITenantEntity
{
    private readonly List<SaleLine> _lines = [];
    private readonly List<SalePayment> _payments = [];

    private Sale() { }

    public Sale(Guid shopId, Guid branchId, Guid warehouseId, string number, Guid? customerId, Guid? cashShiftId, Guid createdBy, DateTimeOffset now, Guid idempotencyKey)
    {
        if (idempotencyKey == Guid.Empty)
        {
            throw new DomainException(ErrorCodes.IdempotencyKeyRequired);
        }

        ShopId = shopId;
        BranchId = branchId;
        WarehouseId = warehouseId;
        Number = number;
        CustomerId = customerId;
        CashShiftId = cashShiftId;
        CreatedBy = createdBy;
        CreatedAt = now;
        IdempotencyKey = idempotencyKey;
    }

    public Guid ShopId { get; private set; }
    public Guid BranchId { get; private set; }
    public Guid WarehouseId { get; private set; }
    public string Number { get; private set; } = string.Empty;
    public Guid? CustomerId { get; private set; }
    public Guid? CashShiftId { get; private set; }
    public SaleStatus Status { get; private set; } = SaleStatus.Completed;
    public decimal Subtotal { get; private set; }
    public decimal DiscountTotal { get; private set; }
    public string? DiscountReason { get; private set; }
    public decimal Total { get; private set; }
    public decimal CostTotal { get; private set; }

    /// <summary>False if any line had no reliable cost: gross profit for this sale is not reported.</summary>
    public bool CostReliable { get; private set; } = true;

    public decimal ReturnedTotal { get; private set; }
    public string? Comment { get; private set; }
    public Guid CreatedBy { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public Guid IdempotencyKey { get; private set; }
    public IReadOnlyList<SaleLine> Lines => _lines;
    public IReadOnlyList<SalePayment> Payments => _payments;

    public SaleLine AddLine(Guid productId, string productName, decimal qty, decimal unitPrice, decimal lineDiscount, decimal unitCost, bool costReliable)
    {
        Quantity.EnsurePositive(qty);
        Money.EnsureNonNegative(unitPrice);
        var gross = Money.Round(qty * unitPrice);
        if (lineDiscount < 0 || lineDiscount > gross || Money.Round(lineDiscount) != lineDiscount)
        {
            throw new DomainException(ErrorCodes.DiscountInvalid);
        }

        var line = new SaleLine(Id, productId, productName, qty, unitPrice, lineDiscount, gross - lineDiscount, unitCost, costReliable);
        _lines.Add(line);
        Recalculate();
        return line;
    }

    /// <summary>Applies a whole-receipt discount spread proportionally across lines. Requires a reason.</summary>
    public void ApplyReceiptDiscount(decimal amount, string? reason)
    {
        if (amount == 0 && _lines.All(l => l.Discount == 0))
        {
            return;
        }

        DiscountReason = Guard.Reason(reason);
        if (amount <= 0)
        {
            return;
        }

        var baseTotal = _lines.Sum(l => l.Total);
        if (amount > baseTotal || Money.Round(amount) != amount)
        {
            throw new DomainException(ErrorCodes.DiscountInvalid);
        }

        var left = amount;
        for (var i = 0; i < _lines.Count; i++)
        {
            var line = _lines[i];
            var share = i == _lines.Count - 1 ? left : Money.Round(amount * line.Total / baseTotal);
            share = Math.Min(share, line.Total);
            line.AddDiscount(share);
            left -= share;
        }

        Recalculate();
    }

    public void AddPayment(SalePayment payment) => _payments.Add(payment);

    public void EnsurePaymentsMatch()
    {
        if (_lines.Count == 0)
        {
            throw new DomainException(ErrorCodes.SaleEmpty);
        }

        if (_payments.Sum(p => p.Amount) != Total)
        {
            throw new DomainException(ErrorCodes.PaymentsMismatch, DomainErrorKind.Validation, new Dictionary<string, object?> { ["total"] = Total });
        }

        if (_payments.Any(p => p.IsCredit) && CustomerId is null)
        {
            throw new DomainException(ErrorCodes.CustomerRequired);
        }
    }

    public void SetComment(string? comment) => Comment = Guard.Optional(comment);

    public void RegisterReturn(decimal amount)
    {
        ReturnedTotal += amount;
        Status = ReturnedTotal >= Total ? SaleStatus.Returned : SaleStatus.PartiallyReturned;
    }

    public decimal GrossProfit => CostReliable ? Total - CostTotal : 0m;

    private void Recalculate()
    {
        Subtotal = _lines.Sum(l => l.GrossAmount);
        DiscountTotal = _lines.Sum(l => l.Discount);
        Total = _lines.Sum(l => l.Total);
        CostTotal = _lines.Sum(l => Money.Round(l.Quantity * l.UnitCost));
        CostReliable = _lines.All(l => l.CostReliable);
    }

    public void SetLineCost(SaleLine line, decimal unitCost, bool reliable)
    {
        line.SetCost(unitCost, reliable);
        Recalculate();
    }
}

public sealed class SaleLine : Entity
{
    private SaleLine() { }

    internal SaleLine(Guid saleId, Guid productId, string productName, decimal quantity, decimal unitPrice, decimal discount, decimal total, decimal unitCost, bool costReliable)
    {
        SaleId = saleId;
        ProductId = productId;
        ProductName = productName;
        Quantity = quantity;
        UnitPrice = unitPrice;
        Discount = discount;
        Total = total;
        UnitCost = unitCost;
        CostReliable = costReliable;
    }

    public Guid SaleId { get; private set; }
    public Guid ProductId { get; private set; }
    public string ProductName { get; private set; } = string.Empty;
    public decimal Quantity { get; private set; }
    public decimal UnitPrice { get; private set; }
    public decimal Discount { get; private set; }
    public decimal Total { get; private set; }
    public decimal UnitCost { get; private set; }
    public bool CostReliable { get; private set; }
    public decimal ReturnedQuantity { get; private set; }
    public decimal GrossAmount => Common.Money.Round(Quantity * UnitPrice);

    internal void AddDiscount(decimal amount)
    {
        Discount += amount;
        Total -= amount;
    }

    internal void SetCost(decimal unitCost, bool reliable)
    {
        UnitCost = unitCost;
        CostReliable = reliable;
    }

    /// <summary>Refund for returned quantity, proportional to the paid line total.</summary>
    public decimal RegisterReturn(decimal qty)
    {
        Common.Quantity.EnsurePositive(qty);
        if (ReturnedQuantity + qty > Quantity)
        {
            throw DomainException.Conflict(ErrorCodes.ReturnExceedsSold);
        }

        ReturnedQuantity += qty;
        var amount = ReturnedQuantity == Quantity ? Total - RefundedAmount : Common.Money.Round(Total * qty / Quantity);
        RefundedAmount += amount;
        return amount;
    }

    public decimal RefundedAmount { get; private set; }
}

public sealed class SalePayment : Entity
{
    private SalePayment() { }

    public SalePayment(Guid saleId, Guid? paymentMethodId, bool isCredit, decimal amount, decimal deduction, decimal net)
    {
        if (isCredit == paymentMethodId.HasValue)
        {
            throw new DomainException(ErrorCodes.PaymentMethodRequired);
        }

        SaleId = saleId;
        PaymentMethodId = paymentMethodId;
        IsCredit = isCredit;
        Amount = Money.EnsureValid(amount);
        Deduction = deduction;
        Net = net;
    }

    public Guid SaleId { get; private set; }
    public Guid? PaymentMethodId { get; private set; }
    public bool IsCredit { get; private set; }
    public decimal Amount { get; private set; }
    public decimal Deduction { get; private set; }
    public decimal Net { get; private set; }
}

public sealed class SaleReturn : Entity, ITenantEntity
{
    private readonly List<SaleReturnLine> _lines = [];

    private SaleReturn() { }

    public SaleReturn(Guid shopId, Guid saleId, string number, Guid? refundPaymentMethodId, bool toCustomerDebt, string reason, Guid? cashShiftId, Guid createdBy, DateTimeOffset now, Guid idempotencyKey)
    {
        ShopId = shopId;
        SaleId = saleId;
        Number = number;
        RefundPaymentMethodId = refundPaymentMethodId;
        ToCustomerDebt = toCustomerDebt;
        Reason = Guard.Reason(reason);
        CashShiftId = cashShiftId;
        CreatedBy = createdBy;
        CreatedAt = now;
        IdempotencyKey = idempotencyKey;
        if (!toCustomerDebt && refundPaymentMethodId is null)
        {
            throw new DomainException(ErrorCodes.PaymentMethodRequired);
        }
    }

    public Guid ShopId { get; private set; }
    public Guid SaleId { get; private set; }
    public string Number { get; private set; } = string.Empty;
    public Guid? RefundPaymentMethodId { get; private set; }
    public bool ToCustomerDebt { get; private set; }
    public string Reason { get; private set; } = string.Empty;
    public decimal Total { get; private set; }
    public decimal CostTotal { get; private set; }
    public Guid? CashShiftId { get; private set; }
    public Guid CreatedBy { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public Guid IdempotencyKey { get; private set; }
    public IReadOnlyList<SaleReturnLine> Lines => _lines;

    public void AddLine(SaleLine saleLine, decimal qty, bool restock)
    {
        var amount = saleLine.RegisterReturn(qty);
        _lines.Add(new SaleReturnLine(Id, saleLine.Id, saleLine.ProductId, qty, amount, saleLine.UnitCost, restock));
        Total += amount;
        CostTotal += Money.Round(qty * saleLine.UnitCost);
    }
}

public sealed class SaleReturnLine : Entity
{
    private SaleReturnLine() { }

    internal SaleReturnLine(Guid saleReturnId, Guid saleLineId, Guid productId, decimal quantity, decimal amount, decimal unitCost, bool restock)
    {
        SaleReturnId = saleReturnId;
        SaleLineId = saleLineId;
        ProductId = productId;
        Quantity = quantity;
        Amount = amount;
        UnitCost = unitCost;
        Restock = restock;
    }

    public Guid SaleReturnId { get; private set; }
    public Guid SaleLineId { get; private set; }
    public Guid ProductId { get; private set; }
    public decimal Quantity { get; private set; }
    public decimal Amount { get; private set; }
    public decimal UnitCost { get; private set; }
    public bool Restock { get; private set; }
}

public enum CashShiftStatus
{
    Open = 1,
    Closed = 2,
}

/// <summary>Cash shift: opening float, expected (journal) vs actual counted cash.</summary>
public sealed class CashShift : Entity, ITenantEntity
{
    private CashShift() { }

    public CashShift(Guid shopId, Guid branchId, Guid userId, Guid moneyAccountId, decimal openingCash, DateTimeOffset now)
    {
        ShopId = shopId;
        BranchId = branchId;
        UserId = userId;
        MoneyAccountId = moneyAccountId;
        OpeningCash = Money.EnsureNonNegative(openingCash);
        OpenedAt = now;
    }

    public Guid ShopId { get; private set; }
    public Guid BranchId { get; private set; }
    public Guid UserId { get; private set; }
    public Guid MoneyAccountId { get; private set; }
    public CashShiftStatus Status { get; private set; } = CashShiftStatus.Open;
    public decimal OpeningCash { get; private set; }
    public decimal? ExpectedCash { get; private set; }
    public decimal? ActualCash { get; private set; }
    public decimal? Discrepancy { get; private set; }
    public string? CloseComment { get; private set; }
    public DateTimeOffset OpenedAt { get; private set; }
    public DateTimeOffset? ClosedAt { get; private set; }

    /// <param name="cashMovementsDuringShift">Sum of CashDelta of journal entries in this shift on the cash account.</param>
    public void Close(decimal cashMovementsDuringShift, decimal actualCash, string? comment, DateTimeOffset now)
    {
        if (Status != CashShiftStatus.Open)
        {
            throw DomainException.Conflict(ErrorCodes.ShiftClosed);
        }

        Money.EnsureNonNegative(actualCash);
        var expected = OpeningCash + cashMovementsDuringShift;
        var discrepancy = actualCash - expected;
        var trimmed = Guard.Optional(comment);
        if (discrepancy != 0 && trimmed is null)
        {
            throw new DomainException(ErrorCodes.DiscrepancyCommentRequired, DomainErrorKind.Validation, new Dictionary<string, object?>
            {
                ["expected"] = expected,
                ["discrepancy"] = discrepancy,
            });
        }

        ExpectedCash = expected;
        ActualCash = actualCash;
        Discrepancy = discrepancy;
        CloseComment = trimmed;
        Status = CashShiftStatus.Closed;
        ClosedAt = now;
    }

    public void EnsureOpen()
    {
        if (Status != CashShiftStatus.Open)
        {
            throw DomainException.Conflict(ErrorCodes.ShiftClosed);
        }
    }
}
