using System.Globalization;
using HisobNavo.Domain.Common;
using HisobNavo.Domain.Inventory;
using HisobNavo.Domain.Platform;
using HisobNavo.Domain.Sales;

namespace HisobNavo.Domain.Tests;

public class SaleTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);

    private static Sale NewSale(Guid? customerId = null) =>
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "S-1", customerId, null, Guid.NewGuid(), Now, Guid.NewGuid());

    [Fact]
    public void Totals_are_calculated_from_lines()
    {
        var sale = NewSale();
        sale.AddLine(Guid.NewGuid(), "Tea", 2m, 12.50m, 1m, 8m, true);
        sale.AddLine(Guid.NewGuid(), "Sugar", 1.5m, 10m, 0m, 7m, true);

        Assert.Equal(40m, sale.Subtotal);
        Assert.Equal(1m, sale.DiscountTotal);
        Assert.Equal(39m, sale.Total);
        Assert.Equal(26.5m, sale.CostTotal);
        Assert.Equal(12.5m, sale.GrossProfit);
    }

    [Fact]
    public void Receipt_discount_is_spread_proportionally_and_sums_exactly()
    {
        var sale = NewSale();
        sale.AddLine(Guid.NewGuid(), "A", 1m, 10m, 0m, 0m, true);
        sale.AddLine(Guid.NewGuid(), "B", 1m, 20m, 0m, 0m, true);
        sale.AddLine(Guid.NewGuid(), "C", 1m, 30m, 0m, 0m, true);

        sale.ApplyReceiptDiscount(10m, "loyal customer");

        Assert.Equal(10m, sale.DiscountTotal);
        Assert.Equal(50m, sale.Total);
        Assert.Equal(sale.Total, sale.Lines.Sum(l => l.Total));
    }

    [Fact]
    public void Discount_requires_reason()
    {
        var sale = NewSale();
        sale.AddLine(Guid.NewGuid(), "A", 1m, 10m, 0m, 0m, true);
        Assert.Equal(ErrorCodes.ReasonRequired, Assert.Throws<DomainException>(() => sale.ApplyReceiptDiscount(1m, null)).Code);
    }

    [Fact]
    public void Line_discount_cannot_exceed_line_amount()
    {
        var sale = NewSale();
        Assert.Equal(ErrorCodes.DiscountInvalid,
            Assert.Throws<DomainException>(() => sale.AddLine(Guid.NewGuid(), "A", 1m, 10m, 10.01m, 0m, true)).Code);
    }

    [Fact]
    public void Payments_must_match_total()
    {
        var sale = NewSale();
        sale.AddLine(Guid.NewGuid(), "A", 1m, 10m, 0m, 0m, true);
        sale.AddPayment(new SalePayment(sale.Id, Guid.NewGuid(), false, 9m, 0m, 9m));

        Assert.Equal(ErrorCodes.PaymentsMismatch, Assert.Throws<DomainException>(sale.EnsurePaymentsMatch).Code);
    }

    [Fact]
    public void Credit_part_requires_customer()
    {
        var sale = NewSale();
        sale.AddLine(Guid.NewGuid(), "A", 1m, 10m, 0m, 0m, true);
        sale.AddPayment(new SalePayment(sale.Id, null, true, 10m, 0m, 10m));

        Assert.Equal(ErrorCodes.CustomerRequired, Assert.Throws<DomainException>(sale.EnsurePaymentsMatch).Code);
    }

    [Fact]
    public void Empty_sale_is_rejected()
    {
        Assert.Equal(ErrorCodes.SaleEmpty, Assert.Throws<DomainException>(NewSale().EnsurePaymentsMatch).Code);
    }

    [Fact]
    public void Unreliable_cost_hides_gross_profit()
    {
        var sale = NewSale();
        sale.AddLine(Guid.NewGuid(), "A", 1m, 10m, 0m, 0m, false);
        Assert.False(sale.CostReliable);
        Assert.Equal(0m, sale.GrossProfit);
    }

    [Fact]
    public void Partial_returns_refund_exactly_the_line_total()
    {
        var sale = NewSale();
        var line = sale.AddLine(Guid.NewGuid(), "A", 3m, 10m, 0m, 0m, true);
        sale.ApplyReceiptDiscount(1m, "round");

        var r1 = line.RegisterReturn(1m);
        var r2 = line.RegisterReturn(2m);

        Assert.Equal(29m, r1 + r2);
        Assert.Equal(ErrorCodes.ReturnExceedsSold, Assert.Throws<DomainException>(() => line.RegisterReturn(0.001m)).Code);
    }

    [Fact]
    public void Sale_status_follows_returned_total()
    {
        var sale = NewSale();
        sale.AddLine(Guid.NewGuid(), "A", 2m, 10m, 0m, 0m, true);
        sale.RegisterReturn(5m);
        Assert.Equal(SaleStatus.PartiallyReturned, sale.Status);
        sale.RegisterReturn(15m);
        Assert.Equal(SaleStatus.Returned, sale.Status);
    }

    [Fact]
    public void Sale_requires_idempotency_key()
    {
        Assert.Equal(ErrorCodes.IdempotencyKeyRequired, Assert.Throws<DomainException>(() =>
            new Sale(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "S", null, null, Guid.NewGuid(), Now, Guid.Empty)).Code);
    }
}

