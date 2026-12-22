namespace HisobNavo.Web.Services;

/// <summary>
/// Read-through cache in localStorage, scoped per user and shop, so lists stay visible offline.
/// Only non-secret business data is cached; tokens live in <see cref="TokenStore"/>.
/// </summary>
public sealed class LocalCache(Storage storage, AuthState auth)
{
    private string Key(string name) => $"hn.cache.{auth.Me?.UserId}.{auth.Me?.ShopId}.{name}";

    public async Task<T?> GetAsync<T>(string name) where T : class
    {
        if (auth.Me is null)
        {
            return null;
        }

        var raw = await storage.GetAsync(Key(name));
        return raw is null ? null : Json.Deserialize<T>(raw);
    }

    public async Task SetAsync<T>(string name, T value)
    {
        if (auth.Me is not null)
        {
            await storage.SetAsync(Key(name), Json.Serialize(value));
        }
    }

    /// <summary>Loads from the API and caches; on network failure falls back to the cached copy.</summary>
    public async Task<(T? Value, bool FromCache)> LoadAsync<T>(string name, Func<Task<T>> load) where T : class
    {
        try
        {
            var value = await load();
            await SetAsync(name, value);
            return (value, false);
        }
        catch (ApiException ex) when (ex.IsNetwork)
        {
            var cached = await GetAsync<T>(name);
            if (cached is null)
            {
                throw;
            }

            return (cached, true);
        }
    }
}
