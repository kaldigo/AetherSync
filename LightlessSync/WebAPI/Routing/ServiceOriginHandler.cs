using LightlessSync.API.Routing;
using Microsoft.AspNetCore.Http.Connections.Client;
using System.Net.WebSockets;
using System.Net;
using System.Net.Http.Headers;

namespace LightlessSync.WebAPI.Routing
{
    internal sealed class ServiceOriginHandler(HttpMessageHandler innerHandler, Uri origin) : DelegatingHandler(innerHandler)
    {
        internal static HttpMessageHandler Protect(HttpMessageHandler handler, Uri origin)
        {
            HttpMessageHandler transport = handler;
            while (transport is DelegatingHandler delegating && delegating.InnerHandler is not null)
                transport = delegating.InnerHandler;
            if (transport is HttpClientHandler clientHandler)
            {
                clientHandler.AllowAutoRedirect = false;
                clientHandler.UseCookies = false;
            }
            else if (transport is SocketsHttpHandler socketsHandler)
            {
                socketsHandler.AllowAutoRedirect = false;
                socketsHandler.UseCookies = false;
            }
            return new ServiceOriginHandler(handler, origin);
        }

        internal static async ValueTask<WebSocket> ConnectWebSocketAsync(WebSocketConnectionContext context,
            HttpClient client, Uri origin, CancellationToken cancellationToken)
        {
            UriBuilder destination = new(context.Uri)
            {
                Scheme = string.Equals(context.Uri.Scheme, "wss", StringComparison.Ordinal) ? Uri.UriSchemeHttps : Uri.UriSchemeHttp,
            };
            if (!GatewayUri.SameOrigin(destination.Uri, origin))
                throw new HttpRequestException("WebSocket negotiation attempted to leave the selected origin");
            ClientWebSocket socket = new();
            socket.Options.CollectHttpResponseDetails = true;
            try
            {
                foreach (KeyValuePair<string, string> header in context.Options.Headers)
                    socket.Options.SetRequestHeader(header.Key, header.Value);
                socket.Options.SetRequestHeader("X-Requested-With", "XMLHttpRequest");
                if (context.Options.AccessTokenProvider is { } getToken)
                {
                    string? token = await getToken().ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(token))
                        socket.Options.SetRequestHeader("Authorization", "Bearer " + token);
                }

                await socket.ConnectAsync(context.Uri, client, cancellationToken).ConfigureAwait(false);
                return socket;
            }
            catch (WebSocketException ex) when ((int)socket.HttpStatusCode >= 300)
            {
                HttpStatusCode status = socket.HttpStatusCode;
                RetryConditionHeaderValue? retryAfter = null;
                if (socket.HttpResponseHeaders?.TryGetValue("Retry-After", out IEnumerable<string>? values) == true)
                    RetryConditionHeaderValue.TryParse(values.FirstOrDefault(), out retryAfter);
                socket.Dispose();
                if (status == HttpStatusCode.TooManyRequests)
                    throw new ServiceRateLimitException(ServiceRateLimitException.ReadRetryAfter(retryAfter));
                throw new HttpRequestException("WebSocket handshake was rejected by the service", ex, status);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri is null || !GatewayUri.SameOrigin(request.RequestUri, origin))
                throw new HttpRequestException("Service negotiation attempted to leave the selected origin");
            HttpResponseMessage response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.TooManyRequests)
                return response;
            using (response)
                throw new ServiceRateLimitException(ServiceRateLimitException.ReadRetryAfter(response.Headers.RetryAfter));
        }
    }
}
