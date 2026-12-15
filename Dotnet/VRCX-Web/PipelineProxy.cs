using System;
using System.Collections.Generic;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace VRCXWeb
{
    /// <summary>
    /// Server-side relay for the VRChat pipeline WebSocket, served at /pipeline.
    ///
    /// VRChat binds the auth session to the IP that issued the auth token: a
    /// pipeline connection opened from any other IP is rejected with
    /// "authToken doesn't correspond with an active session". In the web
    /// deployment the login (and every API call) comes from this server, while
    /// the browser opening the pipeline connection sits on a different IP, so
    /// a direct connection from the page can never succeed. This proxy holds
    /// the upstream connection from the server - the issued IP - and relays
    /// events to every connected page.
    ///
    /// The pipeline is receive-only (the page never sends), so the browser
    /// socket is only watched for hang-ups; nothing is forwarded upstream.
    /// Requests without a valid PasswordGate session never reach this handler.
    /// </summary>
    public static class PipelineProxy
    {
        private const string AuthEndpoint = "https://api.vrchat.cloud/api/1/auth";
        private const string PipelineEndpoint = "wss://pipeline.vrchat.cloud/";
        private const int ReceiveBufferSize = 64 * 1024;

        /// <summary>
        /// Handles one /pipeline connection: authenticates against the VRChat
        /// API with the server's cookie jar, opens the upstream pipeline
        /// connection and relays it to the page until either side goes away.
        /// </summary>
        public static async Task HandleAsync(HttpContext context, VRCX.WebApi webApi, string userAgent, ILogger logger)
        {
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsync("WebSocket connection expected");
                return;
            }

            var remote = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";

            using var browser = await context.WebSockets.AcceptWebSocketAsync();
            logger.LogInformation("pipeline-proxy: page connected from {Remote}", remote);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);

            try
            {
                // fetched per connection so a re-login takes effect immediately
                var token = await FetchAuthTokenAsync(webApi, logger);
                if (string.IsNullOrEmpty(token))
                {
                    await FailAsync(browser, "VRChat session invalid - sign in again", logger);
                    return;
                }

                using var upstream = new ClientWebSocket();
                upstream.Options.KeepAliveInterval = TimeSpan.FromSeconds(30);
                upstream.Options.SetRequestHeader("User-Agent", userAgent);

                try
                {
                    await upstream.ConnectAsync(
                        new Uri($"{PipelineEndpoint}?auth={Uri.EscapeDataString(token)}"),
                        cts.Token
                    );
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning("pipeline-proxy: upstream connect failed: {Message}", ex.Message);
                    await FailAsync(browser, $"Pipeline connection failed: {ex.Message}", logger);
                    return;
                }

                logger.LogInformation("pipeline-proxy: upstream connected for {Remote}", remote);

                // notice the page hanging up so the relay can be torn down
                var watchTask = Task.Run(() => WatchBrowserAsync(browser, cts, logger));

                try
                {
                    await RelayUpstreamAsync(upstream, browser, cts.Token, logger);
                }
                catch (OperationCanceledException)
                {
                    // page went away or host is shutting down
                }
                catch (WebSocketException ex)
                {
                    logger.LogDebug("pipeline-proxy: upstream relay ended: {Message}", ex.Message);
                    await CloseBrowserAsync(browser, "Pipeline connection lost", CancellationToken.None);
                }
                finally
                {
                    cts.Cancel();
                    try
                    {
                        await watchTask;
                    }
                    catch (Exception)
                    {
                        // the watcher swallows its own failures
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // host shutting down or client aborted the handshake
            }
            catch (WebSocketException ex)
            {
                logger.LogDebug("pipeline-proxy: websocket error: {Message}", ex.Message);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "pipeline-proxy: connection failed");
            }
            finally
            {
                logger.LogInformation("pipeline-proxy: closed for {Remote}", remote);
            }
        }

        /// <summary>
        /// Gets the pipeline auth token the same way the frontend does:
        /// GET /auth through the cookie-authenticated WebApi, "token" field.
        /// </summary>
        private static async Task<string?> FetchAuthTokenAsync(VRCX.WebApi webApi, ILogger logger)
        {
            try
            {
                var result = await webApi.Execute(new Dictionary<string, object>
                {
                    ["url"] = AuthEndpoint,
                    ["method"] = "GET"
                });

                if (result.Item1 != 200)
                {
                    logger.LogWarning("pipeline-proxy: GET /auth returned status {Status}", result.Item1);
                    return null;
                }

                var token = JObject.Parse(result.Item2 ?? string.Empty)["token"]?.Value<string>();
                if (string.IsNullOrEmpty(token))
                {
                    logger.LogWarning("pipeline-proxy: GET /auth response carried no token");
                    return null;
                }

                return token;
            }
            catch (Exception ex)
            {
                logger.LogWarning("pipeline-proxy: GET /auth failed: {Message}", ex.Message);
                return null;
            }
        }

        /// <summary>
        /// Watches the page's socket; the pipeline never receives messages, so
        /// this only exists to cancel the relay when the tab closes.
        /// </summary>
        private static async Task WatchBrowserAsync(WebSocket browser, CancellationTokenSource cts, ILogger logger)
        {
            var buffer = new byte[ReceiveBufferSize];
            try
            {
                while (browser.State == WebSocketState.Open && !cts.IsCancellationRequested)
                {
                    var result = await browser.ReceiveAsync(new ArraySegment<byte>(buffer), cts.Token);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        logger.LogDebug("pipeline-proxy: page closed the connection");
                        return;
                    }
                    // ignore whatever the page sends; the pipeline is receive-only
                }
            }
            catch (OperationCanceledException)
            {
                // relay finished or host shutting down
            }
            catch (WebSocketException)
            {
                // page went away abruptly
            }
            finally
            {
                cts.Cancel();
            }
        }

        /// <summary>
        /// Relays upstream messages to the page until VRChat closes the
        /// session (an {"err":...} message, when present, arrives just before
        /// the close frame and is relayed like any other message).
        /// </summary>
        private static async Task RelayUpstreamAsync(
            ClientWebSocket upstream,
            WebSocket browser,
            CancellationToken ct,
            ILogger logger
        )
        {
            var buffer = new byte[ReceiveBufferSize];
            var message = new MemoryStream();

            while (upstream.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                message.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await upstream.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        var reason = string.IsNullOrEmpty(result.CloseStatusDescription)
                            ? "Pipeline connection closed by VRChat"
                            : result.CloseStatusDescription;
                        logger.LogInformation("pipeline-proxy: upstream closed ({Code}): {Reason}", (int?)result.CloseStatus, reason);
                        await CloseBrowserAsync(browser, reason, CancellationToken.None);
                        return;
                    }

                    message.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);

                if (result.MessageType == WebSocketMessageType.Text && message.Length > 0)
                {
                    if (browser.State == WebSocketState.Open)
                    {
                        await browser.SendAsync(
                            new ArraySegment<byte>(message.ToArray()),
                            WebSocketMessageType.Text,
                            true,
                            ct
                        );
                    }
                }
            }
        }

        /// <summary>
        /// Tells the page why a connection is failing (in the pipeline's own
        /// {"err":...} shape, so the frontend surfaces it as a WebSocket
        /// Error) and closes it.
        /// </summary>
        private static async Task FailAsync(WebSocket browser, string reason, ILogger logger)
        {
            logger.LogDebug("pipeline-proxy: failing connection: {Reason}", reason);
            try
            {
                if (browser.State == WebSocketState.Open)
                {
                    var payload = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new { err = reason }));
                    await browser.SendAsync(
                        new ArraySegment<byte>(payload),
                        WebSocketMessageType.Text,
                        true,
                        CancellationToken.None
                    );
                }
            }
            catch (Exception)
            {
                // page already gone
            }

            await CloseBrowserAsync(browser, reason, CancellationToken.None);
        }

        private static async Task CloseBrowserAsync(WebSocket browser, string reason, CancellationToken ct)
        {
            if (browser.State != WebSocketState.Open)
                return;

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
            try
            {
                await browser.CloseAsync(WebSocketCloseStatus.NormalClosure, Truncate(reason, 120), linked.Token);
            }
            catch (Exception)
            {
                // peer went away or host is shutting down
            }
        }

        /// <summary>WebSocket close reasons are limited to 123 UTF-8 bytes.</summary>
        private static string Truncate(string value, int maxLength)
        {
            return value.Length <= maxLength ? value : value[..maxLength];
        }
    }
}