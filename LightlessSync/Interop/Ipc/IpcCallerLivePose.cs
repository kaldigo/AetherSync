using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging;
using System.IO.Compression;
using System.Text;

namespace LightlessSync.Interop.Ipc;

public sealed class IpcCallerLivePose : IpcServiceBase
{
    private const string PoseTag = "LivePose_v2";
    private const int FirstRemoteObjectIndex = 2;
    private const int RemoteObjectIndexLimit = 200;

    private static readonly IpcServiceDescriptor LivePoseDescriptor = new("SimpleHeels", "LivePose", new Version(0, 0, 0, 0));

    private readonly ILogger<IpcCallerLivePose> _logger;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly ICallGateSubscriber<(int, int)> _getApiVersion;
    private readonly ICallGateSubscriber<int, string, string?> _getHeelsTag;
    private readonly ICallGateSubscriber<ushort, string, bool> _setPose;

    public IpcCallerLivePose(
        ILogger<IpcCallerLivePose> logger,
        IDalamudPluginInterface pluginInterface,
        DalamudUtilService dalamudUtil,
        LightlessMediator mediator)
        : base(logger, mediator, pluginInterface, LivePoseDescriptor)
    {
        _logger = logger;
        _dalamudUtil = dalamudUtil;
        _getApiVersion = pluginInterface.GetIpcSubscriber<(int, int)>("LivePose.ApiVersion");
        _getHeelsTag = pluginInterface.GetIpcSubscriber<int, string, string?>("SimpleHeels.GetTag");
        _setPose = pluginInterface.GetIpcSubscriber<ushort, string, bool>("LivePose.SetPose");

        CheckAPI();
    }

    protected override IpcConnectionState EvaluateState()
    {
        var state = base.EvaluateState();
        if (state != IpcConnectionState.Available)
            return state;

        try
        {
            return _getApiVersion.InvokeFunc() is { Item1: 1, Item2: >= 0 }
                ? IpcConnectionState.Available
                : IpcConnectionState.VersionMismatch;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to query LivePose API version");
            return IpcConnectionState.Error;
        }
    }

    internal Task ReapplyRetainedPoseAsync(GameObjectHandler handler, CancellationToken token)
    {
        if (!APIAvailable)
            return Task.CompletedTask;

        return _dalamudUtil.RunOnFrameworkThread(() => ReapplyRetainedPoseOnFrameworkThread(handler), token);
    }

    private void ReapplyRetainedPoseOnFrameworkThread(GameObjectHandler handler)
    {
        if (!APIAvailable
            || !IpcTargetResolver.TryGetGameObjectIndex(handler, out var objectIndex)
            || objectIndex is < FirstRemoteObjectIndex or >= RemoteObjectIndexLimit)
        {
            return;
        }

        var tag = _getHeelsTag.InvokeFunc(objectIndex, PoseTag);
        if (string.IsNullOrEmpty(tag))
            return;

        _setPose.InvokeAction(objectIndex, DecodePoseTag(tag));
    }

    internal static string DecodePoseTag(string tag)
    {
        using var compressed = new MemoryStream(Convert.FromBase64String(tag));
        using var gzip = new GZipStream(compressed, CompressionMode.Decompress);
        using var reader = new StreamReader(gzip, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
