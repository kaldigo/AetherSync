using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.WebAPI.Files;
using LightlessSync.WebAPI.Files.Models;
using Pulsar.Api;
using System.Security.Cryptography;
using System.Text;

namespace LightlessSync.Tests
{
    /// <summary>
    /// Supplies an available Pulsar integration with no active sound for tests of other integrations.
    /// Full capture can therefore include an empty Pulsar value without plugin IPC or files.
    /// </summary>
    internal static class PulsarScenarioFixture
    {
        public static PulsarIntegration CreateStoppedIntegration(Action? onCapture = null,
            Func<IpcConnectionState>? getState = null, Action? onClear = null)
        {
            return new PulsarIntegration(new TestPulsarCharacterIpc
            {
                GetState = getState ?? (static () => IpcConnectionState.Available),
                Capture = () =>
                {
                    onCapture?.Invoke();
                    return null;
                },
                Clear = _ =>
                {
                    onClear?.Invoke();
                    return true;
                }
            }, NoFileTransfer.Instance);
        }

        public static string EncodeFieldValue(PairChangeType type, string value)
        {
            return type == PairChangeType.Pulsar
                ? PulsarIntegration.Encode(new PulsarData
                {
                    CurrentHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))), Cursor = value
                })
                : value;
        }

        private sealed class NoFileTransfer : IPulsarFileTransfer
        {
            public static NoFileTransfer Instance { get; } = new();

            public Task<FileTransferStatus> IngestAsync(PulsarSyncFile source, CancellationToken token)
            {
                return Task.FromResult(FileTransferStatus.Missing);
            }

            public Task<FileTransferStatus> EnsureUploadedAsync(string hash, IReadOnlyList<UserData> recipients,
                CancellationToken token)
            {
                return Task.FromResult(FileTransferStatus.Missing);
            }

            public Task<FileTransferStatus> DownloadAsync(string hash, string? ownerUid, DownloadPriority priority,
                CancellationToken token)
            {
                return Task.FromResult(FileTransferStatus.Missing);
            }

            public string? ResolveManagedPath(string hash)
            {
                return null;
            }
        }
    }
}