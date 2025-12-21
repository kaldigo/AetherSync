namespace LightlessSync.FileCache;

public enum FileState
{
    Valid,
    RequireUpdate,
    RequireDeletion,
    RequireRehash
}