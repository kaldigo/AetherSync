using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto;
using LightlessSync.API.Dto.Intoner;
using LightlessSync.FileCache;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.Services.Intoner;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.ServerConfiguration;
using LightlessSync.WebAPI;
using LightlessSync.WebAPI.Files;
using LightlessSync.WebAPI.SignalR;
using MessagePack;
using Microsoft.Extensions.Logging.Abstractions;
using System.Collections.Concurrent;
using System.IdentityModel.Tokens.Jwt;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using IntonerApi = Intoner.Objects.Api;

namespace LightlessSync.Tests;

// The publication workflow is real; only Intoner IPC and the server transports are replaced.
internal sealed class IntonerPublicationTestEnvironment : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"lightless-publication-{Guid.NewGuid():N}");
    private readonly HttpClient _http;
    private readonly TokenProvider _tokens;
    private readonly FileUploadManager _uploads;
    private readonly ServerConfigService _serverConfig;
    private readonly LightlessConfigService _lightlessConfig;
    private readonly FileCacheManager _files;
    private readonly List<TestHubConnection> _hubs = [];

    internal ApiConnectionSessionSource Sessions { get; }
    internal TestHubConnection Hub { get; private set; } = null!;
    internal LightlessMediator Mediator { get; } = new(NullLogger<LightlessMediator>.Instance, null!, null!);
    internal IntonerLayoutConfigService Configuration { get; }
    internal IntonerLayoutCatalogService Catalog { get; }
    internal ApiController Api { get; }
    internal IntonerLayoutSnapshotClient Snapshots { get; }
    internal IntonerLayoutPublisher Publisher { get; }
    internal PublicationIntoner Intoner { get; } = new();
    internal IntonerLayoutCatalogDto ServerCatalog { get; set; } = new(null, []);
    internal ConcurrentQueue<IntonerLayoutPersonalAudienceDto> Audiences { get; } = new();
    internal Channel<PublicationHttpRequest> Mutations { get; } = Channel.CreateUnbounded<PublicationHttpRequest>();
    internal bool PauseMutations { get; set; }

    internal IntonerPublicationTestEnvironment()
    {
        Directory.CreateDirectory(_directory);
        _serverConfig = new(_directory);
        var servers = new ServerConfigurationManager(NullLogger<ServerConfigurationManager>.Instance,
            _serverConfig, null!, null!, null!, null!, null!, null!, Mediator);
        Sessions = new(NullLogger<ApiConnectionSessionSource>.Instance, servers);
        Configuration = new(_directory);
        Catalog = new(NullLogger<IntonerLayoutCatalogService>.Instance, Sessions);
        // ApiController's unrelated game services are not used by publication commands.
        Api = (ApiController)RuntimeHelpers.GetUninitializedObject(typeof(ApiController));
        typeof(ApiController).GetField("_connectionSessionSource", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(Api, Sessions);
        typeof(ApiController).GetField("_intonerLayoutCatalog", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(Api, Catalog);
        _http = new(new PublicationHttpHandler(this));
        _tokens = new(NullLogger<TokenProvider>.Instance, null!, null!, Mediator, _http);
        Snapshots = new(_http, _tokens, Api);
        _lightlessConfig = new(_directory);
        _files = new(NullLogger<FileCacheManager>.Instance, null!, _lightlessConfig, Mediator,
            null!, null!, null!, null!);
        // These layouts have no mod files, so the upload manager has no transfers to start.
        _uploads = new(NullLogger<FileUploadManager>.Instance, Mediator, null!, null!, null!, null!);
        Publisher = new(Intoner, _files, _uploads, Snapshots, Catalog, Configuration, Api);
    }

    internal ApiConnectionSession Connect(string serviceUri = "wss://example.test", string uid = "user-a")
    {
        Sessions.Current?.End();
        var hub = new TestHubConnection
        {
            Handler = (method, args, _) =>
            {
                if (method == nameof(ApiController.IntonerLayoutSetPersonalAudience))
                {
                    var audience = (IntonerLayoutPersonalAudienceDto)args[0]!;
                    Audiences.Enqueue(audience);
                    return Task.FromResult<object?>(audience);
                }

                Assert.True(method is nameof(ApiController.IntonerLayoutsGetCatalog)
                    or nameof(ApiController.IntonerLayoutsGetCatalogEntries), $"Unexpected invocation: {method}");
                return Task.FromResult<object?>(ServerCatalog);
            },
        };
        Hub = hub;
        _hubs.Add(hub);
        var server = new ServerStorage { ServerUri = serviceUri };
        _serverConfig.Current.ServerStorage.Add(server);
        _serverConfig.Current.CurrentServer = _serverConfig.Current.ServerStorage.Count - 1;
        var capabilities = new IntonerLayoutCapabilitiesDto
        {
            Supported = true, Enabled = true, SupportedSnapshotFormatVersions = [1],
            MaxCompressedSnapshotBytes = 1024 * 1024, MaxDecompressedSnapshotBytes = 1024 * 1024,
            MaxObjectCount = 100, MaxCollectionCount = 100, MaxRedirectCount = 100, MaxResourceCount = 100,
            MaxIndividualResourceBytes = 1024 * 1024, MaxTotalResourceBytes = 1024 * 1024,
            MaxNameCharacters = 128, MaxDescriptionCharacters = 1024,
        };
        var session = new ApiConnectionSession(hub, serviceUri, new(new LightlessSync.API.Data.UserData(uid))
        {
            ServerCapabilities = new() { IntonerLayouts = capabilities },
        }, server, new(serviceUri, "character", uid, "secret", UseOAuth2: false));
        Sessions.SetCurrent(session);
        Assert.True(Api.IsCurrentConnectionSession(session));
        return session;
    }

    internal Task<PublicationHttpRequest> NextMutationAsync()
        => Mutations.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

    public void Dispose()
    {
        Sessions.Current?.End();
        Catalog.Dispose();
        foreach (var hub in _hubs)
            hub.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _uploads.Dispose();
        Mediator.UnsubscribeAll(_files);
        _tokens.Dispose();
        _http.Dispose();
        Configuration.Dispose();
        _serverConfig.Dispose();
        _lightlessConfig.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    private sealed class PublicationHttpHandler(IntonerPublicationTestEnvironment owner) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method == HttpMethod.Post)
            {
                var jwt = new JwtSecurityToken(expires: DateTime.UtcNow.AddHours(6));
                return new(HttpStatusCode.OK) { Content = new StringContent(new JwtSecurityTokenHandler().WriteToken(jwt)) };
            }

            Assert.True(request.Method == HttpMethod.Put || request.Method == HttpMethod.Delete);
            IntonerLayoutPublishRequestDto? publication = null;
            if (request.Content is { } content)
            {
                await using var stream = await content.ReadAsStreamAsync(token);
                await using var brotli = new BrotliStream(stream, CompressionMode.Decompress);
                publication = await MessagePackSerializer.DeserializeAsync<IntonerLayoutPublishRequestDto>(brotli,
                    cancellationToken: token);
            }

            var mutation = new PublicationHttpRequest(owner.Sessions.Current!, request.Method, request.RequestUri!, publication);
            owner.Mutations.Writer.TryWrite(mutation);
            if (!owner.PauseMutations)
                mutation.Complete(IntonerLayoutPublicationMutationStatus.Success);
            return await mutation.Completion.Task.WaitAsync(token);
        }
    }
}

