namespace LightlessSync.WebAPI;

/// <summary> reports a rejected or unavailable profile media request </summary>
#pragma warning disable S3871 // exception is internal with the media client
internal sealed class ProfileMediaRequestException : Exception
{
    public ProfileMediaRequestException(string message)
        : base(message)
    {
    }

    public ProfileMediaRequestException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
#pragma warning restore S3871
