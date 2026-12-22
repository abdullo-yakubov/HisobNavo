namespace HisobNavo.Contracts.Auth;

public sealed record RegisterRequest(string ShopName, string? ShopAddress, string FullName, string Phone, string Password, string Language);

public sealed record LoginRequest(string Phone, string Password, Guid? ShopId);

public sealed record RefreshRequest(string RefreshToken);

public sealed record TokenResponse(string AccessToken, DateTimeOffset AccessTokenExpiresAt, string RefreshToken, DateTimeOffset RefreshTokenExpiresAt);

public sealed record MeResponse(
    Guid UserId,
    string FullName,
    string Phone,
    string Language,
    Guid ShopId,
    string ShopName,
    string Role,
    IReadOnlyList<string> Permissions,
    string Plan,
    IReadOnlyList<string> Features,
    IReadOnlyList<Guid> BranchIds,
    string TimeZoneId,
    bool AssistantEnabled,
    bool IsPlatformAdmin);

public sealed record ShopChoice(Guid ShopId, string ShopName, string Role);

public sealed record ChangePasswordRequest(string CurrentPassword, string NewPassword);

public sealed record LogoutRequest(string RefreshToken);
