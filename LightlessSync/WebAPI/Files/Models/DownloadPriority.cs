namespace LightlessSync.WebAPI.Files.Models;

/// <summary>
/// Priority tier used when competing for a global download slot.
/// </summary>
public enum DownloadPriority
{
    /// <summary>
    /// Default tier for syncshell-only / non-preferred pairs and misc transfers.
    /// </summary>
    Normal = 0,

    /// <summary>
    /// Direct pairs or pairs with preferred or sticky permissions.
    /// </summary>
    High = 1,
}
