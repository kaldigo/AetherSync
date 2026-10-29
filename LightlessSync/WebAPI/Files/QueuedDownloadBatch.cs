using LightlessSync.WebAPI.Files.Models;

namespace LightlessSync.WebAPI.Files
{
    internal sealed record QueuedDownloadBatch(string StatusKey, List<DownloadFileTransfer> Items)
    {
        public static QueuedDownloadBatch[] Create(IReadOnlyList<DownloadFileTransfer> downloads, int maxBatchesPerHost)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(maxBatchesPerHost, 1);
            List<QueuedDownloadBatch> result = [];
            foreach (IGrouping<(string Host, int Port), DownloadFileTransfer> group in downloads.GroupBy(static download =>
                     {
                         Uri uri = download.DownloadUri;
                         return (uri.Host, uri.Port);
                     }))
            {
                List<DownloadFileTransfer> items = group.ToList();
                int chunkSize = (items.Count - 1) / Math.Min(maxBatchesPerHost, items.Count) + 1;
                int batchCount = (items.Count - 1) / chunkSize + 1;
                List<DownloadFileTransfer>[] batches = Balance(items, batchCount, chunkSize);
                for (int index = 0; index < batches.Length; index++)
                    result.Add(new QueuedDownloadBatch($"{group.Key.Host}:{group.Key.Port}#{index + 1}", batches[index]));
            }

            return result.ToArray();
        }

        private static List<DownloadFileTransfer>[] Balance(List<DownloadFileTransfer> items, int batchCount, int chunkSize)
        {
            if (batchCount == 1)
                return [items];

            UInt128 originalMaximum = 0;
            UInt128 totalSize = 0;
            ulong largestFile = 0;
            for (int batch = 0; batch < batchCount; batch++)
            {
                UInt128 originalSize = 0;
                int start = batch * chunkSize;
                int end = start + Math.Min(chunkSize, items.Count - start);
                for (int index = start; index < end; index++)
                {
                    ulong size = (ulong)Math.Max(0, items[index].Total);
                    originalSize += size;
                    largestFile = Math.Max(largestFile, size);
                }

                totalSize += originalSize;
                originalMaximum = UInt128.Max(originalMaximum, originalSize);
            }

            List<DownloadFileTransfer>[] batches = new List<DownloadFileTransfer>[batchCount];
            if (originalMaximum > largestFile && (originalMaximum - 1) * (uint)batchCount >= totalSize)
            {
                UInt128[] sizes = new UInt128[batchCount];
                for (int index = 0; index < batchCount; index++)
                    batches[index] = new List<DownloadFileTransfer>(chunkSize);

                foreach (DownloadFileTransfer item in items.OrderByDescending(static item => item.Total)
                             .ThenBy(static item => item.Hash, StringComparer.OrdinalIgnoreCase))
                {
                    int next = 0;
                    for (int index = 1; index < batchCount; index++)
                    {
                        if (sizes[index] < sizes[next]
                            || sizes[index] == sizes[next] && batches[index].Count < batches[next].Count)
                            next = index;
                    }

                    batches[next].Add(item);
                    sizes[next] += (ulong)Math.Max(0, item.Total);
                }

                if (sizes.Max() < originalMaximum)
                    return batches;
            }

            for (int index = 0; index < batchCount; index++)
            {
                int start = index * chunkSize;
                batches[index] = items.GetRange(start, Math.Min(chunkSize, items.Count - start));
            }

            return batches;
        }
    }
}
