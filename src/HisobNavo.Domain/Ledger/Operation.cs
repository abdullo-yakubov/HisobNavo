using HisobNavo.Domain.Common;

namespace HisobNavo.Domain.Ledger;

public enum OperationType
{
    OpeningBalance = 1,
    DebtIssue = 2,
    DebtRepayment = 3,
    Sale = 4,
    SaleReturn = 5,
    CashIn = 6,
    CashOut = 7,
    Expense = 8,
    SupplierPurchase = 9,
    SupplierPayment = 10,
    SupplierReturn = 11,
    AccountTransferOut = 12,
    AccountTransferIn = 13,
    Reversal = 100,
}

/// <summary>Result of applying a deduction rule. Copied into the operation so history never changes.</summary>
public readonly record struct DeductionResult(decimal Gross, decimal Deduction, decimal Net, decimal Rate, DeductionKind? Kind, bool NetEditedManually)
{
    public static DeductionResult None(decimal gross) => new(gross, 0m, gross, 0m, null, false);
}

public static class DeductionCalculator
{
    /// <summary>deduction = round(gross × rate, 2, away from zero); net = gross − deduction. A manual net must satisfy 0 &lt; net ≤ gross.</summary>
    public static DeductionResult Calculate(decimal gross, decimal rate, DeductionKind? kind, decimal? manualNet = null)
    {
        Money.EnsureValid(gross);
        if (rate < 0 || rate > DeductionRule.MaxRate)
        {
            throw new DomainException(ErrorCodes.RateInvalid);
        }

        if (manualNet is { } net)
        {
            if (net <= 0 || net > gross || Money.Round(net) != net)
            {
                throw new DomainException(ErrorCodes.NetAmountInvalid);
            }

            var computedNet = gross - Money.Round(gross * rate);
            return new DeductionResult(gross, gross - net, net, rate, kind, net != computedNet);
        }

        var deduction = Money.Round(gross * rate);
        return new DeductionResult(gross, deduction, gross - deduction, rate, rate == 0 ? null : kind, false);
    }
}

/// <summary>Immutable financial journal entry. Mistakes are corrected only by a Reversal entry.</summary>
public sealed class Operation : Entity, ITenantEntity
{
    private Operation() { }

    public Guid ShopId { get; private set; }
    public Guid? BranchId { get; private set; }
    public OperationType Type { get; private set; }
    public Guid? CustomerId { get; private set; }
    public Guid? SupplierId { get; private set; }

    /// <summary>Gross amount, always positive.</summary>
    public decimal Amount { get; private set; }

    /// <summary>Signed change of customer debt (+ debt grows, − debt decreases).</summary>
    public decimal DebtDelta { get; private set; }

    /// <summary>Signed change of shop debt to supplier.</summary>
    public decimal SupplierDebtDelta { get; private set; }

    /// <summary>Signed change of money account (net after deduction).</summary>
    public decimal CashDelta { get; private set; }

