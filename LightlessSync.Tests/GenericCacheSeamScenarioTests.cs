using LightlessSync.FileCache;
using LightlessSync.Services;
using LightlessSync.Services.Intoner;
using LightlessSync.Utils;
using LightlessSync.WebAPI.Files;
using LightlessSync.WebAPI.Files.Models;
using Microsoft.Extensions.Logging.Abstractions;
using System.Collections.Immutable;

namespace LightlessSync.Tests;

public sealed class GenericCacheSeamScenarioTests
{
    [Fact]
    public async Task ExplicitPathIngestionRejectsExpectedHashMismatchWithoutPublishing()
    {
        using var store = new TestManagedCacheFileStore();
        var sourcePath = store.CreateExternalFile("resource.bin", "actual bytes"u8.ToArray());
        var service = CreateIngestionService(store, new CacheLeaseRegistry());
        var wrongHash = new string('A', 64);

        var error = await Assert.ThrowsAsync<FileCacheIngestionException>(() =>
            service.IngestVerifiedAsync(sourcePath, wrongHash, "bin", CancellationToken.None));

        Assert.Equal(FileCacheIngestionFailureReason.HashMismatch, error.Reason);
        Assert.Equal(0, store.RegistrationCount);
        Assert.Empty(store.GetStagingFiles());
    }

    [Fact]
    public async Task ExplicitPathIngestionRejectsSourceReplacementDuringCopy()
    {
        using var store = new TestManagedCacheFileStore();
        var original = "original stable bytes"u8.ToArray();
        var replacement = "replacement changed!!"u8.ToArray();
        Assert.Equal(original.Length, replacement.Length);
        var sourcePath = store.CreateExternalFile("resource.bin", original);
        var expectedHash = Crypto.ComputeFileHash(sourcePath, Crypto.HashAlgo.Blake3);
        var replaced = 0;
        store.BeforeCreateStaging = () =>
        {
            if (Interlocked.Exchange(ref replaced, 1) == 0)
            {
                File.WriteAllBytes(sourcePath, replacement);
            }
        };
        var service = CreateIngestionService(store, new CacheLeaseRegistry());

        var error = await Assert.ThrowsAsync<FileCacheIngestionException>(() =>
            service.IngestVerifiedAsync(sourcePath, expectedHash, "bin", CancellationToken.None));

        Assert.Equal(FileCacheIngestionFailureReason.SourceChanged, error.Reason);
        Assert.Equal(0, store.RegistrationCount);
        Assert.Empty(store.GetStagingFiles());
    }

    [Fact]
    public async Task ConcurrentIngestionOfTheSameHashPublishesOnce()
    {
        using var store = new TestManagedCacheFileStore();
        var sourcePath = store.CreateExternalFile("shared.bin", new byte[2 * 1024 * 1024]);
        var expectedHash = Crypto.ComputeFileHash(sourcePath, Crypto.HashAlgo.Blake3);
        var service = CreateIngestionService(store, new CacheLeaseRegistry());

        var first = service.IngestVerifiedAsync(sourcePath, expectedHash, "bin", CancellationToken.None);
        var second = service.IngestVerifiedAsync(sourcePath, expectedHash, "bin", CancellationToken.None);
        var results = await Task.WhenAll(first, second);

        Assert.Equal(results[0], results[1]);
        Assert.Equal(1, store.RegistrationCount);
        Assert.Empty(store.GetStagingFiles());
    }

    [Fact]
    public async Task CacheLeasesAreReferenceCountedAndSerializeWithEviction()
    {
        var registry = new CacheLeaseRegistry();
        var hash = Crypto.ComputeHash("leased"u8, Crypto.HashAlgo.Blake3);

        var first = await registry.AcquireAsync([hash, hash.ToLowerInvariant()]);
        var second = await registry.AcquireAsync([hash]);
        Assert.Null(registry.TryBeginEviction(hash));

        first.Dispose();
        Assert.Null(registry.TryBeginEviction(hash));
        second.Dispose();

        using var eviction = registry.TryBeginEviction(hash);
        Assert.NotNull(eviction);
        var waitingLease = registry.AcquireAsync([hash]);
        Assert.False(waitingLease.IsCompleted);

        eviction.Dispose();
        await using var acquired = await waitingLease;
        Assert.Null(registry.TryBeginEviction(hash));
    }

