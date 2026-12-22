using System.Security.Claims;
using System.Text;
using HisobNavo.Application.Abstractions;
using HisobNavo.Domain.Identity;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace HisobNavo.Api.Auth;

public sealed class JwtOptions
{
    public const string Section = "Jwt";

    public string Issuer { get; set; } = "hisobnavo";
    public string Audience { get; set; } = "hisobnavo";

    /// <summary>HMAC key (min 32 bytes). Supplied via user-secrets / environment only.</summary>
    public string SigningKey { get; set; } = string.Empty;

    public int AccessTokenMinutes { get; set; } = 15;

    public SymmetricSecurityKey Key()
    {
        var bytes = Encoding.UTF8.GetBytes(SigningKey);
        if (bytes.Length < 32)
        {
            throw new InvalidOperationException("Jwt:SigningKey must be configured (at least 32 bytes) via user-secrets or environment.");
        }

        return new SymmetricSecurityKey(bytes);
    }
}

public static class AppClaims
{
    public const string ShopId = "shop_id";
    public const string Role = "role";
    public const string Branches = "branches";
}

public sealed class JwtTokenService(IOptions<JwtOptions> options, IClock clock) : ITokenService
{
    private readonly JsonWebTokenHandler _handler = new();

    public (string Token, DateTimeOffset ExpiresAt) CreateAccessToken(User user, ShopMember member)
    {
        var o = options.Value;
        var now = clock.UtcNow;
        var expires = now.AddMinutes(o.AccessTokenMinutes);
        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = o.Issuer,
            Audience = o.Audience,
            IssuedAt = now.UtcDateTime,
            NotBefore = now.UtcDateTime,
            Expires = expires.UtcDateTime,
            SigningCredentials = new SigningCredentials(o.Key(), SecurityAlgorithms.HmacSha256),
            Subject = new ClaimsIdentity(
            [
                new Claim(JwtRegisteredClaimNames.Sub, user.Id.ToString()),
                new Claim(JwtRegisteredClaimNames.Jti, Guid.CreateVersion7().ToString()),
                new Claim(AppClaims.ShopId, member.ShopId.ToString()),
                new Claim(AppClaims.Role, member.Role.ToString()),
                new Claim(AppClaims.Branches, string.Join(',', member.BranchIds)),
            ]),
        };
        return (_handler.CreateToken(descriptor), expires);
    }
}
