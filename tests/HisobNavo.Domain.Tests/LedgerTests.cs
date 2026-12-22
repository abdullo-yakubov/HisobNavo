using System.Globalization;
using HisobNavo.Domain.Common;
using HisobNavo.Domain.Ledger;

namespace HisobNavo.Domain.Tests;

public class DeductionCalculatorTests
{
    [Theory]
    [InlineData("100", "3.00", "97.00")]
    [InlineData("33.33", "1.00", "32.33")]
    [InlineData("0.01", "0.00", "0.01")]
    [InlineData("16.50", "0.50", "16.00")] // 0.495 -> 0.50 (away from zero)
    public void Calculates_deduction_with_away_from_zero_rounding(string gross, string deduction, string net)
    {
        var r = DeductionCalculator.Calculate(decimal.Parse(gross, CultureInfo.InvariantCulture), 0.03m, DeductionKind.Commission);

        Assert.Equal(decimal.Parse(deduction, CultureInfo.InvariantCulture), r.Deduction);
        Assert.Equal(decimal.Parse(net, CultureInfo.InvariantCulture), r.Net);
        Assert.Equal(r.Gross, r.Deduction + r.Net);
    }

    [Fact]
    public void Zero_rate_has_no_kind()
    {
        var r = DeductionCalculator.Calculate(50m, 0m, DeductionKind.Commission);
        Assert.Equal(0m, r.Deduction);
        Assert.Null(r.Kind);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("1000000.01")]
    [InlineData("10.001")]
    public void Rejects_invalid_amounts(string gross)
    {
        var ex = Assert.Throws<DomainException>(() => DeductionCalculator.Calculate(decimal.Parse(gross, CultureInfo.InvariantCulture), 0.03m, DeductionKind.Commission));
        Assert.Equal(ErrorCodes.AmountInvalid, ex.Code);
    }

    [Fact]
    public void Accepts_max_amount()
    {
        var r = DeductionCalculator.Calculate(1_000_000m, 0m, null);
        Assert.Equal(1_000_000m, r.Net);
    }

    [Fact]
    public void Rejects_rate_above_max()
    {
        var ex = Assert.Throws<DomainException>(() => DeductionCalculator.Calculate(100m, 0.51m, DeductionKind.Other));
        Assert.Equal(ErrorCodes.RateInvalid, ex.Code);
    }

    [Fact]
    public void Manual_net_is_flagged_when_different_from_computed()
    {
        var r = DeductionCalculator.Calculate(100m, 0.03m, DeductionKind.Commission, manualNet: 96m);
        Assert.Equal(4m, r.Deduction);
        Assert.True(r.NetEditedManually);

        var same = DeductionCalculator.Calculate(100m, 0.03m, DeductionKind.Commission, manualNet: 97m);
        Assert.False(same.NetEditedManually);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("100.01")]
    [InlineData("50.005")]
    public void Rejects_invalid_manual_net(string net)
    {
        var ex = Assert.Throws<DomainException>(() => DeductionCalculator.Calculate(100m, 0.03m, DeductionKind.Commission, decimal.Parse(net, CultureInfo.InvariantCulture)));
        Assert.Equal(ErrorCodes.NetAmountInvalid, ex.Code);
    }

    [Fact]
    public void Resolves_latest_rule_valid_on_date()
    {
        var shop = Guid.NewGuid();
        var pm = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var old = new DeductionRule(shop, pm, DeductionKind.Commission, 0.02m, new DateOnly(2026, 1, 1), null, Guid.NewGuid(), now);
        var current = new DeductionRule(shop, pm, DeductionKind.Commission, 0.03m, new DateOnly(2026, 6, 1), null, Guid.NewGuid(), now);
        var future = new DeductionRule(shop, pm, DeductionKind.Commission, 0.05m, new DateOnly(2027, 1, 1), null, Guid.NewGuid(), now);
        DeductionRule[] rules = [old, current, future];

        Assert.Same(current, DeductionRule.Resolve(rules, new DateOnly(2026, 12, 20)));
        Assert.Same(old, DeductionRule.Resolve(rules, new DateOnly(2026, 3, 1)));
        Assert.Null(DeductionRule.Resolve(rules, new DateOnly(2025, 12, 31)));
    }
}

