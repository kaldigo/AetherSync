using LightlessSync.API.Data.Enum;
using LightlessSync.Services.CharaData.Models;
using System.Collections.Immutable;

namespace LightlessSync.Services.CharaData;

public sealed class CharacterAnalysisSummary
{
    public static CharacterAnalysisSummary Empty { get; } =
        new(ImmutableDictionary<ObjectKind, CharacterAnalysisObjectSummary>.Empty);

    internal CharacterAnalysisSummary(IImmutableDictionary<ObjectKind, CharacterAnalysisObjectSummary> objects)
    {
        Objects = objects;
        FirstObjectWithEntries = objects.Values.FirstOrDefault(summary => summary.HasEntries);
        HasData = FirstObjectWithEntries.HasEntries;
    }

    public IImmutableDictionary<ObjectKind, CharacterAnalysisObjectSummary> Objects { get; }

    public CharacterAnalysisObjectSummary FirstObjectWithEntries { get; }

    public bool HasData { get; }
}