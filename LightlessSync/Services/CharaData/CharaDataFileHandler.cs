using K4os.Compression.LZ4.Legacy;
using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.CharaData;
using LightlessSync.FileCache;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.PlayerData.Factories;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.Services.CharaData;
using LightlessSync.Services.CharaData.Models;
using LightlessSync.Services.Mediator;
using LightlessSync.UI.Models;
using LightlessSync.Utils;
using LightlessSync.WebAPI.Files;
using LightlessSync.WebAPI.Files.Models;
using Microsoft.Extensions.Logging;
using System.Buffers;

namespace LightlessSync.Services;

internal sealed class CharaDataFileHandler
{
    private const int McdfCopyBufferSize = 81920;

    private readonly DalamudUtilService _dalamudUtilService;
    private readonly FileCacheManager _fileCacheManager;
    private readonly FileDownloadManager _fileDownloadManager;
    private readonly FileUploadManager _fileUploadManager;
    private readonly GameObjectHandlerFactory _gameObjectHandlerFactory;
    private readonly GposeActorService _gposeActors;
    private readonly ILogger<CharaDataFileHandler> _logger;
    private readonly LightlessCharaFileDataFactory _lightlessCharaFileDataFactory;
    private readonly PlayerDataFactory _playerDataFactory;
    private readonly CharacterSyncAlgebra _syncAlgebra;
    private readonly NotificationService _notificationService;

    internal CharaDataFileHandler(ILogger<CharaDataFileHandler> logger, FileDownloadManager fileDownloadManager, FileUploadManager fileUploadManager, FileCacheManager fileCacheManager,
        DalamudUtilService dalamudUtilService, GposeActorService gposeActors, GameObjectHandlerFactory gameObjectHandlerFactory,
        PlayerDataFactory playerDataFactory, CharacterSyncAlgebra syncAlgebra, NotificationService notificationService)
    {
        _fileDownloadManager = fileDownloadManager;
        _logger = logger;
        _fileUploadManager = fileUploadManager;
        _fileCacheManager = fileCacheManager;
        _dalamudUtilService = dalamudUtilService;
        _gposeActors = gposeActors;
        _gameObjectHandlerFactory = gameObjectHandlerFactory;
        _playerDataFactory = playerDataFactory;
        _syncAlgebra = syncAlgebra;
        _notificationService = notificationService;
        _lightlessCharaFileDataFactory = new(fileCacheManager);
    }

    public void ComputeMissingFiles(CharaDataDownloadDto charaDataDownloadDto, out Dictionary<string, string> modPaths, out List<FileReplacementData> missingFiles)
    {
        modPaths = [];
        missingFiles = [];
        foreach (var file in charaDataDownloadDto.FileGamePaths)
        {
            var localCacheFile = _fileCacheManager.GetFileCacheByHash(file.HashOrFileSwap);
            if (localCacheFile == null)
            {
                var existingFile = missingFiles.Find(f => string.Equals(f.Hash, file.HashOrFileSwap, StringComparison.Ordinal));
                if (existingFile == null)
                {
                    missingFiles.Add(new FileReplacementData()
                    {
                        Hash = file.HashOrFileSwap,
                        GamePaths = [file.GamePath]
                    });
                }
                else
                {
                    existingFile.GamePaths = existingFile.GamePaths.Concat([file.GamePath]).ToArray();
                }
            }
            else
            {
                modPaths[file.GamePath] = localCacheFile.ResolvedFilepath;
            }
        }

        foreach (var swap in charaDataDownloadDto.FileSwaps)
        {
            modPaths[swap.GamePath] = swap.HashOrFileSwap;
        }
    }

    public async Task<CharacterData?> CreatePlayerData()
    {
        var chara = await _dalamudUtilService.GetPlayerCharacterAsync().ConfigureAwait(false);
        if (chara == null)
            return null;

        var actor = _dalamudUtilService.IsInGpose
            ? await _gposeActors.FindGposeMirrorAsync(chara.Name.TextValue).ConfigureAwait(false)
            : await _gposeActors.FindActorAsync(chara.Address).ConfigureAwait(false);
        if (actor == null)
            return null;

        using var tempHandler = await _gameObjectHandlerFactory.CreateAsync(ObjectKind.Player,
            () => _gposeActors.ResolveAddress(actor.Value), isPlayerRelated: false).ConfigureAwait(false);
        var capture = await _playerDataFactory.CapturePlayerAsync(tempHandler, CancellationToken.None).ConfigureAwait(false);
        if (capture is null)
        {
            return null;
        }

        return ProjectPlayerData(_syncAlgebra, capture.Value);
    }

