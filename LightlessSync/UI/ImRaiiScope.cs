using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;

namespace LightlessSync.UI;

internal static class ImRaiiScope
{
    public static ImRaii.IEndObject Compose(ImRaii.IEndObject scope, IDisposable outerScope)
        => new ComposedEndObject(scope, outerScope);

    public static ImRaii.IEndObject Window(string name, ImGuiWindowFlags flags)
        => new CallbackEndObject(ImGui.Begin(name, flags), ImGui.End);

    public static IDisposable TextWrapPos(float wrapPos = 0f)
    {
        ImGui.PushTextWrapPos(wrapPos);
        return new CallbackDisposable(ImGui.PopTextWrapPos);
    }

    private sealed class ComposedEndObject : ImRaii.IEndObject
    {
        private readonly ImRaii.IEndObject _scope;
        private readonly IDisposable _outerScope;
        private bool _disposed;

        public ComposedEndObject(ImRaii.IEndObject scope, IDisposable outerScope)
        {
            _scope = scope;
            _outerScope = outerScope;
        }

        public bool Success => _scope.Success;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _scope.Dispose();
            _outerScope.Dispose();
            _disposed = true;
        }
    }

    private sealed class CallbackEndObject : ImRaii.IEndObject
    {
        private readonly Action _endAction;
        private bool _disposed;

        public CallbackEndObject(bool success, Action endAction)
        {
            Success = success;
            _endAction = endAction;
        }

        public bool Success { get; }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _endAction();
            _disposed = true;
        }
    }

    private sealed class CallbackDisposable : IDisposable
    {
        private readonly Action _disposeAction;
        private bool _disposed;

        public CallbackDisposable(Action disposeAction)
        {
            _disposeAction = disposeAction;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposeAction();
            _disposed = true;
        }
    }
}
