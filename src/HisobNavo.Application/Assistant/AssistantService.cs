using HisobNavo.Application.Abstractions;
using HisobNavo.Application.Common;
using HisobNavo.Application.Purchasing;
using HisobNavo.Application.Reports;
using HisobNavo.Contracts.Inventory;
using HisobNavo.Contracts.Platform;
using HisobNavo.Domain.Common;
using HisobNavo.Domain.Identity;
using HisobNavo.Domain.Platform;
using HisobNavo.Domain.Shops;
using Microsoft.EntityFrameworkCore;

namespace HisobNavo.Application.Assistant;

/// <summary>
/// Read-only business assistant. Questions are mapped to a fixed allowlist of intents; every answer is computed
/// by deterministic report queries inside the current tenant and states its period and formula.
/// The assistant never writes business data: a purchase draft is only proposed and must be confirmed by the user.
/// </summary>
public sealed class AssistantService(
    IAppDbContext db,
    ICurrentUser current,
    IClock clock,
    IFeatureGate features,
    ReportService reports,
    SupplierService suppliers)
{
    public static readonly IReadOnlyList<string> Intents =
    [
        AssistantIntents.SalesSummary, AssistantIntents.DebtSummary, AssistantIntents.TopDebtors, AssistantIntents.Profit,
        AssistantIntents.TopProducts, AssistantIntents.LowStock, AssistantIntents.PeakHours, AssistantIntents.Expenses, AssistantIntents.Anomalies, AssistantIntents.Forecast,
    ];

    public async Task<AssistantAnswerDto> AskAsync(AssistantAskRequest req, CancellationToken ct)
    {
        current.Require(Permission.AssistantUse);
        await features.EnsureFeatureAsync(PlanFeature.Assistant, ct);
        var shop = await db.GetShopAsync(current.ShopId, ct);
        if (!shop.AssistantEnabled)
        {
            throw DomainException.Forbidden(ErrorCodes.AssistantDisabled);
        }

        var question = Guard.Required(req.Question, ErrorCodes.ValidationFailed, 500).ToLowerInvariant();
        var lang = Languages.Normalize(req.Language ?? shop.Language);
        var tz = BusinessClock.Resolve(shop.TimeZoneId);
        var today = BusinessClock.LocalDate(clock.UtcNow, tz);
        var intent = AssistantParser.DetectIntent(question);
        var (from, to) = AssistantParser.DetectPeriod(question, today);
        var t = new AssistantTexts(lang);

        AssistantAnswerDto answer = intent switch
        {
            AssistantIntents.SalesSummary => await SalesAsync(from, to, t, lang, ct),
            AssistantIntents.DebtSummary => await DebtAsync(today, t, lang, ct),
            AssistantIntents.TopDebtors => await TopDebtorsAsync(today, t, lang, ct),
            AssistantIntents.Profit => await ProfitAsync(from, to, t, lang, ct),
            AssistantIntents.TopProducts => await TopProductsAsync(from, to, t, lang, ct),
            AssistantIntents.LowStock => await LowStockAsync(today, t, ct),
            AssistantIntents.PeakHours => await PeakHoursAsync(from, to, t, lang, ct),
            AssistantIntents.Expenses => await ExpensesAsync(from, to, t, lang, ct),
            AssistantIntents.Anomalies => await AnomaliesAsync(today, t, lang, ct),
            AssistantIntents.Forecast => await ForecastAsync(today, tz, t, ct),
            _ => new AssistantAnswerDto(AssistantIntents.Unknown, t["unknown"], null, null, null, [], true, t.Suggestions, null),
        };

        db.AssistantQueries.Add(new AssistantQuery(current.ShopId, current.UserId, answer.Intent, answer.PeriodFrom, answer.PeriodTo, !answer.InsufficientData, clock.UtcNow));
        await db.SaveChangesAsync(ct);
        return answer;
    }

    /// <summary>User-confirmed purchase draft: creates a Draft PO (never sent to the supplier automatically).</summary>
    public async Task<PurchaseOrderDto> ConfirmPurchaseDraftAsync(ConfirmPurchaseDraftRequest req, CancellationToken ct)
    {
        current.Require(Permission.AssistantUse);
        var shop = await db.GetShopAsync(current.ShopId, ct);
        if (!shop.AssistantEnabled)
        {
            throw DomainException.Forbidden(ErrorCodes.AssistantDisabled);
        }

        var lines = req.Lines.Select(l => new PurchaseOrderLineRequest(l.ProductId, l.Quantity, l.UnitCost)).ToList();
        return await suppliers.CreateOrderAsync(new SavePurchaseOrderRequest(req.SupplierId, req.WarehouseId, null, "assistant", lines), createdByAssistant: true, ct);
    }

    private async Task<AssistantAnswerDto> SalesAsync(DateOnly from, DateOnly to, AssistantTexts t, string lang, CancellationToken ct)
    {
        var days = await reports.DailyAsync(from, to, null, ct);
        var total = days.Sum(d => d.Sales);
        var (fromUtc, toUtc) = BusinessClock.ToUtcRange(from, to, BusinessClock.Resolve((await db.GetShopAsync(current.ShopId, ct)).TimeZoneId));
        var count = await db.Sales.CountAsync(s => s.CreatedAt >= fromUtc && s.CreatedAt < toUtc, ct);
        var avg = count == 0 ? 0m : Math.Round(total / count, 2, MidpointRounding.AwayFromZero);
        var rows = new List<AssistantRow> { new(t["sales_total"], total, "TJS"), new(t["sales_count"], count, null), new(t["avg_check"], avg, "TJS") };
        var text = string.Format(t["sales_text"], Format.Money(total, lang), count, Format.Money(avg, lang));
        return new(AssistantIntents.SalesSummary, text, from, to, t["sales_formula"], rows, count == 0, [], null);
    }

    private async Task<AssistantAnswerDto> DebtAsync(DateOnly today, AssistantTexts t, string lang, CancellationToken ct)
    {
        var aging = await reports.DebtAgingAsync(ct);
        var rows = new List<AssistantRow>
        {
            new(t["debt_total"], aging.Total, "TJS"), new("0–7", aging.Days0To7, "TJS"), new("8–30", aging.Days8To30, "TJS"),
            new("31–90", aging.Days31To90, "TJS"), new("90+", aging.Over90, "TJS"),
        };
        var text = string.Format(t["debt_text"], Format.Money(aging.Total, lang), aging.Debtors.Count, Format.Money(aging.Over90, lang));
        return new(AssistantIntents.DebtSummary, text, today, today, t["debt_formula"], rows, false, [], null);
    }

    private async Task<AssistantAnswerDto> TopDebtorsAsync(DateOnly today, AssistantTexts t, string lang, CancellationToken ct)
    {
        var aging = await reports.DebtAgingAsync(ct);
        var top = aging.Debtors.OrderByDescending(d => d.Balance).Take(10).ToList();
        var rows = top.Select(d => new AssistantRow(d.Name, d.Balance, "TJS")).ToList();
        var text = top.Count == 0 ? t["no_debtors"] : string.Format(t["top_debtors_text"], top.Count, Format.Money(top.Sum(d => d.Balance), lang));
        return new(AssistantIntents.TopDebtors, text, today, today, t["debt_formula"], rows, top.Count == 0, [], null);
    }

    private async Task<AssistantAnswerDto> ProfitAsync(DateOnly from, DateOnly to, AssistantTexts t, string lang, CancellationToken ct)
    {
        if (!await features.HasFeatureAsync(PlanFeature.AdvancedReports, ct) || !current.Has(Permission.ReportsFull))
        {
            return new(AssistantIntents.Profit, t["no_access"], from, to, null, [], true, [], null);
        }

        var pnl = await reports.PnlAsync(from, to, null, ct);
        var rows = new List<AssistantRow> { new(t["net_revenue"], pnl.NetRevenue, "TJS"), new(t["expenses"], pnl.Expenses, "TJS") };
        if (pnl.GrossProfit is { } gp)
        {
            rows.Add(new(t["gross_profit"], gp, "TJS"));
        }

        if (pnl.NetProfit is { } np)
        {
            rows.Add(new(t["net_profit"], np, "TJS"));
        }

        var text = pnl.CostReliable && pnl.NetProfit is { } net
            ? string.Format(t["profit_text"], Format.Money(net, lang), Format.Money(pnl.NetRevenue, lang))
            : string.Format(t["profit_unreliable"], Format.Money(pnl.UnreliableRevenue, lang));
        return new(AssistantIntents.Profit, text, from, to, pnl.Formula, rows, !pnl.CostReliable, [], null);
    }

    private async Task<AssistantAnswerDto> TopProductsAsync(DateOnly from, DateOnly to, AssistantTexts t, string lang, CancellationToken ct)
    {
        var abc = await reports.AbcAsync(from, to, null, ct);
        var top = abc.Take(10).ToList();
        var rows = top.Select(a => new AssistantRow($"{a.ProductName} ({a.Class})", a.Revenue, "TJS")).ToList();
        var text = top.Count == 0 ? t["no_data"] : string.Format(t["top_products_text"], top[0].ProductName, Format.Money(top[0].Revenue, lang));
        return new(AssistantIntents.TopProducts, text, from, to, t["abc_formula"], rows, top.Count == 0, [], null);
    }

    private async Task<AssistantAnswerDto> LowStockAsync(DateOnly today, AssistantTexts t, CancellationToken ct)
    {
        current.Require(Permission.StockView);
        var low = await (from s in db.StockLevels
                         join p in db.Products on s.ProductId equals p.Id
                         where p.IsActive && p.MinStock > 0 && s.Quantity <= p.MinStock
                         orderby s.Quantity - p.MinStock
                         select new { p.Id, p.Name, s.Quantity, p.MinStock, p.LastPurchasePrice, p.AverageCost, p.Unit })
            .Take(50).ToListAsync(ct);

        var rows = low.Select(l => new AssistantRow(l.Name, l.Quantity, l.Unit)).ToList();
        AssistantAction? action = null;
        if (low.Count > 0 && current.Has(Permission.PurchasesManage) && await features.HasFeatureAsync(PlanFeature.Suppliers, ct))
        {
            var ids = low.Select(l => l.Id).ToList();
            var supplierId = await db.GoodsReceipts
                .Where(r => r.SupplierId != null && r.Lines.Any(x => ids.Contains(x.ProductId)))
                .OrderByDescending(r => r.CreatedAt)
                .Select(r => r.SupplierId)
                .FirstOrDefaultAsync(ct);

            // Suggested quantity: refill up to 2× minimum stock (deterministic, editable by the user before confirmation).
            var lines = low.Select(l => new AssistantActionLine(l.Id, l.Name, Quantity.Round(Math.Max(l.MinStock * 2 - l.Quantity, l.MinStock)), l.LastPurchasePrice ?? Math.Round(l.AverageCost, 2))).ToList();
            action = new AssistantAction(AssistantActionKinds.PurchaseDraft, supplierId, lines);
        }

        var text = low.Count == 0 ? t["no_low_stock"] : string.Format(t["low_stock_text"], low.Count);
        return new(AssistantIntents.LowStock, text, today, today, t["low_stock_formula"], rows, false, [], action);
    }

    private async Task<AssistantAnswerDto> PeakHoursAsync(DateOnly from, DateOnly to, AssistantTexts t, string lang, CancellationToken ct)
    {
        var hours = await reports.HourlyAsync(from, to, null, ct);
        var rows = hours.Where(h => h.Count > 0).OrderByDescending(h => h.Total).Take(5).Select(h => new AssistantRow($"{h.Hour:00}:00–{h.Hour:00}:59", h.Total, "TJS")).ToList();
        var best = hours.Where(h => h.Count > 0).OrderByDescending(h => h.Total).FirstOrDefault();
        var text = best is null ? t["no_data"] : string.Format(t["peak_text"], $"{best.Hour:00}:00", Format.Money(best.Total, lang));
        return new(AssistantIntents.PeakHours, text, from, to, t["peak_formula"], rows, best is null, [], null);
    }

    private async Task<AssistantAnswerDto> ExpensesAsync(DateOnly from, DateOnly to, AssistantTexts t, string lang, CancellationToken ct)
    {
        if (!await features.HasFeatureAsync(PlanFeature.AdvancedReports, ct) || !current.Has(Permission.ReportsFull))
        {
            return new(AssistantIntents.Expenses, t["no_access"], from, to, null, [], true, [], null);
        }

        var pnl = await reports.PnlAsync(from, to, null, ct);
        var rows = pnl.ExpensesByCategory.OrderByDescending(e => e.Amount).Select(e => new AssistantRow(e.Name, e.Amount, "TJS")).ToList();
        var text = string.Format(t["expenses_text"], Format.Money(pnl.Expenses, lang));
        return new(AssistantIntents.Expenses, text, from, to, t["expenses_formula"], rows, rows.Count == 0, [], null);
    }

    /// <summary>V6: recent days whose sales deviate from the 28-day baseline by at least 2σ.</summary>
    private async Task<AssistantAnswerDto> AnomaliesAsync(DateOnly today, AssistantTexts t, string lang, CancellationToken ct)
    {
        var checkFrom = today.AddDays(-(SalesStatistics.CheckDays - 1));
        if (!current.Has(Permission.ReportsFull))
        {
            return new(AssistantIntents.Anomalies, t["no_access"], checkFrom, today, null, [], true, [], null);
        }

        var days = await reports.DailyAsync(checkFrom.AddDays(-SalesStatistics.BaselineDays), today, null, ct);
        var baseline = SalesStatistics.ComputeBaseline(days.Take(SalesStatistics.BaselineDays).Select(d => d.Sales).ToList());
        var anomalies = SalesStatistics.FindAnomalies(baseline, days.Skip(SalesStatistics.BaselineDays).Select(d => (d.Date, d.Sales)));

        var rows = new List<AssistantRow> { new(t["baseline_mean"], baseline.Mean, "TJS"), new(t["baseline_std"], baseline.StdDev, "TJS") };
        rows.AddRange(anomalies.Select(a => new AssistantRow($"{a.Date:dd.MM} {(a.IsSpike ? "↑" : "↓")} {a.Score:+0.0;-0.0}σ", a.Value, "TJS")));
        var text = !baseline.Sufficient
            ? string.Format(t["anomaly_insufficient"], SalesStatistics.MinHistoryDays, baseline.ActiveDays)
            : anomalies.Count == 0
                ? string.Format(t["anomaly_none"], Format.Money(baseline.Mean, lang))
                : string.Format(t["anomaly_text"], anomalies.Count, Format.Money(baseline.Mean, lang));
        var formula = string.Format(t["anomaly_formula"], SalesStatistics.BaselineDays, SalesStatistics.Threshold);
        return new(AssistantIntents.Anomalies, text, checkFrom, today, formula, rows, !baseline.Sufficient, [], null);
    }

    /// <summary>V6: demand forecast as average daily units over 28 days and days of stock cover. Read-only.</summary>
    private async Task<AssistantAnswerDto> ForecastAsync(DateOnly today, TimeZoneInfo tz, AssistantTexts t, CancellationToken ct)
    {
        var from = today.AddDays(-(SalesStatistics.BaselineDays - 1));
        var formula = string.Format(t["forecast_formula"], SalesStatistics.BaselineDays, SalesStatistics.MinHistoryDays);
        if (!current.Has(Permission.ReportsFull) || !current.Has(Permission.StockView))
        {
            return new(AssistantIntents.Forecast, t["no_access"], from, today, null, [], true, [], null);
        }

        var branches = current.BranchIds;
        var sales = db.Sales.AsNoTracking().Where(s => branches.Count == 0 || branches.Contains(s.BranchId));
        var firstSale = await sales.MinAsync(s => (DateTimeOffset?)s.CreatedAt, ct);
        var historyDays = firstSale is { } first ? today.DayNumber - BusinessClock.LocalDate(first, tz).DayNumber + 1 : 0;
        if (historyDays < SalesStatistics.MinHistoryDays)
        {
            return new(AssistantIntents.Forecast, string.Format(t["forecast_insufficient"], SalesStatistics.MinHistoryDays, historyDays), from, today, formula, [], true, [], null);
        }

        // A younger shop is averaged over its actual history, not over days before it existed.
        var window = Math.Min(historyDays, SalesStatistics.BaselineDays);
        var (fromUtc, toUtc) = BusinessClock.ToUtcRange(today.AddDays(-(window - 1)), today, tz);
        var sold = await sales.Where(s => s.CreatedAt >= fromUtc && s.CreatedAt < toUtc)
            .SelectMany(s => s.Lines)
            .GroupBy(l => l.ProductId)
            .Select(g => new { ProductId = g.Key, Qty = g.Sum(l => l.Quantity - l.ReturnedQuantity) })
            .Where(x => x.Qty > 0)
            .ToListAsync(ct);
        var ids = sold.Select(x => x.ProductId).ToList();
        var stock = await (from s in db.StockLevels
                           join w in db.Warehouses on s.WarehouseId equals w.Id
                           where ids.Contains(s.ProductId) && (branches.Count == 0 || branches.Contains(w.BranchId))
                           group s by s.ProductId into g
                           select new { ProductId = g.Key, Qty = g.Sum(x => x.Quantity) }).ToDictionaryAsync(x => x.ProductId, x => x.Qty, ct);
        var products = await db.Products.AsNoTracking().Where(p => ids.Contains(p.Id) && p.IsActive)
            .Select(p => new { p.Id, p.Name }).ToListAsync(ct);

        var forecast = (from p in products
                        join s in sold on p.Id equals s.ProductId
                        let f = SalesStatistics.Forecast(s.Qty, stock.GetValueOrDefault(p.Id), window)
                        where f.DaysOfCover is not null
                        orderby f.DaysOfCover
                        select (p.Name, f.DailyRate, Cover: f.DaysOfCover!.Value)).Take(10).ToList();

        var rows = forecast.Select(f => new AssistantRow(string.Format(t["forecast_row"], f.Name, f.DailyRate), f.Cover, "days")).ToList();
        var text = forecast.Count == 0
            ? t["no_data"]
            : string.Format(t["forecast_text"], forecast[0].Name, forecast[0].Cover, window);
        return new(AssistantIntents.Forecast, text, today.AddDays(-(window - 1)), today, formula, rows, forecast.Count == 0, [], null);
    }
}

