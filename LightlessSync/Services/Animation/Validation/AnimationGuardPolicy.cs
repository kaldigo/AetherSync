namespace LightlessSync.Services.Animation;

internal enum AnimationRejectionKind
{
    Malformed,
    Unsupported,
    LimitExceeded,
}

internal sealed record AnimationRejection(AnimationRejectionKind Kind, string Reason);

internal static class AnimationGuardPolicy
{
    internal const int MaximumPapBytes = 64 * 1024 * 1024;
    internal const long MaximumCodecWork = 16_000_000;
    internal const int NativeByteArrayReadableTail = 16;
}
