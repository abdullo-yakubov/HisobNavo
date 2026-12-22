using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HisobNavo.Api.Hosting;
using HisobNavo.Contracts.Auth;

namespace HisobNavo.Api.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class SecurityTests(ApiFactory factory)
{
    [Fact]
    public async Task Api_responses_carry_deny_all_csp_and_isolation_headers()
    {
        var res = await factory.CreateClient().GetAsync(new Uri("/health/live", UriKind.Relative));

        Assert.Equal(SecurityHeaders.ApiPolicy, res.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal("same-origin", res.Headers.GetValues("Cross-Origin-Opener-Policy").Single());
        Assert.Equal("nosniff", res.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("DENY", res.Headers.GetValues("X-Frame-Options").Single());
    }

    [Fact]
    public void Shell_policy_pins_inline_scripts_by_hash_and_forbids_everything_foreign()
    {
        const string importMap = """{"imports":{"./a.js":"./a.123.js"}}""";
        var html = $"""<html><head><script type="importmap">{importMap}</script><script src="js/app.js"></script></head></html>""";

        var policy = SecurityHeaders.BuildShellPolicy(html);

        var hash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(importMap)));
        Assert.Contains($"script-src 'self' 'wasm-unsafe-eval' 'sha256-{hash}'", policy, StringComparison.Ordinal);
        Assert.DoesNotContain("unsafe-eval'", policy.Replace("wasm-unsafe-eval'", "", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Contains("object-src 'none'", policy, StringComparison.Ordinal);
        Assert.Contains("frame-ancestors 'none'", policy, StringComparison.Ordinal);
        Assert.Contains("connect-src 'self'", policy, StringComparison.Ordinal);
    }

    [Fact]
    public void Shell_policy_hashes_inline_scripts_with_browser_newline_normalization()
    {
        // index.html built on Windows has CRLF; the HTML parser turns CRLF/CR into LF before the browser hashes a script.
        const string importMap = "{\r\n  \"imports\": {\r  \"./a.js\": \"./a.123.js\"\r\n  }\r\n}";
        var html = $"<html>\r\n<head>\r\n<script type=\"importmap\">{importMap}</script>\r\n</head>\r\n</html>";

        var policy = SecurityHeaders.BuildShellPolicy(html);

        var normalized = importMap.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var hash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
        Assert.Contains($"'sha256-{hash}'", policy, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Registration_with_guessable_password_is_rejected()
    {
        var phone = "+99291" + RandomNumberGenerator.GetInt32(1_000_000, 9_999_999);
        var res = await factory.CreateClient().PostAsJsonAsync("/api/v1/auth/register",
            new RegisterRequest("Weak shop", null, "Owner", phone, "12345678", "ru"));

        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        using var body = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        Assert.Equal("password_too_weak", body.RootElement.GetProperty("code").GetString());
    }
}
