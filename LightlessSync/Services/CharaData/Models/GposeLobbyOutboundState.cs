using LightlessSync.API.Data;
using LightlessSync.API.Dto.CharaData;

namespace LightlessSync.Services.CharaData.Models;

internal readonly record struct GposePosePublication(PoseData Data, int ResendRevision, bool ShouldSend);
internal readonly record struct GposeWorldPublication(WorldData Data, int ResendRevision, bool ShouldSend);

/// <summary> owns generated and acknowledged outbound data for one lobby session </summary>
internal sealed class GposeLobbyOutboundState
{
    private readonly Lock _lock = new();
    private readonly ResendState _poseResend = new();
    private readonly ResendState _worldResend = new();
    private (CharacterData ApiData, CharaDataDownloadDto Dto)? _characterData;
    private PoseData? _fullPose;
    private PoseData? _lastSentDelta;
    private WorldData? _lastSentWorld;
    private int _poseGenerationCount;

    internal (CharacterData ApiData, CharaDataDownloadDto Dto)? CharacterData
    {
        get
        {
            lock (_lock)
            {
                return _characterData;
            }
        }
        set
        {
            lock (_lock)
            {
                _characterData = value;
            }
        }
    }

    internal WorldData? LastSentWorld
    {
        get
        {
            lock (_lock)
            {
                return _lastSentWorld;
            }
        }
    }

    internal GposePosePublication CreatePosePublication(string poseJson)
    {
        lock (_lock)
        {
            var resend = _poseResend.Capture();
            var baseline = resend.Required || _poseGenerationCount++ >= 12 ? null : _fullPose;
            var data = GposePoseCodec.FromBrioJson(poseJson, baseline);
            if (!data.IsDelta)
            {
                _fullPose = data;
                _poseGenerationCount = 0;
            }

            return new GposePosePublication(data, resend.Revision,
                GposePoseCodec.ShouldSend(data, _lastSentDelta, resend.Required));
        }
    }

    internal void Acknowledge(in GposePosePublication publication)
    {
        lock (_lock)
        {
            _poseResend.Acknowledge(publication.ResendRevision);
            _lastSentDelta = publication.Data.IsDelta ? publication.Data : null;
        }
    }

    internal GposeWorldPublication CreateWorldPublication(WorldData data)
    {
        lock (_lock)
        {
            var resend = _worldResend.Capture();
            return new GposeWorldPublication(data, resend.Revision,
                resend.Required || data != _lastSentWorld);
        }
    }

    internal void Acknowledge(in GposeWorldPublication publication)
    {
        lock (_lock)
        {
            _worldResend.Acknowledge(publication.ResendRevision);
            _lastSentWorld = publication.Data;
        }
    }

    internal void ForceResend()
    {
        lock (_lock)
        {
            _poseResend.Force();
            _worldResend.Force();
        }
    }

    internal void ResetForGposeTransition()
    {
        lock (_lock)
        {
            _characterData = null;
            _poseGenerationCount = 0;
            _poseResend.Force();
            _worldResend.Force();
        }
    }

    private sealed class ResendState
    {
        private int _acknowledged;
        private int _revision = 1;

        internal (int Revision, bool Required) Capture()
            => (_revision, _acknowledged != _revision);

        internal void Acknowledge(int revision)
            => _acknowledged = Math.Max(_acknowledged, revision);

        internal void Force()
            => _revision++;
    }
}
