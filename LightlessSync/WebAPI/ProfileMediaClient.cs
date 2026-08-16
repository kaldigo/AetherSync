using LightlessSync.API.Data;
using LightlessSync.API.Dto;
using LightlessSync.API.Dto.Profile;
using LightlessSync.Services.Images;
using LightlessSync.Services.ServerConfiguration;
using LightlessSync.WebAPI.SignalR;
using System.Net.Http.Headers;
using System.Text.Json;

namespace LightlessSync.WebAPI;

/// <summary> sends authenticated profile media requests through the server's bounded HTTP contract </summary>
internal sealed class ProfileMediaClient
{
    private const string RoutePrefix = "profile-media";
    private const int MaxFramePayloadBytes = 64 * 1024;
    private const int MaxErrorResponseBytes = 16 * 1024;

    private readonly HttpClient _httpClient;
    private readonly Func<CancellationToken, Task<string?>> _getToken;
    private readonly Func<bool> _isConnected;
    private readonly Func<ProfileMediaCapabilitiesDto?> _getCapabilities;
    private readonly Func<Uri> _getBaseUri;

    public ProfileMediaClient(
        HttpClient httpClient,
        TokenProvider tokenProvider,
        ServerConfigurationManager serverManager,
        ApiController apiController)
        : this(
            httpClient,
            tokenProvider.GetOrUpdateToken,
            () => apiController.IsConnected,
            () => apiController.ServerCapabilities.ProfileMedia,
            () => ResolveBaseUri(serverManager.CurrentApiUrl))
    {
    }

    internal ProfileMediaClient(
        HttpClient httpClient,
        Func<CancellationToken, Task<string?>> getToken,
        Func<bool> isConnected,
        Func<ProfileMediaCapabilitiesDto?> getCapabilities,
        Func<Uri> getBaseUri)
    {
        _httpClient = httpClient;
        _getToken = getToken;
        _isConnected = isConnected;
        _getCapabilities = getCapabilities;
        _getBaseUri = getBaseUri;
    }

    public string? UnavailableReason => GetUnavailableReason(_isConnected(), _getCapabilities());

    public Task UploadUserImageAsync(
        ProfileImageKind kind,
        byte[] image,
        CancellationToken cancellationToken)
    {
        ValidateImagePayload(image);
        return SendBytesWithoutResponseAsync(
            HttpMethod.Put,
            $"{RoutePrefix}/user/{GetSlot(kind, allowPortrait: true)}",
            image,
            "application/octet-stream",
            cancellationToken);
    }

    public Task ClearUserImageAsync(ProfileImageKind kind, CancellationToken cancellationToken)
        => SendWithoutResponseAsync(
            HttpMethod.Delete,
            $"{RoutePrefix}/user/{GetSlot(kind, allowPortrait: true)}",
            content: null,
            contentType: null,
            cancellationToken);

    public Task UploadGroupImageAsync(
        GroupData group,
        ProfileImageKind kind,
        byte[] image,
        CancellationToken cancellationToken)
    {
        ValidateImagePayload(image);
        return SendBytesWithoutResponseAsync(
            HttpMethod.Put,
            $"{RoutePrefix}/group/{GetGroupId(group)}/{GetSlot(kind, allowPortrait: false)}",
            image,
            "application/octet-stream",
            cancellationToken);
    }

    public Task ClearGroupImageAsync(
        GroupData group,
        ProfileImageKind kind,
        CancellationToken cancellationToken)
    {
        return SendWithoutResponseAsync(
            HttpMethod.Delete,
            $"{RoutePrefix}/group/{GetGroupId(group)}/{GetSlot(kind, allowPortrait: false)}",
            content: null,
            contentType: null,
            cancellationToken);
    }

    public async Task<ProfileFrameDto?> GetFrameAsync(
        ProfileFrameKind kind,
        CancellationToken cancellationToken)
    {
        RequireCapabilities();
        using HttpRequestMessage request = new(
            HttpMethod.Get,
            BuildUri($"{RoutePrefix}/user/frames/{GetFrameSlot(kind)}"));
        using HttpResponseMessage response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == System.Net.HttpStatusCode.NoContent)
            return null;

