using LightlessSync.Services.ServerConfiguration;
using LightlessSync.WebAPI;
using LightlessSync.WebAPI.SignalR;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.PixelFormats;
using System.Buffers;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace LightlessSync.Services.Images;

internal sealed class ImageAssetLoader(
    HttpClient httpClient,
    HttpClient serviceHttpClient,
    TokenProvider tokenProvider,
    ServerConfigurationManager serverManager,
    ApiController apiController)
{
    private static readonly TimeSpan DownloadNoProgressTimeout = TimeSpan.FromSeconds(30);

    public (Uri Uri, ApiConnectionSession? Session) ResolveUri(string imageUrl)
    {
        var server = serverManager.CurrentServer;
        if (!ServerConfigurationMaintenance.TryGetHttpBaseUri(server.ServerUri, out Uri baseUri))
            throw new InvalidOperationException("Current server URI is invalid");

        Uri uri = Uri.TryCreate(imageUrl, UriKind.Absolute, out Uri? absoluteUri)
            ? absoluteUri
            : new Uri(baseUri, imageUrl);
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Image URI must use HTTP or HTTPS");
        }

        ApiConnectionSession? currentSession = apiController.ConnectionSession;
        ApiConnectionSession? session = null;
        if (IsSameOrigin(uri, baseUri)
            || (currentSession is not null && IsSameOrigin(uri, currentSession.Route.BaseUri)))
        {
            session = currentSession;
            if (session is null || !ReferenceEquals(session.Server, server))
                throw new InvalidOperationException("Image authentication is unavailable");
            uri = session.Route.ResolveService(uri);
        }

        return (uri, session);
    }

    internal static bool IsSameOrigin(Uri uri, Uri baseUri)
        => string.Equals(uri.Scheme, baseUri.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(uri.Host, baseUri.Host, StringComparison.OrdinalIgnoreCase)
            && uri.Port == baseUri.Port;

    public async Task<byte[]> DownloadAsync(ImageAssetSource source, CancellationToken cancellationToken)
    {
        Uri uri = source.Uri ?? throw new InvalidOperationException("Remote image source has no URI");
        ApiConnectionSession? session = source.Session;
        using CancellationTokenSource? requestCts = session is null
            ? null
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, session.Lifetime);
        CancellationToken requestToken = requestCts?.Token ?? cancellationToken;
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (session is not null)
        {
            EnsureCurrent(session);
            var token = await tokenProvider
                .GetOrUpdateToken(session.Identifier, requestToken, session.Route)
                .ConfigureAwait(false);
            EnsureCurrent(session);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        HttpClient client = session is null ? httpClient : serviceHttpClient;
        using HttpResponseMessage response = await client.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            requestToken).ConfigureAwait(false);
        if (session is not null)
            EnsureCurrent(session);

        response.EnsureSuccessStatusCode();

        if (response.Content.Headers.ContentLength is long contentLength
            && contentLength > source.Limits.MaxBytes)
        {
            throw new InvalidDataException($"Image response exceeds {source.Limits.MaxBytes} bytes");
        }

        MediaTypeHeaderValue? contentType = response.Content.Headers.ContentType;
        if (contentType?.MediaType is { } mediaType
            && !mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(mediaType, "application/octet-stream", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"Unsupported image content type {mediaType}");
        }

        await using Stream stream = await response.Content.ReadAsStreamAsync(requestToken).ConfigureAwait(false);
        byte[] bytes = await ReadBoundedAsync(stream, source.Limits.MaxBytes, requestToken).ConfigureAwait(false);
        if (session is not null)
            EnsureCurrent(session);

        return bytes;
    }

    private void EnsureCurrent(ApiConnectionSession session)
    {
        if (!apiController.IsCurrentConnectionSession(session))
        {
            throw new InvalidOperationException("The active Lightless service changed during image download");
        }
    }

    internal static Task<byte[]> ReadBoundedAsync(
        Stream source,
        int maxBytes,
        CancellationToken cancellationToken)
        => ReadBoundedAsync(source, maxBytes, DownloadNoProgressTimeout, cancellationToken);

    internal static async Task<byte[]> ReadBoundedAsync(
        Stream source,
        int maxBytes,
        TimeSpan noProgressTimeout,
        CancellationToken cancellationToken)
    {
        using var output = new MemoryStream(Math.Min(maxBytes, 64 * 1024));
        using var readCts = noProgressTimeout > TimeSpan.Zero && noProgressTimeout != Timeout.InfiniteTimeSpan
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            : null;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            long remaining = (long)maxBytes + 1;
            while (remaining > 0)
            {
                if (readCts != null)
                    readCts.CancelAfter(noProgressTimeout);

                int read;
                try
                {
                    read = await source.ReadAsync(
                        buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)),
                        readCts?.Token ?? cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException ex) when (readCts != null && !cancellationToken.IsCancellationRequested)
                {
                    throw new TimeoutException($"Image download stalled for {noProgressTimeout}.", ex);
                }
                finally
                {
                    if (readCts is { IsCancellationRequested: false })
                        readCts.CancelAfter(Timeout.InfiniteTimeSpan);
                }

                if (read == 0)
                    break;

                output.Write(buffer, 0, read);
                remaining -= read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        if (output.Length > maxBytes)
            throw new InvalidDataException($"Image response exceeds {maxBytes} bytes");

        return output.ToArray();
    }

    internal static (int Width, int Height) Validate(ReadOnlySpan<byte> bytes, ImageAssetLimits limits)
    {
        limits.Validate();
        if (bytes.IsEmpty || bytes.Length > limits.MaxBytes)
            throw new InvalidDataException("Image data is empty or exceeds the encoded size limit");

        ImageInfo? info;
        try
        {
            info = Image.Identify(bytes);
        }
        catch (Exception ex) when (ex is UnknownImageFormatException or InvalidImageContentException)
        {
            throw new InvalidDataException("Image format could not be identified", ex);
        }

        if (info is null || info.Width <= 0 || info.Height <= 0)
            throw new InvalidDataException("Image format could not be identified");
        if (info.Width > limits.MaxWidth || info.Height > limits.MaxHeight)
            throw new InvalidDataException($"Image dimensions {info.Width}x{info.Height} exceed {limits.MaxWidth}x{limits.MaxHeight}");

        return (info.Width, info.Height);
    }

    internal static bool HasVisiblePixels(ReadOnlySpan<byte> bytes)
    {
        using Image<Rgba32> image = Image.Load<Rgba32>(new DecoderOptions { MaxFrames = 1 }, bytes);
        bool visible = false;
        image.ProcessPixelRows(accessor =>
        {
            for (int y = 0; y < accessor.Height; y++)
            {
                foreach (Rgba32 pixel in accessor.GetRowSpan(y))
                {
                    if (pixel.A == 0)
                        continue;

                    visible = true;
                    return;
                }
            }
        });
        return visible;
    }

    internal static string Hash(string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    internal static string GetCacheIdentity(Uri uri, string? revision)
        => string.IsNullOrWhiteSpace(revision) ? uri.AbsoluteUri : $"{uri.AbsoluteUri}\n{revision}";
}
