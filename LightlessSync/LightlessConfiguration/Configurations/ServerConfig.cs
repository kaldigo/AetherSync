using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.WebAPI;
using LightlessSync.Utils;

namespace LightlessSync.LightlessConfiguration.Configurations;

[Serializable]
public class ServerConfig : ILightlessConfiguration
{
    public int CurrentServer { get; set; } = 0;

    public SnapshotList<ServerStorage> ServerStorage { get; set; } = new()
    {
        { new ServerStorage() { ServerName = ApiController.MainServer, ServerUri = ApiController.MainServiceUri, UseOAuth2 = true, AuthProvider = AuthProvider.Discord } },
    };

    public bool SendCensusData { get; set; } = false;
    public bool ShownCensusPopup { get; set; } = false;

    public int Version { get; set; } = 3;
}