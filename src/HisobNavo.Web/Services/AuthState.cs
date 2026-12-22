using Microsoft.JSInterop;

namespace HisobNavo.Web.Services;

/// <summary>Current session: profile, permissions, plan features and UI language.</summary>
public sealed class AuthState(ApiClient api, TokenStore tokens, Storage storage, IJSRuntime js)
{
    private const string MeKey = "hn.me";
    private const string LangKey = "hn.lang";

    public MeResponse? Me { get; private set; }

    public string Language { get; private set; } = UiTexts.DefaultLanguage;

    public bool Initialized { get; private set; }

    public bool IsAuthenticated => Me is not null;

    public event Action? Changed;

    public string T(string key) => UiTexts.Get(Language, key);

    public string Money(decimal value) => Fmt.Money(value, Language);

    public bool Can(string permission) => Me?.Permissions.Contains(permission) == true;

    public bool HasFeature(string feature) => Me?.Features.Contains(feature) == true;

    public string ErrorText(Exception ex) => UiTexts.Error(Language, ex is ApiException api ? api.Code : "server_error");

    public bool IsOwner => Me?.Role == "Owner";

    public async Task InitAsync()
    {
        if (Initialized)
        {
            return;
        }

        var lang = await storage.GetAsync(LangKey);
        if (UiTexts.IsSupported(lang))
        {
            Language = lang!;
        }

        if (await tokens.GetAsync() is not null)
        {
            try
            {
                await LoadMeAsync();
            }
            catch (ApiException ex) when (ex.IsNetwork)
            {
                // Offline start: reuse the last known profile so the PWA keeps working.
                var raw = await storage.GetAsync(MeKey);
                Me = raw is null ? null : Json.Deserialize<MeResponse>(raw);
            }
            catch (ApiException)
            {
                await ClearAsync();
            }
        }

        Initialized = true;
        await js.InvokeVoidAsync("hn.setLang", Language);
        Changed?.Invoke();
    }

    public async Task LoginAsync(string phone, string password, Guid? shopId)
    {
        var result = await api.AnonymousPostAsync<TokenResponse>("auth/login", new LoginRequest(phone, password, shopId));
        await tokens.SetAsync(result);
        await LoadMeAsync();
    }

    public async Task RegisterAsync(RegisterRequest request)
    {
        var result = await api.AnonymousPostAsync<TokenResponse>("auth/register", request);
        await tokens.SetAsync(result);
        await LoadMeAsync();
    }

    public async Task LoadMeAsync()
    {
        Me = await api.GetAsync<MeResponse>("auth/me");
        await storage.SetAsync(MeKey, Json.Serialize(Me));
        if (UiTexts.IsSupported(Me.Language) && Me.Language != Language)
        {
            Language = Me.Language;
            await storage.SetAsync(LangKey, Language);
            await js.InvokeVoidAsync("hn.setLang", Language);
        }

        Changed?.Invoke();
    }

    public async Task SetLanguageAsync(string language)
    {
        if (!UiTexts.IsSupported(language))
        {
            return;
        }

        Language = language;
        await storage.SetAsync(LangKey, language);
        await js.InvokeVoidAsync("hn.setLang", language);
        if (IsAuthenticated)
        {
            await api.PutAsync("auth/language", new { language });
            Me = Me! with { Language = language };
        }

        Changed?.Invoke();
    }

    public async Task LogoutAsync()
    {
        var current = await tokens.GetAsync();
        if (current is not null)
        {
            try
            {
                await api.AnonymousPostAsync<object>("auth/logout", new LogoutRequest(current.RefreshToken));
            }
            catch (ApiException)
            {
                // Best effort: local session is cleared regardless.
            }
        }

        await ClearAsync();
    }

    public async Task ClearAsync()
    {
        Me = null;
        await tokens.ClearAsync();
        await storage.RemoveAsync(MeKey);
        Changed?.Invoke();
    }
}
