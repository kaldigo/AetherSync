namespace LightlessSync.FileCache;

public enum FileCacheRefreshResult
{
    Unchanged = 0,
    ContentChangedManagedEntry = 1,
    ContentChangedExternalEntry = 2,
}