    internal static CharacterData ProjectPlayerData(CharacterSyncAlgebra syncAlgebra, LocalFullCaptureResult capture)
    {
        var data = syncAlgebra.ExportFull(capture.Snapshot);

        data.PulsarData = null; // CharaData shouldn't save Pulsar playback data

        if (data.FileReplacements.TryGetValue(ObjectKind.Player, out var playerData) && playerData is not null)
        {
            foreach (var replacement in playerData)
            {
                replacement.GamePaths = [.. replacement.GamePaths.Where(IsSupportedCharaDataGamePath)];
            }

            playerData.RemoveAll(static replacement => replacement.GamePaths.Length == 0);
        }

        return data;
    }

    private static bool IsSupportedCharaDataGamePath(string gamePath)
    {
        return !gamePath.EndsWith(".pap", StringComparison.OrdinalIgnoreCase) &&
               !gamePath.EndsWith(".tmb", StringComparison.OrdinalIgnoreCase) &&
               !AssetPathClassifier.IsSoundPath(gamePath) &&
               (!(gamePath.EndsWith(".avfx", StringComparison.OrdinalIgnoreCase) ||
                  gamePath.EndsWith(".atex", StringComparison.OrdinalIgnoreCase)) ||
                gamePath.Contains("/weapon/", StringComparison.OrdinalIgnoreCase) ||
                gamePath.Contains("/equipment/", StringComparison.OrdinalIgnoreCase));
    }

    public async Task DownloadFilesAsync(GameObjectHandler tempHandler, List<FileReplacementData> missingFiles, Dictionary<string, string> modPaths, CancellationToken token)
    {
        var result = await _fileDownloadManager.DownloadFiles(tempHandler, missingFiles, token).ConfigureAwait(false);
        if (result.FailureKind == DownloadExecutionFailureKind.StorageUnavailable)
        {
            throw new IOException("Lightless storage does not have enough free space for the download.");
        }

        token.ThrowIfCancellationRequested();
        foreach (var file in missingFiles.SelectMany(m => m.GamePaths, (FileEntry, GamePath) => (FileEntry.Hash, GamePath)))
        {
            var localFile = _fileCacheManager.GetFileCacheByHash(file.Hash)?.ResolvedFilepath;
            if (localFile == null)
            {
                throw new FileNotFoundException("File not found locally.");
            }
            modPaths[file.GamePath] = localFile;
        }
    }

    public Task<(LightlessCharaFileHeader loadedCharaFile, long expectedLength)> LoadCharaFileHeader(string filePath)
    {
        try
        {
            using var unwrapped = File.OpenRead(filePath);
            using var lz4Stream = new LZ4Stream(unwrapped, LZ4StreamMode.Decompress, LZ4StreamFlags.HighCompression);
            using var reader = new BinaryReader(lz4Stream);
            var loadedCharaFile = LightlessCharaFileHeader.FromBinaryReader(filePath, reader);

            _logger.LogInformation("Read Lightless Chara File");
            _logger.LogInformation("Version: {ver}", (loadedCharaFile?.Version ?? -1));
            long expectedLength = 0;
            if (loadedCharaFile != null)
            {
                _logger.LogTrace("Data");
                foreach (var item in loadedCharaFile.CharaFileData.FileSwaps)
                {
                    foreach (var gamePath in item.GamePaths)
                    {
                        _logger.LogTrace("Swap: {gamePath} => {fileSwapPath}", gamePath, item.FileSwapPath);
                    }
                }

                var itemNr = 0;
                foreach (var item in loadedCharaFile.CharaFileData.Files)
                {
                    itemNr++;
                    expectedLength += item.Length;
                    foreach (var gamePath in item.GamePaths)
                    {
                        _logger.LogTrace("File {itemNr}: {gamePath} = {len}", itemNr, gamePath, item.Length.ToByteString());
                    }
                }

                _logger.LogInformation("Expected length: {expected}", expectedLength.ToByteString());
            }
            else
            {
                throw new InvalidOperationException("MCDF Header was null");
            }
            return Task.FromResult((loadedCharaFile, expectedLength));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not parse MCDF header of file {file}", filePath);
            throw;
        }
    }

