using Dalamud.Bindings.ImGui;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace LightlessSync.UI.FreyjaUI;

internal readonly record struct RippleAnimatorSettings(
    float ClickRippleDuration = 1.65f,
    float ClickRippleMaxRadiusScale = 0.82f,
    float ClickRippleWaveWidthScale = 1.35f,
    int MaxClickRipples = 8);

// One layer of the ripple animation. Each layer is a circular wave that expands outward
// from a fixed origin, goes dormant, then repeats. Multiple layers with different origins
// and phase offsets overlap to create the pulsing effect on the settings backdrop.
internal readonly record struct RippleFieldLayer(
    float OriginXFactor,        // origin X as fraction of panel width (0..1)
    float OriginYFactor,        // origin Y as fraction of panel height (0..1)
    float CycleDuration,        // total seconds per cycle (active + dormant)
    float ActiveDuration,       // how long the wave expands before going dormant
    float MaxRadiusScale,       // wave reaches this * panel diagonal at full expansion
    float WaveWidthScale,       // ring thickness = dot spacing * this
    float PhaseOffset,          // time offset so layers don't all fire at once
    float Weight);              // contribution to final intensity (0..1)

internal readonly record struct RippleFieldLayout(
    float BaseIntensity,        // added to all dots even with no active wave
    float ClickWeight,          // scales click-triggered ripple intensity
    IReadOnlyList<RippleFieldLayer> Layers);

internal sealed class RippleFieldAnimator
{
    private readonly RippleAnimatorSettings _settings;
    private readonly List<ClickRipple> _clickRipples = [];

    private readonly record struct ClickRipple(Vector2 LocalOrigin, float StartTime);

    internal readonly record struct Frame(
        Vector2 Min,
        Vector2 Size,
        float Spacing,
        float Time,
        RippleFieldLayout Layout);

    public RippleFieldAnimator()
        : this(new RippleAnimatorSettings(1.65f, 0.82f, 1.35f, 8))
    {
    }

    public RippleFieldAnimator(RippleAnimatorSettings settings)
    {
        _settings = settings;
    }

    // click ripple ring data for DrawHybrid overlay rendering
    internal readonly struct ClickRippleState
    {
        public readonly Vector2 Origin;  // world-space
        public readonly float Radius;    // current wave front radius
        public readonly float WaveWidth;
        public readonly float Progress;  // 0..1
        public readonly bool Active;

        public ClickRippleState(Vector2 origin, float radius, float waveWidth, float progress)
        {
            Origin = origin;
            Radius = radius;
            WaveWidth = waveWidth;
            Progress = progress;
            Active = true;
        }
    }

    public ClickRippleState[] GetActiveClickRipples(in Frame frame)
    {
        if (_clickRipples.Count == 0)
            return [];

        var diag = frame.Size.Length();
        var maxRadius = diag * _settings.ClickRippleMaxRadiusScale;
        var waveWidth = frame.Spacing * _settings.ClickRippleWaveWidthScale;
        var result = new List<ClickRippleState>();

        foreach (var ripple in _clickRipples)
        {
            var elapsed = frame.Time - ripple.StartTime;
            if (elapsed < 0f || elapsed > _settings.ClickRippleDuration)
                continue;

            var progress = elapsed / _settings.ClickRippleDuration;
            var radius = progress * maxRadius;
            result.Add(new ClickRippleState(frame.Min + ripple.LocalOrigin, radius, waveWidth, progress));
        }

        return result.ToArray();
    }

    public void AddClickRipple(Vector2 localOrigin)
    {
        _clickRipples.Add(new ClickRipple(localOrigin, (float)ImGui.GetTime()));
        if (_clickRipples.Count > _settings.MaxClickRipples)
        {
            _clickRipples.RemoveAt(0);
        }
    }

    public Frame BeginFrame(Vector2 min, Vector2 size, float spacing, in RippleFieldLayout layout)
    {
        var time = (float)ImGui.GetTime();
        PruneExpiredClickRipples(time);
        return new Frame(
            min,
            size,
            spacing,
            time,
            layout);
    }

