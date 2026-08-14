using Dalamud.Plugin;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.Interop.Ipc.Penumbra;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging;
using Penumbra.Api.Enums;
using Penumbra.Api.Helpers;
using Penumbra.Api.IpcSubscribers;

namespace LightlessSync.Interop.Ipc;

public sealed class IpcCallerPenumbra : IpcServiceBase
{
    private static readonly IpcServiceDescriptor PenumbraDescriptor = new("Penumbra", "Penumbra", new Version(1, 2, 0, 22));

    private readonly PenumbraCollections _collections;
    private readonly PenumbraResource _resources;
    private readonly PenumbraRedraw _redraw;
    private readonly PenumbraTexture _textures;

    private readonly DalamudUtilService _dalamudUtil;
    private readonly GetEnabledState _penumbraEnabled;
    private readonly GetModDirectory _penumbraGetModDirectory;
    private readonly GetModList _penumbraGetModList;
    private readonly OpenMainWindow _penumbraOpenMainWindow;
    private readonly EventSubscriber _penumbraInit;
    private readonly EventSubscriber _penumbraDispose;
    private readonly EventSubscriber<bool> _penumbraEnabledChanged;
    private readonly EventSubscriber<string> _penumbraModAdded;
    private readonly EventSubscriber<string> _penumbraModDeleted;
    private readonly EventSubscriber<string, bool> _penumbraModDirectoryChanged;
    private readonly EventSubscriber<string, string> _penumbraModMoved;
    private readonly EventSubscriber<ModSettingChange, Guid, string, bool> _penumbraModSettingChanged;

    private bool _shownPenumbraUnavailable;
    private string? _modDirectory;

    internal IpcCallerPenumbra(
        ILogger<IpcCallerPenumbra> logger,
        IDalamudPluginInterface pluginInterface,
        DalamudUtilService dalamudUtil,
        LightlessMediator mediator,
        RedrawManager redrawManager) : base(logger, mediator, pluginInterface, PenumbraDescriptor)
    {
        _dalamudUtil = dalamudUtil;
        _penumbraEnabled = new GetEnabledState(pluginInterface);
        _penumbraGetModDirectory = new GetModDirectory(pluginInterface);
        _penumbraGetModList = new GetModList(pluginInterface);
        _penumbraOpenMainWindow = new OpenMainWindow(pluginInterface);
        _penumbraInit = Initialized.Subscriber(pluginInterface, HandlePenumbraInitialized);
        _penumbraDispose = Disposed.Subscriber(pluginInterface, HandlePenumbraDisposed);
        _penumbraEnabledChanged = EnabledChange.Subscriber(pluginInterface, HandlePenumbraEnabledChanged);
        _penumbraModAdded = ModAdded.Subscriber(pluginInterface, modDirectory => Mediator.Publish(new PenumbraModAddedMessage(modDirectory)));
        _penumbraModDeleted = ModDeleted.Subscriber(pluginInterface, modDirectory => Mediator.Publish(new PenumbraModDeletedMessage(modDirectory)));
        _penumbraModDirectoryChanged = ModDirectoryChanged.Subscriber(pluginInterface, HandlePenumbraModDirectoryChanged);
        _penumbraModMoved = ModMoved.Subscriber(pluginInterface, (previous, current) => Mediator.Publish(new PenumbraModMovedMessage(previous, current)));
        _penumbraModSettingChanged = ModSettingChanged.Subscriber(pluginInterface, HandlePenumbraModSettingChanged);
        _collections = RegisterInterop(new PenumbraCollections(logger, pluginInterface, dalamudUtil, mediator));
        _resources = RegisterInterop(new PenumbraResource(logger, pluginInterface, dalamudUtil, mediator));
        _redraw = RegisterInterop(new PenumbraRedraw(logger, pluginInterface, dalamudUtil, mediator, redrawManager));
        _textures = RegisterInterop(new PenumbraTexture(logger, pluginInterface, dalamudUtil, mediator, _redraw));

        SubscribeMediatorEvents();

        CheckAPI();
        CheckModDirectory();
    }

    public string? ModDirectory
    {
        get => _modDirectory;
        private set
        {
            if (string.Equals(_modDirectory, value, StringComparison.Ordinal))
            {
                return;
            }

            _modDirectory = value;
            Mediator.Publish(new PenumbraDirectoryChangedMessage(_modDirectory));
        }
    }

