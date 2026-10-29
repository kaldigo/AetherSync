using LightlessSync.FileCache;
using LightlessSync.Utils;

namespace LightlessSync.UI
{
    /// <summary> checks and applies a folder selection when its background validation finishes </summary>
    internal sealed class CacheFolderSelection(CacheFolderValidator validator, CacheMonitor monitor)
    {
        private Task<string?>? _validation;
        private string _pendingFolder = string.Empty;

        public bool IsChecking => _validation is not null;
        public string? Error { get; private set; }

        public void Check(string folder, string penumbra, bool requireEmpty)
        {
            _pendingFolder = folder;
            Error = null;
            string game = Path.GetDirectoryName(Environment.ProcessPath) ?? string.Empty;
            _validation = Task.Run(() => validator.Validate(folder, penumbra, game, requireEmpty));
        }

        public bool TryComplete(out string folder)
        {
            folder = string.Empty;
            if (_validation is not { IsCompleted: true }) return false;
            Task<string?> validation = _validation;
            _validation = null;
            Error = validation.GetAwaiter().GetResult();
            if (Error is not null) return false;
            bool changed = monitor.TryChangeCacheFolder(_pendingFolder, out string? error);
            Error = error;
            if (changed) folder = _pendingFolder;
            return changed;
        }

        public void Reset()
        {
            _validation = null;
            Error = null;
            _pendingFolder = string.Empty;
        }
    }
}
