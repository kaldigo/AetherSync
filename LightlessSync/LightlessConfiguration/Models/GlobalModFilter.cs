namespace LightlessSync.LightlessConfiguration.Models;

[Flags]
public enum GlobalModFilter
{
    None = 0,
    Vfx = 1 << 0,
    Sound = 1 << 1,
    Animations = 1 << 2,
    Mounts = 1 << 3,
    Minions = 1 << 4,
    FashionAccessories = 1 << 5,
    Pets = 1 << 6,
}
