using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace HisobNavo.Api.Hosting;

/// <summary>
/// Security headers for every response plus a Content-Security-Policy.
/// API and file responses get a deny-all policy; the PWA shell (index.html) gets a policy that allows only
/// same-origin resources, WebAssembly compilation and the inline scripts actually present in the served HTML
/// (the Blazor import map is generated at build time, so its hash is computed from the response, not hard-coded).
/// </summary>
public static partial class SecurityHeaders
{
    /// <summary>Policy for JSON, files and anything that is not the HTML shell.</summary>
    public const string ApiPolicy = "default-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";

    private const int MaxHtmlBytes = 256 * 1024;

    // Keyed by the SHA-256 of the HTML body: index.html changes only on deploy, so this stays tiny.
    private static readonly ConcurrentDictionary<string, string> HtmlPolicies = new();

    public static IApplicationBuilder UseSecurityHeaders(this IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            var h = context.Response.Headers;
            h.XContentTypeOptions = "nosniff";
            h.XFrameOptions = "DENY";
            h["Referrer-Policy"] = "no-referrer";
            h["Permissions-Policy"] = "camera=(self), microphone=(), geolocation=(), payment=(), usb=()";
            h["Cross-Origin-Opener-Policy"] = "same-origin";
            h["Cross-Origin-Resource-Policy"] = "same-origin";
            h.ContentSecurityPolicy = ApiPolicy;

            if (!MayServeShell(context.Request))
            {
                await next();
                return;
            }

            // Buffer the shell so the policy can be derived from its inline scripts before headers are sent.
            var original = context.Response.Body;
            await using var buffer = new MemoryStream();
            context.Response.Body = buffer;
            try
            {
                await next();
                buffer.Position = 0;
                if (IsHtml(context.Response) && buffer.Length is > 0 and <= MaxHtmlBytes)
                {
                    var html = buffer.ToArray();
                    context.Response.Headers.ContentSecurityPolicy = HtmlPolicies.GetOrAdd(
                        Convert.ToHexString(SHA256.HashData(html)), _ => BuildShellPolicy(Encoding.UTF8.GetString(html)));
                }

                await buffer.CopyToAsync(original, context.RequestAborted);
            }
            finally
            {
                context.Response.Body = original;
            }
        });

    /// <summary>Shell policy: same-origin only, WASM allowed, inline scripts pinned by hash.</summary>
    public static string BuildShellPolicy(string html)
    {
        var hashes = InlineScript().Matches(html)
            .Select(m => m.Groups["body"].Value)
            .Where(body => body.Length > 0)
            // The HTML parser normalizes CRLF and CR to LF before the browser hashes the script text.
            .Select(body => body.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n'))
            .Select(body => $"'sha256-{Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(body)))}'")
            .Distinct();
        var scriptSrc = string.Join(' ', new[] { "'self'", "'wasm-unsafe-eval'" }.Concat(hashes));
        return string.Join("; ",
            "default-src 'self'",
            $"script-src {scriptSrc}",
            // Razor renders style attributes (progress bars, charts), which require inline styles.
            "style-src 'self' 'unsafe-inline'",
            "img-src 'self' data: blob:",
            "font-src 'self'",
            "connect-src 'self'",
            "worker-src 'self'",
            "manifest-src 'self'",
            "object-src 'none'",
            "base-uri 'self'",
            "form-action 'self'",
            "frame-ancestors 'none'");
    }

    /// <summary>Only GET navigations outside the API/framework paths can return the HTML shell.</summary>
    private static bool MayServeShell(HttpRequest request)
    {
        if (!HttpMethods.IsGet(request.Method))
        {
            return false;
        }

        var path = request.Path;
        if (path.StartsWithSegments("/api") || path.StartsWithSegments("/_framework") || path.StartsWithSegments("/health")
            || path.StartsWithSegments("/openapi") || path.StartsWithSegments("/css") || path.StartsWithSegments("/js"))
        {
            return false;
        }

        var ext = Path.GetExtension(path.Value);
        return string.IsNullOrEmpty(ext) || ext.Equals(".html", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsHtml(HttpResponse response) =>
        response.ContentType?.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) == true;

    // Inline <script> elements without a src attribute; the body is hashed exactly as the browser sees it.
    [GeneratedRegex(@"<script(?![^>]*\bsrc\s*=)[^>]*>(?<body>.*?)</script>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex InlineScript();
}
