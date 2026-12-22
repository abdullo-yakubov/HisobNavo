using HisobNavo.Web;
using HisobNavo.Web.Services;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;

var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.RootComponents.Add<App>("#app");
builder.RootComponents.Add<HeadOutlet>("head::after");

// The API is served from the same origin (Api hosts the WASM bundle), so relative URLs are used.
builder.Services.AddScoped(_ => new HttpClient { BaseAddress = new Uri(builder.HostEnvironment.BaseAddress) });
builder.Services.AddScoped<Storage>();
builder.Services.AddScoped<TokenStore>();
builder.Services.AddScoped<ApiClient>();
builder.Services.AddScoped<AuthState>();
builder.Services.AddScoped<ToastService>();
builder.Services.AddScoped<NetworkState>();
builder.Services.AddScoped<FileSaver>();
builder.Services.AddScoped<OfflineQueue>();
builder.Services.AddScoped<LocalCache>();

await builder.Build().RunAsync();