    public Task<Guid> CreateTemporaryCollectionAsync(ILogger logger, string uid)
        => _collections.CreateTemporaryCollectionAsync(logger, uid);

    public Task<PenumbraApiEc?> RemoveTemporaryCollectionAsync(
        ILogger logger,
        Guid applicationId,
        Guid collectionId,
        CancellationToken cancellationToken = default)
        => _collections.RemoveTemporaryCollectionAsync(logger, applicationId, collectionId, cancellationToken);

    public Task<bool> ApplyTemporaryCollectionStateAsync(
        ILogger logger,
        Guid applicationId,
        PenumbraTemporaryCollectionState state,
        CancellationToken cancellationToken = default)
        => _collections.ApplyTemporaryCollectionStateAsync(logger, applicationId, state, cancellationToken);

    public Task<(bool ObjectValid, bool IndividualSet, Guid CollectionId, string CollectionName)?> GetCollectionForObjectAsync(int objectIndex)
        => _collections.GetCollectionForObjectAsync(objectIndex);

    public Task<Dictionary<string, HashSet<string>>?> GetCharacterData(ILogger logger, GameObjectHandler handler)
        => _resources.GetCharacterDataAsync(logger, handler);

    public Task<Dictionary<string, HashSet<string>>?> GetGameObjectResourcePathsAsync(ILogger logger, ushort objectIndex)
        => _resources.GetGameObjectResourcePathsAsync(logger, objectIndex);

    public Task<Dictionary<string, HashSet<string>>?[]> GetGameObjectResourcePathsAsync(ushort[] objectIndices)
        => _resources.GetGameObjectResourcePathsAsync(objectIndices);

    public string GetMetaManipulations()
        => _resources.GetMetaManipulations();

    public Task<(string[] forward, string[][] reverse)> ResolvePathsAsync(string[] forward, string[] reverse)
        => _resources.ResolvePathsAsync(forward, reverse);

    public string ResolveGameObjectPath(string gamePath, int objectIndex)
        => _resources.ResolveGameObjectPath(gamePath, objectIndex);

    public string[] ReverseResolveGameObjectPath(string moddedPath, int objectIndex)
        => _resources.ReverseResolveGameObjectPath(moddedPath, objectIndex);

    public Task RedrawAsync(ILogger logger, GameObjectHandler handler, Guid applicationId, CancellationToken token)
        => _redraw.RedrawAsync(logger, handler, applicationId, token);

    internal Task RedrawIfNeededAsync(
        ILogger logger,
        GameObjectHandler handler,
        Guid applicationId,
        Func<bool> shouldRedraw,
        CancellationToken token)
        => _redraw.RedrawIfNeededAsync(logger, handler, applicationId, shouldRedraw, token);

    public Task<bool> RedrawDirectAsync(ILogger logger, GameObjectHandler handler, Guid applicationId, CancellationToken token)
        => _redraw.RedrawDirectAsync(logger, handler, applicationId, token);

    public void RequestImmediateRedraw(int objectIndex, RedrawType redrawType)
        => _redraw.RequestImmediateRedraw(objectIndex, redrawType);

    public Task ConvertTextureFiles(ILogger logger, IReadOnlyList<TextureConversionJob> jobs, IProgress<TextureConversionProgress>? progress, CancellationToken token, bool requestRedraw = true)
        => _textures.ConvertTextureFilesAsync(logger, jobs, progress, token, requestRedraw);

    public Task ConvertTextureFileDirectAsync(TextureConversionJob job, CancellationToken token)
        => _textures.ConvertTextureFileDirectAsync(job, token);

    public async Task<string?> GetModDisplayNameAsync(string modFolderName)
    {
        if (!APIAvailable || string.IsNullOrEmpty(modFolderName))
        {
            return null;
        }

        try
        {
            var modList = await _dalamudUtil.RunOnFrameworkThread(() => _penumbraGetModList.Invoke()).ConfigureAwait(false);
            foreach (var (directory, name) in modList)
            {
                if (string.Equals(directory, modFolderName, StringComparison.OrdinalIgnoreCase))
                {
                    return name;
                }
            }

            return null;
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to resolve Penumbra mod name for folder {folder}", modFolderName);
            return null;
        }
    }

