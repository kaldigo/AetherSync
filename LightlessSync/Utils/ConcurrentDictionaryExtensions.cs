using System.Collections.Concurrent;

namespace LightlessSync.Utils;

internal static class ConcurrentDictionaryExtensions
{
    public static List<KeyValuePair<TKey, TValue>> Snapshot<TKey, TValue>(this ConcurrentDictionary<TKey, TValue> source)
        where TKey : notnull
    {
        var snapshot = new List<KeyValuePair<TKey, TValue>>(source.Count);
        foreach (var entry in source)
        {
            snapshot.Add(entry);
        }

        return snapshot;
    }

    public static List<TKey> SnapshotKeys<TKey, TValue>(this ConcurrentDictionary<TKey, TValue> source)
        where TKey : notnull
    {
        var snapshot = new List<TKey>(source.Count);
        foreach (var entry in source)
        {
            snapshot.Add(entry.Key);
        }

        return snapshot;
    }

    public static List<TValue> SnapshotValues<TKey, TValue>(this ConcurrentDictionary<TKey, TValue> source)
        where TKey : notnull
    {
        var snapshot = new List<TValue>(source.Count);
        foreach (var entry in source)
        {
            snapshot.Add(entry.Value);
        }

        return snapshot;
    }
}
