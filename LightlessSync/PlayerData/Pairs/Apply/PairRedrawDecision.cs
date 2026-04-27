namespace LightlessSync.PlayerData.Pairs;

internal enum PairRedrawDecision
{
    None = 0,
    SoftReapply = 1,
    DeferredSoftReapply = 2,
    HardRedraw = 3,
}
