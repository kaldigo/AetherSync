using Dalamud.Bindings.ImGui;
using LightlessSync.Services.GpuProcessing;
using SharpDX.Direct3D11;
using System.Numerics;
using System.Runtime.InteropServices;
using Buffer = SharpDX.Direct3D11.Buffer;

namespace LightlessSync.Objects.UI.Services;

/// <summary> base for window backdrop effects </summary>
internal abstract class ObjectWindowBackdropEffectBase
{
    protected ObjectWindowBackdropEffectBase(ObjectWindowBackdropRenderer renderer)
    {
        Renderer = renderer;
    }

    protected ObjectWindowBackdropRenderer Renderer { get; }

    /// <summary> releases effect owned runtime resources </summary>
    internal virtual void DisposeResources()
    { }
}

internal abstract class ObjectWindowBackdropPreparedEffectBase<TStyle, TRequest> : ObjectWindowBackdropEffectBase
    where TRequest : struct
{
    protected ObjectWindowBackdropPreparedEffectBase(ObjectWindowBackdropRenderer renderer)
        : base(renderer)
    { }

    /// <summary> tint used when drawing the prepared texture back into imgui </summary>
    protected virtual uint ResolveDrawTint(in TRequest request)
        => 0xFFFFFFFFu;

    /// <summary> builds an effect request for a prepared backdrop region </summary>
    protected abstract TRequest CreateRequest(in ObjectWindowBackdropRenderer.BackdropRegion region, TStyle style);

    /// <summary> resolves texture draw info for a prepared effect request </summary>
    protected abstract bool TryResolveDraw(in TRequest request, out ObjectWindowBackdropRenderer.TextureDrawInfo draw);

    /// <summary> draws the prepared effect output over a rounded region </summary>
    public void DrawRegion(
        ImDrawListPtr drawList,
        Vector2 min,
        Vector2 max,
        float rounding,
        TStyle style,
        ImDrawFlags roundingFlags = ImDrawFlags.RoundCornersAll)
    {
        if (!Renderer.TryPrepareBackdropRegion(drawList, min, max, rounding, roundingFlags, out var region))
        {
            return;
        }

        var request = CreateRequest(region, style);
        if (!TryResolveDraw(request, out var draw))
        {
            return;
        }

        drawList.AddImageRounded(
            new ImTextureID(draw.TextureHandle),
            min,
            max,
            draw.UvMin,
            draw.UvMax,
            ResolveDrawTint(request),
            rounding,
            roundingFlags);
    }
}

/// <summary> stores registered backdrop effects and provides typed lookup </summary>
internal sealed class ObjectWindowBackdropEffectRegistry
{
    private readonly ObjectWindowBackdropRenderer _renderer;
    private readonly Lock _lock = new();
    private readonly Dictionary<Type, Func<ObjectWindowBackdropRenderer, ObjectWindowBackdropEffectBase>> _factories = [];
    private readonly Dictionary<Type, ObjectWindowBackdropEffectBase> _effects = [];

    public ObjectWindowBackdropEffectRegistry(ObjectWindowBackdropRenderer renderer)
    {
        _renderer = renderer;
    }

    /// <summary> registers a lazy factory for a backdrop effect type and resets any cached instance for that type </summary>
    public ObjectWindowBackdropEffectRegistry Register<T>(Func<ObjectWindowBackdropRenderer, T> factory)
        where T : ObjectWindowBackdropEffectBase
    {
        return Register(typeof(T), renderer => factory(renderer));
    }

    internal ObjectWindowBackdropEffectRegistry Register(Type effectType, Func<ObjectWindowBackdropRenderer, ObjectWindowBackdropEffectBase> factory)
    {
        ObjectWindowBackdropEffectBase? existingEffect = null;
        lock (_lock)
        {
            _factories[effectType] = factory;
            if (_effects.Remove(effectType, out var cachedEffect))
            {
                existingEffect = cachedEffect;
            }
        }

        existingEffect?.DisposeResources();
        return this;
    }

    /// <summary> resolves a backdrop effect instance, creating it on first use </summary>
    public T Get<T>()
        where T : ObjectWindowBackdropEffectBase
    {
        var effectType = typeof(T);
        lock (_lock)
        {
            if (_effects.TryGetValue(effectType, out var effect) && effect is T typedEffect)
            {
                return typedEffect;
            }

            if (_factories.TryGetValue(effectType, out var factory))
            {
                var createdEffect = factory(_renderer);
                _effects[effectType] = createdEffect;
                return (T)createdEffect;
            }
        }

        throw new InvalidOperationException($"backdrop effect '{effectType.Name}' is not registered");
    }

