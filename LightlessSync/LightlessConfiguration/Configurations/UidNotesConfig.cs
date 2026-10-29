using LightlessSync.LightlessConfiguration.Models;
using System.Collections.Concurrent;

namespace LightlessSync.LightlessConfiguration.Configurations;

public class UidNotesConfig : ILightlessConfiguration
{
    public ConcurrentDictionary<string, ServerNotesStorage> ServerNotes { get; set; } = new(StringComparer.Ordinal);
    public int Version { get; set; } = 0;
}
