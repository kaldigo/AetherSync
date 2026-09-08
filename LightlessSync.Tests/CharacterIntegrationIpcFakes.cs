using LightlessSync.API.Data.Enum;
using LightlessSync.FileCache;
using LightlessSync.Interop.Ipc;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.Interop.Ipc.Penumbra;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.PlayerData.Integrations;
using Microsoft.Extensions.DependencyInjection;
using Penumbra.Api.Enums;
using Pulsar.Api;

namespace LightlessSync.Tests
{
    internal sealed class TestLocalCaptureEnvironment(
        Func<ObjectKind, CancellationToken, ValueTask<bool>> ensureReady,
        Func<CharacterSyncSnapshot, IReadOnlyDictionary<ObjectKind, LocalModCaptureSidecar>, LocalCaptureContext>
            createContext) : ILocalFullCaptureEnvironment
    {
        public ValueTask<bool> EnsureReadyAsync(ObjectKind objectKind, CancellationToken cancellationToken)
        {
            return ensureReady(objectKind, cancellationToken);
        }

        public LocalCaptureContext CreateContext(CharacterSyncSnapshot snapshot,
            IReadOnlyDictionary<ObjectKind, LocalModCaptureSidecar> currentModSidecars)
        {
            return createContext(snapshot, currentModSidecars);
        }
    }

    internal sealed class TestGlamourerCharacterIpc : IGlamourerCharacterIpc
    {
        public Func<IpcConnectionState> GetState { get; init; } = static () => IpcConnectionState.Available;

        public Func<nint, CancellationToken, ValueTask<string>> CaptureCustomization { get; init; } =
            static (_, _) => ValueTask.FromResult(string.Empty);

        public Func<int, string, Guid, bool> Reconcile { get; init; } = static (_, _, _) => true;

        public Func<int, Guid, bool> RevertByObjectIndex { get; init; } = static (_, _) => true;

        public Func<string, Guid, ValueTask<bool>> RevertByName { get; init; } = static (_, _) => ValueTask.FromResult(true);

        public IpcConnectionState State => GetState();

        public ValueTask<string> CaptureCustomizationAsync(nint address, CancellationToken cancellationToken)
        {
            return CaptureCustomization(address, cancellationToken);
        }

        public bool ReconcileOnFrameworkThread(int objectIndex, string customization, Guid applicationId)
        {
            return Reconcile(objectIndex, customization, applicationId);
        }

        public bool TryRevertByObjectIndexOnFrameworkThread(int objectIndex, Guid applicationId)
        {
            return RevertByObjectIndex(objectIndex, applicationId);
        }

        public ValueTask<bool> TryRevertByNameAsync(string name, Guid applicationId)
        {
            return RevertByName(name, applicationId);
        }
    }

    internal sealed class TestCustomizePlusCharacterIpc : ICustomizePlusCharacterIpc
    {
        public Func<IpcConnectionState> GetState { get; init; } = static () => IpcConnectionState.Available;

        public Func<nint, CancellationToken, ValueTask<string>> CaptureScale { get; init; } =
            static (_, _) => ValueTask.FromResult(string.Empty);

        public Func<int, string, Guid?, CustomizePlusMutationResult> Reconcile { get; init; } = static (_, value, _) =>
            CustomizePlusMutationResult.Applied(string.IsNullOrEmpty(value) ? null : Guid.NewGuid());

        public Func<Guid, ValueTask<bool>> RevertById { get; init; } = static _ => ValueTask.FromResult(true);

        public IpcConnectionState State => GetState();

        public ValueTask<string> CaptureScaleAsync(nint address, CancellationToken cancellationToken)
        {
            return CaptureScale(address, cancellationToken);
        }

        public CustomizePlusMutationResult ReconcileOnFrameworkThread(int objectIndex, string scale, Guid? currentProfileId)
        {
            return Reconcile(objectIndex, scale, currentProfileId);
        }

        public ValueTask<bool> TryRevertByIdAsync(Guid profileId)
        {
            return RevertById(profileId);
        }
    }

    internal sealed class TestSimpleHeelsCharacterIpc : ISimpleHeelsCharacterIpc
    {
        public Func<IpcConnectionState> GetState { get; init; } = static () => IpcConnectionState.Available;

        public Func<CancellationToken, ValueTask<string>> CaptureOffset { get; init; } =
            static _ => ValueTask.FromResult(string.Empty);

        public Func<int, string, bool> Apply { get; init; } = static (_, _) => true;

        public Func<int, bool> Restore { get; init; } = static _ => true;

        public IpcConnectionState State => GetState();

        public ValueTask<string> CaptureOffsetAsync(CancellationToken cancellationToken)
        {
            return CaptureOffset(cancellationToken);
        }

        public bool TryApplyOnFrameworkThread(int objectIndex, string offset)
        {
            return Apply(objectIndex, offset);
        }

        public bool TryRestoreOnFrameworkThread(int objectIndex)
        {
            return Restore(objectIndex);
        }
    }

    internal sealed class TestHonorificCharacterIpc : IHonorificCharacterIpc
    {
        public Func<IpcConnectionState> GetState { get; init; } = static () => IpcConnectionState.Available;