public class OperationTests
{
    private static readonly Guid Shop = Guid.NewGuid();
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);

    private static OperationContext Ctx(Guid actor, DateTimeOffset? now = null) => new(Shop, null, actor, now ?? Now, Guid.NewGuid());

    [Fact]
    public void Repayment_reduces_debt_by_gross_and_adds_net_to_cash()
    {
        var d = DeductionCalculator.Calculate(100m, 0.03m, DeductionKind.Commission);
        var op = Operation.DebtRepayment(Ctx(Guid.NewGuid()), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), d, false);

        Assert.Equal(-100m, op.DebtDelta);
        Assert.Equal(97m, op.CashDelta);
        Assert.Equal(100m, op.GrossAmount);
        Assert.Equal(3m, op.DeductionAmount);
        Assert.Equal(97m, op.NetAmount);
        Assert.Equal(0.03m, op.DeductionRate);
    }

    [Fact]
    public void Reversal_mirrors_all_deltas_and_keeps_deduction_snapshot()
    {
        var d = DeductionCalculator.Calculate(33.33m, 0.03m, DeductionKind.Commission);
        var original = Operation.DebtRepayment(Ctx(Guid.NewGuid()), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), d, false);

        var reversal = original.Reverse(Ctx(Guid.NewGuid()), "mistake");

        Assert.Equal(OperationType.Reversal, reversal.Type);
        Assert.Equal(original.Id, reversal.ReversedOperationId);
        Assert.Equal(-original.DebtDelta, reversal.DebtDelta);
        Assert.Equal(-original.CashDelta, reversal.CashDelta);
        Assert.Equal(original.GrossAmount, reversal.GrossAmount);
        Assert.Equal(original.DeductionAmount, reversal.DeductionAmount);
        Assert.Equal(original.NetAmount, reversal.NetAmount);
    }

    [Fact]
    public void Reversal_requires_reason()
    {
        var original = Operation.DebtIssue(Ctx(Guid.NewGuid()), Guid.NewGuid(), 10m, false);
        var ex = Assert.Throws<DomainException>(() => original.Reverse(Ctx(Guid.NewGuid()), "  "));
        Assert.Equal(ErrorCodes.ReasonRequired, ex.Code);
    }

    [Fact]
    public void Seller_can_reverse_own_entry_within_24h()
    {
        var seller = Guid.NewGuid();
        var op = Operation.DebtIssue(Ctx(seller), Guid.NewGuid(), 10m, false);

        ReversalPolicy.EnsureCanReverse(op, false, seller, false, true, Now.AddHours(23), 24);
    }

    [Fact]
    public void Seller_cannot_reverse_after_24h()
    {
        var seller = Guid.NewGuid();
        var op = Operation.DebtIssue(Ctx(seller), Guid.NewGuid(), 10m, false);

        var ex = Assert.Throws<DomainException>(() => ReversalPolicy.EnsureCanReverse(op, false, seller, false, true, Now.AddHours(24).AddMinutes(1), 24));
        Assert.Equal(ErrorCodes.ReversalWindowExpired, ex.Code);
    }

    [Fact]
    public void Seller_cannot_reverse_foreign_entry()
    {
        var op = Operation.DebtIssue(Ctx(Guid.NewGuid()), Guid.NewGuid(), 10m, false);

        var ex = Assert.Throws<DomainException>(() => ReversalPolicy.EnsureCanReverse(op, false, Guid.NewGuid(), false, true, Now, 24));
        Assert.Equal(ErrorCodes.ReversalNotOwn, ex.Code);
    }

    [Fact]
    public void Owner_can_reverse_any_entry_at_any_time()
    {
        var op = Operation.DebtIssue(Ctx(Guid.NewGuid()), Guid.NewGuid(), 10m, false);
        ReversalPolicy.EnsureCanReverse(op, false, Guid.NewGuid(), true, true, Now.AddDays(300), 24);
    }

    [Fact]
    public void Cannot_reverse_twice_or_reverse_a_reversal()
    {
        var actor = Guid.NewGuid();
        var op = Operation.DebtIssue(Ctx(actor), Guid.NewGuid(), 10m, false);
        var reversal = op.Reverse(Ctx(actor), "x");

        Assert.Equal(ErrorCodes.AlreadyReversed,
            Assert.Throws<DomainException>(() => ReversalPolicy.EnsureCanReverse(op, true, actor, true, true, Now, 24)).Code);
        Assert.Equal(ErrorCodes.CannotReverseReversal,
            Assert.Throws<DomainException>(() => ReversalPolicy.EnsureCanReverse(reversal, false, actor, true, true, Now, 24)).Code);
    }

    [Fact]
    public void Sale_bound_entries_are_reversed_only_via_document()
    {
        var actor = Guid.NewGuid();
        var op = Operation.SalePayment(Ctx(actor), Guid.NewGuid(), null, Guid.NewGuid(), Guid.NewGuid(), DeductionResult.None(10m));

        Assert.Equal(ErrorCodes.ReverseViaDocument,
            Assert.Throws<DomainException>(() => ReversalPolicy.EnsureCanReverse(op, false, actor, true, true, Now, 24)).Code);
        ReversalPolicy.EnsureCanReverse(op, false, actor, true, true, Now, 24, viaDocument: true);
    }

    [Fact]
    public void Transfer_creates_balanced_pair_with_distinct_keys()
    {
        var (outOp, inOp) = Operation.Transfer(Ctx(Guid.NewGuid()), Guid.NewGuid(), Guid.NewGuid(), 50m);

        Assert.Equal(0m, outOp.CashDelta + inOp.CashDelta);
        Assert.Equal(outOp.TransferGroupId, inOp.TransferGroupId);
        Assert.NotEqual(outOp.IdempotencyKey, inOp.IdempotencyKey);
    }

    [Fact]
    public void Derived_key_is_deterministic()
    {
        var key = Guid.NewGuid();
        Assert.Equal(Operation.DeriveKey(key), Operation.DeriveKey(key));
        Assert.NotEqual(key, Operation.DeriveKey(key));
        Assert.NotEqual(Operation.DeriveKey(key, 1), Operation.DeriveKey(key, 2));
    }
}