    public Dictionary<string, string> McdfExtractFiles(LightlessCharaFileHeader? charaFileHeader, long expectedLength, List<string> extractedFiles)
    {
        if (charaFileHeader == null) return [];

        using var sourceFile = File.OpenRead(charaFileHeader.FilePath);
        using var lz4Stream = new LZ4Stream(sourceFile, LZ4StreamMode.Decompress, LZ4StreamFlags.HighCompression);
        using var reader = new BinaryReader(lz4Stream);
        LightlessCharaFileHeader.AdvanceReaderToData(reader);

        long totalRead = 0;
        Dictionary<string, string> gamePathToFilePath = new(StringComparer.Ordinal);
        foreach (var fileData in charaFileHeader.CharaFileData.Files)
        {
            var fileName = CreateExtractionTempPath();
            extractedFiles.Add(fileName);
            var length = fileData.Length;
            using var fs = new FileStream(fileName, FileMode.CreateNew, FileAccess.Write, FileShare.None, McdfCopyBufferSize, FileOptions.SequentialScan);
            _logger.LogTrace("Reading {length} of {fileName}", length.ToByteString(), fileName);
            CopyExact(reader.BaseStream, fs, length);
            foreach (var path in fileData.GamePaths)
            {
                gamePathToFilePath[path] = fileName;
                _logger.LogTrace("{path} => {fileName} [{hash}]", path, fileName, fileData.Hash);
            }
            totalRead += length;
            _logger.LogTrace("Read {read}/{expected} bytes", totalRead.ToByteString(), expectedLength.ToByteString());
        }

        return gamePathToFilePath;
    }

    public async Task UpdateCharaDataAsync(CharaDataExtendedUpdateDto updateDto)
    {
        var data = await CreatePlayerData().ConfigureAwait(false);

        if (data != null)
        {
            var hasGlamourerData = data.GlamourerData.TryGetValue(ObjectKind.Player, out var playerDataString);
            if (!hasGlamourerData) updateDto.GlamourerData = null;
            else updateDto.GlamourerData = playerDataString;

            var hasCustomizeData = data.CustomizePlusData.TryGetValue(ObjectKind.Player, out var customizeDataString);
            if (!hasCustomizeData) updateDto.CustomizeData = null;
            else updateDto.CustomizeData = customizeDataString;

            updateDto.ManipulationData = data.ManipulationData;

            var hasFiles = data.FileReplacements.TryGetValue(ObjectKind.Player, out var fileReplacements);
            if (!hasFiles)
            {
                updateDto.FileGamePaths = [];
                updateDto.FileSwaps = [];
            }
            else
            {
                updateDto.FileGamePaths = NormalizeFileGamePathEntries(fileReplacements!
                    .Where(static file => string.IsNullOrEmpty(file.FileSwapPath))
                    .SelectMany(static file => file.GamePaths, static (file, path) => new GamePathEntry(file.Hash, path)));
                updateDto.FileSwaps = NormalizeFileSwapEntries(fileReplacements!
                    .Where(static file => !string.IsNullOrEmpty(file.FileSwapPath))
                    .SelectMany(static file => file.GamePaths, static (file, path) => new GamePathEntry(file.FileSwapPath, path)));
            }
        }
    }

    internal async Task SaveCharaFileAsync(string description, string filePath)
    {
        var createPlayerDataStopwatch = System.Diagnostics.Stopwatch.StartNew();
        var data = await CreatePlayerData().ConfigureAwait(false);
        createPlayerDataStopwatch.Stop();
        _logger.LogInformation("CreatePlayerData took {elapsed}ms", createPlayerDataStopwatch.ElapsedMilliseconds);

        if (data == null) return;

        await Task.Run(async () => await SaveCharaFileAsyncInternal(description, filePath, data).ConfigureAwait(false)).ConfigureAwait(false);
    }