        await using Stream stream = await response.Content
            .ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false);
        byte[] payload = await ImageAssetLoader
            .ReadBoundedAsync(stream, MaxFramePayloadBytes, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            return JsonSerializer.Deserialize<ProfileFrameDto>(payload, JsonSerializerOptions.Web)
                ?? throw new ProfileMediaRequestException("The server returned an empty profile frame.");
        }
        catch (JsonException ex)
        {
            throw new ProfileMediaRequestException("The server returned an invalid profile frame.", ex);
        }
    }

    public Task SaveFrameAsync(
        ProfileFrameKind kind,
        ProfileFrameDto? frame,
        CancellationToken cancellationToken)
    {
        string path = $"{RoutePrefix}/user/frames/{GetFrameSlot(kind)}";
        if (frame is null)
        {
            return SendWithoutResponseAsync(
                HttpMethod.Delete,
                path,
                content: null,
                contentType: null,
                cancellationToken);
        }

        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(frame, JsonSerializerOptions.Web);
        if (payload.Length > MaxFramePayloadBytes)
            throw new ProfileMediaRequestException("The profile frame exceeds the server request limit.");

        return SendBytesWithoutResponseAsync(
            HttpMethod.Put,
            path,
            payload,
            "application/json",
            cancellationToken);
    }

    internal static string? GetUnavailableReason(bool isConnected, ProfileMediaCapabilitiesDto? capabilities)
    {
        if (!isConnected)
            return "Connect to Lightless to save profile media.";
        if (capabilities is null)
            return "This server does not support saving profile media.";
        if (!capabilities.Supported)
            return "This server does not support saving profile media.";
        if (capabilities.ContractVersion != ProfileMediaCapabilitiesDto.CurrentContractVersion)
            return "This client does not support the server's profile media save contract.";
        if (!capabilities.Enabled)
            return "Saving profile media is disabled on this server.";
        if (capabilities.MaxEncodedImageBytes <= 0)
            return "The server reported an invalid profile image limit.";

        return null;
    }

    private void ValidateImagePayload(byte[] image)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (image.Length == 0)
            throw new ProfileMediaRequestException("The processed profile image is empty.");

        ProfileMediaCapabilitiesDto capabilities = RequireCapabilities();
        if (image.Length > capabilities.MaxEncodedImageBytes)
        {
            throw new ProfileMediaRequestException(
                $"The processed profile image is {image.Length:N0} bytes, but this server allows {capabilities.MaxEncodedImageBytes:N0} bytes.");
        }
    }

    private ProfileMediaCapabilitiesDto RequireCapabilities()
    {
        ProfileMediaCapabilitiesDto? capabilities = _getCapabilities();
        string? unavailableReason = GetUnavailableReason(_isConnected(), capabilities);
        if (unavailableReason is not null)
            throw new ProfileMediaRequestException(unavailableReason);

        return capabilities!;
    }

    private async Task SendWithoutResponseAsync(
        HttpMethod method,
        string path,
        HttpContent? content,
        string? contentType,
        CancellationToken cancellationToken)
    {
        RequireCapabilities();
        using HttpRequestMessage request = new(method, BuildUri(path))
        {
            Content = content,
        };
        if (contentType is not null)
            request.Content!.Headers.ContentType = new MediaTypeHeaderValue(contentType);

        using HttpResponseMessage response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private async Task SendBytesWithoutResponseAsync(
        HttpMethod method,
        string path,
        byte[] payload,
        string contentType,
        CancellationToken cancellationToken)
    {
        using ByteArrayContent content = new(payload);
        await SendWithoutResponseAsync(method, path, content, contentType, cancellationToken).ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        string? token = await _getToken(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(token))
            throw new ProfileMediaRequestException("Lightless authentication is unavailable.");

        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        HttpResponseMessage response = await _httpClient
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        if (response.IsSuccessStatusCode)
            return response;

        using (response)
        {
            string? serverMessage = await TryReadErrorAsync(response, cancellationToken).ConfigureAwait(false);
            string message = serverMessage ?? GetStatusError(response);
            throw new ProfileMediaRequestException(message);
        }
    }

    private async Task<string?> TryReadErrorAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        try
        {
            await using Stream stream = await response.Content
                .ReadAsStreamAsync(cancellationToken)
                .ConfigureAwait(false);
            byte[] payload = await ImageAssetLoader
                .ReadBoundedAsync(stream, MaxErrorResponseBytes, cancellationToken)
                .ConfigureAwait(false);
            using JsonDocument document = JsonDocument.Parse(payload);
            foreach (JsonProperty property in document.RootElement.EnumerateObject())
            {
                if ((string.Equals(property.Name, "error", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(property.Name, "detail", StringComparison.OrdinalIgnoreCase))
                    && property.Value.ValueKind == JsonValueKind.String
                    && property.Value.GetString() is { Length: > 0 } message)
                {
                    return message;
                }
            }
        }
        catch (JsonException)
        {
        }
        catch (InvalidDataException)
        {
        }

        return null;
    }

    private static string GetStatusError(HttpResponseMessage response)
        => response.StatusCode switch
        {
            System.Net.HttpStatusCode.RequestEntityTooLarge => "The profile image exceeds the server request limit.",
            System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden =>
                "Lightless authentication was rejected. Reconnect and try again.",
            System.Net.HttpStatusCode.Conflict => "The profile changed at the same time. Please try again.",
            System.Net.HttpStatusCode.TooManyRequests => "The profile image limit has been reached. Try again later.",
            System.Net.HttpStatusCode.ServiceUnavailable => "Profile image storage is temporarily unavailable.",
            _ => $"Profile media request failed ({(int)response.StatusCode} {response.ReasonPhrase ?? response.StatusCode.ToString()}).",
        };

    private Uri BuildUri(string path)
        => new(_getBaseUri(), path);

    private static Uri ResolveBaseUri(string serverUri)
    {
        if (!ServerConfigurationMaintenance.TryGetHttpBaseUri(serverUri, out Uri baseUri))
            throw new ProfileMediaRequestException("The current Lightless server address is invalid.");

        return baseUri;
    }

    private static string GetSlot(ProfileImageKind kind, bool allowPortrait)
        => kind switch
        {
            ProfileImageKind.Avatar => "avatar",
            ProfileImageKind.Banner => "banner",
            ProfileImageKind.Portrait when allowPortrait => "portrait",
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported profile image slot"),
        };

    private static string GetFrameSlot(ProfileFrameKind kind)
        => kind switch
        {
            ProfileFrameKind.Portrait => "portrait",
            ProfileFrameKind.QuickProfile => "quick-profile",
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported profile frame kind"),
        };

    private static string GetGroupId(GroupData group)
    {
        ArgumentNullException.ThrowIfNull(group);
        if (string.IsNullOrWhiteSpace(group.GID))
            throw new ArgumentException("The syncshell ID is required.", nameof(group));

        return Uri.EscapeDataString(group.GID);
    }
}
