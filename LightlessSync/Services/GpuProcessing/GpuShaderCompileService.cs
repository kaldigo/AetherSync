using System.Diagnostics;
using SharpDX.D3DCompiler;

namespace LightlessSync.Services.GpuProcessing;

internal static class GpuShaderCompileService
{
    public static byte[] CreateComputeShaderBytecode(
        Type resourceAnchorType,
        string resourceName,
        string shaderName,
        string entryPoint = "CSMain")
    {
        var shaderFlags = ShaderFlags.OptimizationLevel3;
#if DEBUG
        shaderFlags |= ShaderFlags.Debug;
#else
        if (Debugger.IsAttached)
        {
            shaderFlags |= ShaderFlags.Debug;
        }
#endif

        var shaderSource = LoadShaderSource(resourceAnchorType, resourceName);
        using var compilation = ShaderBytecode.Compile(
            shaderSource,
            entryPoint,
            "cs_5_0",
            shaderFlags,
            EffectFlags.None);

        if (compilation is null)
        {
            throw new InvalidOperationException($"failed to compile {shaderName}");
        }

        if (compilation.HasErrors)
        {
            throw new InvalidOperationException($"failed to compile {shaderName}: {compilation.Message}");
        }

        return compilation.Bytecode.Data;
    }

    public static string LoadShaderSource(Type resourceAnchorType, string resourceName)
    {
        using var stream = resourceAnchorType.Assembly.GetManifestResourceStream(resourceName);
        if (stream is null)
        {
            throw new InvalidOperationException($"missing embedded shader resource '{resourceName}'");
        }

        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