public static class AssistantIntents
{
    public const string SalesSummary = "sales_summary";
    public const string DebtSummary = "debt_summary";
    public const string TopDebtors = "top_debtors";
    public const string Profit = "profit";
    public const string TopProducts = "top_products";
    public const string LowStock = "low_stock";
    public const string PeakHours = "peak_hours";
    public const string Expenses = "expenses";
    public const string Anomalies = "anomalies";
    public const string Forecast = "forecast";
    public const string Unknown = "unknown";
}

public static class AssistantActionKinds
{
    public const string PurchaseDraft = "purchase_draft";
}

/// <summary>Deterministic keyword-based intent and period detection (tg/ru/en/uz). No external AI calls in V6 MVP.</summary>
public static class AssistantParser
{
    private static readonly (string Intent, string[] Keywords)[] Rules =
    [
        (AssistantIntents.Forecast, ["прогноз", "пешгӯ", "forecast", "predict", "prognoz", "на сколько дней", "хватит", "кифоя", "days of cover", "yetadi"]),
        (AssistantIntents.Anomalies, ["аномал", "необычн", "всплеск", "ғайриоддӣ", "anomal", "unusual", "spike", "g'ayrioddiy", "noodatiy"]),
        (AssistantIntents.TopDebtors, ["кто должен", "больше всего должен", "должен больше", "owe the most", "owes the most", "должник", "қарздор", "debtor", "qarzdor", "who owes"]),
        (AssistantIntents.DebtSummary, ["долг", "қарз", "debt", "qarz", "насия", "nasiya"]),
        (AssistantIntents.Profit, ["прибыл", "фойда", "фоида", "profit", "foyda", "маржа", "margin"]),
        (AssistantIntents.LowStock, ["заканчива", "законч", "run out", "остат", "закуп", "заказ", "тамом", "low stock", "running low", "reorder", "restock", "qoldiq", "tugay", "бақия"]),
        (AssistantIntents.TopProducts, ["топ товар", "лучш", "продаваем", "беҳтарин", "top product", "best sell", "abc", "eng ko'p"]),
        (AssistantIntents.PeakHours, ["час", "соат", "hour", "peak", "пик", "vaqt"]),
        (AssistantIntents.Expenses, ["расход", "харољот", "хароҷот", "expense", "xarajat"]),
        (AssistantIntents.SalesSummary, ["продаж", "продал", "фурӯхт", "sold", "sell", "sotild", "tushum", "выручк", "фурӯш", "sales", "revenue", "savdo", "чек"]),
    ];

