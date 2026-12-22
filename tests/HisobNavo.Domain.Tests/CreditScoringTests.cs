using HisobNavo.Domain.Ledger;

namespace HisobNavo.Domain.Tests;

public class CreditScoringTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private static DebtEvent E(int daysAgo, decimal delta) => new(Now.AddDays(-daysAgo), delta);

    [Fact]
    public void Customer_without_borrowing_is_new_and_gets_no_limit_recommendation()
    {
        var a = CreditScoring.Evaluate([], 500m, Now);

        Assert.Equal(CreditGrade.New, a.Grade);
        Assert.Null(a.RecommendedLimit);
        Assert.Contains(CreditScoring.ReasonCodes.NoHistory, a.Reasons);
    }

    [Fact]
    public void Fast_and_settled_payer_gets_top_grade_and_higher_limit()
    {
        var a = CreditScoring.Evaluate([E(60, 100), E(57, -100), E(20, 200), E(15, -200)], 500m, Now);

        Assert.Equal(100, a.Score);
        Assert.Equal(CreditGrade.A, a.Grade);
        Assert.Equal(4.3, a.AverageDaysToRepay);
        Assert.Equal(200m, a.PeakBalance);
        Assert.Equal(300m, a.RecommendedLimit);
        Assert.Contains(CreditScoring.ReasonCodes.FastRepayment, a.Reasons);
        Assert.Contains(CreditScoring.ReasonCodes.Settled, a.Reasons);
    }

    [Fact]
    public void Old_unpaid_debt_over_limit_stops_credit()
    {
        var a = CreditScoring.Evaluate([E(120, 1000)], 500m, Now);

        Assert.Equal(0, a.Score);
        Assert.Equal(CreditGrade.D, a.Grade);
        Assert.Equal(0m, a.RecommendedLimit);
        Assert.Equal(120, a.OldestOpenDebtDays);
        Assert.Contains(CreditScoring.ReasonCodes.OverdueDebt, a.Reasons);
        Assert.Contains(CreditScoring.ReasonCodes.OverLimit, a.Reasons);
        Assert.Contains(CreditScoring.ReasonCodes.NeverRepaid, a.Reasons);
    }

    [Fact]
    public void Repayments_close_the_oldest_debt_first()
    {
        var a = CreditScoring.Evaluate([E(40, 100), E(10, 100), E(5, -100)], null, Now);

        Assert.Equal(35, a.AverageDaysToRepay); // FIFO: the 40-day-old sum was repaid, not the fresh one
        Assert.Equal(10, a.OldestOpenDebtDays);
        Assert.Contains(CreditScoring.ReasonCodes.SlowRepayment, a.Reasons);
    }

    [Fact]
    public void Partial_repayment_keeps_the_remainder_of_the_same_debt_open()
    {
        var a = CreditScoring.Evaluate([E(30, 100), E(20, -40)], null, Now);

        Assert.Equal(10, a.AverageDaysToRepay);
        Assert.Equal(30, a.OldestOpenDebtDays);
        Assert.Equal(40m, a.TotalRepaid);
    }

    [Fact]
    public void Advance_payment_covers_later_borrowing()
    {
        var a = CreditScoring.Evaluate([E(10, -50), E(5, 30)], null, Now);

        Assert.Equal(0, a.OldestOpenDebtDays);
        Assert.Equal(CreditGrade.A, a.Grade);
    }

    [Fact]
    public void Slow_partial_payer_lands_in_middle_grade_without_limit_growth()
    {
        var a = CreditScoring.Evaluate([E(45, 300), E(20, -100)], null, Now);

        // speed 23 + age 10 + ratio 7 + utilization 6 + recency 7
        Assert.Equal(53, a.Score);
        Assert.Equal(CreditGrade.C, a.Grade);
        Assert.Equal(200m, a.RecommendedLimit);
        Assert.Equal(20, a.DaysSinceLastRepayment);
    }

    [Fact]
    public void Event_order_in_input_does_not_matter_and_score_stays_in_range()
    {
        var rnd = new Random(42);
        for (var i = 0; i < 200; i++)
        {
            // Distinct days: ties keep input order by design, so only distinct timestamps must be order-independent.
            var events = Enumerable.Range(0, 200).OrderBy(_ => rnd.Next()).Take(rnd.Next(1, 15))
                .Select(day => E(day, rnd.Next(-500, 500)))
                .ToList();
            decimal? limit = rnd.Next(0, 3) == 0 ? null : rnd.Next(1, 2000);
            var a = CreditScoring.Evaluate(events, limit, Now);
            var b = CreditScoring.Evaluate(events.AsEnumerable().Reverse(), limit, Now);

            Assert.Equal(a.Score, b.Score);
            Assert.Equal(a.RecommendedLimit, b.RecommendedLimit);
            Assert.InRange(a.Score, 0, 100);
            Assert.True(a.RecommendedLimit is null || a.RecommendedLimit >= 0);
        }
    }
}
