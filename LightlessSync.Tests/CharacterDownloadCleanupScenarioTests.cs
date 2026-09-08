using LightlessSync.API.Data;
using LightlessSync.LightlessConfiguration;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.TextureCompression;
using LightlessSync.UI;
using LightlessSync.WebAPI.Files;
using LightlessSync.WebAPI.Files.Models;
using Microsoft.Extensions.Logging.Abstractions;
using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace LightlessSync.Tests;

public sealed class CharacterDownloadCleanupScenarioTests
{
    [Theory]
    [InlineData("active", true, "publisher", true)]
    [InlineData("running", true, "publisher", true)]
    [InlineData("pending", true, "publisher", true)]
    [InlineData("active", false, "publisher", false)]
    [InlineData("running", false, "publisher", false)]
    [InlineData("pending", false, "publisher", false)]
    [InlineData("active", true, "other-publisher", false)]
    [InlineData("running", true, "other-publisher", false)]
    [InlineData("pending", true, "other-publisher", false)]
    public async Task Character_cleanup_cancels_only_character_downloads_for_that_owner(
        string location, bool hasActor, string ownerUid, bool shouldCancel)
    {
        await using var harness = new DownloadHarness();
        var cancellation = harness.AddDownload(location, hasActor, ownerUid);

        harness.Manager.ClearCharacterDownloads("publisher");

        Assert.Equal(shouldCancel, cancellation.IsCancellationRequested);
        if (!shouldCancel)
            Assert.True(harness.Manager.IsDownloadingFor(ownerUid));
    }

    [Theory]
    [InlineData("active")]
    [InlineData("running")]
    [InlineData("pending")]
    public async Task Explicit_cancel_all_still_cancels_actorless_downloads(string location)
    {
        await using var harness = new DownloadHarness();
        var cancellation = harness.AddDownload(location, hasActor: false, "publisher");

        harness.Manager.ClearDownload();

        Assert.True(cancellation.IsCancellationRequested);
    }

    [Fact]
    public async Task Removing_a_queued_character_download_keeps_the_active_actorless_session_registered()
    {
        await using var harness = new DownloadHarness();
        var layout = harness.AddDownload("active-running", hasActor: false, "publisher");
        var character = harness.AddDownload("pending", hasActor: true, "publisher");

        harness.Manager.ClearCharacterDownloads("publisher");

        Assert.True(character.IsCancellationRequested);
        Assert.False(layout.IsCancellationRequested);
        Assert.True(harness.IsActiveFor("publisher"));
        Assert.True(harness.Manager.IsDownloadingFor("publisher"));
    }

