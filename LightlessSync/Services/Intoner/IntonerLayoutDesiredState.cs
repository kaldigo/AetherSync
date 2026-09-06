using LightlessSync.API.Dto.Intoner;

namespace LightlessSync.Services.Intoner
{
    internal enum IntonerLayoutDesiredKind : byte
    {
        Unknown,
        WantNone,
        Want,
    }

    internal readonly record struct IntonerLayoutDesiredState
    {
        private IntonerLayoutDesiredState(IntonerLayoutDesiredKind kind, IntonerLayoutRefDto? layoutRef)
        {
            Kind = kind;
            LayoutRef = layoutRef;
        }

        internal IntonerLayoutDesiredKind Kind { get; }
        internal IntonerLayoutRefDto? LayoutRef { get; }

        internal static IntonerLayoutDesiredState Unknown => default;
        internal static IntonerLayoutDesiredState WantNone { get; } = new(IntonerLayoutDesiredKind.WantNone, null);

        internal static IntonerLayoutDesiredState Want(IntonerLayoutRefDto layoutRef)
        {
            return new IntonerLayoutDesiredState(IntonerLayoutDesiredKind.Want, layoutRef);
        }
    }
}
