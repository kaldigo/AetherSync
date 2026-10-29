using System.Collections.Immutable;
using TransientRecord = LightlessSync.FileCache.TransientResourceManager.TransientRecord;

namespace LightlessSync.FileCache
{
    internal sealed class TransientRecording
    {
        private readonly Lock _stateLock = new();
        private readonly Dictionary<TransientRecord, int> _indices = [];
        private ImmutableList<TransientRecord> _records = [];

        public ImmutableList<TransientRecord> Snapshot => Volatile.Read(ref _records);

        public bool Add(TransientRecord record)
        {
            lock (_stateLock)
            {
                if (!_indices.TryAdd(record, _records.Count))
                {
                    return false;
                }

                Volatile.Write(ref _records, _records.Add(record));
                return true;
            }
        }

        public void SetSelection(TransientRecord record, bool addTransient)
        {
            lock (_stateLock)
            {
                if (_indices.TryGetValue(record, out int index) && _records[index].AddTransient != addTransient)
                {
                    Volatile.Write(ref _records, _records.SetItem(index, _records[index] with { AddTransient = addTransient }));
                }
            }
        }

        public ImmutableList<TransientRecord> TakeSnapshot()
        {
            lock (_stateLock)
            {
                ImmutableList<TransientRecord> snapshot = _records;
                _indices.Clear();
                Volatile.Write(ref _records, ImmutableList<TransientRecord>.Empty);
                return snapshot;
            }
        }

        public void Clear()
        {
            TakeSnapshot();
        }
    }
}