internal sealed record PublicationHttpRequest(ApiConnectionSession Session, HttpMethod Method, Uri Uri,
    IntonerLayoutPublishRequestDto? Publication)
{
    internal TaskCompletionSource<HttpResponseMessage> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal void Fail() => Completion.SetException(new IOException("Upload interrupted"));
    internal void Complete(IntonerLayoutPublicationMutationStatus status, HttpStatusCode code = HttpStatusCode.OK)
        => Completion.SetResult(new(code)
        {
            Content = new StringContent(JsonSerializer.Serialize(new IntonerLayoutPublicationMutationResultDto(
                status, null, CurrentPublicationRevision: 10))),
        });
}

internal sealed class PublicationIntoner : IIntonerIpcAdapter
{
    internal ConcurrentDictionary<Guid, IntonerApi.SavedObjectLayout> Layouts { get; } = new();
    internal Channel<PublicationBuild> Builds { get; } = Channel.CreateUnbounded<PublicationBuild>();
    internal bool PauseBuilds { get; set; }
    public IntonerApi.IntonerApiAvailability Availability { get; } = new(IntonerApi.IntonerApiConnectionStatus.Ready,
        new(new(1, 0), "test", Guid.NewGuid(), IntonerApi.ObjectApiHostState.Ready,
            IntonerApi.ObjectApiCapabilities.Layouts | IntonerApi.ObjectApiCapabilities.SourceBuilder));
    public event Action<IntonerApi.IntonerApiAvailability> AvailabilityChanged { add { } remove { } }
    public event Action<IntonerApi.ObjectSceneChanged> SceneChanged { add { } remove { } }
    public event Action<IntonerApi.SavedObjectLayoutsChanged>? SavedLayoutsChanged;

