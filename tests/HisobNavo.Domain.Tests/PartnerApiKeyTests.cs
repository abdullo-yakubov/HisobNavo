using HisobNavo.Domain.Common;
using HisobNavo.Domain.Platform;

namespace HisobNavo.Domain.Tests;

public class PartnerApiKeyTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Issued_secret_is_random_and_only_its_hash_is_stored()
    {
        var (key, secret) = PartnerApiKey.Issue(Guid.NewGuid(), Guid.NewGuid(), "  Accounting  ", Now);
        var (_, other) = PartnerApiKey.Issue(Guid.NewGuid(), Guid.NewGuid(), "Other", Now);

        Assert.True(PartnerApiKey.LooksValid(secret));
        Assert.NotEqual(secret, other);
        Assert.Equal("Accounting", key.Name);
        Assert.Equal(11, key.Prefix.Length);
        Assert.StartsWith(key.Prefix, secret, StringComparison.Ordinal);
        Assert.Equal(PartnerApiKey.Hash(secret), key.KeyHash);
        Assert.Equal(64, key.KeyHash.Length);
        Assert.DoesNotContain(secret[key.Prefix.Length..], key.KeyHash, StringComparison.Ordinal);
        Assert.True(key.IsActive);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("hn_short")]
    [InlineData("xx_0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]
    [InlineData("hn_0123456789ABCDEF0123456789abcdef0123456789abcdef0123456789abcdef")]
    [InlineData("hn_0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdeg")]
    public void Malformed_secrets_are_rejected_before_lookup(string? secret) => Assert.False(PartnerApiKey.LooksValid(secret));

    [Fact]
    public void Name_is_required()
    {
        var ex = Assert.Throws<DomainException>(() => PartnerApiKey.Issue(Guid.NewGuid(), Guid.NewGuid(), " ", Now));
        Assert.Equal(ErrorCodes.NameRequired, ex.Code);
    }

    [Fact]
    public void Usage_timestamp_is_written_at_most_once_per_interval()
    {
        var (key, _) = PartnerApiKey.Issue(Guid.NewGuid(), Guid.NewGuid(), "Key", Now);
        Assert.True(key.MarkUsed(Now));
        Assert.False(key.MarkUsed(Now.AddSeconds(30)));
        Assert.True(key.MarkUsed(Now + PartnerApiKey.UsageWriteInterval));
        Assert.Equal(Now + PartnerApiKey.UsageWriteInterval, key.LastUsedAt);
    }

    [Fact]
    public void Revoked_key_cannot_be_revoked_again()
    {
        var (key, _) = PartnerApiKey.Issue(Guid.NewGuid(), Guid.NewGuid(), "Key", Now);
        key.Revoke(Now);
        Assert.False(key.IsActive);
        var ex = Assert.Throws<DomainException>(() => key.Revoke(Now.AddMinutes(1)));
        Assert.Equal(ErrorCodes.ApiKeyRevoked, ex.Code);
        Assert.Equal(Now, key.RevokedAt);
    }

    [Theory]
    [InlineData(PlanCode.Free, false)]
    [InlineData(PlanCode.Pro, false)]
    [InlineData(PlanCode.Business, true)]
    [InlineData(PlanCode.Pilot, true)]
    public void Partner_api_is_a_business_feature(PlanCode plan, bool expected) =>
        Assert.Equal(expected, PlanCatalog.Get(plan).Features.Contains(PlanFeature.PartnerApi));
}
