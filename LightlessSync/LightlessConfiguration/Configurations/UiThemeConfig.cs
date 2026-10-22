using System;
using System.Collections.Concurrent;

namespace LightlessSync.LightlessConfiguration.Configurations;

[Serializable]
public class UiThemeConfig : ILightlessConfiguration
{
    public ConcurrentDictionary<string, UiStyleOverride> StyleOverrides { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public int Version { get; set; } = 1;
}
