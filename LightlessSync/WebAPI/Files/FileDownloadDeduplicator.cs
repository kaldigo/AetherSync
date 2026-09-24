using LightlessSync.WebAPI.Files.Models;
using System.Collections.Concurrent;

namespace LightlessSync.WebAPI.Files;

internal sealed record InFlightDownload(TaskCompletionSource<DownloadExecutionResult> Completion);

public readonly record struct DownloadClaim(bool IsOwner, Task<DownloadExecutionResult> Completion)
{
    internal InFlightDownload? Operation { get; init; }
}

public sealed class FileDownloadDeduplicator
{
    private readonly ConcurrentDictionary<string, InFlightDownload> _inFlight =
        new(StringComparer.OrdinalIgnoreCase);

    public DownloadClaim Claim(string hash)
    {
        if (string.IsNullOrWhiteSpace(hash))
        {
            return new DownloadClaim(false, Task.FromResult(DownloadExecutionResult.Completed));
        }

        var completion = new TaskCompletionSource<DownloadExecutionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var created = new InFlightDownload(completion);
        var operation = _inFlight.GetOrAdd(hash, created);
        return new DownloadClaim(ReferenceEquals(operation, created), operation.Completion.Task)
        {
            Operation = operation
        };
    }

    public void Complete(string hash, DownloadClaim claim, DownloadExecutionResult result)
    {
        if (string.IsNullOrWhiteSpace(hash) || !claim.IsOwner || claim.Operation is not { } operation)
        {
            return;
        }

        if (_inFlight.TryRemove(new KeyValuePair<string, InFlightDownload>(hash, operation)))
        {
            operation.Completion.TrySetResult(result);
        }
    }

}