public class CashShiftTests
{
    [Fact]
    public void Close_without_discrepancy()
    {
        var shift = new CashShift(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 100m, DateTimeOffset.UtcNow);
        shift.Close(250m, 350m, null, DateTimeOffset.UtcNow);

        Assert.Equal(350m, shift.ExpectedCash);
        Assert.Equal(0m, shift.Discrepancy);
        Assert.Equal(CashShiftStatus.Closed, shift.Status);
    }

    [Fact]
    public void Discrepancy_requires_comment()
    {
        var shift = new CashShift(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 100m, DateTimeOffset.UtcNow);
        var ex = Assert.Throws<DomainException>(() => shift.Close(0m, 90m, " ", DateTimeOffset.UtcNow));
        Assert.Equal(ErrorCodes.DiscrepancyCommentRequired, ex.Code);

        shift.Close(0m, 90m, "short change", DateTimeOffset.UtcNow);
        Assert.Equal(-10m, shift.Discrepancy);
    }

    [Fact]
    public void Closed_shift_cannot_be_closed_again()
    {
        var shift = new CashShift(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 0m, DateTimeOffset.UtcNow);
        shift.Close(0m, 0m, null, DateTimeOffset.UtcNow);
        Assert.Equal(ErrorCodes.ShiftClosed, Assert.Throws<DomainException>(() => shift.Close(0m, 0m, null, DateTimeOffset.UtcNow)).Code);
        Assert.Throws<DomainException>(shift.EnsureOpen);
    }
}

public class StockTests
{
    private static readonly Guid Shop = Guid.NewGuid();
    private static readonly Guid Wh = Guid.NewGuid();
    private static readonly Guid Product = Guid.NewGuid();
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static StockLot Lot(decimal qty, decimal cost, DateOnly? expiry, int day) =>
        new(Shop, Wh, Product, qty, cost, expiry, null, null, T0.AddDays(day));

    [Fact]
    public void Fefo_takes_earliest_expiry_first_then_oldest_receipt()
    {
        var noExpiryOld = Lot(5m, 1m, null, 0);
        var lateExpiry = Lot(5m, 2m, new DateOnly(2027, 6, 1), 1);
        var earlyExpiry = Lot(5m, 3m, new DateOnly(2027, 1, 1), 2);

        var (alloc, shortage) = FefoAllocator.Allocate([noExpiryOld, lateExpiry, earlyExpiry], 12m);

        Assert.Equal(0m, shortage);
        Assert.Equal([earlyExpiry.Id, lateExpiry.Id, noExpiryOld.Id], alloc.Select(a => a.LotId));
        Assert.Equal(2m, alloc[2].Quantity);
        Assert.Equal(3m, noExpiryOld.Remaining);
    }

    [Fact]
    public void Fefo_reports_shortage_when_lots_are_insufficient()
    {
        var (alloc, shortage) = FefoAllocator.Allocate([Lot(2m, 1m, null, 0)], 3.5m);
        Assert.Single(alloc);
        Assert.Equal(1.5m, shortage);
    }

    [Fact]
    public void Stock_cannot_go_negative_without_override()
    {
        var level = new StockLevel(Shop, Wh, Product);
        level.Increase(2m);

        var ex = Assert.Throws<DomainException>(() => level.Decrease(3m, allowNegative: false));
        Assert.Equal(ErrorCodes.InsufficientStock, ex.Code);

        level.Decrease(3m, allowNegative: true);
        Assert.Equal(-1m, level.Quantity);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("0.0001")]
    [InlineData("1000000.001")]
    public void Quantity_validation(string qty)
    {
        Assert.Equal(ErrorCodes.QuantityInvalid, Assert.Throws<DomainException>(() => Quantity.EnsurePositive(decimal.Parse(qty, CultureInfo.InvariantCulture))).Code);
    }

    [Fact]
    public void Inventory_count_delta()
    {
        Assert.Equal(-2.5m, StockDocument.CountDelta(10m, 7.5m));
        Assert.Throws<DomainException>(() => StockDocument.CountDelta(10m, -1m));
    }

