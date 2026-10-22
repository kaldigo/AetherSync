using System.Collections.Concurrent;

namespace LightlessSync.LightlessConfiguration.Models;

public class ServerNotesStorage
{
    public ConcurrentDictionary<string, string> GidServerComments { get; set; } = new(StringComparer.Ordinal);
    public ConcurrentDictionary<string, string> UidServerComments { get; set; } = new(StringComparer.Ordinal);
}