    public static string DetectIntent(string question)
    {
        foreach (var (intent, keywords) in Rules)
        {
            if (keywords.Any(question.Contains))
            {
                return intent;
            }
        }

        return AssistantIntents.Unknown;
    }

    public static (DateOnly From, DateOnly To) DetectPeriod(string question, DateOnly today)
    {
        bool Has(params string[] words) => words.Any(question.Contains);

        if (Has("вчера", "дирӯз", "yesterday", "kecha"))
        {
            return (today.AddDays(-1), today.AddDays(-1));
        }

        if (Has("сегодня", "имрӯз", "today", "bugun"))
        {
            return (today, today);
        }

        if (Has("прошлый месяц", "прошлом месяце", "моҳи гузашта", "last month", "o'tgan oy"))
        {
            var first = new DateOnly(today.Year, today.Month, 1).AddMonths(-1);
            return (first, first.AddMonths(1).AddDays(-1));
        }

        if (Has("месяц", "моҳ", "month", "oy"))
        {
            return (new DateOnly(today.Year, today.Month, 1), today);
        }

        if (Has("год", "сол", "year", "yil"))
        {
            return (new DateOnly(today.Year, 1, 1), today);
        }

        // Default and "week": last 7 days including today.
        return (today.AddDays(-6), today);
    }
}

