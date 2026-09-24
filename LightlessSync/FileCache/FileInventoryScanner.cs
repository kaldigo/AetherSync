using System.IO.Enumeration;

namespace LightlessSync.FileCache;

internal readonly record struct FileInventoryEntry(string Path, long Length, long LastModifiedTicks);

internal readonly record struct FileInventoryScanResult(
    bool Completed,
    IReadOnlyList<FileInventoryEntry> Entries,
    Exception? Error = null);

internal static class FileInventoryScanner
{
    public static FileInventoryScanResult Scan(
        FileInventoryPolicy policy,
        CancellationToken cancellationToken = default)
    {
        try
        {
            _ = File.GetAttributes(policy.RootPath);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return policy.MissingRootIsEmpty
                ? new(true, [])
                : new(false, [], exception);
        }
        catch (Exception exception)
        {
            return new(false, [], exception);
        }

        return Scan(
            policy.RootPath,
            policy.RecurseSubdirectories,
            policy.IncludesEntry,
            policy.ShouldRecurse,
            cancellationToken);
    }

    private static FileInventoryScanResult Scan(
        string root,
        bool recurse,
        FileSystemEnumerable<FileInventoryEntry>.FindPredicate shouldInclude,
        FileSystemEnumerable<FileInventoryEntry>.FindPredicate shouldRecurse,
        CancellationToken cancellationToken)
    {
        try
        {
            EnumerationOptions options = new()
            {
                AttributesToSkip = 0,
                IgnoreInaccessible = false,
                RecurseSubdirectories = recurse,
                ReturnSpecialDirectories = false,
            };
            FileSystemEnumerable<FileInventoryEntry> enumerable = new(
                root,
                static (ref FileSystemEntry entry) => new(
                    entry.ToFullPath(),
                    entry.Length,
                    entry.LastWriteTimeUtc.UtcTicks),
                options)
            {
                ShouldIncludePredicate = shouldInclude,
                ShouldRecursePredicate = shouldRecurse,
            };

            List<FileInventoryEntry> entries = [];
            foreach (var entry in enumerable)
            {
                cancellationToken.ThrowIfCancellationRequested();
                entries.Add(entry);
            }

            return new(true, entries);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new(false, [], ex);
        }
    }
}