    /// <summary> disposes all created backdrop effect resources </summary>
    public void DisposeResources()
    {
        ObjectWindowBackdropEffectBase[] effects;
        lock (_lock)
        {
            effects = [.. _effects.Values];
        }

        foreach (var effect in effects)
        {
            effect.DisposeResources();
        }
    }
}

/// <summary> stores backdrop effect factories that should be applied to new renderers </summary>
internal sealed class ObjectWindowBackdropEffectRegistrationService
{
    private readonly Lock _lock = new();
    private readonly Dictionary<Type, Func<ObjectWindowBackdropRenderer, ObjectWindowBackdropEffectBase>> _factories = [];
    private bool _isFrozen;

    /// <summary> registers a backdrop effect factory for future renderer instances before the first registry snapshot is created </summary>
    public ObjectWindowBackdropEffectRegistrationService Register<T>(Func<ObjectWindowBackdropRenderer, T> factory)
        where T : ObjectWindowBackdropEffectBase
    {
        lock (_lock)
        {
            if (_isFrozen)
            {
                throw new InvalidOperationException("backdrop effect registration is closed after the first renderer is created");
            }

            _factories[typeof(T)] = renderer => factory(renderer);
        }

        return this;
    }

    /// <summary> creates a runtime effect registry for a renderer from the registered factories </summary>
    public ObjectWindowBackdropEffectRegistry CreateRegistry(ObjectWindowBackdropRenderer renderer)
    {
        KeyValuePair<Type, Func<ObjectWindowBackdropRenderer, ObjectWindowBackdropEffectBase>>[] factories;
        lock (_lock)
        {
            _isFrozen = true;
            factories = [.. _factories];
        }

        var registry = new ObjectWindowBackdropEffectRegistry(renderer);
        foreach (var (effectType, factory) in factories)
        {
            registry.Register(effectType, factory);
        }

        return registry;
    }
}

internal readonly struct ObjectWindowBlurRequest
{
    public ObjectWindowBlurRequest(ObjectWindowBackdropRenderer.BackdropRegion region, uint tintColor)
    {
        Region = region;
        TintColor = tintColor;
    }

    public ObjectWindowBackdropRenderer.BackdropRegion Region { get; }
    public uint TintColor { get; }
}