    // Snapshot of one layer's state for the current frame, with pre-computed distance
    // bounds for spatial culling.
    //
    // The wave is a gaussian ring: intensity = exp(-((dist - radius) / width)^2 * 2.4).
    // It drops to near-zero outside a narrow band around RippleRadius. We store the
    // squared distance bounds of that band so per-dot checks can reject with cheap
    // dist^2 comparisons instead of sqrt + exp.
    //
    // Used by DrawCore (per-dot fallback) for culling, and by DrawHybrid to check
    // whether any layer is active and to read the current wave position.
    internal readonly struct CullingData
    {
        public readonly Vector2 Origin;
        public readonly float RippleRadius;     // current radius of the expanding wave front
        public readonly float WaveWidth;        // half-width of the gaussian ring, in pixels
        public readonly float MaxRadius;
        public readonly float Weight;           // 0..1
        public readonly float Progress;         // 0 = just started, 1 = fully expanded
        public readonly bool Active;            // false when layer is in its dormant phase

        public readonly float BandMinDistSq;    // (RippleRadius - 1.4*WaveWidth)^2
        public readonly float BandMaxDistSq;    // (RippleRadius + 1.4*WaveWidth)^2
        public readonly float GlowCutoffDistSq; // (2.15*WaveWidth)^2 -- center glow falloff

        public CullingData(Vector2 origin, float rippleRadius, float waveWidth, float maxRadius, float weight, float progress)
        {
            Origin = origin;
            RippleRadius = rippleRadius;
            WaveWidth = waveWidth;
            MaxRadius = maxRadius;
            Weight = weight;
            Progress = progress;
            Active = true;

            // exp(-x^2 * 2.4) drops below 0.01 at |x| > ~1.4
            var bandHalf = waveWidth * 1.4f;
            var bandMin = MathF.Max(0f, rippleRadius - bandHalf);
            var bandMax = rippleRadius + bandHalf;
            BandMinDistSq = bandMin * bandMin;
            BandMaxDistSq = bandMax * bandMax;

            // center glow: exp(-d^2/w^2) drops below 0.01 at d ~ 2.15*w
            var glowCutoff = waveWidth * 2.15f;
            GlowCutoffDistSq = glowCutoff * glowCutoff;
        }

        public static CullingData Inactive => default;
    }

    // Pre-compute culling bounds for each layer this frame.
    // Inactive layers (in their dormant phase) are marked as such and skipped later.
    public CullingData[] PrecomputeCulling(in Frame frame)
    {
        var layers = frame.Layout.Layers;
        var result = new CullingData[layers.Count];
        var diag = frame.Size.Length();

        for (int i = 0; i < layers.Count; i++)
        {
            var layer = layers[i];
            var phase = (frame.Time + layer.PhaseOffset) % layer.CycleDuration;
            if (phase > layer.ActiveDuration)
            {
                result[i] = CullingData.Inactive;
                continue;
            }

            var progress = phase / layer.ActiveDuration;
            var origin = frame.Min + new Vector2(frame.Size.X * layer.OriginXFactor, frame.Size.Y * layer.OriginYFactor);
            var maxRadius = diag * layer.MaxRadiusScale;
            var waveWidth = frame.Spacing * layer.WaveWidthScale;
            var rippleRadius = progress * maxRadius;

            result[i] = new CullingData(origin, rippleRadius, waveWidth, maxRadius, layer.Weight, progress);
        }

        return result;
    }