    private async Task SaveCharaFileAsyncInternal(string description, string filePath, CharacterData data)
    {
        var tempFilePath = filePath + ".tmp";
        var overallStopwatch = System.Diagnostics.Stopwatch.StartNew();

        try
        {
            var lightlessCharaFileData = _lightlessCharaFileDataFactory.Create(description, data);
            LightlessCharaFileHeader output = new(LightlessCharaFileHeader.CurrentVersion, lightlessCharaFileData);

            await using var fs = new FileStream(tempFilePath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: McdfCopyBufferSize, useAsync: true);
            using var lz4 = new LZ4Stream(fs, LZ4StreamMode.Compress, LZ4StreamFlags.HighCompression);
            using var writer = new BinaryWriter(lz4);
            output.WriteToStream(writer);
            writer.Flush();

            int fileIndex = 0;
            long totalBytesWritten = 0;
            long totalBytesToWrite = output.CharaFileData.Files.Sum(f => f.Length);
            var fileWriteStopwatch = System.Diagnostics.Stopwatch.StartNew();
            const long updateIntervalMs = 1000;

            foreach (var item in output.CharaFileData.Files)
            {
                fileIndex++;
                var fileStopwatch = System.Diagnostics.Stopwatch.StartNew();

                var file = _fileCacheManager.GetFileCacheByHash(item.Hash)
                    ?? throw new FileNotFoundException($"File {item.Hash} was not found in the local cache.");
                _logger.LogDebug("Saving to MCDF [{fileNum}/{totalFiles}]: {hash}:{file}", fileIndex, output.CharaFileData.Files.Count, item.Hash, file.ResolvedFilepath);
                _logger.LogDebug("\tAssociated GamePaths:");
                foreach (var path in item.GamePaths)
                {
                    _logger.LogDebug("\t{path}", path);
                }

                await CopyCacheFileToMcdfAsync(file.ResolvedFilepath, lz4, item.Length).ConfigureAwait(false);
                totalBytesWritten += item.Length;

                fileStopwatch.Stop();
                _logger.LogDebug("Wrote file [{fileNum}/{totalFiles}] in {elapsed}ms ({sizeKb}kb)", fileIndex, output.CharaFileData.Files.Count, fileStopwatch.ElapsedMilliseconds, item.Length / 1024);

                if (fileWriteStopwatch.ElapsedMilliseconds >= updateIntervalMs && totalBytesToWrite > 0)
                {
                    float progress = (float)totalBytesWritten / totalBytesToWrite;
                    var elapsed = overallStopwatch.Elapsed;
                    var eta = CalculateEta(elapsed, progress);

                    var notification = new LightlessNotification
                    {
                        Id = "chara_file_save_progress",
                        Title = "Character Data",
                        Message = $"Compressing and saving character file... {(progress * 100):F0}%\nETA: {FormatTimespan(eta)}",
                        Type = NotificationType.Info,
                        Duration = TimeSpan.FromMinutes(5),
                        ShowProgress = true,
                        Progress = progress
                    };

                    _notificationService.Mediator.Publish(new LightlessNotificationMessage(notification));

                    fileWriteStopwatch.Restart();
                }
            }

            var flushStopwatch = System.Diagnostics.Stopwatch.StartNew();
            writer.Flush();
            lz4.Flush();
            await fs.FlushAsync().ConfigureAwait(false);
            writer.Dispose();
            flushStopwatch.Stop();
            _logger.LogInformation("Flush operations took {elapsed}ms", flushStopwatch.ElapsedMilliseconds);

            var moveStopwatch = System.Diagnostics.Stopwatch.StartNew();
            File.Move(tempFilePath, filePath, true);
            moveStopwatch.Stop();
            _logger.LogInformation("File move took {elapsed}ms", moveStopwatch.ElapsedMilliseconds);

            overallStopwatch.Stop();
            _logger.LogInformation("SaveCharaFileAsync completed successfully in {elapsed}ms. Total bytes written: {totalBytes}mb", overallStopwatch.ElapsedMilliseconds, totalBytesWritten / (1024 * 1024));

            _notificationService.ShowNotification(
                "Character Data",
                "Character file saved successfully!",
                NotificationType.Info,
                duration: TimeSpan.FromSeconds(5));

            _notificationService.Mediator.Publish(new LightlessNotificationDismissMessage("chara_file_save_progress"));
        }
        catch (Exception ex)
        {
            overallStopwatch.Stop();
            _logger.LogError(ex, "Failure Saving Lightless Chara File after {elapsed}ms, deleting output", overallStopwatch.ElapsedMilliseconds);
            try
            {
                File.Delete(tempFilePath);
            }
            catch (Exception deleteEx)
            {
                _logger.LogError(deleteEx, "Failed to delete temporary file {file}", tempFilePath);
            }

            _notificationService.ShowErrorNotification(
                "Character Data Save Failed",
                "Failed to save character file",
                ex);

            _notificationService.Mediator.Publish(new LightlessNotificationDismissMessage("chara_file_save_progress"));
        }
    }