    [Fact]
    public void Receipt_recalculates_moving_average_cost()
    {
        var product = new Product(Shop, "Rice", null, null, "kg", 15m, 10m, null, 0m, false, T0);

        var history = product.ApplyReceipt(10m, 10m, 12m, Guid.NewGuid(), T0);

        Assert.Equal(11m, product.AverageCost);
        Assert.NotNull(history);
        Assert.Equal(PriceKind.Purchase, history!.Kind);
        Assert.Null(product.ApplyReceipt(20m, 1m, 12m, Guid.NewGuid(), T0));
    }

    [Fact]
    public void Negative_on_hand_does_not_distort_average()
    {
        var product = new Product(Shop, "Oil", null, null, "l", 30m, 20m, null, 0m, false, T0);
        product.ApplyReceipt(-5m, 10m, 22m, Guid.NewGuid(), T0);
        Assert.Equal(22m, product.AverageCost);
    }

    [Fact]
    public void Unknown_unit_is_normalized_to_pieces()
    {
        Assert.Equal("pcs", Units.Normalize("bag"));
        Assert.Equal("kg", Units.Normalize("kg"));
    }
}

public class PlanTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Past_due_or_expired_subscription_falls_back_to_free()
    {
        var sub = new Subscription(Guid.NewGuid(), PlanCode.Pro, Now, Now.AddDays(30));
        Assert.Equal(PlanCode.Pro, sub.EffectivePlan(Now));
        Assert.Equal(PlanCode.Free, sub.EffectivePlan(Now.AddDays(31)));

        sub.MarkPastDue();
        Assert.Equal(PlanCode.Free, sub.EffectivePlan(Now));

        sub.ExtendTo(Now.AddDays(60));
        Assert.Equal(PlanCode.Pro, sub.EffectivePlan(Now));
    }

    [Fact]
    public void Free_plan_has_debt_book_but_no_assistant_or_multi_branch()
    {
        var free = PlanCatalog.Get(PlanCode.Free);
        Assert.Contains(PlanFeature.Debts, free.Features);
        Assert.DoesNotContain(PlanFeature.Assistant, free.Features);
        Assert.DoesNotContain(PlanFeature.MultiBranch, free.Features);
        Assert.Equal(1, free.MaxSellers);
    }

    [Fact]
    public void Business_has_all_features()
    {
        Assert.Equal(Enum.GetValues<PlanFeature>().Length, PlanCatalog.Get(PlanCode.Business).Features.Count);
    }

    [Fact]
    public void Invoice_can_be_paid_once()
    {
        var inv = new Invoice(Guid.NewGuid(), "INV-1", PlanCode.Pro, 99m, new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 31), Now);
        inv.MarkPaid("ref", Now);
        Assert.Equal(InvoiceStatus.Paid, inv.Status);
        Assert.Throws<DomainException>(() => inv.MarkPaid(null, Now));
    }
}

public class PrimitivesTests
{
    [Theory]
    [InlineData("900 12 34 56", "+992900123456")]
    [InlineData("+992 (90) 012-34-56", "+992900123456")]
    [InlineData("998901234567", "+998901234567")]
    public void Phone_is_normalized(string raw, string expected) => Assert.Equal(expected, Phone.Normalize(raw));

    [Theory]
    [InlineData("12345")]
    [InlineData("")]
    public void Invalid_phone_is_rejected(string raw) =>
        Assert.Equal(ErrorCodes.PhoneInvalid, Assert.Throws<DomainException>(() => Phone.Normalize(raw)).Code);

    [Fact]
    public void Phone_mask_hides_middle_digits()
    {
        var masked = Phone.Mask("+992900123456");
        Assert.StartsWith("+992", masked);
        Assert.EndsWith("3456", masked);
        Assert.DoesNotContain("90012", masked);
    }

    [Fact]
    public void Local_date_uses_dushanbe_time()
    {
        var tz = BusinessClock.Resolve(BusinessClock.DefaultTimeZoneId);
        // 20:30 UTC is 01:30 next day in Dushanbe (UTC+5).
        Assert.Equal(new DateOnly(2026, 12, 21), BusinessClock.LocalDate(new DateTimeOffset(2026, 12, 20, 20, 30, 0, TimeSpan.Zero), tz));
    }

    [Fact]
    public void Local_day_range_converts_to_utc_half_open_interval()
    {
        var tz = BusinessClock.Resolve(BusinessClock.DefaultTimeZoneId);
        var (from, to) = BusinessClock.ToUtcRange(new DateOnly(2026, 12, 20), new DateOnly(2026, 12, 20), tz);
        Assert.Equal(new DateTimeOffset(2026, 12, 19, 19, 0, 0, TimeSpan.Zero), from);
        Assert.Equal(new DateTimeOffset(2026, 12, 20, 19, 0, 0, TimeSpan.Zero), to);
    }
}
