namespace HisobNavo.Contracts;

public sealed record PagedResult<T>(IReadOnlyList<T> Items, int Total, int Page, int PageSize);

public sealed record IdResponse(Guid Id);

/// <summary>Stable error codes returned in ProblemDetails "code" extension.</summary>
public sealed record ApiError(string Code, string? Title, IDictionary<string, object?>? Details);

public static class Headers
{
    public const string IdempotencyKey = "Idempotency-Key";
    public const string TelegramSecret = "X-Telegram-Bot-Api-Secret-Token";
    public const string DeviceId = "X-Device-Id";
}

public sealed record LookupItem(Guid Id, string Name);