        public Func<CancellationToken, ValueTask<string>> CaptureTitle { get; init; } =
            static _ => ValueTask.FromResult(string.Empty);

        public Func<int, string, bool> Apply { get; init; } = static (_, _) => true;

        public Func<int, bool> Clear { get; init; } = static _ => true;

        public IpcConnectionState State => GetState();

        public ValueTask<string> CaptureTitleAsync(CancellationToken cancellationToken)
        {
            return CaptureTitle(cancellationToken);
        }

        public bool TryApplyOnFrameworkThread(int objectIndex, string title)
        {
            return Apply(objectIndex, title);
        }

        public bool TryClearOnFrameworkThread(int objectIndex)
        {
            return Clear(objectIndex);
        }
    }

    internal sealed class TestMoodlesCharacterIpc : IMoodlesCharacterIpc
    {
        public Func<IpcConnectionState> GetState { get; init; } = static () => IpcConnectionState.Available;

        public Func<nint, CancellationToken, ValueTask<string>> CaptureStatus { get; init; } =
            static (_, _) => ValueTask.FromResult(string.Empty);

        public Func<nint, string?> GetStatus { get; init; } = static _ => string.Empty;

        public Func<nint, string, bool> SetStatus { get; init; } = static (_, _) => true;

        public IpcConnectionState State => GetState();

        public ValueTask<string> CaptureStatusAsync(nint address, CancellationToken cancellationToken)
        {
            return CaptureStatus(address, cancellationToken);
        }

        public string? GetStatusOnFrameworkThread(nint address)
        {
            return GetStatus(address);
        }

        public bool TrySetStatusOnFrameworkThread(nint address, string status)
        {
            return SetStatus(address, status);
        }
    }

    internal sealed class TestPetNamesCharacterIpc : IPetNamesCharacterIpc
    {
        public Func<IpcConnectionState> GetState { get; init; } = static () => IpcConnectionState.Available;

        public Func<string> Capture { get; init; } = static () => string.Empty;

        public Func<string, bool> Apply { get; init; } = static _ => true;

        public Func<int, bool> Clear { get; init; } = static _ => true;

        public IpcConnectionState State => GetState();

        public string CaptureNames()
        {
            return Capture();
        }

        public bool TryApplyOnFrameworkThread(string nonEmptyNames)
        {
            return Apply(nonEmptyNames);
        }

        public bool TryClearOnFrameworkThread(int objectIndex)
        {
            return Clear(objectIndex);
        }
    }

    internal sealed class TestPulsarCharacterIpc : IPulsarCharacterIpc
    {
        private PulsarPlaybackState? _playback;
        private PulsarPlaybackState Playback => _playback ??= new PulsarPlaybackState(
            (address, current, prefetch, cursor) => State == IpcConnectionState.Available &&
                Apply(address, current, prefetch, cursor),
            address => State == IpcConnectionState.Available && Clear(address));

        public Func<Func<bool>, CancellationToken, ValueTask<bool>> ReleaseOnFramework { get; init; } =
            static (release, token) =>
            {
                token.ThrowIfCancellationRequested();
                return ValueTask.FromResult(release());
            };

        public Func<IpcConnectionState> GetState { get; init; } = static () => IpcConnectionState.Available;

        public Func<PulsarPlayerData?> Capture { get; init; } = static () => null;

        public Func<nint, string, string?, string, bool> Apply { get; init; } = static (_, _, _, _) => true;

        public Func<nint, bool> Clear { get; init; } = static _ => true;

        public IpcConnectionState State => GetState();

        public PulsarPlayerData? CapturePlayerData()
        {
            var state = State;
            if (state != IpcConnectionState.Available)
            {
                throw new OptionalPluginUnavailableForCaptureException("Pulsar", state);
            }

            return state == IpcConnectionState.Available
                ? Capture()
                : throw new InvalidOperationException(
                    $"Pulsar cannot provide an authoritative capture while its IPC state is {state}.");
        }

        public PulsarPlaybackHandle? TryApplyOnFrameworkThread(nint address, string currentPath, string? prefetchPath,
            string payload, PulsarPlaybackHandle? previous)
        {
            return Playback.Apply(address, currentPath, prefetchPath, payload, previous);
        }

        public bool TryClearOnFrameworkThread(nint address)
        {
            return Playback.Clear(address);
        }

        public ValueTask<bool> TryReleaseAsync(PulsarPlaybackHandle handle, CancellationToken cancellationToken)
        {
            return ReleaseOnFramework(() => Playback.Release(handle,
                CharacterIntegrationIpcState.IsMissingOrDisabled(State)), cancellationToken);
        }
    }

    internal sealed class TestPenumbraCapture : IPenumbraCapture
    {
        public Func<IReadOnlyDictionary<ObjectKind, GameObjectHandler>, ObjectKindSet, PenumbraCapturePurpose, bool,
            CancellationToken, Task<PenumbraCaptureResult>> Capture
        {
            get;
            init;
        } = static (_, objectKinds, _, includeManipulation, _) => Task.FromResult(
            new PenumbraCaptureResult(
                objectKinds.ToDictionary(static kind => kind, static _ => LocalModCaptureSidecar.Empty), string.Empty));

