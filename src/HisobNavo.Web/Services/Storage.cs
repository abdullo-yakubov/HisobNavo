using Microsoft.JSInterop;

namespace HisobNavo.Web.Services;

/// <summary>Thin wrapper over browser localStorage (see wwwroot/js/app.js).</summary>
public sealed class Storage(IJSRuntime js)
{
    public ValueTask<string?> GetAsync(string key) => js.InvokeAsync<string?>("hn.get", key);

    public ValueTask SetAsync(string key, string value) => js.InvokeVoidAsync("hn.set", key, value);

    public ValueTask RemoveAsync(string key) => js.InvokeVoidAsync("hn.remove", key);
}

/// <summary>
/// Access and refresh tokens. Stored in localStorage so the PWA survives reloads offline;
/// refresh tokens are rotated by the server and revoked on reuse.
/// </summary>
public sealed class TokenStore(Storage storage)
{
    private const string Key = "hn.tokens";
    private TokenResponse? cached;
    private bool loaded;

    public async ValueTask<TokenResponse?> GetAsync()
    {
        if (!loaded)
        {
            var raw = await storage.GetAsync(Key);
            cached = string.IsNullOrEmpty(raw) ? null : Json.Deserialize<TokenResponse>(raw);
            loaded = true;
        }

        return cached;
    }

    public async ValueTask SetAsync(TokenResponse tokens)
    {
        cached = tokens;
        loaded = true;
        await storage.SetAsync(Key, Json.Serialize(tokens));
    }

    public async ValueTask ClearAsync()
    {
        cached = null;
        loaded = true;
        await storage.RemoveAsync(Key);
    }
}
