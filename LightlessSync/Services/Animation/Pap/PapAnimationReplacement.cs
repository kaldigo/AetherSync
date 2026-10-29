using FFXIVClientStructs.Havok.Animation;
using FFXIVClientStructs.Havok.Animation.Animation;
using FFXIVClientStructs.Havok.Common.Base.Container.Array;
using FFXIVClientStructs.Havok.Common.Base.Types;

namespace LightlessSync.Services.Animation;

internal sealed unsafe class PapAnimationReplacement : IDisposable
{
    private readonly hkaAnimationContainer* _container;
    private readonly hkArray<hkRefPtr<hkaAnimation>> _originalAnimations;
    private readonly Dictionary<nint, nint> _originalBindings = [];
    private readonly HashSet<nint> _sources = [];
    private readonly HashSet<nint> _replaced = [];

    internal PapAnimationReplacement(hkaAnimationContainer* container)
    {
        _container = container;
        _originalAnimations = container->Animations;
        for (int i = 0; i < container->Animations.Length; ++i)
            _sources.Add((nint)container->Animations[i].ptr);
        for (int i = 0; i < container->Bindings.Length; ++i)
        {
            hkaAnimationBinding* binding = container->Bindings[i].ptr;
            if (binding != null)
                _originalBindings.TryAdd((nint)binding, (nint)binding->Animation.ptr);
        }
    }

    internal bool TryReplace(hkaAnimationBinding* binding, hkaAnimation* replacement, out string reason)
    {
        reason = string.Empty;
        if (replacement == null || !_originalBindings.TryGetValue((nint)binding, out nint source)
            || source == 0 || !_sources.Contains(source))
        {
            reason = "Binding animation pointer was not present in the animation container";
            return false;
        }
        _replaced.Add(source);
        binding->Animation.ptr = replacement;
        return true;
    }

    internal void Apply(PapRebuildAllocations allocations)
    {
        if (_replaced.Count == 0)
            return;

        Dictionary<nint, HashSet<nint>> outputs = [];
        foreach ((nint binding, nint source) in _originalBindings)
        {
            if (!_replaced.Contains(source))
                continue;
            if (!outputs.TryGetValue(source, out HashSet<nint>? values))
            {
                values = [];
                outputs.Add(source, values);
            }
            values.Add((nint)((hkaAnimationBinding*)binding)->Animation.ptr);
        }

        List<nint> animations = [];
        for (int i = 0; i < _originalAnimations.Length; ++i)
        {
            nint source = (nint)_originalAnimations[i].ptr;
            if (!_replaced.Contains(source))
                animations.Add(source);
            else if (outputs.Remove(source, out HashSet<nint>? values))
                animations.AddRange(values);
        }

        hkRefPtr<hkaAnimation>* data = (hkRefPtr<hkaAnimation>*)allocations.Allocate(
            checked(animations.Count * sizeof(hkRefPtr<hkaAnimation>)));
        for (int i = 0; i < animations.Count; ++i)
            data[i].ptr = (hkaAnimation*)animations[i];
        _container->Animations = new()
        {
            Data = data,
            Length = animations.Count,
            CapacityAndFlags = animations.Count | unchecked((int)hkArray<hkRefPtr<hkaAnimation>>.hkArrayFlags.DontDeallocate),
        };
    }

    public void Dispose()
    {
        foreach ((nint binding, nint source) in _originalBindings)
            ((hkaAnimationBinding*)binding)->Animation.ptr = (hkaAnimation*)source;
        _container->Animations = _originalAnimations;
    }
}