        public Task<PenumbraCaptureResult> CaptureAsync(IReadOnlyDictionary<ObjectKind, GameObjectHandler> trackedObjects,
            ObjectKindSet objectKinds, PenumbraCapturePurpose purpose, bool includeManipulation, CancellationToken token)
        {
            return Capture(trackedObjects, objectKinds, purpose, includeManipulation, token);
        }
    }

    internal sealed class TestPenumbraRealization : IPenumbraRealization
    {
        public IpcConnectionState ConnectionState { get; init; } = IpcConnectionState.MissingPlugin;

        public bool IsCollectionCurrent(PenumbraTemporaryCollectionHandle handle)
        {
            return false;
        }

        public Task<PenumbraRuntimeResult<PenumbraTemporaryCollectionHandle>> CreateTemporaryCollectionAsync(
            string collectionName)
        {
            return Task.FromResult(PenumbraRuntimeResult<PenumbraTemporaryCollectionHandle>.Unavailable());
        }

        public Task RunFrameworkTransactionAsync(Action action)
        {
            action();
            return Task.CompletedTask;
        }

        public PenumbraRuntimeResult<PenumbraTemporaryCollectionApplyResult> ReconcileOnFrameworkThread(
            PenumbraTemporaryCollectionHandle handle, Guid applicationId, PenumbraTemporaryCollectionState state)
        {
            return PenumbraRuntimeResult<PenumbraTemporaryCollectionApplyResult>.Unavailable();
        }

        public Task<PenumbraRuntimeResult<PenumbraApiEc?>> ReleaseAsync(PenumbraTemporaryCollectionHandle handle,
            Guid applicationId)
        {
            return Task.FromResult(PenumbraRuntimeResult<PenumbraApiEc?>.Unavailable());
        }

        public void RegisterJanitor(Guid collectionId) { }

        public void UnregisterJanitor(Guid collectionId) { }

        public void RelinquishJanitor(PairPenumbraSessionSnapshot collection) => collection.ModState.Dispose();
    }

    internal static class TestCharacterIntegrationComposition
    {
        public static GlamourerIntegration CreateGlamourer()
        {
            return new GlamourerIntegration(new TestGlamourerCharacterIpc());
        }

        public static CustomizePlusIntegration CreateCustomizePlus()
        {
            return new CustomizePlusIntegration(new TestCustomizePlusCharacterIpc());
        }

        public static SimpleHeelsIntegration CreateSimpleHeels()
        {
            return new SimpleHeelsIntegration(new TestSimpleHeelsCharacterIpc());
        }

        public static HonorificIntegration CreateHonorific()
        {
            return new HonorificIntegration(new TestHonorificCharacterIpc());
        }

        public static MoodlesIntegration CreateMoodles()
        {
            return new MoodlesIntegration(new TestMoodlesCharacterIpc());
        }

        public static PetNamesIntegration CreatePetNames()
        {
            return new PetNamesIntegration(new TestPetNamesCharacterIpc());
        }

        public static PenumbraIntegration CreatePenumbra()
        {
            return new PenumbraIntegration(new TestPenumbraCapture(), new TestPenumbraRealization(), new CacheLeaseRegistry());
        }

        public static CharacterSyncAlgebra CreateEngine(IEnumerable<CharacterFieldIntegration> integrations)
        {
            return new CharacterSyncAlgebra(integrations.SelectMany(static integration => integration.Fields));
        }

        public static CharacterFieldIntegration[] CreateCaptureSources(IEnumerable<CharacterFieldIntegration> integrations)
        {
            return integrations.ToArray();
        }

        public static IServiceCollection AddTestSyncIntegrations(this IServiceCollection services)
        {
            var penumbra = CreatePenumbra();
            var glamourer = CreateGlamourer();
            var customizePlus = CreateCustomizePlus();
            var simpleHeels = CreateSimpleHeels();
            var honorific = CreateHonorific();
            var moodles = CreateMoodles();
            var petNames = CreatePetNames();
            var pulsar = PulsarScenarioFixture.CreateStoppedIntegration();

            AddIntegration(services, penumbra);
            AddIntegration(services, glamourer);
            AddIntegration(services, customizePlus);
            AddIntegration(services, simpleHeels);
            AddIntegration(services, honorific);
            AddIntegration(services, moodles);
            AddIntegration(services, petNames);
            AddIntegration(services, pulsar);

            var composition = new IntegrationRegistry(glamourer, customizePlus, simpleHeels, honorific, moodles, petNames,
                penumbra, pulsar);
            services.AddSingleton(composition);
            services.AddSingleton(new CharacterSyncAlgebra(IntegrationRegistry.SchemaFields));
            services.AddSingleton(new PairIntegrationApplyRunner(composition));
            services.AddSingleton(new PairIntegrationCleanupFactory(composition));
            return services;
        }

        private static void AddIntegration<TIntegration>(IServiceCollection services, TIntegration integration)
            where TIntegration : CharacterFieldIntegration
        {
            services.AddSingleton(integration);
        }
    }
}
