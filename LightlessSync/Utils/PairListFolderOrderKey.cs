namespace LightlessSync.Utils;

internal static class PairListFolderOrderKey
{
    public const string LightfinderPlayers = "__folder_lightfinder_players";
    public const string LightfinderSyncshells = "__folder_lightfinder_syncshells";
    public const string AllSyncshells = "syncshells:all";

    public static string PairTag(string tag) => "tag:" + tag;
    public static string SyncshellTag(string tag) => "syncshells:" + tag;
    public static string Syncshell(string gid) => "gid:" + gid;
}
