namespace LightlessSync.Services;

public record LightlessGroupProfileData(string Base64ProfilePicture, string Description, string Tags)
{
    public Lazy<byte[]> ImageData { get; } = new Lazy<byte[]>(Convert.FromBase64String(Base64ProfilePicture));
}