    [Theory]
    [InlineData(true, DownloadExecutionFailureKind.None, DownloadExecutionFailureKind.None)]
    [InlineData(true, DownloadExecutionFailureKind.Transfer, DownloadExecutionFailureKind.None)]
    [InlineData(true, DownloadExecutionFailureKind.StorageUnavailable, DownloadExecutionFailureKind.None)]
    [InlineData(false, DownloadExecutionFailureKind.None, DownloadExecutionFailureKind.Transfer)]
    [InlineData(false, DownloadExecutionFailureKind.Transfer, DownloadExecutionFailureKind.Transfer)]
    [InlineData(false, DownloadExecutionFailureKind.StorageUnavailable, DownloadExecutionFailureKind.StorageUnavailable)]
    public async Task Shared_waiters_receive_the_owned_files_result(
        bool success, DownloadExecutionFailureKind sessionFailure, DownloadExecutionFailureKind expected)
    {
        await using var harness = new DownloadHarness();
        var hash = new string('A', 64);
        var complete = harness.OwnDownload(hash, sessionFailure);
        var waiter = harness.Deduplicator.Claim(hash);
        Assert.False(waiter.IsOwner);
        Assert.False(waiter.Completion.IsCompleted);

        complete(success);

        var result = await waiter.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(expected, result.FailureKind);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Completed_download_removes_its_ui_entry_with_or_without_an_actor(bool hasActor)
    {
        await using var harness = new DownloadHarness();
        using var ui = new DownloadUiState(NullLogger<DownloadUiState>.Instance, harness.Mediator,
            null!, new DownloadUiNotificationController(harness.Mediator));
        List<DownloadStartedMessage> started = [];
        List<DownloadFinishedMessage> finished = [];
        harness.Mediator.Subscribe<DownloadStartedMessage>(harness.Manager, started.Add);
        harness.Mediator.Subscribe<DownloadFinishedMessage>(harness.Manager, finished.Add);
        harness.Mediator.Subscribe<BarrierMessage>(harness.Manager, msg => msg.Completion.TrySetResult());
        await harness.Mediator.StartAsync(CancellationToken.None);
        harness.Mediator.StartQueueProcessing();

        // Another owner's entry must survive this download's completion.
        harness.Mediator.Publish(new DownloadStartedMessage("owner:other", null, "Other",
            new Dictionary<string, FileDownloadStatus> { ["file"] = new() { TotalFiles = 1 } }, "other"));
        await harness.ExecuteEmptyDownloadAsync(hasActor, "publisher");
        var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Mediator.Publish(new BarrierMessage(barrier));
        await barrier.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var start = Assert.Single(started, msg => msg.OwnerKey == "publisher");
        var finish = Assert.Single(finished);
        Assert.Equal(start.DownloadKey, finish.DownloadKey);
        Assert.Equal(start.OwnerKey, finish.OwnerKey);
        Assert.Same(start.Handler, finish.Handler);
        Assert.Equal(hasActor, finish.Handler is not null);
        Assert.Equal("owner:other", Assert.Single(ui.EnumerateDownloads()).Key);
        Assert.False(harness.Manager.IsDownloadingFor("publisher"));
    }

    private sealed record BarrierMessage(TaskCompletionSource Completion) : MessageBase;

    // Exercise actual session tracking, completion, and queue removal without network
    // or game dependencies. Reflection accesses the private session boundaries.
    private sealed class DownloadHarness : IAsyncDisposable
    {
        private static readonly Type SessionType = typeof(FileDownloadManager)
            .GetNestedType("DownloadSession", BindingFlags.NonPublic)!;
        private static readonly Type RequestType = typeof(FileDownloadManager)
            .GetNestedType("DownloadRequest", BindingFlags.NonPublic)!;
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<IDisposable> _sessions = [];
        private readonly object _queue;
        private readonly LightlessConfigService _config = new(Path.Combine(Path.GetTempPath(),
            "lightless-download-tests", Guid.NewGuid().ToString("N")));

        public DownloadHarness()
        {
            Mediator = new LightlessMediator(NullLogger<LightlessMediator>.Instance, null!, _config);
            _config.Current.LogPerformance = false;
            var textureOptimization = new TextureDownloadOptimizationService(
                NullLogger<TextureDownloadOptimizationService>.Instance, null!, null!, null!);
            Manager = new FileDownloadManager(
                NullLogger<FileDownloadManager>.Instance, Mediator,
                orchestrator: null!, fileCacheManager: null!, storageCapacity: null!, fileCompactor: null!, configService: _config,
                textureDerivedCacheService: null!, textureDownloadOptimizationService: textureOptimization,
                modelDecimationService: null!, shardHealthTracker: null!, sessionStats: null!,
                downloadDecodeLimiter: null!, downloadDeduplicator: Deduplicator, assetReadinessService: null!,
                blacklist: null);
            _queue = Field("_downloadQueue").GetValue(Manager)!;
            var processor = _queue.GetType().GetField("_processor", BindingFlags.Instance | BindingFlags.NonPublic)!;
            processor.SetValue(_queue, Delegate.CreateDelegate(
                processor.FieldType, this,
                GetType().GetMethod(nameof(HoldDownload), BindingFlags.Instance | BindingFlags.NonPublic)!));
        }

        public LightlessMediator Mediator { get; }
        public FileDownloadManager Manager { get; }
        public FileDownloadDeduplicator Deduplicator { get; } = new();

        public async Task ExecuteEmptyDownloadAsync(bool hasActor, string ownerUid)
        {
            // Run the real execution/completion path with no network or file work.
            var completion = new TaskCompletionSource<DownloadExecutionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var request = Activator.CreateInstance(RequestType,
                [CreateSession(hasActor, ownerUid), new List<FileReplacementData>(), CancellationToken.None,
                    true, true, completion])!;
            await ((Task)typeof(FileDownloadManager)
                .GetMethod("ExecuteDownloadRequestAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(Manager, [request])!).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True((await completion.Task.WaitAsync(TimeSpan.FromSeconds(5))).NoFailureRecorded);
        }

        public Action<bool> OwnDownload(string hash, DownloadExecutionFailureKind sessionFailure)
        {
            var session = CreateSession(hasActor: false, "publisher");
            var owner = Deduplicator.Claim(hash);
            Assert.True(owner.IsOwner);
            ((IDictionary)SessionType.GetProperty("OwnedDownloads")!.GetValue(session)!).Add(hash, owner);
            SessionType.GetMethod("RecordFailure")!.Invoke(session, [sessionFailure]);

            return success => typeof(FileDownloadManager)
                .GetMethod("CompleteOwnedDownload", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(Manager, [session, hash, success]);
        }

        public CancellationToken AddDownload(string location, bool hasActor, string ownerUid)
        {
            var session = CreateSession(hasActor, ownerUid);
            var cancellation = (CancellationToken)SessionType.GetProperty("CancellationToken")!.GetValue(session)!;
            if (location is "active" or "active-running")
            {
                var active = (IDictionary)Field("_activeSessions").GetValue(Manager)!;
                active.Add("owner:" + ownerUid, session);
            }
            if (location != "active")
            {
                if (location == "pending" && !(bool)_queue.GetType().GetProperty("HasWork")!.GetValue(_queue)!)
                    Enqueue(CreateSession(hasActor: false, "queue-blocker"));
                Enqueue(session);
            }
            return cancellation;
        }

        public bool IsActiveFor(string ownerUid)
            => ((IDictionary)Field("_activeSessions").GetValue(Manager)!).Contains("owner:" + ownerUid);

        private object CreateSession(bool hasActor, string ownerUid)
        {
            // Only handler identity is needed; no game memory or handler methods run.
            var handler = hasActor
                ? (GameObjectHandler)RuntimeHelpers.GetUninitializedObject(typeof(GameObjectHandler))
                : null;
            var session = Activator.CreateInstance(SessionType,
                [null, "owner:" + ownerUid, handler, new List<DownloadFileTransfer>(), ownerUid, DownloadPriority.Normal])!;
            _sessions.Add((IDisposable)session);
            typeof(FileDownloadManager).GetMethod("TrackSessionForOwner", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(Manager, [session]);
            return session;
        }

        private void Enqueue(object session)
        {
            var request = Activator.CreateInstance(RequestType,
                [session, new List<FileReplacementData>(), CancellationToken.None, true, true,
                    new TaskCompletionSource<DownloadExecutionResult>(TaskCreationOptions.RunContinuationsAsynchronously)])!;
            _queue.GetType().GetMethod("Enqueue")!.Invoke(_queue, ["shared-owner-queue", request]);
        }

        private Task HoldDownload(object request) => _release.Task;

        private static FieldInfo Field(string name)
            => typeof(FileDownloadManager).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;

        public async ValueTask DisposeAsync()
        {
            Manager.Dispose();
            await Mediator.StopAsync(CancellationToken.None);
            _config.Dispose();
            _release.TrySetResult();
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while ((bool)_queue.GetType().GetProperty("HasWork")!.GetValue(_queue)!)
            {
                Assert.True(DateTime.UtcNow < deadline, "Download queue did not finish.");
                await Task.Delay(10);
            }
            foreach (var session in _sessions)
                session.Dispose();
        }
    }
}
