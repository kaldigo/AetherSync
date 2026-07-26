namespace LightlessSync.Services.CharaData.Models;

/// <summary> identifies one character by its table slot and observed address </summary>
internal readonly record struct ActorIdentity(int TableIndex, nint Address, string Name);