public class DebtPolicyTests
{
    private static Customer CustomerWithBalance(decimal balance, decimal? limit)
    {
        var c = new Customer(Guid.NewGuid(), "Ali", "+992900000001", limit, DateTimeOffset.UtcNow);
        if (balance != 0)
        {
            c.ApplyDebtDelta(balance, DateTimeOffset.UtcNow);
        }

        return c;
    }

    [Fact]
    public void Within_limit_needs_no_confirmation()
    {
        Assert.False(DebtPolicy.CheckLimit(CustomerWithBalance(400m, 500m), 100m, null, false));
    }

    [Fact]
    public void Exceeding_limit_requires_confirmation_with_details()
    {
        var ex = Assert.Throws<DomainException>(() => DebtPolicy.CheckLimit(CustomerWithBalance(400m, 500m), 100.01m, null, false));

        Assert.Equal(ErrorCodes.LimitExceededNeedsConfirm, ex.Code);
        Assert.Equal(DomainErrorKind.NeedsConfirmation, ex.Kind);
        Assert.Equal(500.01m, ex.Details!["newBalance"]);
    }

    [Fact]
    public void Confirmed_limit_override_is_reported_for_audit()
    {
        Assert.True(DebtPolicy.CheckLimit(CustomerWithBalance(400m, 500m), 200m, null, true));
    }

    [Fact]
    public void Shop_default_limit_applies_when_customer_has_none()
    {
        Assert.Throws<DomainException>(() => DebtPolicy.CheckLimit(CustomerWithBalance(0m, null), 101m, 100m, false));
        Assert.False(DebtPolicy.CheckLimit(CustomerWithBalance(0m, null), 1_000_000m, null, false));
    }

    [Fact]
    public void Overpayment_requires_confirmation_and_becomes_advance()
    {
        var c = CustomerWithBalance(100m, null);
        var ex = Assert.Throws<DomainException>(() => DebtPolicy.CheckOverpayment(c, 150m, false));
        Assert.Equal(ErrorCodes.OverpaymentNeedsConfirm, ex.Code);
        Assert.Equal(50m, ex.Details!["advance"]);

        Assert.True(DebtPolicy.CheckOverpayment(c, 150m, true));
        c.ApplyDebtDelta(-150m, DateTimeOffset.UtcNow);
        Assert.Equal(-50m, c.Balance);
        Assert.Null(c.DebtSince);
    }

    [Fact]
    public void Exact_repayment_is_not_overpayment()
    {
        Assert.False(DebtPolicy.CheckOverpayment(CustomerWithBalance(100m, null), 100m, false));
    }

    [Fact]
    public void Reminder_is_allowed_at_most_once_per_24h()
    {
        var c = CustomerWithBalance(10m, null);
        var t = new DateTimeOffset(2026, 12, 20, 9, 0, 0, TimeSpan.Zero);
        Assert.True(c.CanRemind(t));
        c.MarkReminded(t);
        Assert.False(c.CanRemind(t.AddHours(23)));
        Assert.True(c.CanRemind(t.AddHours(24)));
    }

    [Fact]
    public void Archived_customer_rejects_operations()
    {
        var c = CustomerWithBalance(0m, null);
        c.Archive();
        Assert.Equal(ErrorCodes.CustomerArchived, Assert.Throws<DomainException>(() => DebtPolicy.EnsureActive(c)).Code);
    }
}
