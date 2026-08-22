using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using LightlessSync.Interop.Ipc.Framework;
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
    private readonly ICallGateSubscriber<(int, int)> _getApiVersion;
    private readonly ICallGateSubscriber<int, string, string?> _getHeelsTag;
    private readonly ICallGateSubscriber<ushort, string, bool> _setPose;

    public IpcCallerLivePose(
        ILogger<IpcCallerLivePose> logger,
        IDalamudPluginInterface pluginInterface,
        LightlessMediator mediator)
        : base(logger, mediator, pluginInterface, LivePoseDescriptor)
    {
        _logger = logger;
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

    internal bool ReapplyRetainedPoseOnFrameworkThread(int objectIndex)
    {
        if (!APIAvailable
            || objectIndex is < FirstRemoteObjectIndex or >= RemoteObjectIndexLimit)
        {
            return false;
        }

        var tag = _getHeelsTag.InvokeFunc(objectIndex, PoseTag);
        if (string.IsNullOrEmpty(tag))
            return true;

        _setPose.InvokeAction((ushort)objectIndex, DecodePoseTag(tag));
        return true;
    }

    private static string DecodePoseTag(string tag)
    {
        using var compressed = new MemoryStream(Convert.FromBase64String(tag));
        using var gzip = new GZipStream(compressed, CompressionMode.Decompress);
        using var reader = new StreamReader(gzip, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