    public void OpenModPage(string modFolderName, string modName = "")
    {
        if (!APIAvailable || string.IsNullOrEmpty(modFolderName))
        {
            return;
        }

        try
        {
            var result = _penumbraOpenMainWindow.Invoke(TabType.Mods, modFolderName, modName);
            if (result != PenumbraApiEc.Success)
            {
                Logger.LogDebug("OpenMainWindow Penumbra for mod {folder} returned {result}", modFolderName, result);
            }
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to open Penumbra mod page for {folder}", modFolderName);
        }
    }

    public void CheckModDirectory()
    {
        if (!APIAvailable)
        {
            ModDirectory = string.Empty;
            return;
        }

        try
        {
            ModDirectory = NormalizeModDirectory(_penumbraGetModDirectory.Invoke());
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to resolve Penumbra mod directory");
        }
    }

    protected override bool IsPluginEnabled(IExposedPlugin plugin)
    {
        try
        {
            return _penumbraEnabled.Invoke();
        }
        catch
        {
            return false;
        }
    }

    protected override void OnConnectionStateChanged(IpcConnectionState previous, IpcConnectionState current)
    {
        base.OnConnectionStateChanged(previous, current);

        if (current == IpcConnectionState.Available)
        {
            _shownPenumbraUnavailable = false;
            if (string.IsNullOrEmpty(ModDirectory))
            {
                CheckModDirectory();
            }

            return;
        }

        ModDirectory = string.Empty;
        _redraw.CancelPendingRedraws();
        if (_shownPenumbraUnavailable || current == IpcConnectionState.Unknown)
        {
            return;
        }

        _shownPenumbraUnavailable = true;
        Mediator.Publish(new NotificationMessage(
            "Penumbra inactive",
            "Your Penumbra installation is not active or out of date. Update Penumbra and/or the Enable Mods setting in Penumbra to continue to use Lightless. If you just updated Penumbra, ignore this message.",
            NotificationType.Error));
    }

    private void SubscribeMediatorEvents()
    {
        Mediator.Subscribe<PenumbraRedrawCharacterMessage>(this, msg =>
        {
            _redraw.RequestImmediateRedraw(msg.Character.ObjectIndex, RedrawType.AfterGPose);
        });

        Mediator.Subscribe<DalamudLoginMessage>(this, _ => _shownPenumbraUnavailable = false);
    }

    private void HandlePenumbraInitialized()
    {
        CheckAPI();
        CheckModDirectory();
        _redraw.RequestImmediateRedraw(0, RedrawType.Redraw);
        Mediator.Publish(new PenumbraInitializedMessage());
    }

    private void HandlePenumbraDisposed()
    {
        _redraw.CancelPendingRedraws();
        ModDirectory = string.Empty;
        Mediator.Publish(new PenumbraDisposedMessage());
        SetConnectionState(IpcConnectionState.NotReady);
    }

    private void HandlePenumbraEnabledChanged(bool enabled)
    {
        if (enabled)
        {
            CheckAPI();
            return;
        }

        SetConnectionState(IpcConnectionState.PluginDisabled);
    }

    private void HandlePenumbraModDirectoryChanged(string path, bool valid)
        => ModDirectory = valid ? NormalizeModDirectory(path) : string.Empty;

    private void HandlePenumbraModSettingChanged(ModSettingChange change, Guid _, string __, bool ___)
    {
        Mediator.Publish(new PenumbraModSettingChangedMessage(change));
        if (change == ModSettingChange.EnableState)
        {
            CheckAPI();
        }
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);

        if (!disposing)
        {
            return;
        }

        _penumbraModSettingChanged.Dispose();
        _penumbraModMoved.Dispose();
        _penumbraModDirectoryChanged.Dispose();
        _penumbraModDeleted.Dispose();
        _penumbraModAdded.Dispose();
        _penumbraEnabledChanged.Dispose();
        _penumbraDispose.Dispose();
        _penumbraInit.Dispose();
    }

    private static string NormalizeModDirectory(string? path)
        => string.IsNullOrWhiteSpace(path)
            ? string.Empty
            : Path.TrimEndingDirectorySeparator(path);
}