    internal void SetLayout(Guid id, long revision, string? name = null)
        => Layouts[id] = new(id, name ?? $"Layout {revision}", revision, DateTime.UnixEpoch, DateTime.UnixEpoch,
            new([], [], new Dictionary<string, string>()));

    internal void ChangeRevision(long revision)
    {
        foreach (var id in Layouts.Keys)
            SetLayout(id, revision);
        SavedLayoutsChanged?.Invoke(new(Availability.Info!.InstanceId, revision));
    }

    internal Task<PublicationBuild> NextBuildAsync()
        => Builds.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

    public IntonerIpcCallResult<IntonerApi.SavedObjectLayoutsSnapshot> GetSavedLayouts()
        => IntonerIpcCallResult<IntonerApi.SavedObjectLayoutsSnapshot>.Succeeded(new(Availability.Info!.InstanceId, 1,
            Layouts.Values.Select(layout => new IntonerApi.SavedObjectLayoutInfo(layout.Id, layout.Name, layout.Revision,
                layout.CreatedAtUtc, layout.UpdatedAtUtc)).ToArray()), Availability);

    public IntonerIpcCallResult<IntonerApi.SavedObjectLayout?> GetSavedLayout(Guid layoutId)
        => IntonerIpcCallResult<IntonerApi.SavedObjectLayout?>.Succeeded(Layouts.GetValueOrDefault(layoutId), Availability);

    public async Task<IntonerIpcCallResult<IntonerApi.TemporarySourceBuildResult>> BuildTemporarySourceAsync(
        IntonerApi.TemporarySourceBuildRequest request, CancellationToken cancellationToken = default)
    {
        var build = new PublicationBuild(request, cancellationToken);
        Builds.Writer.TryWrite(build);
        if (!PauseBuilds)
            build.Complete();
        // Some IPC providers complete despite cancellation. Let the real publisher reject that result.
        return IntonerIpcCallResult<IntonerApi.TemporarySourceBuildResult>.Succeeded(
            await build.Completion.Task, Availability);
    }

    public IntonerApi.IntonerApiAvailability RefreshAvailability() => Availability;
    public IntonerIpcCallResult<IReadOnlyList<IntonerApi.TemporarySourceInfo>> GetOwnedTemporarySources() => throw new NotSupportedException();
    public IntonerIpcCallResult<IntonerApi.TemporarySourceMutationResult> ApplyTemporarySource(IntonerApi.TemporarySourceApplyRequest source) => throw new NotSupportedException();
    public IntonerIpcCallResult<IntonerApi.TemporarySourceMutationResult> RemoveTemporarySource(IntonerApi.TemporarySourceRemoveRequest request) => throw new NotSupportedException();
    public IntonerIpcCallResult<IntonerApi.ObjectSceneSnapshot> GetSceneRuntime() => throw new NotSupportedException();
}

internal sealed record PublicationBuild(IntonerApi.TemporarySourceBuildRequest Request, CancellationToken Token)
{
    internal TaskCompletionSource<IntonerApi.TemporarySourceBuildResult> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal void Complete()
        => Completion.SetResult(new(IntonerApi.TemporarySourceBuildStatus.Success, string.Empty,
            new(Request.SourceId, Request.SessionId, Request.Name, Request.Revision, Request.Objects, []), [], []));
}
