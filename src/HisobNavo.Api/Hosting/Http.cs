namespace HisobNavo.Api.Hosting;

public static class Http
{
    public const string IdempotencyHeader = "Idempotency-Key";

    /// <summary>Reads the Idempotency-Key header. Missing/invalid → Guid.Empty, which services reject with idempotency_key_required.</summary>
    public static Guid IdempotencyKey(this HttpRequest request) =>
        Guid.TryParse(request.Headers[IdempotencyHeader].ToString(), out var key) ? key : Guid.Empty;

    /// <summary>201 on first execution, 200 on idempotent replay.</summary>
    public static IResult CreatedOrOk<T>((T Value, bool Created) result, Func<T, string> location) =>
        result.Created ? TypedResults.Created(location(result.Value), result.Value) : TypedResults.Ok(result.Value);
}
