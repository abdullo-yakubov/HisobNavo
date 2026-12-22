using System.Globalization;

namespace HisobNavo.Web.Services;

/// <summary>
/// Display formatting. Money: "1 234,50 сомони" (NBSP group separator, comma decimals).
/// Dates are stored in UTC and shown in Asia/Dushanbe (UTC+05:00, no DST).
/// </summary>
public static class Fmt
{
    public const decimal MaxAmount = 1_000_000m;
    public static readonly TimeSpan DushanbeOffset = TimeSpan.FromHours(5);

    private static readonly NumberFormatInfo Number = new()
    {
        NumberDecimalSeparator = ",",
        NumberGroupSeparator = "\u00A0",
        NumberGroupSizes = [3],
        NegativeSign = "−",
    };

    public static string Currency(string language) => language switch
    {
        "ru" => "сомони",
        "en" => "TJS",
        "uz" => "somoni",
        _ => "сомонӣ",
    };

    public static string Amount(decimal value) => value.ToString("#,0.00", Number);

    public static string Money(decimal value, string language) => $"{Amount(value)}\u00A0{Currency(language)}";

    public static string Qty(decimal value) => value == decimal.Truncate(value) ? value.ToString("#,0", Number) : value.ToString("#,0.###", Number);

    public static string Percent(decimal rate) => (rate * 100m).ToString("0.##", Number) + "%";

    public static DateTimeOffset Local(DateTimeOffset utc) => utc.ToOffset(DushanbeOffset);

    public static DateOnly Today() => DateOnly.FromDateTime(Local(DateTimeOffset.UtcNow).DateTime);

    public static string Date(DateTimeOffset? utc) => utc is { } v ? Local(v).ToString("dd.MM.yyyy", CultureInfo.InvariantCulture) : "—";

    public static string Date(DateOnly? date) => date is { } d ? d.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture) : "—";

    public static string DateTime(DateTimeOffset? utc) => utc is { } v ? Local(v).ToString("dd.MM.yyyy HH:mm", CultureInfo.InvariantCulture) : "—";

    public static string Time(DateTimeOffset utc) => Local(utc).ToString("HH:mm", CultureInfo.InvariantCulture);

    public static string Iso(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>Parses user input such as "1 234,50", "1234.5" or "1234". Returns null when invalid.</summary>
    public static decimal? ParseDecimal(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return null;
        }

        var normalized = input.Replace("\u00A0", string.Empty).Replace(" ", string.Empty).Replace(',', '.');
        return decimal.TryParse(normalized, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var v)
            ? v
            : null;
    }

    /// <summary>Validates a money amount: 0 &lt; amount ≤ 1 000 000 with at most 2 decimals (1 diram).</summary>
    public static bool IsValidAmount(decimal? amount) =>
        amount is { } a && a > 0 && a <= MaxAmount && decimal.Round(a, 2) == a;

    public static string Initials(string name)
    {
        var parts = name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length switch
        {
            0 => "?",
            1 => parts[0][..1].ToUpperInvariant(),
            _ => (parts[0][..1] + parts[1][..1]).ToUpperInvariant(),
        };
    }
}