internal sealed class AssistantTexts(string lang)
{
    private static readonly Dictionary<string, Dictionary<string, string>> All = new()
    {
        [Languages.Russian] = new()
        {
            ["unknown"] = "Я отвечаю только на вопросы о продажах, долгах, прибыли, товарах, остатках, часах продаж, расходах, аномалиях и прогнозе спроса. Попробуйте один из примеров.",
            ["sales_total"] = "Выручка",
            ["sales_count"] = "Чеков",
            ["avg_check"] = "Средний чек",
            ["sales_text"] = "Продажи: {0}, чеков: {1}, средний чек: {2}.",
            ["sales_formula"] = "Выручка = сумма проведённых продаж − возвраты; средний чек = выручка / число чеков",
            ["debt_total"] = "Всего долгов",
            ["debt_text"] = "Покупатели должны {0} ({1} должников). Просрочено более 90 дней: {2}.",
            ["debt_formula"] = "Долг = сумма положительных балансов покупателей; возраст — от первой непогашенной выдачи",
            ["no_debtors"] = "Должников нет.",
            ["top_debtors_text"] = "Топ-{0} должников, всего {1}.",
            ["no_access"] = "Этот отчёт недоступен для вашей роли или тарифа.",
            ["net_revenue"] = "Чистая выручка",
            ["expenses"] = "Расходы",
            ["gross_profit"] = "Валовая прибыль",
            ["net_profit"] = "Чистая прибыль",
            ["profit_text"] = "Чистая прибыль: {0} при чистой выручке {1}.",
            ["profit_unreliable"] = "Недостаточно данных: себестоимость не подтверждена для части товаров (выручка {0}). Оформите приход с закупочными ценами.",
            ["no_data"] = "Недостаточно данных за выбранный период.",
            ["top_products_text"] = "Лидер продаж: {0} — {1}.",
            ["abc_formula"] = "ABC: доля товара в выручке; A — до 80%, B — до 95%, C — остальное",
            ["no_low_stock"] = "Товаров ниже минимального остатка нет.",
            ["low_stock_text"] = "Ниже минимума: {0} товаров. Могу подготовить черновик заказа поставщику — он будет создан только после вашего подтверждения.",
            ["low_stock_formula"] = "Остаток ≤ минимальный остаток; предложение = 2 × минимум − остаток",
            ["peak_text"] = "Пиковый час: {0}, выручка {1}.",
            ["peak_formula"] = "Сумма продаж по часу локального времени (Asia/Dushanbe)",
            ["expenses_text"] = "Расходы за период: {0}.",
            ["expenses_formula"] = "Сумма операций «Расход» без отменённых, по категориям",
            ["baseline_mean"] = "Средние продажи в день",
            ["baseline_std"] = "Стандартное отклонение (σ)",
            ["anomaly_insufficient"] = "Недостаточно истории для поиска аномалий: нужно не меньше {0} дней с продажами, сейчас {1}.",
            ["anomaly_none"] = "За последние 7 дней необычных дней нет. Обычные продажи — около {0} в день.",
            ["anomaly_text"] = "Необычных дней за последние 7 дней: {0} (обычно около {1} в день). Проверьте их в отчёте по дням.",
            ["anomaly_formula"] = "База — {0} дней до проверяемой недели; аномалия: |продажи дня − среднее| ≥ {1} × σ",
            ["forecast_formula"] = "Спрос = продано (минус возвраты) / дней в окне (до {0}); дней хватит = остаток / спрос. Ограничения: нужно не меньше {1} дней истории; акции, сезонность и праздники не учитываются; это ориентир, а не обещание",
            ["forecast_insufficient"] = "Недостаточно данных для прогноза: нужно не меньше {0} дней истории продаж, сейчас {1}.",
            ["forecast_row"] = "{0} ({1}/день)",
            ["forecast_text"] = "Быстрее всего закончится «{0}» — примерно через {1} дн. при спросе последних {2} дней. Прогноз ничего не заказывает сам.",
        },
        [Languages.Tajik] = new()
        {
            ["unknown"] = "Ман танҳо ба саволҳо оид ба фурӯш, қарзҳо, фойда, мол, бақия, соатҳо, хароҷот, ҳолатҳои ғайриоддӣ ва пешгӯии талабот ҷавоб медиҳам.",
            ["sales_total"] = "Даромад",
            ["sales_count"] = "Чекҳо",
            ["avg_check"] = "Чеки миёна",
            ["sales_text"] = "Фурӯш: {0}, чекҳо: {1}, чеки миёна: {2}.",
            ["sales_formula"] = "Даромад = фурӯши гузаронидашуда − баргардонидан; чеки миёна = даромад / шумораи чекҳо",
            ["debt_total"] = "Ҳамаи қарзҳо",
            ["debt_text"] = "Харидорон {0} қарздоранд ({1} нафар). Зиёда аз 90 рӯз: {2}.",
            ["debt_formula"] = "Қарз = ҷамъи бақияҳои мусбати харидорон",
            ["no_debtors"] = "Қарздор нест.",
            ["top_debtors_text"] = "Топ-{0} қарздорон, ҳамагӣ {1}.",
            ["no_access"] = "Ин ҳисобот барои нақш ё тарифи шумо дастрас нест.",
            ["net_revenue"] = "Даромади соф",
            ["expenses"] = "Хароҷот",
            ["gross_profit"] = "Фойдаи умумӣ",
            ["net_profit"] = "Фойдаи соф",
            ["profit_text"] = "Фойдаи соф: {0}, даромади соф {1}.",
            ["profit_unreliable"] = "Маълумот кам аст: арзиши аслии баъзе молҳо тасдиқ нашудааст (даромад {0}).",
            ["no_data"] = "Барои давраи интихобшуда маълумот кам аст.",
            ["top_products_text"] = "Пешсафи фурӯш: {0} — {1}.",
            ["abc_formula"] = "ABC: ҳиссаи мол дар даромад; A — то 80%, B — то 95%, C — боқимонда",
            ["no_low_stock"] = "Моли камтар аз ҳадди ақал нест.",
            ["low_stock_text"] = "Камтар аз ҳадди ақал: {0} мол. Метавонам лоиҳаи фармоишро омода кунам — танҳо пас аз тасдиқи шумо сохта мешавад.",
            ["low_stock_formula"] = "Бақия ≤ ҳадди ақал; пешниҳод = 2 × ҳадди ақал − бақия",
            ["peak_text"] = "Соати авҷ: {0}, даромад {1}.",
            ["peak_formula"] = "Ҷамъи фурӯш аз рӯи соати маҳаллӣ (Asia/Dushanbe)",
            ["expenses_text"] = "Хароҷот дар давра: {0}.",
            ["expenses_formula"] = "Ҷамъи амалиётҳои «Хароҷот» бе бекоркардашудаҳо",
            ["baseline_mean"] = "Фурӯши миёна дар як рӯз",
            ["baseline_std"] = "Инҳирофи стандартӣ (σ)",
            ["anomaly_insufficient"] = "Барои ёфтани ҳолатҳои ғайриоддӣ таърих кам аст: камаш {0} рӯзи фурӯш лозим, ҳоло {1}.",
            ["anomaly_none"] = "Дар 7 рӯзи охир рӯзи ғайриоддӣ нест. Фурӯши муқаррарӣ — тақрибан {0} дар як рӯз.",
            ["anomaly_text"] = "Рӯзҳои ғайриоддӣ дар 7 рӯзи охир: {0} (одатан тақрибан {1} дар як рӯз).",
            ["anomaly_formula"] = "Асос — {0} рӯз пеш аз ҳафтаи санҷишӣ; ғайриоддӣ: |фурӯши рӯз − миёна| ≥ {1} × σ",
            ["forecast_formula"] = "Талабот = фурӯхташуда (бе баргардонидан) / рӯзҳо (то {0}); кифоя мекунад = бақия / талабот. Маҳдудиятҳо: камаш {1} рӯзи таърих; аксияҳо, мавсим ва идҳо ба ҳисоб гирифта намешаванд",
            ["forecast_insufficient"] = "Барои пешгӯӣ маълумот кам аст: камаш {0} рӯзи таърихи фурӯш лозим, ҳоло {1}.",
            ["forecast_row"] = "{0} ({1}/рӯз)",
            ["forecast_text"] = "Аз ҳама зудтар «{0}» тамом мешавад — тақрибан пас аз {1} рӯз аз рӯи талаботи {2} рӯзи охир. Пешгӯӣ худаш чизе фармоиш намедиҳад.",
        },
        [Languages.English] = new()
        {
            ["unknown"] = "I only answer questions about sales, debts, profit, products, stock, peak hours, expenses, anomalies and demand forecast. Try one of the examples.",
            ["sales_total"] = "Revenue",
            ["sales_count"] = "Receipts",
            ["avg_check"] = "Average receipt",
            ["sales_text"] = "Sales: {0}, receipts: {1}, average receipt: {2}.",
            ["sales_formula"] = "Revenue = completed sales − returns; average receipt = revenue / number of receipts",
            ["debt_total"] = "Total debt",
            ["debt_text"] = "Customers owe {0} ({1} debtors). Overdue more than 90 days: {2}.",
            ["debt_formula"] = "Debt = sum of positive customer balances; age counts from the oldest unpaid issue",
            ["no_debtors"] = "No debtors.",
            ["top_debtors_text"] = "Top {0} debtors, {1} in total.",
            ["no_access"] = "This report is not available for your role or plan.",
            ["net_revenue"] = "Net revenue",
            ["expenses"] = "Expenses",
            ["gross_profit"] = "Gross profit",
            ["net_profit"] = "Net profit",
            ["profit_text"] = "Net profit: {0} on net revenue of {1}.",
            ["profit_unreliable"] = "Not enough data: cost is not confirmed for some products (revenue {0}). Record goods receipts with purchase prices.",
            ["no_data"] = "Not enough data for the selected period.",
            ["top_products_text"] = "Best seller: {0} — {1}.",
            ["abc_formula"] = "ABC: product share of revenue; A — up to 80%, B — up to 95%, C — the rest",
            ["no_low_stock"] = "No products below minimum stock.",
            ["low_stock_text"] = "Below minimum: {0} products. I can prepare a purchase order draft — it is created only after you confirm.",
            ["low_stock_formula"] = "Stock ≤ minimum stock; suggestion = 2 × minimum − stock",
            ["peak_text"] = "Peak hour: {0}, revenue {1}.",
            ["peak_formula"] = "Sales total per local hour (Asia/Dushanbe)",
            ["expenses_text"] = "Expenses for the period: {0}.",
            ["expenses_formula"] = "Sum of non-cancelled Expense operations, by category",
            ["baseline_mean"] = "Average sales per day",
            ["baseline_std"] = "Standard deviation (σ)",
            ["anomaly_insufficient"] = "Not enough history to detect anomalies: at least {0} days with sales are needed, currently {1}.",
            ["anomaly_none"] = "No unusual days in the last 7 days. Typical sales are about {0} per day.",
            ["anomaly_text"] = "Unusual days in the last 7 days: {0} (typically about {1} per day). Check them in the daily report.",
            ["anomaly_formula"] = "Baseline: {0} days before the checked week; anomaly: |day sales − mean| ≥ {1} × σ",
            ["forecast_formula"] = "Demand = units sold (net of returns) / days in window (up to {0}); days of cover = stock / demand. Limits: needs at least {1} days of history; promotions, seasonality and holidays are not modelled; this is an estimate, not a promise",
            ["forecast_insufficient"] = "Not enough data for a forecast: at least {0} days of sales history are needed, currently {1}.",
            ["forecast_row"] = "{0} ({1}/day)",
            ["forecast_text"] = "\"{0}\" will run out first — in about {1} days at the demand of the last {2} days. The forecast never orders anything by itself.",
        },
        [Languages.Uzbek] = new()
        {
            ["unknown"] = "Men faqat savdo, qarzlar, foyda, tovarlar, qoldiq, savdo soatlari, xarajatlar, g'ayrioddiy kunlar va talab prognozi haqidagi savollarga javob beraman.",
            ["sales_total"] = "Tushum",
            ["sales_count"] = "Cheklar",
            ["avg_check"] = "O'rtacha chek",
            ["sales_text"] = "Savdo: {0}, cheklar: {1}, o'rtacha chek: {2}.",
            ["sales_formula"] = "Tushum = o'tkazilgan savdo − qaytarishlar; o'rtacha chek = tushum / cheklar soni",
            ["debt_total"] = "Jami qarz",
            ["debt_text"] = "Xaridorlar {0} qarzdor ({1} nafar). 90 kundan ortiq: {2}.",
            ["debt_formula"] = "Qarz = xaridorlarning musbat balanslari yig'indisi",
            ["no_debtors"] = "Qarzdorlar yo'q.",
            ["top_debtors_text"] = "Top-{0} qarzdor, jami {1}.",
            ["no_access"] = "Bu hisobot sizning rolingiz yoki tarifingiz uchun mavjud emas.",
            ["net_revenue"] = "Sof tushum",
            ["expenses"] = "Xarajatlar",
            ["gross_profit"] = "Yalpi foyda",
            ["net_profit"] = "Sof foyda",
            ["profit_text"] = "Sof foyda: {0}, sof tushum {1}.",
            ["profit_unreliable"] = "Ma'lumot yetarli emas: ayrim tovarlarning tannarxi tasdiqlanmagan (tushum {0}).",
            ["no_data"] = "Tanlangan davr uchun ma'lumot yetarli emas.",
            ["top_products_text"] = "Savdo yetakchisi: {0} — {1}.",
            ["abc_formula"] = "ABC: tovarning tushumdagi ulushi; A — 80% gacha, B — 95% gacha, C — qolgani",
            ["no_low_stock"] = "Minimal qoldiqdan kam tovar yo'q.",
            ["low_stock_text"] = "Minimaldan kam: {0} ta tovar. Buyurtma qoralamasini tayyorlashim mumkin — u faqat siz tasdiqlaganingizdan keyin yaratiladi.",
            ["low_stock_formula"] = "Qoldiq ≤ minimal qoldiq; taklif = 2 × minimum − qoldiq",
            ["peak_text"] = "Eng faol soat: {0}, tushum {1}.",
            ["peak_formula"] = "Mahalliy soat bo'yicha savdo yig'indisi (Asia/Dushanbe)",
            ["expenses_text"] = "Davr xarajatlari: {0}.",
            ["expenses_formula"] = "Bekor qilinmagan «Xarajat» operatsiyalari yig'indisi, toifalar bo'yicha",
            ["baseline_mean"] = "Kunlik o'rtacha savdo",
            ["baseline_std"] = "Standart og'ish (σ)",
            ["anomaly_insufficient"] = "G'ayrioddiy kunlarni topish uchun tarix yetarli emas: kamida {0} savdo kuni kerak, hozir {1}.",
            ["anomaly_none"] = "Oxirgi 7 kunda g'ayrioddiy kun yo'q. Odatdagi savdo — kuniga taxminan {0}.",
            ["anomaly_text"] = "Oxirgi 7 kundagi g'ayrioddiy kunlar: {0} (odatda kuniga taxminan {1}).",
            ["anomaly_formula"] = "Asos — tekshirilayotgan haftadan oldingi {0} kun; g'ayrioddiy: |kun savdosi − o'rtacha| ≥ {1} × σ",
            ["forecast_formula"] = "Talab = sotilgan (qaytarishsiz) / oynadagi kunlar ({0} gacha); yetadi = qoldiq / talab. Cheklovlar: kamida {1} kunlik tarix kerak; aksiyalar, mavsum va bayramlar hisobga olinmaydi",
            ["forecast_insufficient"] = "Prognoz uchun ma'lumot yetarli emas: kamida {0} kunlik savdo tarixi kerak, hozir {1}.",
            ["forecast_row"] = "{0} ({1}/kun)",
            ["forecast_text"] = "Eng tez «{0}» tugaydi — oxirgi {2} kunlik talab bo'yicha taxminan {1} kunda. Prognoz o'zi hech narsa buyurtma qilmaydi.",
        },
    };

    public IReadOnlyList<string> Suggestions => lang switch
    {
        Languages.Tajik => ["Фурӯши имрӯза чанд аст?", "Кӣ бештар қарздор аст?", "Кадом мол тамом мешавад?", "Пешгӯии талабот"],
        Languages.English => ["How much did we sell today?", "Who owes the most?", "Which products are running low?", "Demand forecast"],
        Languages.Uzbek => ["Bugun qancha savdo bo'ldi?", "Kim ko'proq qarzdor?", "Qaysi tovarlar tugayapti?", "Talab prognozi"],
        _ => ["Сколько продали сегодня?", "Кто больше всего должен?", "Какие товары заканчиваются?", "Прогноз спроса"],
    };

    public static IEnumerable<string> Keys(string lang) => All[lang].Keys;

    public string this[string key] =>
        All.TryGetValue(lang, out var dict) && dict.TryGetValue(key, out var value) ? value : All[Languages.Russian][key];
}
