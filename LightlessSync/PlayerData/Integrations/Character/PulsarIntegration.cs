using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.Interop.Ipc;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.Services.Mediator;
using LightlessSync.WebAPI.Files;
using LightlessSync.WebAPI.Files.Models;
using Pulsar.Api;
using System.Text;
using System.Text.Json;

namespace LightlessSync.PlayerData.Integrations;

internal readonly record struct PulsarPreparationResult(
    PulsarData? Projection,
    FileTransferStatus Status = FileTransferStatus.Ready,
    PulsarPreparedPlayback? Playback = null,
    string? ApplyFailureReason = null)
{
    public bool IsReady => Status == FileTransferStatus.Ready;
    public bool ShouldRetry => Status is FileTransferStatus.Missing or FileTransferStatus.Failed;
}

internal readonly record struct PulsarPreparedPlayback(string CurrentPath, string? PrefetchPath, string Cursor);

internal sealed class PulsarIntegration(IPulsarCharacterIpc ipc, IPulsarFileTransfer fileTransfer)
    : SingleFieldCharacterIntegration(FieldDefinition),
        IFrameworkCharacterApplyEndpoint,
        IOptionalPluginWarningIntegration,
        IPluginStateCleanup
{
    private readonly PulsarCaptureSlot _captureSlot = new(ipc, fileTransfer);

    public const int MaxPayloadUtf8Bytes = 8 * 1024;

    private static readonly JsonSerializerOptions SnapshotJsonOptions = new(JsonSerializerDefaults.Web);

    internal static readonly PlayerStringCharacterFieldDefinition FieldDefinition = new(PairChangeType.Pulsar, 150,
        static data => Encode(data.PulsarData),
        static (data, encoded) => data.PulsarData = TryDecode(encoded, out var value) ? value : null, true);

    public override string DisplayName => "Pulsar";

    public override LocalCaptureSlot CaptureSlot => _captureSlot;

    public OptionalPluginWarningDescriptor OptionalPluginWarning { get; } = new("Pulsar", PairChangeType.Pulsar);

    public IpcConnectionState IpcState => ipc.State;

    public override void Subscribe(LocalChangeSubscriptionContext context)
    {
        context.OnIntegrationReady(PairChangeType.Pulsar, () => _captureSlot.Invalidate(null, true));
        context.OnIntegrationDisabled(PairChangeType.Pulsar, () => _captureSlot.Invalidate(null, false));
        context.On<PulsarChangedMessage>(message => _captureSlot.Invalidate(message.PlayerData, false));
    }

    internal IntegrationApplyResult ApplyPreparedOnFrameworkThread(AdmittedPairApplyContext context,
        PulsarPreparationResult preparation)
    {
        if (preparation.ApplyFailureReason is { } failure)
        {
            return ClearStaleAndRetry(context, failure);
        }

        return preparation.Playback is { } playback ? ApplyPlaybackOnFrameworkThread(context, playback) :
            ClearPlayback(context) ? IntegrationApplyResult.Applied() :
            IntegrationApplyResult.IpcCallFailed("Pulsar rejected the clear IPC");
    }

    private IntegrationApplyResult ApplyPlaybackOnFrameworkThread(AdmittedPairApplyContext context,
        PulsarPreparedPlayback playback)
    {
        context.EffectReceipts.TryGet<PulsarEffectReceipt>(context.Target.Lease, out var previous);
        var handle = ipc.TryApplyOnFrameworkThread(context.Target.Address, playback.CurrentPath, playback.PrefetchPath,
            playback.Cursor, previous?.Handle);
        if (handle is null)
        {
            return IntegrationApplyResult.IpcCallFailed("Pulsar rejected the apply IPC");
        }

        context.EffectReceipts.Set(context.Target.Lease, new PulsarEffectReceipt(handle));
        return IntegrationApplyResult.Applied();
    }

    public async ValueTask<PairCleanupStepResult> RestoreAsync(PairCleanupContext context,
        CancellationToken cancellationToken)
    {
        if (!context.CoversHandlerLifetime)
        {
            return context.Target is { } target
                ? await ReleaseTargetAsync(context.EffectReceipts, target.Lease, cancellationToken).ConfigureAwait(false)
                : PairCleanupStepResult.NoOp();
        }

        var completedAny = false;
        var retryRequired = false;
        foreach (var (lease, _) in context.EffectReceipts.Snapshot<PulsarEffectReceipt>())
        {
            var result = await ReleaseTargetAsync(context.EffectReceipts, lease, cancellationToken).ConfigureAwait(false);
            completedAny |= result.EffectCompleted;
            retryRequired |= !result.IsSuccessful;
        }

        return retryRequired ? PairCleanupStepResult.Retry("Pulsar could not release every playback entry") :
            completedAny ? PairCleanupStepResult.Completed() : PairCleanupStepResult.NoOp();
    }

    internal async ValueTask<PairCleanupStepResult> ReleaseTargetAsync(PairIntegrationEffectReceipts receipts,
        PairTargetIncarnationLease lease, CancellationToken cancellationToken = default)
    {
        if (!receipts.TryGet<PulsarEffectReceipt>(lease, out var receipt))
        {
            return PairCleanupStepResult.NoOp();
        }

        if (!await ipc.TryReleaseAsync(receipt.Handle, cancellationToken).ConfigureAwait(false))
        {
            return PairCleanupStepResult.Retry("Pulsar rejected playback release");
        }

        if (!receipts.Remove(lease, receipt) && receipts.TryGet<PulsarEffectReceipt>(lease, out _))
        {
            return PairCleanupStepResult.Retry("Pulsar receipt changed during playback release");
        }

        return PairCleanupStepResult.Completed();
    }

    internal async ValueTask<PulsarPreparationResult> PrepareOutboundAsync(PulsarData? data,
        IReadOnlyList<UserData> recipients, CancellationToken cancellationToken)
    {
        if (data is null)
        {
            return new PulsarPreparationResult(null);
        }

        return await PrepareFilesAsync(data,
                hash => fileTransfer.EnsureUploadedAsync(hash, recipients, cancellationToken), cancellationToken)
            .ConfigureAwait(false);
    }

    internal async ValueTask<PulsarPreparationResult> PrepareInboundPlayerAsync(PulsarData? data, string? ownerUid,
        DownloadPriority priority, CancellationToken cancellationToken)
    {
        if (data is null)
        {
            return new PulsarPreparationResult(null);
        }

        if (data.Cursor is null || Encoding.UTF8.GetByteCount(data.Cursor) > MaxPayloadUtf8Bytes)
        {
            return new PulsarPreparationResult(null, FileTransferStatus.Invalid);
        }

        var prepared = await PrepareFilesAsync(data,
                hash => fileTransfer.DownloadAsync(hash, ownerUid, priority, cancellationToken), cancellationToken)
            .ConfigureAwait(false);
        if (!prepared.IsReady || prepared.Projection is not { } projection)
        {
            return prepared with { Projection = null };
        }

        if (fileTransfer.ResolveManagedPath(projection.CurrentHash) is not { } currentPath)
        {
            return new PulsarPreparationResult(null, ApplyFailureReason: "Pulsar current file is not available");
        }

        string? prefetchPath = null;
        if (GetPrefetchHash(projection) is { Length: > 0 } prefetchHash)
        {
            prefetchPath = fileTransfer.ResolveManagedPath(prefetchHash);
        }

        return new PulsarPreparationResult(null,
            Playback: new PulsarPreparedPlayback(currentPath, prefetchPath, projection.Cursor));
    }

    private static async ValueTask<PulsarPreparationResult> PrepareFilesAsync(PulsarData data,
        Func<string, Task<FileTransferStatus>> transfer, CancellationToken cancellationToken)
    {
        var current = await TryTransferAsync(data.CurrentHash, transfer, cancellationToken).ConfigureAwait(false);
        if (current != FileTransferStatus.Ready)
        {
            return new PulsarPreparationResult(null, current);
        }

        string? availablePrefetch = null;
        if (GetPrefetchHash(data) is { Length: > 0 } prefetch)
        {
            var status = await TryTransferAsync(prefetch, transfer, cancellationToken).ConfigureAwait(false);
            if (status == FileTransferStatus.Ready)
            {
                availablePrefetch = prefetch;
            }
        }

        return new PulsarPreparationResult(new PulsarData
        {
            CurrentHash = data.CurrentHash,
            PrefetchHash = availablePrefetch ?? string.Empty,
            Cursor = data.Cursor
        });
    }

    private static async Task<FileTransferStatus> TryTransferAsync(string hash,
        Func<string, Task<FileTransferStatus>> transfer, CancellationToken cancellationToken)
    {
        try
        {
            return await transfer(hash).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return FileTransferStatus.Failed;
        }
    }

    private IntegrationApplyResult ClearStaleAndRetry(AdmittedPairApplyContext context, string reason)
    {
        return ClearPlayback(context)
            ? IntegrationApplyResult.Retry(reason)
            : IntegrationApplyResult.IpcCallFailed("Pulsar rejected stale playback cleanup");
    }

    private bool ClearPlayback(AdmittedPairApplyContext context)
    {
        if (!ipc.TryClearOnFrameworkThread(context.Target.Address))
        {
            return false;
        }

        if (context.EffectReceipts.TryGet<PulsarEffectReceipt>(context.Target.Lease, out var receipt))
        {
            context.EffectReceipts.Remove(context.Target.Lease, receipt);
        }
        return true;
    }

    internal static string Encode(PulsarData? data)
    {
        return data is null ? string.Empty : JsonSerializer.Serialize(data, SnapshotJsonOptions);
    }

    internal static bool TryDecode(string? encoded, out PulsarData? data)
    {
        if (string.IsNullOrEmpty(encoded))
        {
            data = null;
            return true;
        }

        try
        {
            data = JsonSerializer.Deserialize<PulsarData>(encoded, SnapshotJsonOptions);
            return data is not null;
        }
        catch (JsonException)
        {
            data = null;
            return false;
        }
    }

    internal static string? GetPrefetchHash(PulsarData? data)
    {
        return string.IsNullOrWhiteSpace(data?.PrefetchHash) ? null : data.PrefetchHash;
    }

    private sealed class PulsarCaptureSlot(IPulsarCharacterIpc ipc, IPulsarFileTransfer fileTransfer)
        : LocalCaptureSlot(FieldDefinition.DebounceMilliseconds)
    {
        private PulsarPlayerData? _activePlayerData;
        private bool _activeQueriesCurrent;
        private PulsarPlayerData? _pendingPlayerData;
        private bool _pendingQueriesCurrent;

        public void Invalidate(PulsarPlayerData? playerData, bool queryCurrent)
        {
            lock (Gate)
            {
                _pendingPlayerData = playerData;
                _pendingQueriesCurrent = queryCurrent;
                MarkPendingUnderLock(DateTimeOffset.UtcNow);
            }

            NotifyPending();
        }

        protected override void MovePendingToActiveUnderLock()
        {
            _activePlayerData = _pendingPlayerData;
            _activeQueriesCurrent = _pendingQueriesCurrent;
            _pendingPlayerData = null;
            _pendingQueriesCurrent = false;
        }

        protected override void MergeActiveIntoPendingUnderLock()
        {
            if (HasPendingUnderLock)
            {
                return;
            }

            _pendingPlayerData = _activePlayerData;
            _pendingQueriesCurrent = _activeQueriesCurrent;
        }

        protected override void ClearActiveUnderLock()
        {
            _activePlayerData = null;
            _activeQueriesCurrent = false;
        }

        protected override ValueTask<LocalCaptureResult> CaptureActiveCoreAsync(LocalCaptureContext context,
            CancellationToken cancellationToken)
        {
            return CaptureAsync(_activePlayerData, _activeQueriesCurrent, cancellationToken);
        }

        public override ValueTask<LocalCaptureResult> CaptureFullAsync(ObjectKindSet capturableObjectKinds,
            LocalCaptureContext context, CancellationToken cancellationToken)
        {
            return CaptureAsync(null, true, cancellationToken);
        }

        private async ValueTask<LocalCaptureResult> CaptureAsync(PulsarPlayerData? playerData, bool queryCurrent,
            CancellationToken cancellationToken)
        {
            playerData = queryCurrent ? ipc.CapturePlayerData() : playerData;
            if (playerData is null)
            {
                return SelectedCapture(null);
            }

            var captured = await IngestCaptureAsync(playerData, cancellationToken).ConfigureAwait(false);
            return SelectedCapture(captured);
        }

        private async Task<PulsarData?> IngestCaptureAsync(PulsarPlayerData playerData,
            CancellationToken cancellationToken)
        {
            if (Encoding.UTF8.GetByteCount(playerData.Payload) > MaxPayloadUtf8Bytes)
            {
                return null;
            }

            var current = await fileTransfer.IngestAsync(playerData.Current, cancellationToken).ConfigureAwait(false);
            if (current is FileTransferStatus.Missing or FileTransferStatus.Failed)
            {
                throw new InvalidDataException("Pulsar current file could not be ingested.");
            }

            if (current != FileTransferStatus.Ready)
            {
                return null;
            }

            string? prefetchHash = null;
            if (playerData.Prefetch is { } prefetchFile)
            {
                var prefetch = await fileTransfer.IngestAsync(prefetchFile, cancellationToken).ConfigureAwait(false);
                if (prefetch == FileTransferStatus.Ready)
                {
                    prefetchHash = prefetchFile.Blake3Hash.ToUpperInvariant();
                }
            }

            return new PulsarData
            {
                CurrentHash = playerData.Current.Blake3Hash.ToUpperInvariant(),
                PrefetchHash = prefetchHash ?? string.Empty,
                Cursor = playerData.Payload
            };
        }

        private static LocalCaptureResult SelectedCapture(PulsarData? captured)
        {
            return new LocalCaptureResult(FieldDefinition.CreatePatch(Encode(captured)));
        }
    }
}
