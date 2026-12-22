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
        AssistantIntents.TopProducts, AssistantIntents.LowStock, AssistantIntents.PeakHours, AssistantIntents.Expenses,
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
        (AssistantIntents.TopDebtors, ["кто должен", "должник", "қарздор", "debtor", "qarzdor", "who owes"]),
        (AssistantIntents.DebtSummary, ["долг", "қарз", "debt", "qarz", "насия", "nasiya"]),
        (AssistantIntents.Profit, ["прибыл", "фойда", "profit", "foyda", "маржа", "margin"]),
        (AssistantIntents.LowStock, ["заканчива", "остат", "закуп", "заказ", "тамом", "low stock", "reorder", "restock", "qoldiq", "бақия"]),
        (AssistantIntents.TopProducts, ["топ товар", "лучш", "продаваем", "беҳтарин", "top product", "best sell", "abc", "eng ko'p"]),
        (AssistantIntents.PeakHours, ["час", "соат", "hour", "peak", "пик", "vaqt"]),
        (AssistantIntents.Expenses, ["расход", "харољот", "хароҷот", "expense", "xarajat"]),
        (AssistantIntents.SalesSummary, ["продаж", "выручк", "фурӯш", "sales", "revenue", "savdo", "чек"]),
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
            ["unknown"] = "Я отвечаю только на вопросы о продажах, долгах, прибыли, товарах, остатках, часах продаж и расходах. Попробуйте один из примеров.",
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
        },
        [Languages.Tajik] = new()
        {
            ["unknown"] = "Ман танҳо ба саволҳо оид ба фурӯш, қарзҳо, фойда, мол, бақия, соатҳо ва хароҷот ҷавоб медиҳам.",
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
        },
    };

    public IReadOnlyList<string> Suggestions => lang == Languages.Tajik
        ? ["Фурӯши имрӯза чанд аст?", "Кӣ бештар қарздор аст?", "Кадом мол тамом мешавад?"]
        : ["Сколько продали сегодня?", "Кто больше всего должен?", "Какие товары заканчиваются?"];

    public string this[string key] =>
        All.TryGetValue(lang, out var dict) && dict.TryGetValue(key, out var value) ? value : All[Languages.Russian][key];
}
