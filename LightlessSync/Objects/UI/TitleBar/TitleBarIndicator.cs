using Dalamud.Interface;
using System.Numerics;

namespace LightlessSync.Objects.UI.TitleBar;

internal readonly record struct TitleBarIndicator(
    FontAwesomeIcon Icon,
    string Label,
    string CompactLabel,
    string Tooltip,
    Vector4 Accent);
