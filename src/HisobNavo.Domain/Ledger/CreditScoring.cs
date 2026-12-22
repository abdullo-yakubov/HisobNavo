namespace HisobNavo.Domain.Ledger;

/// <summary>One signed change of a customer's debt (positive = borrowed, negative = repaid/returned).</summary>
public readonly record struct DebtEvent(DateTimeOffset At, decimal Delta);

public enum CreditGrade
{
    /// <summary>No credit history yet.</summary>
    New = 0,
    A = 1,
    B = 2,
    C = 3,
    D = 4,
}

/// <summary>Explainable credit assessment of a customer (насия).</summary>
public sealed record CreditAssessment(
    int Score,
    CreditGrade Grade,
    decimal? RecommendedLimit,
    decimal TotalBorrowed,
    decimal TotalRepaid,
    double? AverageDaysToRepay,
    int OldestOpenDebtDays,
    int? DaysSinceLastRepayment,
    decimal PeakBalance,
    IReadOnlyList<string> Reasons);

/// <summary>
/// Deterministic customer credit scoring. Repayments are matched to borrowings FIFO
/// (oldest debt is paid first), which yields the real "days to repay" for every sum
/// and the age of the oldest still-open debt. The score is a sum of five capped factors.
/// </summary>
public static class CreditScoring
{
    public static class ReasonCodes
    {
        public const string FastRepayment = "fast_repayment";
        public const string SlowRepayment = "slow_repayment";
        public const string OverdueDebt = "overdue_debt";
        public const string OverLimit = "over_limit";
        public const string HighUtilization = "high_utilization";
        public const string NoRecentPayment = "no_recent_payment";
        public const string NeverRepaid = "never_repaid";
        public const string Settled = "settled";
        public const string NoHistory = "no_history";
    }

    private const decimal LimitRounding = 10m;

    public static CreditAssessment Evaluate(IEnumerable<DebtEvent> history, decimal? effectiveLimit, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(history);

        var open = new LinkedList<(DateTimeOffset At, decimal Amount)>();
        decimal advance = 0m, borrowed = 0m, repaid = 0m, balance = 0m, peak = 0m;
        decimal weightedDays = 0m, matched = 0m;
        DateTimeOffset? lastRepayment = null;

        foreach (var e in history.Where(e => e.Delta != 0).OrderBy(e => e.At))
        {
            balance += e.Delta;
            peak = Math.Max(peak, balance);
            if (e.Delta > 0)
            {
                borrowed += e.Delta;
                var amount = e.Delta;
                var fromAdvance = Math.Min(advance, amount);
                advance -= fromAdvance;
                amount -= fromAdvance;
                if (amount > 0)
                {
                    open.AddLast((e.At, amount));
                }

                continue;
            }

            var credit = -e.Delta;
            repaid += credit;
            lastRepayment = e.At;
            while (credit > 0 && open.First is { } lot)
            {
                var take = Math.Min(credit, lot.Value.Amount);
                weightedDays += take * (decimal)Math.Max(0, (e.At - lot.Value.At).TotalDays);
                matched += take;
                credit -= take;
                if (take == lot.Value.Amount)
                {
                    open.RemoveFirst();
                }
                else
                {
                    lot.Value = (lot.Value.At, lot.Value.Amount - take);
                }
            }

            advance += credit;
        }

        if (borrowed == 0)
        {
            return new CreditAssessment(0, CreditGrade.New, null, 0, repaid, null, 0, null, 0, [ReasonCodes.NoHistory]);
        }

        var outstanding = Math.Max(0, balance);
        var avgDays = matched > 0 ? (double)(weightedDays / matched) : (double?)null;
        var oldestOpenDays = open.First is { } first ? Math.Max(0, (int)(now - first.Value.At).TotalDays) : 0;
        int? sinceRepayment = lastRepayment is { } lr ? Math.Max(0, (int)(now - lr).TotalDays) : null;
        var reasons = new List<string>();

        var score = SpeedPoints(avgDays, oldestOpenDays, reasons)
            + AgePoints(oldestOpenDays, reasons)
            + RatioPoints(borrowed, outstanding)
            + UtilizationPoints(outstanding, effectiveLimit, reasons)
            + RecencyPoints(outstanding, sinceRepayment, oldestOpenDays, reasons);
        score = Math.Clamp(score, 0, 100);

        if (outstanding == 0)
        {
            reasons.Add(ReasonCodes.Settled);
        }

        var grade = score switch
        {
            >= 80 => CreditGrade.A,
            >= 60 => CreditGrade.B,
            >= 40 => CreditGrade.C,
            _ => CreditGrade.D,
        };

        return new CreditAssessment(score, grade, RecommendLimit(grade, peak, outstanding), borrowed, repaid,
            avgDays is { } d ? Math.Round(d, 1) : null, oldestOpenDays, sinceRepayment, peak, reasons);
    }

