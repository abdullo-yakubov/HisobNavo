namespace HisobNavo.Web.Services;

/// <summary>
/// Built-in knowledge base (V6). Texts live in <see cref="UiTexts"/> as <c>help.{id}.title</c> / <c>help.{id}.body</c>
/// so they are localized and covered by the dictionary tests; this list only fixes the order and icons.
/// </summary>
public static class HelpArticles
{
    public sealed record Article(string Id, string Icon)
    {
        public string TitleKey => $"help.{Id}.title";

        public string BodyKey => $"help.{Id}.body";
    }

    public static readonly IReadOnlyList<Article> All =
    [
        new("start", "🚀"),
        new("debts", "📒"),
        new("pos", "🛒"),
        new("stock", "📦"),
        new("reports", "📊"),
        new("telegram", "✈"),
        new("offline", "📶"),
        new("roles", "👥"),
    ];

    /// <summary>Case-insensitive search over the localized title and body; an empty query returns everything.</summary>
    public static IReadOnlyList<Article> Search(string language, string? query)
    {
        var q = query?.Trim();
        if (string.IsNullOrEmpty(q))
        {
            return All;
        }

        return All
            .Where(a => UiTexts.Get(language, a.TitleKey).Contains(q, StringComparison.CurrentCultureIgnoreCase)
                        || UiTexts.Get(language, a.BodyKey).Contains(q, StringComparison.CurrentCultureIgnoreCase))
            .ToList();
    }
}
