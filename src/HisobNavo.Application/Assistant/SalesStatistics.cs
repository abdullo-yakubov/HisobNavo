namespace HisobNavo.Application.Assistant;

/// <summary>
/// Deterministic statistics behind the V6 assistant insights (anomalies and demand forecast).
/// Pure functions only, so every number can be reproduced from the daily report.
/// </summary>
public static class SalesStatistics
{
    /// <summary>Days of history used as the baseline (4 full weeks, so weekday effects average out).</summary>
    public const int BaselineDays = 28;

    /// <summary>Recent days checked for anomalies.</summary>
    public const int CheckDays = 7;

    /// <summary>Minimum days with sales before a baseline or forecast is considered meaningful.</summary>
    public const int MinHistoryDays = 14;

    /// <summary>A day is anomalous when it deviates from the baseline mean by at least this many standard deviations.</summary>
    public const decimal Threshold = 2m;

    public sealed record Baseline(decimal Mean, decimal StdDev, int ActiveDays)
    {
        public bool Sufficient => ActiveDays >= MinHistoryDays && StdDev > 0;
    }

    public sealed record Anomaly(DateOnly Date, decimal Value, decimal Mean, decimal StdDev, decimal Score)
    {
        public bool IsSpike => Value > Mean;
    }

    /// <summary>Population mean and standard deviation; <paramref name="values"/> includes zero-sales days.</summary>
    public static Baseline ComputeBaseline(IReadOnlyList<decimal> values)
    {
        if (values.Count == 0)
        {
            return new Baseline(0, 0, 0);
        }

        var mean = values.Sum() / values.Count;
        var variance = values.Sum(v => (v - mean) * (v - mean)) / values.Count;
        var std = (decimal)Math.Sqrt((double)variance);
        return new Baseline(Round(mean), Round(std), values.Count(v => v > 0));
    }

    /// <summary>Returns the days among <paramref name="recent"/> that fall outside mean ± Threshold × σ of the baseline.</summary>
    public static IReadOnlyList<Anomaly> FindAnomalies(Baseline baseline, IEnumerable<(DateOnly Date, decimal Value)> recent)
    {
        if (!baseline.Sufficient)
        {
            return [];
        }

        return recent
            .Select(d => new Anomaly(d.Date, d.Value, baseline.Mean, baseline.StdDev, Round((d.Value - baseline.Mean) / baseline.StdDev)))
            .Where(a => Math.Abs(a.Score) >= Threshold)
            .OrderBy(a => a.Date)
            .ToList();
    }

    /// <summary>Average units sold per day over the window, and how many days the current stock lasts at that rate.</summary>
    public static (decimal DailyRate, decimal? DaysOfCover) Forecast(decimal soldInWindow, decimal stock, int windowDays = BaselineDays)
    {
        var rate = windowDays <= 0 ? 0 : Math.Round(soldInWindow / windowDays, 3, MidpointRounding.AwayFromZero);
        decimal? cover = rate <= 0 ? null : Math.Round(Math.Max(stock, 0) / rate, 1, MidpointRounding.AwayFromZero);
        return (rate, cover);
    }

    private static decimal Round(decimal v) => Math.Round(v, 2, MidpointRounding.AwayFromZero);
}