    /// <summary>Up to 35 points: how fast sums were actually repaid (FIFO-weighted).</summary>
    private static int SpeedPoints(double? avgDays, int oldestOpenDays, List<string> reasons)
    {
        // Without any repayment the age of the open debt is the best estimate of speed.
        var days = avgDays ?? oldestOpenDays;
        var points = days switch
        {
            <= 7 => 35,
            <= 30 => 35 - (int)Math.Round((days - 7) / 23 * 15),
            <= 90 => 20 - (int)Math.Round((days - 30) / 60 * 15),
            _ => 0,
        };
        if (avgDays is { } avg)
        {
            if (avg <= 14) reasons.Add(ReasonCodes.FastRepayment);
            else if (avg > 30) reasons.Add(ReasonCodes.SlowRepayment);
        }

        return points;
    }

    /// <summary>Up to 25 points: age of the oldest debt that is still unpaid.</summary>
    private static int AgePoints(int oldestOpenDays, List<string> reasons)
    {
        if (oldestOpenDays > 30)
        {
            reasons.Add(ReasonCodes.OverdueDebt);
        }

        return oldestOpenDays switch
        {
            <= 14 => 25,
            <= 30 => 18,
            <= 60 => 10,
            <= 90 => 4,
            _ => 0,
        };
    }

    /// <summary>Up to 20 points: share of everything borrowed that is already returned.</summary>
    private static int RatioPoints(decimal borrowed, decimal outstanding) =>
        (int)Math.Round((1 - outstanding / borrowed) * 20, MidpointRounding.AwayFromZero);

    /// <summary>Up to 10 points: current debt relative to the limit (no limit = neutral 6).</summary>
    private static int UtilizationPoints(decimal outstanding, decimal? limit, List<string> reasons)
    {
        if (limit is not { } l || l <= 0)
        {
            return outstanding == 0 ? 10 : 6;
        }

        var utilization = outstanding / l;
        if (utilization > 1) reasons.Add(ReasonCodes.OverLimit);
        else if (utilization > 0.8m) reasons.Add(ReasonCodes.HighUtilization);
        return utilization switch
        {
            <= 0.5m => 10,
            <= 0.8m => 6,
            <= 1m => 3,
            _ => 0,
        };
    }

    /// <summary>Up to 10 points: is the customer still paying while in debt.</summary>
    private static int RecencyPoints(decimal outstanding, int? sinceRepayment, int oldestOpenDays, List<string> reasons)
    {
        if (outstanding == 0)
        {
            return 10;
        }

        if (sinceRepayment is not { } days)
        {
            if (oldestOpenDays > 30) reasons.Add(ReasonCodes.NeverRepaid);
            return oldestOpenDays <= 30 ? 5 : 0;
        }

        if (days > 30) reasons.Add(ReasonCodes.NoRecentPayment);
        return days switch
        {
            <= 14 => 10,
            <= 30 => 7,
            <= 60 => 3,
            _ => 0,
        };
    }

    /// <summary>Limit grows from the proven peak: A ×1.5, B ×1, C keeps current debt, D stops credit.</summary>
    private static decimal RecommendLimit(CreditGrade grade, decimal peak, decimal outstanding)
    {
        var raw = grade switch
        {
            CreditGrade.A => peak * 1.5m,
            CreditGrade.B => peak,
            CreditGrade.C => outstanding,
            _ => 0m,
        };
        return Math.Ceiling(raw / LimitRounding) * LimitRounding;
    }
}
