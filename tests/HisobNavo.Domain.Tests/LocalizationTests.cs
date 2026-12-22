using System.Text.RegularExpressions;
using HisobNavo.Application.Common;
using HisobNavo.Web.Services;

namespace HisobNavo.Domain.Tests;

public partial class LocalizationTests
{
    [Fact]
    public void Ui_dictionary_has_all_four_languages_for_every_key()
    {
        var empty = UiTexts.Entries
            .Where(e => string.IsNullOrWhiteSpace(e.Value.Tg) || string.IsNullOrWhiteSpace(e.Value.Ru)
                        || string.IsNullOrWhiteSpace(e.Value.En) || string.IsNullOrWhiteSpace(e.Value.Uz))
            .Select(e => e.Key)
            .ToList();

        Assert.Empty(empty);
    }

    [Fact]
    public void Every_literal_key_used_in_razor_exists_in_dictionary()
    {
        var webRoot = Path.Combine(FindRepoRoot(), "src", "HisobNavo.Web");
        var used = Directory.EnumerateFiles(webRoot, "*.*", SearchOption.AllDirectories)
            .Where(f => (f.EndsWith(".razor", StringComparison.Ordinal) || f.EndsWith(".cs", StringComparison.Ordinal))
                        && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                        && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .SelectMany(f => LiteralKey().Matches(File.ReadAllText(f)).Select(m => (File: Path.GetFileName(f), Key: m.Groups[1].Value)))
            .ToList();

        // Guard against a vacuous pass (wrong path or broken regex).
        Assert.True(used.Count > 200, $"Only {used.Count} T(\"...\") usages found under {webRoot}");

        var missing = used
            .Where(x => !UiTexts.Entries.ContainsKey(x.Key))
            .Select(x => $"{x.File}: {x.Key}")
            .Distinct()
            .ToList();

        Assert.Empty(missing);
    }

    [Theory]
    [InlineData("unit.", new[] { "pcs", "kg", "g", "l", "m", "pack", "box", "days" })]
    [InlineData("role.", new[] { "Owner", "Manager", "Seller", "Stockkeeper", "Accountant" })]
    [InlineData("role.hint.", new[] { "Manager", "Seller", "Stockkeeper", "Accountant" })]
    [InlineData("acc.kind.", new[] { "Cash", "Bank", "Wallet" })]
    [InlineData("pm.kind.", new[] { "Commission", "TaxWithholding", "Other" })]
    [InlineData("ntf.status.", new[] { "Pending", "Sent", "Failed", "Dead", "Skipped" })]
    [InlineData("ntf.type.", new[] { "OperationCreated", "Reminder", "LinkConfirmed", "LowStock", "ShiftDiscrepancy" })]
    [InlineData("bill.status.", new[] { "Active", "PastDue", "Cancelled", "Pending", "Paid" })]
    [InlineData("feature.", new[] { "Debts", "Pos", "Telegram", "Inventory", "Suppliers", "AdvancedReports", "MultiBranch", "Assistant", "Export", "Import", "Offline", "PartnerApi" })]
    [InlineData("inv.kind.", new[] { "WriteOff", "InventoryCount", "SupplierReturn", "Opening" })]
    [InlineData("inv.mv.", new[] { "Receipt", "Sale", "SaleReturn", "WriteOff", "InventoryAdjustment", "TransferOut", "TransferIn", "SupplierReturn", "Opening" })]
    [InlineData("inv.ts.", new[] { "Sent", "Received" })]
    [InlineData("inv.tab.", new[] { "stock", "receipt", "document", "transfer", "journal", "movements", "expiring" })]
    [InlineData("po.status.", new[] { "Draft", "Confirmed", "PartiallyReceived", "Received", "Cancelled" })]
    [InlineData("rep.tab.", new[] { "pnl", "aging", "daily", "abc", "hourly", "staff", "methods", "accounts" })]
    [InlineData("rep.period.", new[] { "today", "week", "month", "prev_month", "custom" })]
    [InlineData("data.kind.", new[] { "customers", "operations", "products", "stock" })]
    [InlineData("sync.type.", new[] { "operation.create", "sale.create", "customer.create", "expense.create" })]
    [InlineData("sync.status.", new[] { "Pending", "Syncing", "Synced", "Failed", "Conflict" })]
    [InlineData("op.", new[] { "OpeningBalance", "DebtIssue", "DebtRepayment", "Sale", "SaleReturn", "CashIn", "CashOut", "Expense", "SupplierPurchase", "SupplierPayment", "SupplierReturn", "AccountTransferOut", "AccountTransferIn", "Reversal" })]
    [InlineData("onb.", new[] { "shop_profile", "first_customer", "first_operation", "first_product", "invite_member", "telegram_link", "deduction_rule" })]
    [InlineData("products.price_kind.", new[] { "Sale", "Purchase" })]
    [InlineData("pk.status.", new[] { "Active", "Revoked" })]
    public void Dynamic_key_families_are_complete(string prefix, string[] values)
    {
        var missing = values.Select(v => prefix + v).Where(k => !UiTexts.Entries.ContainsKey(k)).ToList();
        Assert.Empty(missing);
    }

    [Fact]
    public void Credit_reason_codes_and_grades_are_translated()
    {
        var reasons = typeof(HisobNavo.Domain.Ledger.CreditScoring.ReasonCodes)
            .GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            .Select(f => (string)f.GetRawConstantValue()!)
            .ToList();
        Assert.NotEmpty(reasons);
        var missing = reasons.Select(r => "credit.reason." + r).Where(k => !UiTexts.Entries.ContainsKey(k)).ToList();
        Assert.Empty(missing);
    }

    public static TheoryData<string, Type> EnumFamilies => new()
    {
        { "role.", typeof(HisobNavo.Domain.Identity.ShopRole) },
        { "role.hint.", typeof(HisobNavo.Domain.Identity.ShopRole) },
        { "acc.kind.", typeof(HisobNavo.Domain.Ledger.MoneyAccountKind) },
        { "pm.kind.", typeof(HisobNavo.Domain.Ledger.DeductionKind) },
        { "op.", typeof(HisobNavo.Domain.Ledger.OperationType) },
        { "ntf.status.", typeof(HisobNavo.Domain.Notifications.NotificationStatus) },
        { "ntf.type.", typeof(HisobNavo.Domain.Notifications.NotificationType) },
        { "bill.status.", typeof(HisobNavo.Domain.Platform.SubscriptionStatus) },
        { "bill.status.", typeof(HisobNavo.Domain.Platform.InvoiceStatus) },
        { "feature.", typeof(HisobNavo.Domain.Platform.PlanFeature) },
        { "sync.status.", typeof(HisobNavo.Domain.Platform.SyncStatus) },
        { "inv.kind.", typeof(HisobNavo.Domain.Inventory.StockDocumentKind) },
        { "inv.mv.", typeof(HisobNavo.Domain.Inventory.StockMovementType) },
        { "inv.ts.", typeof(HisobNavo.Domain.Inventory.StockTransferStatus) },
        { "po.status.", typeof(HisobNavo.Domain.Inventory.PurchaseOrderStatus) },
        { "products.price_kind.", typeof(HisobNavo.Domain.Inventory.PriceKind) },
        { "sp.status.", typeof(HisobNavo.Domain.Platform.SupportTicketStatus) },
    };

    /// <summary>Adding an enum member without translations must fail the build pipeline.</summary>
    [Theory]
    [MemberData(nameof(EnumFamilies))]
    public void Enum_backed_key_families_are_complete(string prefix, Type enumType)
    {
        var missing = Enum.GetNames(enumType).Select(n => prefix + n).Where(k => !UiTexts.Entries.ContainsKey(k)).ToList();
        Assert.Empty(missing);
    }

    [Fact]
    public void Error_falls_back_to_generic_text_with_code()
    {
        Assert.Contains("some_unknown_code", UiTexts.Error("ru", "some_unknown_code"), StringComparison.Ordinal);
        Assert.Equal(UiTexts.Get("en", "err.invoice_not_found"), UiTexts.Error("en", "invoice_not_found"));
    }

    [Fact]
    public void Bot_texts_have_same_keys_in_all_languages()
    {
        var reference = BotTexts.All["tg"].Keys.ToHashSet();
        Assert.Equal(4, BotTexts.All.Count);
        foreach (var (lang, texts) in BotTexts.All)
        {
            Assert.True(reference.SetEquals(texts.Keys), $"Language '{lang}' keys differ from 'tg'");
            Assert.DoesNotContain(texts, t => string.IsNullOrWhiteSpace(t.Value));
        }
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "HisobNavo.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found");
    }

    [GeneratedRegex("""\bT\("([A-Za-z0-9_]+(?:\.[A-Za-z0-9_]+)+)"\)""")]
    private static partial Regex LiteralKey();
}
