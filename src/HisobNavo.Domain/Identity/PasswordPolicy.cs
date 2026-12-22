using HisobNavo.Domain.Common;

namespace HisobNavo.Domain.Identity;

/// <summary>
/// Password rules (NIST SP 800-63B style): length 8–128, no composition rules, but reject values that are
/// trivially guessable — common passwords, repeated or sequential characters, and the user's own phone digits.
/// </summary>
public static class PasswordPolicy
{
    public const int MinLength = 8;
    public const int MaxLength = 128;

    /// <summary>Minimum number of distinct characters; "11112222" or "abababab" fall below it.</summary>
    public const int MinDistinctChars = 4;

    // Most frequent leaked passwords plus local patterns (shop/city words seen in Tajik and Russian leaks).
    private static readonly HashSet<string> Common = new(StringComparer.OrdinalIgnoreCase)
    {
        "password", "password1", "password123", "passw0rd", "qwerty123", "qwertyui", "qwertyuiop", "1q2w3e4r",
        "1q2w3e4r5t", "1qaz2wsx", "zaq12wsx", "asdfghjk", "iloveyou", "sunshine", "princess", "football",
        "baseball", "welcome1", "admin123", "administrator", "letmein1", "trustno1", "superman", "michael1",
        "11223344", "12341234", "12121212", "11111111", "12344321", "87654321", "123123123", "123qweasd",
        "qweasdzxc", "parol123", "dushanbe", "tajikistan", "hisobnavo", "magazin1", "magoza123",
    };

    /// <returns>An error code, or null when the password is acceptable.</returns>
    public static string? Validate(string? password, string? phone = null)
    {
        if (password is null || password.Length < MinLength || password.Length > MaxLength)
        {
            return ErrorCodes.PasswordTooShort;
        }

        if (Common.Contains(password) || password.Distinct().Count() < MinDistinctChars || IsSequence(password)
            || ContainsPhone(password, phone))
        {
            return ErrorCodes.PasswordTooWeak;
        }

        return null;
    }

    public static void Ensure(string? password, string? phone = null)
    {
        if (Validate(password, phone) is { } code)
        {
            throw new DomainException(code);
        }
    }

    /// <summary>Strictly ascending or descending by one code point, e.g. "12345678", "hgfedcba".</summary>
    private static bool IsSequence(string s)
    {
        var step = s[1] - s[0];
        if (step is not (1 or -1))
        {
            return false;
        }

        for (var i = 2; i < s.Length; i++)
        {
            if (s[i] - s[i - 1] != step)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The local part of the phone (last 7–9 digits) is the first thing an attacker tries.</summary>
    private static bool ContainsPhone(string password, string? phone)
    {
        var digits = new string((phone ?? string.Empty).Where(char.IsAsciiDigit).ToArray());
        if (digits.Length < 7)
        {
            return false;
        }

        return password.Contains(digits[^7..], StringComparison.Ordinal);
    }
}
