using System.Security.Cryptography;
using System.Text;
using HisobNavo.Domain.Common;

namespace HisobNavo.Domain.Platform;

/// <summary>
/// Read-only credential for the partner API, scoped to one shop. Only the SHA-256 hash of the secret
/// is stored; the plaintext is shown to the owner once at creation. A revoked key can never be reactivated.
/// </summary>
public sealed class PartnerApiKey : Entity, ITenantEntity
{
    public const string SecretPrefix = "hn_";
    public const int NameMaxLength = 80;
    public const int MaxActivePerShop = 5;

    /// <summary>LastUsedAt is refreshed at most this often to avoid a write on every partner request.</summary>
    public static readonly TimeSpan UsageWriteInterval = TimeSpan.FromMinutes(1);

    private PartnerApiKey() { }

    private PartnerApiKey(Guid shopId, Guid createdBy, string name, string prefix, string keyHash, DateTimeOffset now)
    {
        ShopId = shopId;
        CreatedBy = createdBy;
        Name = Guard.Required(name, ErrorCodes.NameRequired, NameMaxLength);
        Prefix = prefix;
        KeyHash = keyHash;
        CreatedAt = now;
    }

    public Guid ShopId { get; private set; }
    public string Name { get; private set; } = string.Empty;

    /// <summary>First characters of the secret, shown in the UI so the owner can tell keys apart.</summary>
    public string Prefix { get; private set; } = string.Empty;

    public string KeyHash { get; private set; } = string.Empty;
    public Guid CreatedBy { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset? LastUsedAt { get; private set; }
    public DateTimeOffset? RevokedAt { get; private set; }

    public bool IsActive => RevokedAt is null;

    /// <summary>Creates a key and returns the plaintext secret, which is not stored anywhere.</summary>
    public static (PartnerApiKey Key, string Secret) Issue(Guid shopId, Guid createdBy, string name, DateTimeOffset now)
    {
        var secret = SecretPrefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var key = new PartnerApiKey(shopId, createdBy, name, secret[..(SecretPrefix.Length + 8)], Hash(secret), now);
        return (key, secret);
    }

    public static string Hash(string secret) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));

    /// <summary>Cheap shape check before touching the database.</summary>
    public static bool LooksValid(string? secret) =>
        secret is { Length: 67 } && secret.StartsWith(SecretPrefix, StringComparison.Ordinal) && !secret.AsSpan(SecretPrefix.Length).ContainsAnyExcept("0123456789abcdef".AsSpan());

    /// <returns>True if LastUsedAt changed and should be persisted.</returns>
    public bool MarkUsed(DateTimeOffset now)
    {
        if (LastUsedAt is { } last && now - last < UsageWriteInterval)
        {
            return false;
        }

        LastUsedAt = now;
        return true;
    }

    public void Revoke(DateTimeOffset now)
    {
        if (RevokedAt is not null)
        {
            throw DomainException.Conflict(ErrorCodes.ApiKeyRevoked);
        }

        RevokedAt = now;
    }
}
