using LightlessSync.WebAPI.Files.Models;

namespace LightlessSync.WebAPI.Files
{
    internal sealed record QueuedDownloadBatch(string StatusKey, List<DownloadFileTransfer> Items)
    {
        public static QueuedDownloadBatch[] Create(IReadOnlyList<DownloadFileTransfer> downloads, int maxBatchesPerHost)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(maxBatchesPerHost, 1);
            List<QueuedDownloadBatch> result = [];
            foreach (IGrouping<string, DownloadFileTransfer> group in downloads.GroupBy(static download =>
                     {
                         Uri uri = download.DownloadUri;
                         return $"{uri.Host}:{uri.Port}";
                     }, StringComparer.Ordinal))
            {
                List<DownloadFileTransfer> items = group.ToList();
                int chunkSize = (items.Count - 1) / Math.Min(maxBatchesPerHost, items.Count) + 1;
                int batchCount = (items.Count - 1) / chunkSize + 1;
                List<DownloadFileTransfer>[] batches = Balance(items, batchCount, chunkSize);
                for (int index = 0; index < batches.Length; index++)
                    result.Add(new QueuedDownloadBatch($"{group.Key}#{index + 1}", batches[index]));
            }

            return result.ToArray();
        }

        private static List<DownloadFileTransfer>[] Balance(List<DownloadFileTransfer> items, int batchCount, int chunkSize)
        {
            if (batchCount == 1)
                return [items];

            UInt128 originalMaximum = 0;
            UInt128 originalSize = 0;
            for (int index = 0; index < items.Count; index++)
            {
                originalSize += (ulong)Math.Max(0, items[index].Total);
                if ((index + 1) % chunkSize == 0 || index == items.Count - 1)
                {
                    originalMaximum = UInt128.Max(originalMaximum, originalSize);
                    originalSize = 0;
                }
            }

            List<DownloadFileTransfer>[] batches = new List<DownloadFileTransfer>[batchCount];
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

            for (int index = 0; index < batchCount; index++)
            {
                int start = index * chunkSize;
                batches[index] = items.GetRange(start, Math.Min(chunkSize, items.Count - start));
            }

            return batches;
        }
    }
}
