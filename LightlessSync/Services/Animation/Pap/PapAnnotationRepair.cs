using FFXIVClientStructs.Havok.Animation.Animation;
using FFXIVClientStructs.Havok.Common.Base.Container.Array;

namespace LightlessSync.Services.Animation;

internal sealed unsafe class PapAnnotationRepair : IDisposable
{
    private readonly List<Backup> _backups = [];
    private sealed record Backup(nint Animation, hkArray<hkaAnnotationTrack> Array, hkaAnnotationTrack[] Tracks);

    internal bool TryRemap(hkaAnimation* animation, ReadOnlySpan<int> keptTracks, int oldTrackCount, out string reason)
    {
        reason = string.Empty;
        hkArray<hkaAnnotationTrack> original = animation->AnnotationTracks;
        if (original.Length == 0)
            return true;
        if (original.Length < 0 || original.Length > original.Capacity || original.Data == null)
        {
            reason = "Invalid annotation track array";
            return false;
        }
        if (original.Length > oldTrackCount)
        {
            reason = "Annotation tracks exceed the transform track mapping";
            return false;
        }
        int previous = -1;
        foreach (int track in keptTracks)
        {
            if (track <= previous || track >= oldTrackCount)
            {
                reason = "Invalid annotation track selection";
                return false;
            }
            previous = track;
        }

        hkaAnnotationTrack[] saved = new ReadOnlySpan<hkaAnnotationTrack>(original.Data, original.Length).ToArray();
        _backups.Add(new((nint)animation, original, saved));
        int write = 0;
        foreach (int track in keptTracks)
        {
            if (track >= original.Length)
                break;
            original.Data[write++] = saved[track];
        }
        animation->AnnotationTracks.Length = write;
        return true;
    }

    internal void RestoreLatest(hkaAnimation* animation)
    {
        if (_backups.Count == 0 || _backups[^1].Animation != (nint)animation)
            throw new InvalidOperationException("Animation was not the latest annotation repair");
        Restore(_backups[^1]);
        _backups.RemoveAt(_backups.Count - 1);
    }

    private static void Restore(Backup backup)
    {
        backup.Tracks.AsSpan().CopyTo(new Span<hkaAnnotationTrack>(backup.Array.Data, backup.Array.Length));
        ((hkaAnimation*)backup.Animation)->AnnotationTracks = backup.Array;
    }

    public void Dispose()
    {
        for (int i = _backups.Count - 1; i >= 0; --i)
        {
            Restore(_backups[i]);
        }
        _backups.Clear();
    }
}
