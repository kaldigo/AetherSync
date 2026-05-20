using LightlessSync.FileFormats.Lls2;
using LightlessSync.WebAPI.Files.Models;
using System.Net;
using System.Net.Http.Headers;

namespace LightlessSync.WebAPI.Files.Content;

internal sealed class Lls2UploadContent : HttpContent
{
    private readonly string _sourcePath;
    private readonly bool _munged;
    private readonly Func<int, CancellationToken, ValueTask>? _waitForBytes;
    private readonly IProgress<UploadProgress>? _progress;
    private readonly long _rawLength;
    private bool _contentConsumed;

    public Lls2UploadContent(
        string sourcePath,
        long rawLength,
        bool munged,
        Func<int, CancellationToken, ValueTask>? waitForBytes,
        IProgress<UploadProgress>? progress)
    {
        _sourcePath = sourcePath;
        _rawLength = rawLength;
        _munged = munged;
        _waitForBytes = waitForBytes;
        _progress = progress;
        Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        => SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        PrepareContent();

        Progress<long>? rawProgress = null;
        if (_progress != null)
        {
            rawProgress = new Progress<long>(uploaded => _progress.Report(new UploadProgress(uploaded, _rawLength)));
        }

        Lls2FileWriter.BufferTransform? transform = _munged ? FileDownloadManager.MungeBuffer : null;
        await Lls2FileWriter.WriteFileAsync(
                _sourcePath,
                stream,
                _waitForBytes,
                rawProgress,
                transform,
                cancellationToken)
            .ConfigureAwait(false);
    }

    protected override bool TryComputeLength(out long length)
    {
        length = 0;
        return false;
    }

    private void PrepareContent()
    {
        if (_contentConsumed)
        {
            throw new InvalidOperationException("The content has already been written.");
        }

        _contentConsumed = true;
    }
}
