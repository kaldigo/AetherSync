using LightlessSync.Services.ActorTracking;

namespace LightlessSync.Services.CharaData.Models;

/// <summary> retains one tracked character lifetime across asynchronous work </summary>
internal readonly record struct ActorIdentity(ActorObjectService.ActorDescriptor Descriptor, string Name)
{
    public int TableIndex => Descriptor.ObjectIndex;
    public nint Address => Descriptor.Address;
}