/// <summary> shared contract for shader backed object window backdrop effects </summary>
internal abstract unsafe class ObjectWindowBackdropShaderEffectBase<TStyle, TRequest, TEffectConstants> : ObjectWindowBackdropEffectBase
    where TRequest : struct
    where TEffectConstants : unmanaged
{
    private PixelShader? _shader;
    private ObjectWindowBackdropRenderer.BackdropFramebuffer? _framebuffer;
    private Buffer? _effectConstantBuffer;
    private int _clearedFrame = -1;

    protected ObjectWindowBackdropShaderEffectBase(ObjectWindowBackdropRenderer renderer)
        : base(renderer)
    { }

    /// <summary> embedded shader resource used for this effect </summary>
    protected abstract Lazy<byte[]> ShaderBytecode { get; }

    /// <summary> log message used when effect processing fails </summary>
    protected abstract string FailureLogMessage { get; }

    /// <summary> tint used when drawing the effect framebuffer back into imgui </summary>
    protected virtual uint DrawTintColor => 0xFFFFFFFFu;

    /// <summary> builds an effect request for a prepared backdrop region </summary>
    protected abstract TRequest CreateRequest(in ObjectWindowBackdropRenderer.BackdropRegion region, TStyle style);

    /// <summary> resolves the prepared region for an effect request </summary>
    protected abstract ObjectWindowBackdropRenderer.BackdropRegion GetRegion(in TRequest request);

    /// <summary> packs effect specific constants for an effect request </summary>
    protected abstract TEffectConstants CreateEffectConstants(in TRequest request);

    /// <summary> draws the effect output over a prepared rounded region </summary>
    public void DrawRegion(
        ImDrawListPtr drawList,
        Vector2 min,
        Vector2 max,
        float rounding,
        TStyle style,
        ImDrawFlags roundingFlags = ImDrawFlags.RoundCornersAll)
    {
        if (!TryPrepareShaderDraw(drawList, min, max, rounding, roundingFlags, out var region, out var draw))
        {
            return;
        }

        var request = CreateRequest(region, style);
        Renderer.QueueEffectCallback(drawList, ProcessEffectCallback, new ShaderCallbackData(this, request));
        drawList.AddImageRounded(
            new ImTextureID(draw.TextureHandle),
            min,
            max,
            draw.UvMin,
            draw.UvMax,
            DrawTintColor,
            rounding,
            roundingFlags);
    }

    protected bool TryRenderShader(in ObjectWindowBackdropRenderer.BackdropRegion region, in ObjectWindowBackdropRenderer.BackdropSurfaceConstants constants)
    {
        if (_shader is null
            || _framebuffer is null
            || _effectConstantBuffer is null)
        {
            return false;
        }

        return Renderer.TryRenderEffect(
            _shader,
            _framebuffer,
            constants,
            _effectConstantBuffer,
            region.ScissorMinX,
            region.ScissorMinY,
            region.ScissorMaxX,
            region.ScissorMaxY,
            ref _clearedFrame,
            FailureLogMessage);
    }

    internal override void DisposeResources()
    {
        _effectConstantBuffer?.Dispose();
        _effectConstantBuffer = null;
        _framebuffer?.Dispose();
        _framebuffer = null;
        _shader?.Dispose();
        _shader = null;
        _clearedFrame = -1;
    }

    private bool TryPrepareShaderDraw(
        ImDrawListPtr drawList,
        Vector2 min,
        Vector2 max,
        float rounding,
        ImDrawFlags roundingFlags,
        out ObjectWindowBackdropRenderer.BackdropRegion region,
        out ObjectWindowBackdropRenderer.TextureDrawInfo draw)
    {
        draw = default;
        if (!Renderer.TryPrepareBackdropRegion(drawList, min, max, rounding, roundingFlags, out region)
            || !Renderer.TryEnsureEffectFramebuffer(ref _framebuffer)
            || !Renderer.TryEnsureEffectShader(ShaderBytecode, ref _shader)
            || !Renderer.TryEnsureEffectConstantBuffer<TEffectConstants>(ref _effectConstantBuffer)
            || _framebuffer?.ShaderResourceView is null)
        {
            return false;
        }

        draw = new ObjectWindowBackdropRenderer.TextureDrawInfo(
            _framebuffer.ShaderResourceView.NativePointer,
            region.UvMin,
            region.UvMax);
        return true;
    }

    private static unsafe void ProcessEffectCallback(ImDrawList* _, ImDrawCmd* cmd)
    {
        var handle = GCHandle.FromIntPtr((nint)cmd->UserCallbackData);
        try
        {
            if (handle.Target is ShaderCallbackData callbackData)
            {
                callbackData.Effect.ProcessRequest(callbackData.Request);
            }
        }
        finally
        {
            handle.Free();
        }
    }

    private sealed class ShaderCallbackData
    {
        public ShaderCallbackData(ObjectWindowBackdropShaderEffectBase<TStyle, TRequest, TEffectConstants> effect, TRequest request)
        {
            Effect = effect;
            Request = request;
        }

        public ObjectWindowBackdropShaderEffectBase<TStyle, TRequest, TEffectConstants> Effect { get; }
        public TRequest Request { get; }
    }

    private void ProcessRequest(in TRequest request)
    {
        var region = GetRegion(request);
        var surfaceConstants = Renderer.CreateSurfaceConstants(region);
        var effectConstants = CreateEffectConstants(request);
        if (_effectConstantBuffer is null || !Renderer.TryUpdateConstantBuffer(_effectConstantBuffer, effectConstants))
        {
            return;
        }

        TryRenderShader(region, surfaceConstants);
    }
}

/// <summary> draws blurred backdrop regions </summary>
internal sealed class ObjectWindowBlurEffect
    : ObjectWindowBackdropPreparedEffectBase<ObjectWindowBlurEffect.Style, ObjectWindowBlurRequest>
{
    internal readonly struct Style
    {
        public Style()
        {
            TintColor = 0xFFFFFFFFu;
        }

        public uint TintColor { get; init; }
    }

    public ObjectWindowBlurEffect(ObjectWindowBackdropRenderer renderer)
        : base(renderer)
    { }

    protected override uint ResolveDrawTint(in ObjectWindowBlurRequest request)
        => request.TintColor;

    protected override ObjectWindowBlurRequest CreateRequest(in ObjectWindowBackdropRenderer.BackdropRegion region, Style style)
        => new(region, style.TintColor);

    protected override bool TryResolveDraw(in ObjectWindowBlurRequest request, out ObjectWindowBackdropRenderer.TextureDrawInfo draw)
        => Renderer.TryCreateBlurDraw(request.Region, out draw);

    public void DrawRegion(
        ImDrawListPtr drawList,
        Vector2 min,
        Vector2 max,
        float rounding,
        uint tintColor,
        ImDrawFlags roundingFlags = ImDrawFlags.RoundCornersAll)
        => DrawRegion(drawList, min, max, rounding, new Style { TintColor = tintColor }, roundingFlags);
}

