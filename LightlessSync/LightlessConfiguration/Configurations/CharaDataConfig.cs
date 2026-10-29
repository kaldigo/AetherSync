using LightlessSync.LightlessConfiguration.Models;
using System.Collections.Concurrent;

namespace LightlessSync.LightlessConfiguration.Configurations;

public class CharaDataConfig : ILightlessConfiguration
{
    public bool OpenLightlessHubOnGposeStart { get; set; } = false;
    public string LastSavedCharaDataLocation { get; set; } = string.Empty;
    public bool ReleaseMcdfCollectionAfterApply { get; set; } = true;
    public bool ReleaseMcdoCollectionAfterApply { get; set; } = true;
    public ConcurrentDictionary<string, CharaDataFavorite> FavoriteCodes { get; set; } = [];
    public bool DownloadMcdDataOnConnection { get; set; } = true;
    public int Version { get; set; } = 0;
    public bool NearbyOwnServerOnly { get; set; } = false;
    public bool NearbyIgnoreHousingLimitations { get; set; } = false;
    public bool NearbyDrawWisps { get; set; } = true;
    public int NearbyDistanceFilter { get; set; } = 100;
    public bool NearbyShowOwnData { get; set; } = false;
    public bool ShowHelpTexts { get; set; } = true;
    public bool NearbyShowAlways { get; set; } = false;
}