    internal static List<GamePathEntry> NormalizeFileGamePathEntries(IEnumerable<GamePathEntry> entries)
    {
        return NormalizeGamePathEntries(entries, static value => value.Trim().ToUpperInvariant());
    }

    internal static List<GamePathEntry> NormalizeFileSwapEntries(IEnumerable<GamePathEntry> entries)
    {
        return NormalizeGamePathEntries(entries, static value => value.Trim());
    }

    private static List<GamePathEntry> NormalizeGamePathEntries(IEnumerable<GamePathEntry> entries, Func<string, string> normalizeValue)
    {
        Dictionary<string, GamePathEntry> byGamePath = new(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            var gamePath = (entry.GamePath ?? string.Empty).Trim();
            var value = normalizeValue(entry.HashOrFileSwap ?? string.Empty);

            if (string.IsNullOrEmpty(gamePath) || string.IsNullOrEmpty(value))
            {
                continue;
            }

            if (byGamePath.TryGetValue(gamePath, out var existing))
            {
                if (!string.Equals(existing.HashOrFileSwap, value, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"Conflicting MCDO entries for {gamePath}.");
                }

                continue;
            }

            byGamePath[gamePath] = new GamePathEntry(value, gamePath);
        }

        return byGamePath.Values
            .OrderBy(static entry => entry.GamePath, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static entry => entry.HashOrFileSwap, StringComparer.Ordinal)
            .ToList();
    }

    private string CreateExtractionTempPath()
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            var path = Path.Combine(_fileCacheManager.CacheFolder, $"lightless_{Guid.NewGuid():N}.tmp");
            if (!File.Exists(path))
            {
                return path;
            }
        }

        throw new IOException("Could not allocate a temporary MCDF extraction file.");
    }

    private static void CopyExact(Stream source, Stream destination, int length)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(McdfCopyBufferSize);
        try
        {
            var remaining = length;
            while (remaining > 0)
            {
                var read = source.Read(buffer, 0, Math.Min(buffer.Length, remaining));
                if (read == 0)
                {
                    throw new EndOfStreamException($"Unexpected EOF while extracting MCDF file data. Missing {remaining} bytes.");
                }

                destination.Write(buffer, 0, read);
                remaining -= read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task CopyCacheFileToMcdfAsync(string filePath, Stream destination, int expectedLength)
    {
        var fileInfo = new FileInfo(filePath);
        if (fileInfo.Length != expectedLength)
        {
            throw new InvalidDataException($"Cached file {filePath} has length {fileInfo.Length}, expected {expectedLength}.");
        }

        await using var source = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, McdfCopyBufferSize, useAsync: true);
        var buffer = ArrayPool<byte>.Shared.Rent(McdfCopyBufferSize);
        try
        {
            var remaining = expectedLength;
            while (remaining > 0)
            {
                var read = await source.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, remaining))).ConfigureAwait(false);
                if (read == 0)
                {
                    throw new EndOfStreamException($"Unexpected EOF while saving MCDF file data. Missing {remaining} bytes.");
                }

                await destination.WriteAsync(buffer.AsMemory(0, read)).ConfigureAwait(false);
                remaining -= read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static TimeSpan CalculateEta(TimeSpan elapsed, float progress)
    {
        if (progress <= 0 || elapsed.TotalSeconds < 0.1)
            return TimeSpan.Zero;

        double totalSeconds = elapsed.TotalSeconds / progress;
        double remainingSeconds = totalSeconds - elapsed.TotalSeconds;

        return TimeSpan.FromSeconds(Math.Max(0, remainingSeconds));
    }

    private static string FormatTimespan(TimeSpan ts)
    {
        if (ts.TotalSeconds < 1)
            return "< 1s";

        if (ts.TotalSeconds < 60)
            return $"{ts.TotalSeconds:F0}s";

        if (ts.TotalMinutes < 60)
            return $"{ts.TotalMinutes:F1}m";

        return $"{ts.TotalHours:F1}h";
    }

    internal async Task<List<string>> UploadFiles(List<string> fileList, ValueProgress<string> uploadProgress, CancellationToken token)
    {
        return await _fileUploadManager.UploadFiles(fileList, uploadProgress, token).ConfigureAwait(false);
    }
}