    // Per-dot intensity with spatial culling. Rejects dots outside the wave band using
    // cheap dist^2 checks before doing the expensive exp/sqrt/pow math.
    // Used by DrawCore (per-dot fallback path).
    public float GetIntensityCulled(Vector2 position, in Frame frame, CullingData[] layerCulling)
    {
        var intensity = frame.Layout.BaseIntensity;

        for (int i = 0; i < layerCulling.Length; i++)
        {
            ref readonly var cull = ref layerCulling[i];
            if (!cull.Active)
                continue;

            var dx = position.X - cull.Origin.X;
            var dy = position.Y - cull.Origin.Y;
            var distSq = dx * dx + dy * dy;

            // Quick reject: outside both wave band and glow radius
            if (distSq > cull.BandMaxDistSq && distSq > cull.GlowCutoffDistSq)
                continue;

            // Need actual distance for wave math
            var distance = MathF.Sqrt(distSq);
            var normalizedDistance = (distance - cull.RippleRadius) / MathF.Max(1f, cull.WaveWidth);
            var wave = MathF.Exp(-(normalizedDistance * normalizedDistance) * 2.4f);
            var waveWidthSq = cull.WaveWidth * cull.WaveWidth;
            var centerGlow = MathF.Exp(-(distSq / MathF.Max(1f, waveWidthSq))) * MathF.Pow(MathF.Max(0f, 1f - cull.Progress), 1.8f);
            intensity += MathF.Max(wave * 0.9f, centerGlow) * cull.Weight;
        }

        // Click ripples (rare, skip culling for these)
        var clickPulse = 0f;
        foreach (var ripple in _clickRipples)
        {
            var rippleElapsed = frame.Time - ripple.StartTime;
            if (rippleElapsed < 0f || rippleElapsed > _settings.ClickRippleDuration)
                continue;

            clickPulse = MathF.Max(
                clickPulse,
                ComputeClickPulse(
                    position,
                    frame.Min + ripple.LocalOrigin,
                    rippleElapsed,
                    _settings.ClickRippleDuration,
                    frame.Size.Length() * _settings.ClickRippleMaxRadiusScale,
                    frame.Spacing * _settings.ClickRippleWaveWidthScale));
        }

        return Math.Clamp(intensity + (clickPulse * frame.Layout.ClickWeight), 0f, 1f);
    }

    private void PruneExpiredClickRipples(float time)
    {
        for (int i = _clickRipples.Count - 1; i >= 0; i--)
        {
            if ((time - _clickRipples[i].StartTime) <= _settings.ClickRippleDuration)
            {
                continue;
            }

            _clickRipples.RemoveAt(i);
        }
    }

    private static float ComputeAmbientPulse(Vector2 position, Vector2 origin, float time, float cycleDuration, float activeDuration, float maxRadius, float waveWidth, float phaseOffset)
    {
        var phase = (time + phaseOffset) % cycleDuration;
        if (phase > activeDuration)
        {
            return 0f;
        }

        var progress = phase / activeDuration;
        var distance = Vector2.Distance(position, origin);
        var rippleRadius = progress * maxRadius;
        var normalizedDistance = (distance - rippleRadius) / MathF.Max(1f, waveWidth);
        var wave = MathF.Exp(-(normalizedDistance * normalizedDistance) * 2.4f);
        var centerGlow = MathF.Exp(-((distance * distance) / MathF.Max(1f, waveWidth * waveWidth))) * MathF.Pow(MathF.Max(0f, 1f - progress), 1.8f);
        return MathF.Max(wave * 0.9f, centerGlow);
    }

    private static float ComputeClickPulse(Vector2 position, Vector2 origin, float elapsed, float duration, float maxRadius, float waveWidth)
    {
        if (elapsed < 0f || duration <= 0f)
        {
            return 0f;
        }

        var progress = elapsed / duration;
        var distance = Vector2.Distance(position, origin);
        var rippleRadius = progress * maxRadius;
        var normalizedDistance = (distance - rippleRadius) / MathF.Max(1f, waveWidth);
        var wave = MathF.Exp(-(normalizedDistance * normalizedDistance) * 2.8f) * MathF.Pow(MathF.Max(0f, 1f - progress), 0.58f);
        var centerGlow = MathF.Exp(-((distance * distance) / MathF.Max(1f, waveWidth * waveWidth))) * MathF.Pow(MathF.Max(0f, 1f - progress), 1.2f);
        return MathF.Max(wave, centerGlow * 0.72f);
    }
}
