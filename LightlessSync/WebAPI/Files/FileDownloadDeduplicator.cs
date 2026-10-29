using LightlessSync.WebAPI.Files.Models;
using System.Collections.Concurrent;

namespace LightlessSync.WebAPI.Files;

public readonly record struct DownloadClaim(bool IsOwner, Task<DownloadExecutionResult> Completion)
{
    internal TaskCompletionSource<DownloadExecutionResult>? Operation { get; init; }
}

public sealed class FileDownloadDeduplicator
{
    private readonly ConcurrentDictionary<string, TaskCompletionSource<DownloadExecutionResult>> _inFlight =
        new(StringComparer.OrdinalIgnoreCase);

    public DownloadClaim Claim(string hash)
    {
        if (string.IsNullOrWhiteSpace(hash))
        {
            return new DownloadClaim(false, Task.FromResult(DownloadExecutionResult.Completed));
        }

        TaskCompletionSource<DownloadExecutionResult>? created = null;
        var operation = _inFlight.GetOrAdd(hash,
            static (_, state) => state[0] = new(TaskCreationOptions.RunContinuationsAsynchronously),
            new Span<TaskCompletionSource<DownloadExecutionResult>?>(ref created));
        return new DownloadClaim(ReferenceEquals(operation, created), operation.Task)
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

        if (_inFlight.TryRemove(new KeyValuePair<string, TaskCompletionSource<DownloadExecutionResult>>(hash, operation)))
        {
            operation.TrySetResult(result);
        }
    }

}
