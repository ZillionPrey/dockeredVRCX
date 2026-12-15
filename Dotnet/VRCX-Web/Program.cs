using System;
using System.Collections.Generic;
using System.IO;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace VRCXWeb
{
    /// <summary>
    /// Web host for VRCX: serves the built Vue frontend and exposes the .NET backend
    /// (VRCX-Electron assembly) over a WebSocket bridge that mirrors the
    /// callDotNetMethod(className, methodName, args) surface used by Electron/Cef.
    /// It also relays VRChat's pipeline WebSocket at /pipeline (see
    /// PipelineProxy): VRChat binds the auth token to the IP that issued it,
    /// which for this deployment is the server, never the browsing device.
    ///
    /// Configuration (environment variables):
    ///   VRCX_WEB_PORT   port to listen on (default 8063)
    ///   VRCX_WEB_ROOT   directory with the built frontend (default &lt;app&gt;/html)
    ///   VRCX_CONFIG_DIR VRCX data directory (database, config, cookies); passed to VRCX as --config
    ///   VRCX_PROXY      optional HTTP proxy for VRChat API requests
    ///   VRCX_WEB_PASSWORD  when set, the whole UI (including the interop
    ///                     bridge) sits behind a password login; unset = open
    /// </summary>
    public static class Program
    {
        private const string BridgeResourceSuffix = "bridge.js";
        private const string BridgeRoute = "/__vrcx-web/bridge.js";
        private const string InteropRoute = "/interop";
        private const string PipelineRoute = "/pipeline";

        public static async Task Main(string[] args)
        {
            var port = GetEnvInt("VRCX_WEB_PORT", 8063);
            var webRoot = ResolveWebRoot();
            var bridge = new InteropBridge();

            Log($"VRCX Web host starting on port {port}");
            Log($"Frontend root: {webRoot}");
            if (!Directory.Exists(webRoot))
                Log($"WARNING: frontend root '{webRoot}' does not exist");

            var friendActivityLogger = InitVrcxBackend(bridge);

            // the pipeline relay authenticates with the same initialized WebApi
            // instance the bridge uses (VRCX.WebApi.Instance is not it on Linux)
            var webApi = (VRCX.WebApi)bridge.GetInstance("WebApi");
            var userAgent = ReadVersion();

            var builder = WebApplication.CreateBuilder(Array.Empty<string>());
            builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
            builder.Logging.AddSimpleConsole(options =>
            {
                options.SingleLine = true;
                options.TimestampFormat = "HH:mm:ss.fff ";
            });

            var app = builder.Build();
            var logger = app.Logger;

            var webPassword = Environment.GetEnvironmentVariable("VRCX_WEB_PASSWORD")?.Trim();
            if (!string.IsNullOrEmpty(webPassword))
            {
                PasswordGate.Use(app, webPassword, logger);
            }

            app.UseWebSockets(new WebSocketOptions
            {
                KeepAliveInterval = TimeSpan.FromSeconds(30)
            });

            app.Map(InteropRoute, context => HandleInteropAsync(context, bridge, logger));
            app.Map(PipelineRoute, context => PipelineProxy.HandleAsync(context, webApi, userAgent, logger));
            app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
            app.MapGet(BridgeRoute, context => ServeBridgeJsAsync(context));

            var fileProvider = new PhysicalFileProvider(webRoot);
            app.UseStaticFiles(new StaticFileOptions
            {
                FileProvider = fileProvider,
                OnPrepareResponse = context =>
                {
                    var path = context.Context.Request.Path.Value ?? string.Empty;
                    if (path.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
                    {
                        context.Context.Response.Headers.CacheControl = "no-cache, no-store, must-revalidate";
                        context.Context.Response.Headers.Expires = "0";
                        context.Context.Response.Headers.Pragma = "no-cache";
                    }
                    else if (path.StartsWith("/assets", StringComparison.OrdinalIgnoreCase))
                    {
                        // vite emits content-hashed filenames for everything under assets/,
                        // except the locale JSONs (referenced by original name through
                        // import.meta.glob ?url), which must revalidate instead.
                        context.Context.Response.Headers.CacheControl =
                            path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                                ? "no-cache"
                                : "public, max-age=31536000, immutable";
                    }
                }
            });

            // index.html with the web bridge injected (hash-based routing means "/" is the only entry)
            app.MapGet("/", async context =>
            {
                var indexPath = Path.Combine(webRoot, "index.html");
                if (!File.Exists(indexPath))
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    await context.Response.WriteAsync("Frontend not built. Set VRCX_WEB_ROOT to the vite build output.");
                    return;
                }

                var html = await File.ReadAllTextAsync(indexPath, context.RequestAborted);
                html = html.Replace("<head>", $"<head>\n    <script src=\"{BridgeRoute.Substring(1)}\"></script>", StringComparison.OrdinalIgnoreCase);

                context.Response.ContentType = "text/html; charset=utf-8";
                // no-cache alone is ignored by some mobile browsers' aggressive
                // heuristics; Expires/Pragma pin the entry to "must refetch".
                context.Response.Headers.CacheControl = "no-cache, no-store, must-revalidate";
                context.Response.Headers.Expires = "0";
                context.Response.Headers.Pragma = "no-cache";
                await context.Response.WriteAsync(html, context.RequestAborted);
            });

            app.Lifetime.ApplicationStopping.Register(() =>
            {
                // stop the background writer before the backend closes its database
                friendActivityLogger?.Dispose();
                ShutdownVrcxBackend(logger);
            });

            logger.LogInformation("VRCX Web host listening on http://0.0.0.0:{0}", port);
            await app.RunAsync();
        }

        /// <summary>
        /// Mirrors the initialization sequence of src-electron/main.js for the Linux/Electron
        /// code path. Game-dependent components (Discord rich presence, VR overlay windows) are
        /// left uninitialized; the classes remain callable and degrade gracefully.
        /// </summary>
        /// <returns>The started server-side friend activity logger, or null when disabled.</returns>
        private static FriendActivityLogger? InitVrcxBackend(InteropBridge bridge)
        {
            var version = ReadVersion();
            var vrcxArgs = new List<string>();

            var configDir = Environment.GetEnvironmentVariable("VRCX_CONFIG_DIR");
            if (!string.IsNullOrEmpty(configDir))
                vrcxArgs.Add($"--config={configDir}");

            var proxy = Environment.GetEnvironmentVariable("VRCX_PROXY");
            if (!string.IsNullOrEmpty(proxy))
                vrcxArgs.Add($"--proxy-server={proxy}");

            // keep the instances the bridge initializes: on Linux the bridge
            // creates its own WebApi/SQLite objects, so VRCX.WebApi.Instance is
            // NOT the initialized one
            var webApi = (VRCX.WebApi)bridge.GetInstance("WebApi");
            var sqlite = (VRCX.SQLite)bridge.GetInstance("SQLite");

            RunInitStep("ProgramElectron.PreInit", () =>
                ((VRCX.ProgramElectron)bridge.GetInstance("ProgramElectron")).PreInit(version, vrcxArgs.ToArray()));
            RunInitStep("VRCXStorage.Load", () =>
                ((VRCX.VRCXStorage)bridge.GetInstance("VRCXStorage")).Load());
            RunInitStep("ProgramElectron.Init", () =>
                ((VRCX.ProgramElectron)bridge.GetInstance("ProgramElectron")).Init());
            RunInitStep("SQLite.Init", () => sqlite.Init());
            RunInitStep("AppApiElectron.Init", () =>
                ((VRCX.AppApiElectron)bridge.GetInstance("AppApiElectron")).Init());
            // Discord.Init() is intentionally skipped: rich presence needs a local Discord
            // client (IPC socket) which does not exist in a container. The class stays
            // callable; SetActive/SetAssets just update internal state.
            RunInitStep("WebApi.Init", () => webApi.Init());
            RunInitStep("LogWatcher.Init", () =>
                ((VRCX.LogWatcher)bridge.GetInstance("LogWatcher")).Init());
            RunInitStep("SystemMonitorElectron.Init", () =>
                ((VRCX.SystemMonitorElectron)bridge.GetInstance("SystemMonitorElectron")).Init());
            RunInitStep("AppApiVrElectron.Init", () =>
                ((VRCX.AppApiVrElectron)bridge.GetInstance("AppApiVrElectron")).Init());

            // Keep recording friends' Online/Offline activity even when no browser
            // tab is open; see FriendActivityLogger.
            return FriendActivityLogger.Create(webApi, sqlite);
        }

        private static void RunInitStep(string name, Action action)
        {
            try
            {
                action();
                Log($"Init OK: {name}");
            }
            catch (Exception ex)
            {
                Log($"Init FAILED: {name}: {ex}");
            }
        }

        private static void ShutdownVrcxBackend(ILogger logger)
        {
            TryStep(logger, "WebApi.SaveCookies", () => VRCX.WebApi.Instance.SaveCookies());
            TryStep(logger, "VRCXStorage.Save", () => VRCX.VRCXStorage.Instance.Save());
            TryStep(logger, "LogWatcher.Exit", () => VRCX.LogWatcher.Instance.Exit());
            TryStep(logger, "SQLite.Exit", () => VRCX.SQLite.Instance.Exit());
        }

        private static void TryStep(ILogger logger, string name, Action action)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                logger.LogWarning("Shutdown step {Name} failed: {Message}", name, ex.Message);
            }
        }

        private static async Task HandleInteropAsync(HttpContext context, InteropBridge bridge, ILogger logger)
        {
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsync("WebSocket connection expected");
                return;
            }

            using var webSocket = await context.WebSockets.AcceptWebSocketAsync();
            var sendLock = new SemaphoreSlim(1, 1);
            var receiveBuffer = new byte[64 * 1024];
            var message = new MemoryStream();

            logger.LogInformation("Interop bridge connected from {Remote}", context.Connection.RemoteIpAddress);

            try
            {
                while (webSocket.State == WebSocketState.Open && !context.RequestAborted.IsCancellationRequested)
                {
                    message.SetLength(0);
                    WebSocketReceiveResult receiveResult;
                    do
                    {
                        receiveResult = await webSocket.ReceiveAsync(new ArraySegment<byte>(receiveBuffer), context.RequestAborted);
                        if (receiveResult.MessageType == WebSocketMessageType.Close)
                        {
                            await webSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, string.Empty, CancellationToken.None);
                            return;
                        }

                        message.Write(receiveBuffer, 0, receiveResult.Count);
                    } while (!receiveResult.EndOfMessage);

                    // dispatch concurrently; responses carry the request id so ordering is irrelevant
                    _ = DispatchAsync(webSocket, sendLock, bridge, message.ToArray(), logger);
                }
            }
            catch (OperationCanceledException)
            {
                // client disconnect or host shutdown
            }
            catch (WebSocketException ex)
            {
                logger.LogDebug("Interop websocket error: {Message}", ex.Message);
            }
            finally
            {
                logger.LogInformation("Interop bridge disconnected from {Remote}", context.Connection.RemoteIpAddress);
                sendLock.Dispose();
            }
        }

        private static async Task DispatchAsync(WebSocket webSocket, SemaphoreSlim sendLock, InteropBridge bridge, byte[] payload, ILogger logger)
        {
            JToken id = null;
            JObject response;
            try
            {
                var request = JObject.Parse(Encoding.UTF8.GetString(payload));
                id = request["id"];
                var className = request.Value<string>("className");
                var methodName = request.Value<string>("methodName");
                var args = request["args"] as JArray;

                if (string.IsNullOrEmpty(className) || string.IsNullOrEmpty(methodName))
                    throw new ArgumentException("className and methodName are required");

                var result = await bridge.InvokeAsync(className, methodName, args);
                response = new JObject
                {
                    ["id"] = id,
                    ["result"] = result
                };
            }
            catch (Exception ex)
            {
                logger.LogDebug("Interop call failed: {Exception}", ex);
                response = new JObject
                {
                    ["id"] = id,
                    ["error"] = ex.Message
                };
            }

            var bytes = Encoding.UTF8.GetBytes(response.ToString(Newtonsoft.Json.Formatting.None));
            await sendLock.WaitAsync();
            try
            {
                if (webSocket.State == WebSocketState.Open)
                    await webSocket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None);
            }
            catch (WebSocketException)
            {
                // client went away mid-response
            }
            finally
            {
                sendLock.Release();
            }
        }

        private static async Task ServeBridgeJsAsync(HttpContext context)
        {
            var assembly = Assembly.GetExecutingAssembly();
            var resourceName = Array.Find(
                assembly.GetManifestResourceNames(),
                name => name.EndsWith(BridgeResourceSuffix, StringComparison.OrdinalIgnoreCase));

            if (resourceName == null)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            context.Response.ContentType = "application/javascript; charset=utf-8";
            context.Response.Headers.CacheControl = "no-cache";
            await using var stream = assembly.GetManifestResourceStream(resourceName);
            await stream!.CopyToAsync(context.Response.Body, context.RequestAborted);
        }

        private static string ResolveWebRoot()
        {
            var configured = Environment.GetEnvironmentVariable("VRCX_WEB_ROOT");
            if (!string.IsNullOrEmpty(configured))
                return Path.GetFullPath(configured);

            var candidates = new[]
            {
                Path.Combine(AppContext.BaseDirectory, "html"),
                Path.Combine(Directory.GetCurrentDirectory(), "html"),
                Path.Combine(AppContext.BaseDirectory, "..", "html")
            };

            foreach (var candidate in candidates)
            {
                if (Directory.Exists(candidate))
                    return Path.GetFullPath(candidate);
            }

            return Path.GetFullPath(candidates[0]);
        }

        private static string ReadVersion()
        {
            try
            {
                var versionFile = Path.Combine(AppContext.BaseDirectory, "Version");
                if (File.Exists(versionFile))
                    return $"VRCX {File.ReadAllText(versionFile).Trim()}";
            }
            catch
            {
                // ignored
            }

            return "VRCX Web";
        }

        private static int GetEnvInt(string name, int defaultValue)
        {
            var value = Environment.GetEnvironmentVariable(name);
            return int.TryParse(value, out var parsed) && parsed > 0 && parsed <= 65535 ? parsed : defaultValue;
        }

        private static void Log(string message)
        {
            Console.WriteLine($"{DateTime.UtcNow:HH:mm:ss.fff} {message}");
        }
    }
}
