using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Components;

namespace HisobNavo.Web.Services;

/// <summary>Error parsed from an RFC 7807 ProblemDetails response (extension "code").</summary>
public sealed class ApiException(int status, string code, string? title, JsonElement? details) : Exception(title ?? code)
{
    public int Status { get; } = status;

    public string Code { get; } = code;

    public JsonElement? Details { get; } = details;

    public bool IsNetwork => Status == 0;

    public bool NeedsConfirmation => Status == 422;

    public string? Detail(string name) =>
        Details is { ValueKind: JsonValueKind.Object } d && d.TryGetProperty(name, out var v)
            ? v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText()
            : null;
}

/// <summary>
/// Typed HTTP client for /api/v1: bearer auth, single-flight token refresh on 401,
/// Idempotency-Key header for money-changing commands, ProblemDetails parsing.
/// </summary>
public sealed class ApiClient(HttpClient http, TokenStore tokens, NavigationManager nav)
{
    private const string Prefix = "api/v1/";
    private static readonly SemaphoreSlim RefreshLock = new(1, 1);

    public event Action? SessionExpired;

    public Task<T> GetAsync<T>(string url, CancellationToken ct = default) =>
        SendAsync<T>(() => new HttpRequestMessage(HttpMethod.Get, Prefix + url), ct)!;

    /// <summary>GET that maps 204/404 to null (e.g. current shift, barcode lookup).</summary>
    public async Task<T?> GetOrDefaultAsync<T>(string url, CancellationToken ct = default) where T : class
    {
        try
        {
            return await SendAsync<T>(() => new HttpRequestMessage(HttpMethod.Get, Prefix + url), ct);
        }
        catch (ApiException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    public Task<T> PostAsync<T>(string url, object? body, Guid? idempotencyKey = null, CancellationToken ct = default) =>
        SendAsync<T>(() => Build(HttpMethod.Post, url, body, idempotencyKey), ct)!;

    public Task PostAsync(string url, object? body = null, Guid? idempotencyKey = null, CancellationToken ct = default) =>
        SendAsync<object>(() => Build(HttpMethod.Post, url, body, idempotencyKey), ct);

    public Task<T> PutAsync<T>(string url, object body, CancellationToken ct = default) =>
        SendAsync<T>(() => Build(HttpMethod.Put, url, body, null), ct)!;

    public Task PutAsync(string url, object body, CancellationToken ct = default) =>
        SendAsync<object>(() => Build(HttpMethod.Put, url, body, null), ct);

    private const string XlsxContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

    public async Task<byte[]> GetBytesAsync(string url, CancellationToken ct = default)
    {
        using var response = await SendRawAsync(() => new HttpRequestMessage(HttpMethod.Get, Prefix + url), true, ct);
        await EnsureSuccessAsync(response, ct);
        return await response.Content.ReadAsByteArrayAsync(ct);
    }

    public Task DeleteAsync(string url, CancellationToken ct = default) =>
        SendAsync<object>(() => new HttpRequestMessage(HttpMethod.Delete, Prefix + url), ct);

    public Task<T> UploadAsync<T>(string url, byte[] content, string fileName, string contentType = XlsxContentType, CancellationToken ct = default) =>
        SendAsync<T>(() =>
        {
            var form = new MultipartFormDataContent();
            var file = new ByteArrayContent(content);
            file.Headers.ContentType = new MediaTypeHeaderValue(contentType);
            form.Add(file, "file", fileName);
            return new HttpRequestMessage(HttpMethod.Post, Prefix + url) { Content = form };
        }, ct)!;

    /// <summary>Anonymous auth calls (login/register/refresh) bypass the refresh loop.</summary>
    public async Task<T> AnonymousPostAsync<T>(string url, object body, CancellationToken ct = default)
    {
        using var response = await SendRawAsync(() => Build(HttpMethod.Post, url, body, null), false, ct);
        await EnsureSuccessAsync(response, ct);
        return (await response.Content.ReadFromJsonAsync<T>(Json.Options, ct))!;
    }

    private static HttpRequestMessage Build(HttpMethod method, string url, object? body, Guid? idempotencyKey)
    {
        var request = new HttpRequestMessage(method, Prefix + url);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType(), options: Json.Options);
        }

        if (idempotencyKey is { } key)
        {
            request.Headers.Add(Headers.IdempotencyKey, key.ToString());
        }

        return request;
    }

    private async Task<T?> SendAsync<T>(Func<HttpRequestMessage> factory, CancellationToken ct)
    {
        using var response = await SendRawAsync(factory, true, ct);
        await EnsureSuccessAsync(response, ct);
        if (response.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.Accepted || typeof(T) == typeof(object))
        {
            return default;
        }

        return await response.Content.ReadFromJsonAsync<T>(Json.Options, ct);
    }

    private async Task<HttpResponseMessage> SendRawAsync(Func<HttpRequestMessage> factory, bool authenticated, CancellationToken ct)
    {
        try
        {
            var current = authenticated ? await tokens.GetAsync() : null;
            var response = await http.SendAsync(WithAuth(factory(), current), ct);
            if (!authenticated || response.StatusCode != HttpStatusCode.Unauthorized || current is null)
            {
                return response;
            }

            response.Dispose();
            var refreshed = await RefreshAsync(current, ct);
            if (refreshed is null)
            {
                await ExpireAsync();
                throw new ApiException(401, "session_expired", null, null);
            }

            return await http.SendAsync(WithAuth(factory(), refreshed), ct);
        }
        catch (HttpRequestException)
        {
            throw new ApiException(0, "network_error", null, null);
        }
    }

    private static HttpRequestMessage WithAuth(HttpRequestMessage request, TokenResponse? token)
    {
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.AccessToken);
        }

        return request;
    }

    private async Task<TokenResponse?> RefreshAsync(TokenResponse used, CancellationToken ct)
    {
        await RefreshLock.WaitAsync(ct);
        try
        {
            var latest = await tokens.GetAsync();
            if (latest is null)
            {
                return null;
            }

            if (latest.AccessToken != used.AccessToken)
            {
                return latest; // another request already refreshed
            }

            using var response = await http.PostAsJsonAsync(Prefix + "auth/refresh", new RefreshRequest(latest.RefreshToken), Json.Options, ct);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var fresh = await response.Content.ReadFromJsonAsync<TokenResponse>(Json.Options, ct);
            if (fresh is not null)
            {
                await tokens.SetAsync(fresh);
            }

            return fresh;
        }
        finally
        {
            RefreshLock.Release();
        }
    }

    private async Task ExpireAsync()
    {
        await tokens.ClearAsync();
        SessionExpired?.Invoke();
        nav.NavigateTo("login");
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var status = (int)response.StatusCode;
        string code = status switch { 401 => "unauthorized", 403 => "forbidden", 404 => "not_found", 429 => "rate_limited", _ => "server_error" };
        string? title = null;
        JsonElement? details = null;
        try
        {
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Json.Options, ct);
            if (problem.ValueKind == JsonValueKind.Object)
            {
                if (problem.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String)
                {
                    code = c.GetString()!;
                }

                if (problem.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String)
                {
                    title = t.GetString();
                }

                if (problem.TryGetProperty("details", out var d))
                {
                    details = d.Clone();
                }
            }
        }
        catch (JsonException)
        {
            // Non-JSON error body; keep defaults.
        }
        catch (NotSupportedException)
        {
            // Missing content type.
        }

        throw new ApiException(status, code, title, details);
    }
}