    [Fact]
    public async Task CacheLeaseAcquisitionHonorsCancellationBeforeMutation()
    {
        var registry = new CacheLeaseRegistry();
        var hash = Crypto.ComputeHash("cancelled"u8, Crypto.HashAlgo.Blake3);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            registry.AcquireAsync([hash], cancellation.Token));

        Assert.DoesNotContain(hash, registry.GetLeasedHashesSnapshot());
        using var eviction = registry.TryBeginEviction(hash);
        Assert.NotNull(eviction);
    }

    [Fact]
    public async Task CacheDeletionBatchSkipsLeasedHashesAndHoldsAdmittedReservations()
    {
        var registry = new CacheLeaseRegistry();
        var leasedHash = Crypto.ComputeHash("leased deletion"u8, Crypto.HashAlgo.Blake3);
        var admittedHash = Crypto.ComputeHash("admitted deletion"u8, Crypto.HashAlgo.Blake3);
        await using var lease = await registry.AcquireAsync([leasedHash]);

        using var batch = registry.BeginEvictionBatch();
        Assert.False(batch.TryReserve(leasedHash));
        Assert.False(batch.TryReserve(leasedHash.ToLowerInvariant()));
        Assert.Contains(leasedHash, batch.SkippedHashes);
        lease.Dispose();
        Assert.False(batch.TryReserve(leasedHash));
        Assert.True(batch.TryReserve(admittedHash));

        var waitingLease = registry.AcquireAsync([admittedHash]);
        Assert.False(waitingLease.IsCompleted);

        batch.Dispose();
        await using var admittedLease = await waitingLease;
        Assert.Contains(admittedHash, registry.GetLeasedHashesSnapshot());
    }

    [Fact]
    public async Task CacheDeletionBatchRejectsAPathWhenAnyIndexedIdentityIsLeased()
    {
        var registry = new CacheLeaseRegistry();
        var legacyLookupHash = Crypto.ComputeHash("legacy lookup"u8, Crypto.HashAlgo.Sha1);
        var contentHash = Crypto.ComputeHash("legacy content"u8, Crypto.HashAlgo.Blake3);
        await using var contentLease = await registry.AcquireAsync([contentHash]);

        using var batch = registry.BeginEvictionBatch();
        Assert.True(batch.TryReserve(legacyLookupHash));
        Assert.False(batch.TryReserve(contentHash));
        Assert.Contains(contentHash, batch.SkippedHashes);

        contentLease.Dispose();
        Assert.False(batch.TryReserve(contentHash));
        using var independentEviction = registry.TryBeginEviction(contentHash);
        Assert.NotNull(independentEviction);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExplicitDeletionBypassesLeasesWithoutRevokingThemOrOverlappingAnotherDeletion(
        bool releaseLeaseDuringDeletion)
    {
        var registry = new CacheLeaseRegistry();
        var hash = Crypto.ComputeHash("explicit deletion"u8, Crypto.HashAlgo.Blake3);
        using var existingLease = await registry.AcquireAsync([hash]);
        Assert.Null(registry.TryBeginEviction(hash));

        using var deletion = registry.BeginEvictionBatch(ignoreLeases: true);
        Assert.True(deletion.TryReserve(hash));
        Assert.Empty(deletion.SkippedHashes);
        Assert.Contains(hash, registry.GetLeasedHashesSnapshot());

        using var competingDeletion = registry.BeginEvictionBatch(ignoreLeases: true);
        Assert.False(competingDeletion.TryReserve(hash));
        Assert.Null(registry.TryAcquire([hash]));
        var waitingLease = registry.AcquireAsync([hash]);
        Assert.False(waitingLease.IsCompleted);

        if (releaseLeaseDuringDeletion)
        {
            existingLease.Dispose();
            Assert.Empty(registry.GetLeasedHashesSnapshot());
            Assert.False(waitingLease.IsCompleted);
        }

        deletion.Dispose();
        using var acquired = await waitingLease.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(registry.TryBeginEviction(hash));
        acquired.Dispose();

        if (!releaseLeaseDuringDeletion)
        {
            Assert.Null(registry.TryBeginEviction(hash));
            existingLease.Dispose();
        }

        Assert.Empty(registry.GetLeasedHashesSnapshot());
        using var nextEviction = registry.TryBeginEviction(hash);
        Assert.NotNull(nextEviction);
    }

    [Fact]
    public void ManagedPathRecoveryPinsLookupAndContentHashesOnlyAfterStableValidation()
    {
        var lookupHash = Crypto.ComputeHash("lookup"u8, Crypto.HashAlgo.Blake3);
        var contentHash = Crypto.ComputeHash("content"u8, Crypto.HashAlgo.Blake3);
        var identity = new ManagedCachePathIdentity(
            "{cache}\\resource.bin",
            @"C:\LightlessCache\resource.bin",
            lookupHash,
            contentHash);
        var identities = new TestManagedCachePathIdentitySource([identity], [identity]);
        var registry = new CacheLeaseRegistry();
        var provider = new ManagedCachePathLeaseProvider(
            NullLogger<ManagedCachePathLeaseProvider>.Instance,
            identities,
            registry);

        Assert.True(provider.TryAcquireVerified([identity.Path], out var lease));
        Assert.NotNull(lease);
        Assert.Contains(lookupHash, registry.GetLeasedHashesSnapshot());
        Assert.Contains(contentHash, registry.GetLeasedHashesSnapshot());
        Assert.Equal(1, identities.ValidationCount);
        Assert.Equal(1, identities.TouchCount);

        lease.Dispose();
        Assert.Empty(registry.GetLeasedHashesSnapshot());
    }

    [Fact]
    public void ManagedPathRecoveryDoesNotPartiallyLeaseWhenEvictionOwnsOneIdentity()
    {
        var lookupHash = Crypto.ComputeHash("lookup blocked"u8, Crypto.HashAlgo.Blake3);
        var contentHash = Crypto.ComputeHash("content blocked"u8, Crypto.HashAlgo.Blake3);
        var identity = new ManagedCachePathIdentity(
            "{cache}\\blocked.bin",
            @"C:\LightlessCache\blocked.bin",
            lookupHash,
            contentHash);
        var identities = new TestManagedCachePathIdentitySource([identity], [identity]);
        var registry = new CacheLeaseRegistry();
        var provider = new ManagedCachePathLeaseProvider(
            NullLogger<ManagedCachePathLeaseProvider>.Instance,
            identities,
            registry);
        using var eviction = registry.TryBeginEviction(contentHash);
        Assert.NotNull(eviction);

        Assert.False(provider.TryAcquireVerified([identity.Path], out var lease));
        Assert.Null(lease);
        Assert.DoesNotContain(lookupHash, registry.GetLeasedHashesSnapshot());
        Assert.DoesNotContain(contentHash, registry.GetLeasedHashesSnapshot());
        Assert.Equal(0, identities.ValidationCount);
    }

    [Fact]
    public void ManagedPathRecoveryReleasesPinsWhenTheIndexChangesDuringValidation()
    {
        var lookupHash = Crypto.ComputeHash("lookup changed"u8, Crypto.HashAlgo.Blake3);
        var oldContentHash = Crypto.ComputeHash("old content"u8, Crypto.HashAlgo.Blake3);
        var newContentHash = Crypto.ComputeHash("new content"u8, Crypto.HashAlgo.Blake3);
        var before = new ManagedCachePathIdentity(
            "{cache}\\changed.bin",
            @"C:\LightlessCache\changed.bin",
            lookupHash,
            oldContentHash);
        var after = before with { ContentHash = newContentHash };
        var identities = new TestManagedCachePathIdentitySource([before], [after]);
        var registry = new CacheLeaseRegistry();
        var provider = new ManagedCachePathLeaseProvider(
            NullLogger<ManagedCachePathLeaseProvider>.Instance,
            identities,
            registry);

        Assert.False(provider.TryAcquireVerified([before.Path], out var lease));
        Assert.Null(lease);
        Assert.DoesNotContain(lookupHash, registry.GetLeasedHashesSnapshot());
        Assert.DoesNotContain(oldContentHash, registry.GetLeasedHashesSnapshot());
        Assert.Equal(0, identities.TouchCount);
    }

    [Fact]
    public async Task MaterializerDownloadsOnlyMissingAllowedHashesAndReturnsLeasedVerifiedPaths()
    {
        using var store = new TestManagedCacheFileStore();
        var readyBytes = "already ready"u8.ToArray();
        var downloadBytes = "download me"u8.ToArray();
        var readyHash = store.AddVerifiedFile(readyBytes);
        var downloadHash = Crypto.ComputeHash(downloadBytes, Crypto.HashAlgo.Blake3);
        var forbiddenHash = Crypto.ComputeHash("forbidden"u8, Crypto.HashAlgo.Blake3);
        var missingHash = Crypto.ComputeHash("missing"u8, Crypto.HashAlgo.Blake3);
        var downloader = new TestFileResourceDownloader(store)
        {
            DownloadContent = { [downloadHash] = downloadBytes },
            ForbiddenHashes = { forbiddenHash },
        };
        var leases = new CacheLeaseRegistry();
        var materializer = new FileResourceMaterializer(store, downloader, leases);

        var result = await materializer.MaterializeAsync(
            [readyHash.ToLowerInvariant(), downloadHash, forbiddenHash, missingHash, readyHash],
            "PAIR-OWNER",
            DownloadPriority.High,
            CancellationToken.None);

        Assert.False(result.IsComplete);
        Assert.Equal(FileResourceMaterializationStatus.Ready, result.StatusByHash[readyHash]);
        Assert.Equal(FileResourceMaterializationStatus.Ready, result.StatusByHash[downloadHash]);
        Assert.Equal(FileResourceMaterializationStatus.Forbidden, result.StatusByHash[forbiddenHash]);
        Assert.Equal(FileResourceMaterializationStatus.Missing, result.StatusByHash[missingHash]);
        Assert.Equal(2, result.PathsByHash.Count);
        Assert.Equal(
            new[] { downloadHash, missingHash }.Order(StringComparer.Ordinal),
            downloader.LastRequestedHashes);
        Assert.Equal("PAIR-OWNER", downloader.LastOwnerUid);
        Assert.Equal(DownloadPriority.High, downloader.LastPriority);
        Assert.Contains(readyHash, leases.GetLeasedHashesSnapshot());
        Assert.Contains(downloadHash, leases.GetLeasedHashesSnapshot());
        Assert.DoesNotContain(forbiddenHash, leases.GetLeasedHashesSnapshot());
        Assert.DoesNotContain(missingHash, leases.GetLeasedHashesSnapshot());
        Assert.Null(leases.TryBeginEviction(downloadHash));

        result.Dispose();
        using var eviction = leases.TryBeginEviction(downloadHash);
        Assert.NotNull(eviction);
    }

    [Fact]
    public async Task MaterializerUsesVerifiedLocalContentDespiteAStaleForbiddenTransferMarker()
    {
        using var store = new TestManagedCacheFileStore();
        var readyHash = store.AddVerifiedFile("already local"u8.ToArray());
        var downloader = new TestFileResourceDownloader(store)
        {
            ForbiddenHashes = { readyHash },
        };
        var leases = new CacheLeaseRegistry();
        var materializer = new FileResourceMaterializer(store, downloader, leases);

        await using var result = await materializer.MaterializeAsync(
            [readyHash],
            ownerUid: null,
            priority: DownloadPriority.Normal,
            cancellationToken: CancellationToken.None);

        Assert.True(result.IsComplete);
        Assert.Equal(FileResourceMaterializationStatus.Ready, result.StatusByHash[readyHash]);
        Assert.Equal(store.ResolveVerifiedPath(readyHash), result.PathsByHash[readyHash]);
        Assert.Empty(downloader.LastRequestedHashes);
    }

    [Fact]
    public async Task MaterializerReleasesLeasesWhenTheDownloadFails()
    {
        using var store = new TestManagedCacheFileStore();
        var hash = Crypto.ComputeHash("download failure"u8, Crypto.HashAlgo.Blake3);
        var downloader = new TestFileResourceDownloader(store)
        {
            Failure = new IOException("scripted failure"),
        };
        var leases = new CacheLeaseRegistry();
        var materializer = new FileResourceMaterializer(store, downloader, leases);

        await Assert.ThrowsAsync<IOException>(() => materializer.MaterializeAsync(
            [hash],
            ownerUid: null,
            priority: DownloadPriority.Normal,
            cancellationToken: CancellationToken.None));

        Assert.DoesNotContain(hash, leases.GetLeasedHashesSnapshot());
        using var eviction = leases.TryBeginEviction(hash);
        Assert.NotNull(eviction);
    }

    [Theory]
    [InlineData(DownloadExecutionFailureKind.None)]
    [InlineData(DownloadExecutionFailureKind.Transfer)]
    [InlineData(DownloadExecutionFailureKind.StorageUnavailable)]
    public async Task MaterializerPreservesDownloadFailureAndKeepsOnlyAvailableFilesLeased(
        DownloadExecutionFailureKind failureKind)
    {
        using var store = new TestManagedCacheFileStore();
        var readyHash = store.AddVerifiedFile("already local"u8.ToArray());
        var missingHash = Crypto.ComputeHash("unavailable"u8, Crypto.HashAlgo.Blake3);
        var downloader = new TestFileResourceDownloader(store)
        {
            Result = new DownloadExecutionResult(failureKind),
        };
        var leases = new CacheLeaseRegistry();
        var materializer = new FileResourceMaterializer(store, downloader, leases);

        using (var result = await materializer.MaterializeAsync(
                   [readyHash, missingHash], null, DownloadPriority.Normal, CancellationToken.None))
        {
            Assert.Equal(failureKind, result.FailureKind);
            Assert.Equal(FileResourceMaterializationStatus.Ready, result.StatusByHash[readyHash]);
            Assert.Equal(FileResourceMaterializationStatus.Missing, result.StatusByHash[missingHash]);
            Assert.False(result.IsComplete);
            Assert.Equal([missingHash], downloader.LastRequestedHashes);
            Assert.Contains(readyHash, leases.GetLeasedHashesSnapshot());
            Assert.DoesNotContain(missingHash, leases.GetLeasedHashesSnapshot());
        }

        Assert.Empty(leases.GetLeasedHashesSnapshot());
    }

    private static FileCacheIngestionService CreateIngestionService(
        IManagedCacheFileStore store,
        CacheLeaseRegistry leases)
        => new(
            NullLogger<FileCacheIngestionService>.Instance,
            store,
            new AssetReadinessService(),
            leases);

    private sealed class TestManagedCacheFileStore : IManagedCacheFileStore, IDisposable
    {
        private readonly Lock _sync = new();
        private readonly Dictionary<string, string> _pathsByHash = new(StringComparer.Ordinal);
        private readonly string _externalPath;

        public TestManagedCacheFileStore()
        {
            RootPath = Path.Combine(Path.GetTempPath(), "LightlessSync.Tests", Guid.NewGuid().ToString("N"), "cache");
            _externalPath = Path.Combine(Path.GetDirectoryName(RootPath)!, "external");
            Directory.CreateDirectory(RootPath);
            Directory.CreateDirectory(_externalPath);
        }

        public string RootPath { get; }
        public Action? BeforeCreateStaging { get; set; }
        public int RegistrationCount { get; private set; }
        public int TouchCount { get; private set; }

        public string CreateExternalFile(string name, byte[] content)
        {
            var path = Path.Combine(_externalPath, name);
            File.WriteAllBytes(path, content);
            return path;
        }

        public string AddVerifiedFile(byte[] content, string extension = "bin")
        {
            var hash = Crypto.ComputeHash(content, Crypto.HashAlgo.Blake3);
            var path = GetCachePath(hash, extension);
            File.WriteAllBytes(path, content);
            Assert.NotNull(RegisterVerifiedFile(path, hash));
            return hash;
        }

        public string? ResolveVerifiedPath(string hash)
        {
            lock (_sync)
            {
                if (!_pathsByHash.TryGetValue(hash, out var path) || !File.Exists(path))
                {
                    return null;
                }

                var actual = Crypto.ComputeFileHash(path, Crypto.DetectAlgo(hash));
                return string.Equals(actual, hash, StringComparison.OrdinalIgnoreCase) ? path : null;
            }
        }

        public string GetCachePath(string hash, string extension)
            => Path.Combine(RootPath, hash + "." + extension);

        public string GetPrivateStagingPath(string hash)
        {
            BeforeCreateStaging?.Invoke();
            var stagingDirectory = Path.Combine(RootPath, "staging");
            Directory.CreateDirectory(stagingDirectory);
            return Path.Combine(stagingDirectory, $"{hash}-{Guid.NewGuid():N}.tmp");
        }

        public IDisposable BeginManagedWrite(string path)
            => NoopDisposable.Instance;

        public string? RegisterVerifiedFile(string path, string hash)
        {
            if (!File.Exists(path)
                || !string.Equals(
                    Crypto.ComputeFileHash(path, Crypto.DetectAlgo(hash)),
                    hash,
                    StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            lock (_sync)
            {
                _pathsByHash[hash] = path;
                RegistrationCount++;
            }

            return path;
        }

        public void Touch(string path)
        {
            Assert.True(File.Exists(path));
            TouchCount++;
        }

        public string[] GetStagingFiles()
        {
            var path = Path.Combine(RootPath, "staging");
            return Directory.Exists(path) ? Directory.GetFiles(path) : [];
        }

        public void Dispose()
        {
            var testRoot = Path.GetDirectoryName(RootPath)!;
            if (Directory.Exists(testRoot))
            {
                Directory.Delete(testRoot, recursive: true);
            }
        }

        private sealed class NoopDisposable : IDisposable
        {
            public static NoopDisposable Instance { get; } = new();

            public void Dispose()
            {
            }
        }
    }

    private sealed class TestManagedCachePathIdentitySource(
        ImmutableArray<ManagedCachePathIdentity> before,
        ImmutableArray<ManagedCachePathIdentity> after) : IManagedCachePathIdentitySource
    {
        private int _snapshotCount;

        internal int ValidationCount { get; private set; }
        internal int TouchCount { get; private set; }

        public bool TrySnapshotManagedCachePaths(
            IReadOnlyCollection<string> paths,
            out ImmutableArray<ManagedCachePathIdentity> identities)
        {
            identities = Interlocked.Increment(ref _snapshotCount) == 1 ? before : after;
            return true;
        }

        public bool ValidateStableManagedCachePaths(
            ImmutableArray<ManagedCachePathIdentity> identities)
        {
            ValidationCount++;
            return true;
        }

        public void TouchManagedCachePaths(ImmutableArray<ManagedCachePathIdentity> identities)
            => TouchCount++;
    }

    private sealed class TestFileResourceDownloader(TestManagedCacheFileStore store) : IFileResourceDownloader
    {
        public Dictionary<string, byte[]> DownloadContent { get; } = new(StringComparer.Ordinal);
        public HashSet<string> ForbiddenHashes { get; } = new(StringComparer.Ordinal);
        public string[] LastRequestedHashes { get; private set; } = [];
        public string? LastOwnerUid { get; private set; }
        public DownloadPriority LastPriority { get; private set; }
        public Exception? Failure { get; init; }
        public DownloadExecutionResult Result { get; init; } = DownloadExecutionResult.Completed;

        public Task<DownloadExecutionResult> DownloadHashesAsync(
            IReadOnlyList<string> hashes,
            string? ownerUid,
            DownloadPriority priority,
            CancellationToken cancellationToken)
        {
            if (Failure is not null)
            {
                return Task.FromException<DownloadExecutionResult>(Failure);
            }

            LastRequestedHashes = [.. hashes];
            LastOwnerUid = ownerUid;
            LastPriority = priority;
            foreach (var hash in hashes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!DownloadContent.TryGetValue(hash, out var content))
                {
                    continue;
                }

                var path = store.GetCachePath(hash, "bin");
                File.WriteAllBytes(path, content);
                Assert.NotNull(store.RegisterVerifiedFile(path, hash));
            }

            return Task.FromResult(Result);
        }

        public bool IsForbidden(string hash)
            => ForbiddenHashes.Contains(hash);
    }
}
