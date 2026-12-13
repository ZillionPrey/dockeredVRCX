using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace VRCXWeb
{
    /// <summary>
    /// Optional password gate for the entire web UI. When VRCX_WEB_PASSWORD is
    /// set, every request except /health and the login flow itself requires a
    /// session cookie; the interop WebSocket bridge is included, so nothing
    /// that can touch the VRChat account is reachable without the password.
    /// Sessions live in memory (a container restart logs everyone out) and
    /// slide forward 30 days on activity.
    /// </summary>
    public static class PasswordGate
    {
        private const string CookieName = "vrcx_session";
        private const int SessionDays = 30;
        private const int MaxFailuresPerWindow = 10;
        private static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(10);

        private static readonly ConcurrentDictionary<string, DateTime> Sessions = new(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, (int Count, DateTime WindowStart)> Failures = new(StringComparer.Ordinal);

        public static void Use(IApplicationBuilder app, string password, ILogger logger)
        {
            var passwordHash = Sha256(password);
            logger.LogInformation("Password gate enabled (VRCX_WEB_PASSWORD)");

            app.Use(async (context, next) =>
            {
                var path = context.Request.Path.HasValue ? context.Request.Path.Value : "/";

                // Monitoring endpoint stays open.
                if (path == "/health")
                {
                    await next();
                    return;
                }

                if (IsValidSession(context))
                {
                    TouchSession(context.Request.Cookies[CookieName]);
                    if (path == "/login")
                    {
                        context.Response.Redirect(SanitizeNext(context.Request.Query["next"].ToString()));
                        return;
                    }
                    await next();
                    return;
                }

                if (path == "/logout")
                {
                    HandleLogout(context);
                    return;
                }

                if (context.Request.Method == HttpMethods.Post && path == "/login")
                {
                    await HandleLoginAsync(context, passwordHash);
                    return;
                }

                if (path == "/login")
                {
                    await ServeLoginAsync(context, error: null, nextPath: null);
                    return;
                }

                // Gated: browsers navigating to an HTML page get the login
                // screen; API/asset/WebSocket consumers get a plain 401.
                var acceptsHtml = context.Request.Headers["Accept"].ToString()
                    .Contains("text/html", StringComparison.OrdinalIgnoreCase);
                var isBridge = path == "/interop"
                    || path.StartsWith("/__vrcx-web", StringComparison.OrdinalIgnoreCase)
                    || path.StartsWith("/assets", StringComparison.OrdinalIgnoreCase);
                if (!acceptsHtml || isBridge)
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return;
                }

                var target = path + context.Request.QueryString;
                context.Response.Redirect($"/login?next={Uri.EscapeDataString(target)}");
            });
        }

        private static bool IsValidSession(HttpContext context)
        {
            var token = context.Request.Cookies[CookieName];
            if (string.IsNullOrEmpty(token)) return false;
            return Sessions.TryGetValue(token, out var expires) && expires > DateTime.UtcNow;
        }

        private static void TouchSession(string? token)
        {
            if (!string.IsNullOrEmpty(token))
            {
                Sessions[token] = DateTime.UtcNow.AddDays(SessionDays);
            }
        }

        private static async Task HandleLoginAsync(HttpContext context, string passwordHash)
        {
            var ip = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            if (IsThrottled(ip))
            {
                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                context.Response.ContentType = "text/plain; charset=utf-8";
                await context.Response.WriteAsync("Too many failed attempts. Try again in a few minutes.");
                return;
            }

            var form = await context.Request.ReadFormAsync(context.RequestAborted);
            var submitted = form["password"].ToString();
            var nextPath = form["next"].ToString();

            if (FixedTimeEquals(Sha256(submitted), passwordHash))
            {
                Failures.TryRemove(ip, out _);
                var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
                Sessions[token] = DateTime.UtcNow.AddDays(SessionDays);
                SweepExpiredSessions();
                context.Response.Cookies.Append(CookieName, token, new CookieOptions
                {
                    HttpOnly = true,
                    SameSite = SameSiteMode.Lax,
                    IsEssential = true,
                    Path = "/",
                    MaxAge = TimeSpan.FromDays(SessionDays)
                });
                context.Response.Redirect(SanitizeNext(nextPath));
                return;
            }

            RecordFailure(ip);
            await Task.Delay(500, context.RequestAborted);
            await ServeLoginAsync(context, error: "Wrong password.", nextPath: nextPath);
        }

        private static void HandleLogout(HttpContext context)
        {
            var token = context.Request.Cookies[CookieName];
            if (!string.IsNullOrEmpty(token))
            {
                Sessions.TryRemove(token, out _);
            }
            context.Response.Cookies.Delete(CookieName, new CookieOptions { Path = "/" });
            context.Response.Redirect("/login");
        }

        private static async Task ServeLoginAsync(HttpContext context, string? error, string? nextPath)
        {
            context.Response.ContentType = "text/html; charset=utf-8";
            context.Response.Headers.CacheControl = "no-store";

            var errorHtml = error is null
                ? string.Empty
                : $"<p class=\"error\">{System.Net.WebUtility.HtmlEncode(error)}</p>";
            var nextHidden = string.IsNullOrEmpty(nextPath)
                ? string.Empty
                : $"<input type=\"hidden\" name=\"next\" value=\"{System.Net.WebUtility.HtmlEncode(nextPath)}\" />";

            var html = $$"""
                <!doctype html>
                <html lang="en">
                <head>
                <meta charset="utf-8" />
                <meta name="viewport" content="width=device-width, initial-scale=1" />
                <title>VRCX — Sign in</title>
                <style>
                    :root { color-scheme: dark; }
                    * { box-sizing: border-box; }
                    body {
                        margin: 0; min-height: 100vh; display: flex; align-items: center; justify-content: center;
                        background: oklch(0.145 0 0); color: oklch(0.985 0 0);
                        font-family: system-ui, -apple-system, "Segoe UI", sans-serif;
                    }
                    .card {
                        width: min(92vw, 340px); padding: 28px 24px; border-radius: 12px;
                        background: oklch(0.205 0 0); border: 1px solid oklch(0.28 0 0);
                        box-shadow: 0 18px 50px rgb(0 0 0 / 0.45);
                    }
                    h1 { margin: 0 0 4px; font-size: 20px; font-weight: 650; }
                    p.sub { margin: 0 0 18px; font-size: 13px; color: oklch(0.65 0 0); }
                    p.error { margin: 0 0 14px; font-size: 13px; color: oklch(0.65 0.2 25); }
                    label { display: block; font-size: 13px; margin-bottom: 6px; color: oklch(0.8 0 0); }
                    input[type="password"] {
                        width: 100%; padding: 10px 12px; font-size: 15px; border-radius: 8px;
                        border: 1px solid oklch(0.32 0 0); background: oklch(0.17 0 0); color: inherit; outline: none;
                    }
                    input[type="password"]:focus { border-color: oklch(0.5 0 0); }
                    button {
                        margin-top: 16px; width: 100%; padding: 10px; font-size: 15px; font-weight: 550;
                        border: 0; border-radius: 8px; cursor: pointer;
                        background: oklch(0.92 0 0); color: oklch(0.2 0 0);
                    }
                    button:hover { background: oklch(0.98 0 0); }
                </style>
                </head>
                <body>
                <form class="card" method="post" action="/login">
                    <h1>VRCX</h1>
                    <p class="sub">This instance is password protected.</p>
                    {{errorHtml}}
                    {{nextHidden}}
                    <label for="password">Password</label>
                    <input id="password" name="password" type="password" autofocus autocomplete="current-password" />
                    <button type="submit">Sign in</button>
                </form>
                </body>
                </html>
                """;

            await context.Response.WriteAsync(html, context.RequestAborted);
        }

        /// <summary>Only same-origin absolute paths; blocks open redirects.</summary>
        private static string SanitizeNext(string? next)
        {
            if (string.IsNullOrEmpty(next)) return "/";
            if (!next.StartsWith("/") || next.StartsWith("//") || next.Contains('\\')) return "/";
            return next;
        }

        private static bool IsThrottled(string ip)
        {
            if (!Failures.TryGetValue(ip, out var entry)) return false;
            if (DateTime.UtcNow - entry.WindowStart > FailureWindow)
            {
                Failures.TryRemove(ip, out _);
                return false;
            }
            return entry.Count >= MaxFailuresPerWindow;
        }

        private static void RecordFailure(string ip)
        {
            Failures.AddOrUpdate(ip,
                (_) => (1, DateTime.UtcNow),
                (_, entry) => DateTime.UtcNow - entry.WindowStart > FailureWindow
                    ? (1, DateTime.UtcNow)
                    : (entry.Count + 1, entry.WindowStart));
        }

        private static void SweepExpiredSessions()
        {
            var now = DateTime.UtcNow;
            foreach (var key in Sessions.Where((kv) => kv.Value <= now).Select((kv) => kv.Key).ToList())
            {
                Sessions.TryRemove(key, out _);
            }
        }

        private static string Sha256(string value)
        {
            return Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
        }

        private static bool FixedTimeEquals(string a, string b)
        {
            // Both sides are fixed-length base64 SHA-256 digests.
            return CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
        }
    }
}