using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto;
using LightlessSync.API.Dto.Intoner;
using LightlessSync.API.Dto.Intoner.Snapshot;
using LightlessSync.API.Routes;
using LightlessSync.Services.ServerConfiguration;
using LightlessSync.WebAPI;
using LightlessSync.WebAPI.SignalR;
using MessagePack;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace LightlessSync.Services.Intoner
{
    public class IntonerLayoutException : Exception
    {
        public IntonerLayoutException(string message) : base(message)
        {
        }

        public IntonerLayoutException(string message, Exception innerException) : base(message, innerException)
        {
        }
    }

    /// <summary>
    /// Used for a revision where a retry won't help. Malformed, unsupported format, exceeds limits.
    /// </summary>
    internal sealed class InvalidIntonerLayoutSnapshotException : IntonerLayoutException
    {
        internal InvalidIntonerLayoutSnapshotException(string message) : base(message)
        {
        }

        internal InvalidIntonerLayoutSnapshotException(string message, Exception innerException) : base(message,
            innerException)
        {
        }
    }

    /// <summary>
    /// Uploads/downloads snapshots and updates server publications.
    /// </summary>
    internal sealed class IntonerLayoutSnapshotClient(
        HttpClient httpClient,
        TokenProvider tokenProvider,
        ApiController apiController)
    {
        private const int MaxMutationResponseBytes = 64 * 1024;
        private const int PublicationFramingAllowanceBytes = 64 * 1024;
        private const string ServiceChangedMessage = "The active Lightless service changed. Please try again.";

        private static readonly MessagePackSerializerOptions MessagePackOptions =
            MessagePackSerializerOptions.Standard.WithSecurity(MessagePackSecurity.UntrustedData);

        internal string? UnavailableReason
        {
            get
            {
                var session = apiController.ConnectionSession;
                return session is null ? GetUnavailableReason(false, null) : GetUnavailableReason(session);
            }
        }

        internal string? GetUnavailableReason(ApiConnectionSession session)
        {
            return GetUnavailableReason(apiController.IsCurrentConnectionSession(session),
                session.Connection.ServerCapabilities.IntonerLayouts);
        }

        internal async Task<IntonerLayoutPublicationMutationResultDto> PublishAsync(ApiConnectionSession session,
            IntonerLayoutPublicationTargetDto target, IntonerLayoutPublishRequestDto request,
            CancellationToken cancellationToken)
        {
            var context = CreateContext(session, baseUri => PublicationUri(baseUri, target));
            var capabilities = RequireCapabilities(context.Session);

            var payload = MessagePackSerializer.Serialize(request, MessagePackOptions);
            var compressed = Compress(payload);
            var maximumRequestBytes =
                (long)capabilities.MaxCompressedSnapshotBytes + PublicationFramingAllowanceBytes;
            if (compressed.Length > maximumRequestBytes)
            {
                throw new IntonerLayoutException("The compressed Intoner publication request exceeds the server limit.");
            }

            using var requestCts = CreateRequestCancellation(context, cancellationToken);
            using var content = new ByteArrayContent(compressed);
            content.Headers.ContentType = new MediaTypeHeaderValue(LightlessIntonerLayouts.PublicationRequestContentType);
            content.Headers.ContentEncoding.Add(LightlessIntonerLayouts.BrotliContentEncoding);
            using var httpRequest = new HttpRequestMessage(HttpMethod.Put, context.Uri);
            httpRequest.Content = content;
            using var response = await SendAsync(httpRequest, context, requestCts.Token).ConfigureAwait(false);
            return await ReadMutationResultAsync(response, context, requestCts.Token).ConfigureAwait(false);
        }

        internal async Task<IntonerLayoutPublicationMutationResultDto> UnpublishAsync(ApiConnectionSession session,
            IntonerLayoutPublicationTargetDto target, long expectedPublicationRevision, CancellationToken cancellationToken)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(expectedPublicationRevision, 0);

            var context = CreateContext(session,
                baseUri => LightlessIntonerLayouts.Unpublish(PublicationUri(baseUri, target), expectedPublicationRevision));
            RequireCapabilities(context.Session);
            using var requestCts = CreateRequestCancellation(context, cancellationToken);
            using var request = new HttpRequestMessage(HttpMethod.Delete, context.Uri);
            using var response = await SendAsync(request, context, requestCts.Token).ConfigureAwait(false);
            return await ReadMutationResultAsync(response, context, requestCts.Token).ConfigureAwait(false);
        }

        internal async Task<IntonerLayoutSnapshotDto> DownloadAsync(IntonerLayoutRefDto layoutRef,
            CancellationToken cancellationToken)
        {
            var context = CreateContext(baseUri =>
                LightlessIntonerLayouts.Snapshot(baseUri, layoutRef.LayoutId, layoutRef.PublicationRevision));
            var capabilities = RequireCapabilities(context.Session);
            using var requestCts = CreateRequestCancellation(context, cancellationToken);
            using var request = new HttpRequestMessage(HttpMethod.Get, context.Uri);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(LightlessIntonerLayouts.SnapshotContentType));
            request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue(
                LightlessIntonerLayouts.BrotliContentEncoding));
            using var response = await SendAsync(request, context, requestCts.Token).ConfigureAwait(false);
            await ThrowForErrorResponseAsync(response, requestCts.Token).ConfigureAwait(false);

            if (!string.Equals(response.Content.Headers.ContentType?.MediaType, LightlessIntonerLayouts.SnapshotContentType,
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidIntonerLayoutSnapshotException(
                    "The server returned an unexpected Intoner snapshot content type.");
            }

            byte[] snapshotBytes;
            try
            {
                snapshotBytes = await ReadSnapshotBytesAsync(response.Content, capabilities, requestCts.Token)
                    .ConfigureAwait(false);
            }
            catch (InvalidDataException ex)
            {
                throw new InvalidIntonerLayoutSnapshotException(
                    "The server returned an invalid or oversized Intoner snapshot.", ex);
            }

            if (!apiController.IsCurrentConnectionSession(context.Session))
            {
                throw new IntonerLayoutException(ServiceChangedMessage);
            }

            var digest = Convert.ToHexStringLower(SHA256.HashData(snapshotBytes));
            if (!string.Equals(digest, layoutRef.SnapshotSha256, StringComparison.Ordinal))
            {
                throw new InvalidIntonerLayoutSnapshotException(
                    "The downloaded Intoner snapshot failed its SHA-256 integrity check.");
            }

            var snapshot = IntonerLayoutSnapshotCodec.DecodeAndValidate(snapshotBytes, capabilities);
            return snapshot;
        }

        internal static async Task<byte[]> ReadSnapshotBytesAsync(HttpContent content,
            IntonerLayoutCapabilitiesDto capabilities, CancellationToken cancellationToken)
        {
            var encodings = content.Headers.ContentEncoding;
            var isBrotli = encodings.Count == 1 &&
                           string.Equals(encodings.First(), LightlessIntonerLayouts.BrotliContentEncoding,
                               StringComparison.OrdinalIgnoreCase);
            if (encodings.Count != 0 && !isBrotli)
            {
                throw new InvalidIntonerLayoutSnapshotException(
                    "The server returned an unsupported Intoner snapshot encoding.");
            }

            await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            if (!isBrotli)
            {
                return await ReadBoundedAsync(stream, capabilities.MaxDecompressedSnapshotBytes, cancellationToken)
                    .ConfigureAwait(false);
            }

            var compressed = await ReadBoundedAsync(
                    stream, capabilities.MaxCompressedSnapshotBytes, cancellationToken)
                .ConfigureAwait(false);
            return await DecompressBoundedAsync(compressed, capabilities.MaxDecompressedSnapshotBytes,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        private static string? GetUnavailableReason(bool connected, IntonerLayoutCapabilitiesDto? capabilities)
        {
            if (!connected)
            {
                return "Connect to Lightless to use shared Intoner layouts.";
            }

            if (capabilities is null || !capabilities.Supported)
            {
                return "This server does not support shared Intoner layouts.";
            }

            if (!capabilities.Enabled)
            {
                return "Shared Intoner layouts are disabled on this server.";
            }

            return null;
        }

        private IntonerLayoutCapabilitiesDto RequireCapabilities(ApiConnectionSession session)
        {
            var capabilities = session.Connection.ServerCapabilities.IntonerLayouts;
            var reason = GetUnavailableReason(session);
            return reason is null ? capabilities : throw new IntonerLayoutException(reason);
        }

        private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, RequestContext context,
            CancellationToken cancellationToken)
        {
            var token = await tokenProvider.GetOrUpdateToken(context.Session.Identifier, cancellationToken)
                .ConfigureAwait(false);

            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
        }

        private static async Task ThrowForErrorResponseAsync(HttpResponseMessage response,
            CancellationToken cancellationToken)
        {
            if (response.IsSuccessStatusCode)
            {
                return;
            }

            var message = await TryReadErrorAsync(response, cancellationToken).ConfigureAwait(false) ??
                          StatusError(response.StatusCode);
            throw new IntonerLayoutException(message);
        }

        private async Task<IntonerLayoutPublicationMutationResultDto> ReadMutationResultAsync(HttpResponseMessage response,
            RequestContext context, CancellationToken cancellationToken)
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var payload = await ReadBoundedAsync(stream, MaxMutationResponseBytes, cancellationToken).ConfigureAwait(false);
            if (!apiController.IsCurrentConnectionSession(context.Session))
            {
                throw new IntonerLayoutException(ServiceChangedMessage);
            }

            return ParseMutationResult(payload, response.StatusCode);
        }

        internal static IntonerLayoutPublicationMutationResultDto ParseMutationResult(ReadOnlyMemory<byte> payload,
            HttpStatusCode statusCode)
        {
            var isSuccessStatusCode = (int)statusCode is >= 200 and <= 299;
            IntonerLayoutPublicationMutationResultDto? result = null;
            JsonException? parseError = null;
            try
            {
                result = JsonSerializer.Deserialize<IntonerLayoutPublicationMutationResultDto>(payload.Span,
                    JsonSerializerOptions.Web);
            }
            catch (JsonException ex)
            {
                parseError = ex;
            }

            if (result is not null &&
                result.Status != IntonerLayoutPublicationMutationStatus.Unknown &&
                Enum.IsDefined(result.Status))
            {
                return result;
            }

            if (!isSuccessStatusCode)
            {
                throw new IntonerLayoutException(TryReadError(payload) ?? StatusError(statusCode),
                    (Exception?)parseError ??
                    new InvalidDataException("The server did not return a recognized publication result."));
            }

            throw parseError is null
                ? new IntonerLayoutException("The server returned an empty or unknown Intoner publication result.")
                : new IntonerLayoutException("The server returned an invalid Intoner publication result.", parseError);
        }

        private static async Task<string?> TryReadErrorAsync(HttpResponseMessage response, CancellationToken token)
        {
            try
            {
                await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                var payload = await ReadBoundedAsync(stream, MaxMutationResponseBytes, token).ConfigureAwait(false);
                return TryReadError(payload);
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException)
            {
            }

            return null;
        }

        private static string? TryReadError(ReadOnlyMemory<byte> payload)
        {
            try
            {
                using var document = JsonDocument.Parse(payload);
                foreach (var property in document.RootElement.EnumerateObject())
                {
                    if ((string.Equals(property.Name, "error", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(property.Name, "detail", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(property.Name, "message", StringComparison.OrdinalIgnoreCase)) &&
                        property.Value.ValueKind == JsonValueKind.String &&
                        property.Value.GetString() is { Length: > 0 } value)
                    {
                        return value;
                    }
                }
            }
            catch (JsonException)
            {
            }

            return null;
        }

        private RequestContext CreateContext(Func<Uri, Uri> createUri)
        {
            return CreateContext(RequireCurrentSession(), createUri);
        }

        private ApiConnectionSession RequireCurrentSession()
        {
            return apiController.ConnectionSession ?? throw new IntonerLayoutException("Lightless is not connected.");
        }

        private RequestContext CreateContext(ApiConnectionSession session, Func<Uri, Uri> createUri)
        {
            if (!ServerConfigurationMaintenance.TryGetHttpBaseUri(session.Identifier.ApiUrl, out var baseUri))
            {
                throw new IntonerLayoutException("The current Lightless server address is invalid.");
            }

            if (!apiController.IsCurrentConnectionSession(session))
            {
                throw new IntonerLayoutException(ServiceChangedMessage);
            }

            return new RequestContext(createUri(baseUri), session);
        }

        private static Uri PublicationUri(Uri baseUri, IntonerLayoutPublicationTargetDto target)
        {
            return target.Kind switch
            {
                IntonerLayoutPublicationTargetKind.Personal when string.IsNullOrWhiteSpace(target.GroupGID) =>
                    LightlessIntonerLayouts.PersonalPublication(baseUri),
                IntonerLayoutPublicationTargetKind.Syncshell when !string.IsNullOrWhiteSpace(target.GroupGID) =>
                    LightlessIntonerLayouts.SyncshellPublication(baseUri, target.GroupGID),
                _ => throw new ArgumentException("The Intoner publication target is invalid.", nameof(target)),
            };
        }

        private static byte[] Compress(byte[] payload)
        {
            using var output = new MemoryStream();
            using (var brotli = new BrotliStream(output, CompressionLevel.SmallestSize, true))
            {
                brotli.Write(payload);
            }

            return output.ToArray();
        }

        private static async Task<byte[]> DecompressBoundedAsync(byte[] compressed, int maximumBytes,
            CancellationToken token)
        {
            await using var input = new MemoryStream(compressed, false);
            await using var brotli = new BrotliStream(input, CompressionMode.Decompress, false);
            return await ReadBoundedAsync(brotli, maximumBytes, token).ConfigureAwait(false);
        }

        private static async Task<byte[]> ReadBoundedAsync(Stream stream, int maximumBytes, CancellationToken token)
        {
            using var output = new MemoryStream(Math.Min(maximumBytes, 64 * 1024));
            var buffer = new byte[64 * 1024];
            while (true)
            {
                var read = await stream.ReadAsync(buffer, token).ConfigureAwait(false);
                if (read == 0)
                {
                    return output.ToArray();
                }

                if (output.Length + read > maximumBytes)
                {
                    throw new InvalidDataException("The Intoner response exceeds its declared size limit.");
                }

                await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
            }
        }

        private static string StatusError(HttpStatusCode statusCode)
        {
            return statusCode switch
            {
                HttpStatusCode.NotFound => "The Intoner layout is unavailable or no longer authorized.",
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                    "Lightless authentication was rejected. Reconnect and try again.",
                HttpStatusCode.Conflict => "The Intoner publication changed concurrently. Refresh before replacing it.",
                HttpStatusCode.RequestEntityTooLarge => "The Intoner publication exceeds the server limit.",
                HttpStatusCode.TooManyRequests => "The Intoner publication rate limit has been reached.",
                HttpStatusCode.ServiceUnavailable => "Intoner layout storage is temporarily unavailable.",
                _ => $"The Intoner layout request failed with HTTP {(int)statusCode} ({statusCode}).",
            };
        }

        private static CancellationTokenSource CreateRequestCancellation(RequestContext context,
            CancellationToken cancellationToken)
        {
            return CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, context.Session.Lifetime);
        }

        private readonly record struct RequestContext(Uri Uri, ApiConnectionSession Session);
    }
}
