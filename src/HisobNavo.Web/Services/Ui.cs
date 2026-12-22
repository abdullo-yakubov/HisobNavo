using Microsoft.JSInterop;

namespace HisobNavo.Web.Services;

public sealed record ToastMessage(Guid Id, string Text, string Kind);

/// <summary>Transient notifications shown at the top of the screen.</summary>
public sealed class ToastService
{
    private readonly List<ToastMessage> items = [];

    public IReadOnlyList<ToastMessage> Items => items;

    public event Action? Changed;

    public void Show(string text, string kind = "info")
    {
        var msg = new ToastMessage(Guid.NewGuid(), text, kind);
        items.Add(msg);
        Changed?.Invoke();
        _ = DismissLaterAsync(msg.Id);
    }

    public void Ok(string text) => Show(text, "ok");

    public void Error(string text) => Show(text, "error");

    private async Task DismissLaterAsync(Guid id)
    {
        await Task.Delay(3500);
        items.RemoveAll(i => i.Id == id);
        Changed?.Invoke();
    }
}

/// <summary>Browser online/offline state.</summary>
public sealed class NetworkState(IJSRuntime js) : IDisposable
{
    private DotNetObjectReference<NetworkState>? self;

    public bool IsOnline { get; private set; } = true;

    public event Action? Changed;

    public async Task InitAsync()
    {
        if (self is not null)
        {
            return;
        }

        self = DotNetObjectReference.Create(this);
        IsOnline = await js.InvokeAsync<bool>("hn.isOnline");
        await js.InvokeVoidAsync("hn.watchOnline", self);
    }

    [JSInvokable]
    public void OnOnlineChanged(bool online)
    {
        IsOnline = online;
        Changed?.Invoke();
    }

    public void Dispose() => self?.Dispose();
}

/// <summary>File download helper.</summary>
public sealed class FileSaver(IJSRuntime js)
{
    public ValueTask SaveAsync(string fileName, string contentType, byte[] content) =>
        js.InvokeVoidAsync("hn.download", fileName, contentType, Convert.ToBase64String(content));

    public ValueTask PrintAsync() => js.InvokeVoidAsync("hn.print");
}
