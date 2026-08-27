using System.Collections.Concurrent;
using LightlessSync.Utils;

namespace LightlessSync.WebAPI.Files;

internal sealed record InFlightDownload(long Generation, TaskCompletionSource<bool> Completion);

public readonly record struct DownloadClaim(bool IsOwner, Task<bool> Completion)
{
    internal InFlightDownload? Operation { get; init; }
}

public sealed class FileDownloadDeduplicator
{
    private readonly ConcurrentDictionary<string, InFlightDownload> _inFlight =
        new(StringComparer.OrdinalIgnoreCase);
    private long _generation;

    public DownloadClaim Claim(string hash)
    {
        if (string.IsNullOrWhiteSpace(hash))
        {
            return new DownloadClaim(false, Task.FromResult(true));
        }

        var generation = Volatile.Read(ref _generation);
        while (true)
        {
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var created = new InFlightDownload(generation, completion);
            var operation = _inFlight.GetOrAdd(hash, created);

            if (generation != Volatile.Read(ref _generation))
            {
                if (ReferenceEquals(operation, created) &&
                    _inFlight.TryRemove(new KeyValuePair<string, InFlightDownload>(hash, created)))
                {
                    completion.TrySetResult(false);
                }

                return new DownloadClaim(false, Task.FromResult(false));
            }

            if (operation.Generation != generation)
            {
                if (_inFlight.TryRemove(new KeyValuePair<string, InFlightDownload>(hash, operation)))
                {
                    operation.Completion.TrySetResult(false);
                }

                continue;
            }

            return new DownloadClaim(ReferenceEquals(operation, created), operation.Completion.Task)
            {
                Operation = operation
            };
        }
    }

    public void Complete(string hash, DownloadClaim claim, bool success)
    {
        if (string.IsNullOrWhiteSpace(hash) || !claim.IsOwner || claim.Operation is not { } operation)
        {
            return;
        }

        if (_inFlight.TryRemove(new KeyValuePair<string, InFlightDownload>(hash, operation)))
        {
            operation.Completion.TrySetResult(success);
        }
    }

    public void CompleteAll(bool success)
    {
        var generation = Interlocked.Increment(ref _generation);
        foreach (var entry in _inFlight.Snapshot())
        {
            if (entry.Value.Generation >= generation)
            {
                continue;
            }

            if (_inFlight.TryRemove(entry))
            {
                entry.Value.Completion.TrySetResult(success);
            }
        }
    }
}