    public Guid? MoneyAccountId { get; private set; }
    public Guid? PaymentMethodId { get; private set; }
    public decimal GrossAmount { get; private set; }
    public decimal DeductionAmount { get; private set; }
    public decimal NetAmount { get; private set; }
    public decimal DeductionRate { get; private set; }
    public DeductionKind? DeductionKind { get; private set; }
    public bool NetEditedManually { get; private set; }
    public Guid? ReversedOperationId { get; private set; }
    public string? ReversalReason { get; private set; }
    public Guid? SaleId { get; private set; }
    public Guid? SaleReturnId { get; private set; }
    public Guid? GoodsReceiptId { get; private set; }
    public Guid? CashShiftId { get; private set; }
    public Guid? ExpenseCategoryId { get; private set; }
    public Guid? TransferGroupId { get; private set; }
    public string? Comment { get; private set; }
    public bool LimitOverride { get; private set; }
    public bool OverpaymentConfirmed { get; private set; }
    public Guid CreatedBy { get; private set; }
    public DateTimeOffset OccurredAt { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public Guid IdempotencyKey { get; private set; }

    /// <summary>Operations created by documents (sale, return, goods receipt) are reversed through the document.</summary>
    public bool IsDocumentBound => SaleId is not null || SaleReturnId is not null || GoodsReceiptId is not null;

    public bool AffectsCustomer => CustomerId is not null && DebtDelta != 0;

    private static Operation New(OperationContext ctx, OperationType type, decimal amount)
    {
        if (ctx.IdempotencyKey == Guid.Empty)
        {
            throw new DomainException(ErrorCodes.IdempotencyKeyRequired);
        }

        return new Operation
        {
            ShopId = ctx.ShopId,
            BranchId = ctx.BranchId,
            Type = type,
            Amount = Money.EnsureValid(amount),
            GrossAmount = amount,
            NetAmount = amount,
            CreatedBy = ctx.ActorId,
            CreatedAt = ctx.Now,
            OccurredAt = ctx.Now,
            IdempotencyKey = ctx.IdempotencyKey,
            CashShiftId = ctx.CashShiftId,
            Comment = Guard.Optional(ctx.Comment),
        };
    }

    private void ApplyMoney(Guid moneyAccountId, Guid? paymentMethodId, DeductionResult d, int sign)
    {
        MoneyAccountId = moneyAccountId;
        PaymentMethodId = paymentMethodId;
        GrossAmount = d.Gross;
        DeductionAmount = d.Deduction;
        NetAmount = d.Net;
        DeductionRate = d.Rate;
        DeductionKind = d.Kind;
        NetEditedManually = d.NetEditedManually;
        CashDelta = sign * (sign > 0 ? d.Net : d.Gross);
    }

    public static Operation OpeningBalance(OperationContext ctx, Guid customerId, decimal amount) =>
        CustomerOp(ctx, OperationType.OpeningBalance, customerId, amount, +amount);

    /// <summary>Goods given on credit (nasiya): debt grows, no money moves.</summary>
    public static Operation DebtIssue(OperationContext ctx, Guid customerId, decimal amount, bool limitOverride)
    {
        var op = CustomerOp(ctx, OperationType.DebtIssue, customerId, amount, +amount);
        op.LimitOverride = limitOverride;
        return op;
    }

    /// <summary>Customer pays the debt: debt decreases by gross, money account receives net.</summary>
    public static Operation DebtRepayment(OperationContext ctx, Guid customerId, Guid moneyAccountId, Guid paymentMethodId, DeductionResult deduction, bool overpaymentConfirmed)
    {
        var op = CustomerOp(ctx, OperationType.DebtRepayment, customerId, deduction.Gross, -deduction.Gross);
        op.ApplyMoney(moneyAccountId, paymentMethodId, deduction, +1);
        op.OverpaymentConfirmed = overpaymentConfirmed;
        return op;
    }

    private static Operation CustomerOp(OperationContext ctx, OperationType type, Guid customerId, decimal amount, decimal debtDelta)
    {
        var op = New(ctx, type, amount);
        op.CustomerId = customerId;
        op.DebtDelta = debtDelta;
        return op;
    }

    /// <summary>Sale payment line (or credit part when <paramref name="moneyAccountId"/> is null).</summary>
    public static Operation SalePayment(OperationContext ctx, Guid saleId, Guid? customerId, Guid? moneyAccountId, Guid? paymentMethodId, DeductionResult deduction)
    {
        var op = New(ctx, OperationType.Sale, deduction.Gross);
        op.SaleId = saleId;
        op.CustomerId = customerId;
        if (moneyAccountId is { } account)
        {
            op.ApplyMoney(account, paymentMethodId, deduction, +1);
        }
        else
        {
            op.DebtDelta = customerId is null ? throw new DomainException(ErrorCodes.CustomerRequired) : deduction.Gross;
        }

        return op;
    }

    /// <summary>Return refund: money goes out of the account or the customer's debt decreases.</summary>
    public static Operation SaleRefund(OperationContext ctx, Guid saleId, Guid saleReturnId, Guid? customerId, Guid? moneyAccountId, Guid? paymentMethodId, decimal amount)
    {
        var op = New(ctx, OperationType.SaleReturn, amount);
        op.SaleId = saleId;
        op.SaleReturnId = saleReturnId;
        op.CustomerId = customerId;
        if (moneyAccountId is { } account)
        {
            op.ApplyMoney(account, paymentMethodId, DeductionResult.None(amount), -1);
        }
        else
        {
            op.DebtDelta = customerId is null ? throw new DomainException(ErrorCodes.CustomerRequired) : -amount;
        }

        return op;
    }

    public static Operation CashMovement(OperationContext ctx, bool isIn, Guid moneyAccountId, decimal amount)
    {
        var op = New(ctx, isIn ? OperationType.CashIn : OperationType.CashOut, amount);
        op.Comment ??= Guard.Reason(ctx.Comment);
        op.ApplyMoney(moneyAccountId, null, DeductionResult.None(amount), isIn ? +1 : -1);
        return op;
    }

    public static Operation Expense(OperationContext ctx, Guid expenseCategoryId, Guid moneyAccountId, decimal amount)
    {
        var op = New(ctx, OperationType.Expense, amount);
        op.ExpenseCategoryId = expenseCategoryId;
        op.ApplyMoney(moneyAccountId, null, DeductionResult.None(amount), -1);
        return op;
    }

    /// <summary>Goods received from supplier on credit or paid immediately.</summary>
    public static Operation SupplierPurchase(OperationContext ctx, Guid supplierId, Guid goodsReceiptId, decimal amount)
    {
        var op = New(ctx, OperationType.SupplierPurchase, amount);
        op.SupplierId = supplierId;
        op.GoodsReceiptId = goodsReceiptId;
        op.SupplierDebtDelta = amount;
        return op;
    }

    public static Operation SupplierPayment(OperationContext ctx, Guid supplierId, Guid moneyAccountId, decimal amount)
    {
        var op = New(ctx, OperationType.SupplierPayment, amount);
        op.SupplierId = supplierId;
        op.SupplierDebtDelta = -amount;
        op.ApplyMoney(moneyAccountId, null, DeductionResult.None(amount), -1);
        return op;
    }

    public static Operation SupplierReturn(OperationContext ctx, Guid supplierId, decimal amount)
    {
        var op = New(ctx, OperationType.SupplierReturn, amount);
        op.SupplierId = supplierId;
        op.SupplierDebtDelta = -amount;
        return op;
    }

    /// <summary>Transfer between money accounts: two linked entries sharing <see cref="TransferGroupId"/>.</summary>
    public static (Operation Out, Operation In) Transfer(OperationContext ctx, Guid fromAccountId, Guid toAccountId, decimal amount)
    {
        if (fromAccountId == toAccountId)
        {
            throw new DomainException(ErrorCodes.ValidationFailed);
        }

        var group = Guid.CreateVersion7();
        var outOp = New(ctx, OperationType.AccountTransferOut, amount);
        outOp.ApplyMoney(fromAccountId, null, DeductionResult.None(amount), -1);
        outOp.TransferGroupId = group;
        var inOp = New(ctx with { IdempotencyKey = DeriveKey(ctx.IdempotencyKey) }, OperationType.AccountTransferIn, amount);
        inOp.ApplyMoney(toAccountId, null, DeductionResult.None(amount), +1);
        inOp.TransferGroupId = group;
        return (outOp, inOp);
    }

    /// <summary>Creates the compensating entry. Policy checks are done by <see cref="ReversalPolicy"/>.</summary>
    public Operation Reverse(OperationContext ctx, string reason, Guid? keyOverride = null)
    {
        var op = New(ctx with { IdempotencyKey = keyOverride ?? ctx.IdempotencyKey }, OperationType.Reversal, Amount);
        op.ReversedOperationId = Id;
        op.ReversalReason = Guard.Reason(reason);
        op.CustomerId = CustomerId;
        op.SupplierId = SupplierId;
        op.DebtDelta = -DebtDelta;
        op.SupplierDebtDelta = -SupplierDebtDelta;
        op.CashDelta = -CashDelta;
        op.MoneyAccountId = MoneyAccountId;
        op.PaymentMethodId = PaymentMethodId;
        op.GrossAmount = GrossAmount;
        op.DeductionAmount = DeductionAmount;
        op.NetAmount = NetAmount;
        op.DeductionRate = DeductionRate;
        op.DeductionKind = DeductionKind;
        op.SaleId = SaleId;
        op.SaleReturnId = SaleReturnId;
        op.GoodsReceiptId = GoodsReceiptId;
        op.ExpenseCategoryId = ExpenseCategoryId;
        op.TransferGroupId = TransferGroupId;
        op.BranchId = BranchId;
        return op;
    }

    /// <summary>Deterministic derived idempotency key for secondary entries of one command.</summary>
    public static Guid DeriveKey(Guid key, int index = 1)
    {
        var bytes = key.ToByteArray();
        bytes[15] ^= (byte)(0x5A + index);
        bytes[14] ^= (byte)index;
        return new Guid(bytes);
    }
}

public sealed record OperationContext(Guid ShopId, Guid? BranchId, Guid ActorId, DateTimeOffset Now, Guid IdempotencyKey, string? Comment = null, Guid? CashShiftId = null);

public static class ReversalPolicy
{
    /// <summary>
    /// Owner/manager (canReverseAny) may reverse any entry; seller only own entries within the window.
    /// A reversal cannot be reversed; document-bound entries are reversed via the document.
    /// </summary>
    public static void EnsureCanReverse(Operation original, bool alreadyReversed, Guid actorId, bool canReverseAny, bool canReverseOwn, DateTimeOffset now, int windowHours, bool viaDocument = false)
    {
        if (original.Type == OperationType.Reversal)
        {
            throw DomainException.Conflict(ErrorCodes.CannotReverseReversal);
        }

        if (alreadyReversed)
        {
            throw DomainException.Conflict(ErrorCodes.AlreadyReversed);
        }

        if (original.IsDocumentBound && !viaDocument)
        {
            throw DomainException.Conflict(ErrorCodes.ReverseViaDocument);
        }

        if (canReverseAny)
        {
            return;
        }

        if (!canReverseOwn || original.CreatedBy != actorId)
        {
            throw DomainException.Forbidden(ErrorCodes.ReversalNotOwn);
        }

        if (now - original.CreatedAt > TimeSpan.FromHours(windowHours))
        {
            throw DomainException.Forbidden(ErrorCodes.ReversalWindowExpired);
        }
    }
}

public static class DebtPolicy
{
    /// <summary>Throws a confirmation error if the new balance exceeds the limit and the user did not confirm.</summary>
    public static bool CheckLimit(Customer customer, decimal debtIncrease, decimal? shopDefaultLimit, bool confirmed)
    {
        var limit = customer.EffectiveLimit(shopDefaultLimit);
        var newBalance = customer.Balance + debtIncrease;
        if (limit is null || newBalance <= limit)
        {
            return false;
        }

        if (!confirmed)
        {
            throw DomainException.Confirm(ErrorCodes.LimitExceededNeedsConfirm, new Dictionary<string, object?>
            {
                ["limit"] = limit,
                ["currentBalance"] = customer.Balance,
                ["newBalance"] = newBalance,
            });
        }

        return true;
    }

    /// <summary>Repayment above current debt becomes an advance and requires confirmation.</summary>
    public static bool CheckOverpayment(Customer customer, decimal repayment, bool confirmed)
    {
        var debt = Math.Max(customer.Balance, 0m);
        if (repayment <= debt)
        {
            return false;
        }

        if (!confirmed)
        {
            throw DomainException.Confirm(ErrorCodes.OverpaymentNeedsConfirm, new Dictionary<string, object?>
            {
                ["currentDebt"] = debt,
                ["advance"] = repayment - debt,
            });
        }

        return true;
    }

    public static void EnsureActive(Customer customer)
    {
        if (customer.IsArchived)
        {
            throw DomainException.Conflict(ErrorCodes.CustomerArchived);
        }
    }
}
