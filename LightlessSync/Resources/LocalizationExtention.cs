namespace LightlessSync.Resources;

public static class LocalizationExtensions
{
    public static string F(this string mask, params object[] args)
    {
        return string.Format(mask, args);
    }
}