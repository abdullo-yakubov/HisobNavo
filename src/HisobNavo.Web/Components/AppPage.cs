using Microsoft.AspNetCore.Components;

namespace HisobNavo.Web.Components;

/// <summary>Base class for pages: shared services, localization and uniform API error handling.</summary>
public abstract class AppPage : ComponentBase, IDisposable
{
    [Inject] protected ApiClient Api { get; set; } = default!;
    [Inject] protected AuthState Auth { get; set; } = default!;
    [Inject] protected NavigationManager Nav { get; set; } = default!;
    [Inject] protected ToastService Toast { get; set; } = default!;
    [Inject] protected OfflineQueue Queue { get; set; } = default!;
    [Inject] protected NetworkState Network { get; set; } = default!;
    [Inject] protected LocalCache Cache { get; set; } = default!;
    [Inject] protected FileSaver Files { get; set; } = default!;

    protected string? Error { get; set; }

    protected bool Busy { get; set; }

    protected bool Loaded { get; set; }

    protected string T(string key) => Auth.T(key);

    protected string Money(decimal value) => Auth.Money(value);

    protected bool Can(string permission) => Auth.Can(permission);

    protected bool HasFeature(string feature) => Auth.HasFeature(feature);

    protected string ErrorText(Exception ex) => Auth.ErrorText(ex);

    protected override void OnInitialized() => Auth.Changed += OnAuthChanged;

    private void OnAuthChanged() => InvokeAsync(StateHasChanged);

    /// <summary>Runs an API action, shows errors in <see cref="Error"/> and an optional success toast.</summary>
    protected async Task<bool> RunAsync(Func<Task> action, string? okKey = null)
    {
        if (Busy)
        {
            return false;
        }

        Busy = true;
        Error = null;
        try
        {
            await action();
            if (okKey is not null)
            {
                Toast.Ok(T(okKey));
            }

            return true;
        }
        catch (ApiException ex)
        {
            Error = ErrorText(ex);
            return false;
        }
        finally
        {
            Busy = false;
            StateHasChanged();
        }
    }

    /// <summary>Initial page load wrapper: sets <see cref="Loaded"/> and captures errors.</summary>
    protected async Task LoadAsync(Func<Task> load)
    {
        Error = null;
        try
        {
            await load();
        }
        catch (ApiException ex)
        {
            Error = ErrorText(ex);
        }
        finally
        {
            Loaded = true;
            StateHasChanged();
        }
    }

    protected static string Q(string? value) => Uri.EscapeDataString(value ?? string.Empty);

    protected static string Q(DateOnly value) => Fmt.Iso(value);

    public virtual void Dispose()
    {
        Auth.Changed -= OnAuthChanged;
        GC.SuppressFinalize(this);
    }
}
