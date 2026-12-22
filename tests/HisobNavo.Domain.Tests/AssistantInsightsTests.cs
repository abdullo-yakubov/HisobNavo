using HisobNavo.Application.Assistant;
using HisobNavo.Domain.Shops;

namespace HisobNavo.Domain.Tests;

public class AssistantInsightsTests
{
    private static readonly DateOnly Day = new(2026, 12, 1);

    [Fact]
    public void Baseline_is_population_mean_and_std()
    {
        var b = SalesStatistics.ComputeBaseline([100m, 200m, 100m, 200m]);
        Assert.Equal(150m, b.Mean);
        Assert.Equal(50m, b.StdDev);
        Assert.Equal(4, b.ActiveDays);
        Assert.False(b.Sufficient); // fewer than 14 active days
    }

    [Fact]
    public void Spike_and_drop_beyond_two_sigma_are_reported()
    {
        // 28 days alternating 100/200 → mean 150, σ 50; flag ≥ 250 or ≤ 50.
        var history = Enumerable.Range(0, 28).Select(i => i % 2 == 0 ? 100m : 200m).ToList();
        var b = SalesStatistics.ComputeBaseline(history);
        Assert.True(b.Sufficient);

        var recent = new[] { (Day, 240m), (Day.AddDays(1), 250m), (Day.AddDays(2), 50m), (Day.AddDays(3), 150m) };
        var anomalies = SalesStatistics.FindAnomalies(b, recent);

        Assert.Equal(2, anomalies.Count);
        Assert.True(anomalies[0].IsSpike);
        Assert.Equal(2m, anomalies[0].Score);
        Assert.False(anomalies[1].IsSpike);
        Assert.Equal(-2m, anomalies[1].Score);
    }

    [Fact]
    public void No_anomalies_without_enough_history_or_variance()
    {
        var shortHistory = SalesStatistics.ComputeBaseline([.. Enumerable.Repeat(0m, 20), 100m, 300m]);
        Assert.False(shortHistory.Sufficient);
        Assert.Empty(SalesStatistics.FindAnomalies(shortHistory, [(Day, 10_000m)]));

        var flat = SalesStatistics.ComputeBaseline(Enumerable.Repeat(100m, 28).ToList());
        Assert.Equal(0m, flat.StdDev);
        Assert.Empty(SalesStatistics.FindAnomalies(flat, [(Day, 10_000m)]));
    }

    [Theory]
    [InlineData(56, 10, 28, 2, 5)]
    [InlineData(14, 0, 28, 0.5, 0)]
    [InlineData(14, -3, 28, 0.5, 0)]
    [InlineData(7, 7, 14, 0.5, 14)]
    public void Forecast_rate_and_days_of_cover(decimal sold, decimal stock, int window, decimal rate, decimal cover)
    {
        var (r, c) = SalesStatistics.Forecast(sold, stock, window);
        Assert.Equal(rate, r);
        Assert.Equal(cover, c);
    }

    [Fact]
    public void Forecast_without_sales_has_no_cover()
    {
        var (r, c) = SalesStatistics.Forecast(0, 50);
        Assert.Equal(0m, r);
        Assert.Null(c);
    }

    [Theory]
    [InlineData("прогноз спроса", AssistantIntents.Forecast)]
    [InlineData("на сколько дней хватит товара", AssistantIntents.Forecast)]
    [InlineData("demand forecast", AssistantIntents.Forecast)]
    [InlineData("пешгӯии талабот", AssistantIntents.Forecast)]
    [InlineData("talab prognozi", AssistantIntents.Forecast)]
    [InlineData("были аномалии в продажах?", AssistantIntents.Anomalies)]
    [InlineData("any unusual sales days?", AssistantIntents.Anomalies)]
    [InlineData("сколько продали сегодня", AssistantIntents.SalesSummary)]
    [InlineData("кто должен больше всех", AssistantIntents.TopDebtors)]
    [InlineData("какие товары заканчиваются", AssistantIntents.LowStock)]
    [InlineData("погода в душанбе", AssistantIntents.Unknown)]
    public void Parser_maps_questions_to_allowlisted_intents(string question, string intent) =>
        Assert.Equal(intent, AssistantParser.DetectIntent(question));

    [Fact]
    public void Every_ui_suggestion_is_understood_by_the_parser()
    {
        var keys = Enumerable.Range(1, 6).Select(i => $"ai.s{i}").ToList();
        var questions = keys.SelectMany(k => { var e = Web.Services.UiTexts.Entries[k]; return new[] { e.Tg, e.Ru, e.En, e.Uz }; });
        Assert.All(questions, q => Assert.NotEqual(AssistantIntents.Unknown, AssistantParser.DetectIntent(q.ToLowerInvariant())));
    }

    [Fact]
    public void Assistant_texts_exist_in_all_languages()
    {
        var reference = AssistantTexts.Keys(Languages.Russian).ToHashSet();
        foreach (var lang in Languages.Supported)
        {
            Assert.True(reference.SetEquals(AssistantTexts.Keys(lang)), $"assistant texts differ for {lang}");
            var suggestions = new AssistantTexts(lang).Suggestions;
            Assert.Equal(4, suggestions.Count);
            Assert.All(suggestions, q => Assert.NotEqual(AssistantIntents.Unknown, AssistantParser.DetectIntent(q.ToLowerInvariant())));
        }
    }
}