internal readonly struct ObjectWindowGlassRequest
{
    public ObjectWindowGlassRequest(ObjectWindowBackdropRenderer.BackdropRegion region, ObjectWindowGlassEffect.Style style)
    {
        Region = region;
        TintColor = style.TintColor;
        EdgeColor = style.EdgeColor;
        Params0 = style.PackParams0();
        Params1 = style.PackParams1();
    }

    public ObjectWindowBackdropRenderer.BackdropRegion Region { get; }
    public Vector4 TintColor { get; }
    public Vector4 EdgeColor { get; }
    public Vector4 Params0 { get; }
    public Vector4 Params1 { get; }
}

[StructLayout(LayoutKind.Sequential)]
internal readonly struct ObjectWindowGlassConstants
{
    public ObjectWindowGlassConstants(Vector4 tintColor, Vector4 edgeColor, Vector4 glassParams0, Vector4 glassParams1)
    {
        TintColor = tintColor;
        EdgeColor = edgeColor;
        GlassParams0 = glassParams0;
        GlassParams1 = glassParams1;
    }

    public Vector4 TintColor { get; }
    public Vector4 EdgeColor { get; }
    public Vector4 GlassParams0 { get; }
    public Vector4 GlassParams1 { get; }
}

/// <summary> draws glass regions </summary>
internal sealed class ObjectWindowGlassEffect
    : ObjectWindowBackdropShaderEffectBase<ObjectWindowGlassEffect.Style, ObjectWindowGlassRequest, ObjectWindowGlassConstants>
{
    private const string GlassShaderResourceName = "LightlessSync.Objects.UI.Services.Shaders.ObjectWindowGlass.hlsl";

    private static readonly Lazy<byte[]> GlassShaderBytecode = new(
        () => GpuShaderCompileService.CreatePixelShaderBytecode(
            typeof(ObjectWindowBackdropRenderer),
            GlassShaderResourceName,
            "object window glass shader",
            "PSGlass"));

    internal readonly struct Style
    {
        public Style()
        {
            TintColor = new Vector4(0.16f, 0.19f, 0.24f, 0.38f);
            EdgeColor = new Vector4(0.92f, 0.96f, 1.00f, 0.58f);
            BlurMix = 0.84f;
            DistortionStrength = 8f;
            HighlightStrength = 0.78f;
            FrostStrength = 0.28f;
            NoiseAmount = 0.012f;
            ShadowStrength = 0.16f;
            EdgeBand = 18f;
            ChromaticAberration = 1.1f;
        }

        public Vector4 TintColor { get; init; }
        public Vector4 EdgeColor { get; init; }
        public float BlurMix { get; init; }
        public float DistortionStrength { get; init; }
        public float HighlightStrength { get; init; }
        public float FrostStrength { get; init; }
        public float NoiseAmount { get; init; }
        public float ShadowStrength { get; init; }
        public float EdgeBand { get; init; }
        public float ChromaticAberration { get; init; }

        public readonly Vector4 PackParams0()
            => new(BlurMix, DistortionStrength, HighlightStrength, FrostStrength);

        public readonly Vector4 PackParams1()
            => new(NoiseAmount, ShadowStrength, EdgeBand, ChromaticAberration);
    }

    public ObjectWindowGlassEffect(ObjectWindowBackdropRenderer renderer)
        : base(renderer)
    { }

    protected override Lazy<byte[]> ShaderBytecode => GlassShaderBytecode;
    protected override string FailureLogMessage => "object window glass processing failed";

    protected override ObjectWindowGlassRequest CreateRequest(in ObjectWindowBackdropRenderer.BackdropRegion region, Style style)
        => new(region, style);

    protected override ObjectWindowBackdropRenderer.BackdropRegion GetRegion(in ObjectWindowGlassRequest request)
        => request.Region;

    protected override ObjectWindowGlassConstants CreateEffectConstants(in ObjectWindowGlassRequest request)
        => new(request.TintColor, request.EdgeColor, request.Params0, request.Params1);
}
