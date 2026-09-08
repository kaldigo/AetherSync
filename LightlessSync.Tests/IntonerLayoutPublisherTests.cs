using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto;
using LightlessSync.API.Dto.Intoner;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.Services.Intoner;
using LightlessSync.WebAPI;
using LightlessSync.WebAPI.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace LightlessSync.Tests;

public sealed class IntonerLayoutPublisherTests
{
    private static readonly IntonerLayoutPublicationTargetDto Target = new(IntonerLayoutPublicationTargetKind.Personal);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Queued_automatic_publication_cannot_replace_a_new_selection_or_new_publication(bool publishSameLayout)
    {
        using var fixture = new Fixture();
        var binding = fixture.SelectPublishedLayout();
        await fixture.Gate.WaitAsync();
        var pending = fixture.Publisher.PublishAsync(fixture.Session, binding, 7, null, CancellationToken.None);
        Assert.False(pending.IsCompleted);

        var selectedLayout = publishSameLayout ? binding.LocalSavedLayoutId : Guid.NewGuid();
        if (publishSameLayout)
            fixture.Configuration.RecordPublication(fixture.Session.ServiceUri, "user-a", Target,
                selectedLayout, 2, new string('b', 64), 8);
        else
            fixture.Configuration.Select(fixture.Session.ServiceUri, "user-a", Target, selectedLayout);

        fixture.Gate.Release();
        await Assert.ThrowsAsync<IntonerSavedLayoutChangedException>(() => pending);
        var current = fixture.Configuration.GetBinding(fixture.Session.ServiceUri, "user-a", Target)!;
        Assert.Equal(selectedLayout, current.LocalSavedLayoutId);
        Assert.Equal(publishSameLayout ? 8L : null, current.LastPublication?.ServerPublicationRevision);
    }

    [Fact]
    public async Task Queued_publication_ends_with_its_originating_session()
    {
        using var fixture = new Fixture();
        var binding = fixture.SelectPublishedLayout();
        await fixture.Gate.WaitAsync();
        var pending = fixture.Publisher.PublishAsync(fixture.Session, binding, 7, null, CancellationToken.None);
        Assert.False(pending.IsCompleted);

        fixture.Session.End();
        fixture.Sessions.SetCurrent(NewSession("user-b"));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Empty(fixture.Configuration.GetBindings(fixture.Session.ServiceUri, "user-b"));
        fixture.Gate.Release();
    }

    [Fact]
    public async Task Queued_unpublish_ends_with_its_originating_session()
    {
        using var fixture = new Fixture();
        await fixture.Gate.WaitAsync();
        var pending = fixture.Publisher.UnpublishAsync(fixture.Session, Target, 7, CancellationToken.None);
        Assert.False(pending.IsCompleted);

        fixture.Session.End();
        fixture.Sessions.SetCurrent(NewSession("user-b"));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5)));
        fixture.Gate.Release();
    }

    [Fact]
    public async Task Preview_preparation_returns_without_waiting_for_synchronous_work()
    {
        using var fixture = new Fixture();
        var binding = fixture.SelectPublishedLayout();
        var configurationLock = typeof(IntonerLayoutConfigService)
            .GetField("_lock", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(fixture.Configuration)!;
        var returned = new TaskCompletionSource<Task<PreparedIntonerPublication>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var returnedSignal = new ManualResetEventSlim();
        var caller = new Thread(() =>
        {
            var preparation = fixture.Publisher.PrepareAsync(fixture.Session, binding, 7, null, CancellationToken.None);
            returned.SetResult(preparation);
            returnedSignal.Set();
        }) { IsBackground = true };

        bool returnedWithoutBlocking;
        // Block a synchronous dependency. Preparation must return to the caller
        // while the background task waits, so the UI thread isn't blocked.
        lock ((Lock)configurationLock)
        {
            caller.Start();
            returnedWithoutBlocking = returnedSignal.Wait(TimeSpan.FromSeconds(5));
            // Change the linked layout before letting the task continue. It should
            // reject the old selection before calling Intoner.
            fixture.Configuration.Select(fixture.Session.ServiceUri, "user-a", Target, Guid.NewGuid());
        }

        var preparation = await returned.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<IntonerSavedLayoutChangedException>(() => preparation);
        Assert.True(caller.Join(TimeSpan.FromSeconds(5)));
        Assert.True(returnedWithoutBlocking, "Preview preparation blocked its caller on synchronous work.");
    }

    [Fact]
    public async Task Preparing_a_candidate_does_not_select_it()
    {
        using var fixture = new Fixture();
        var binding = new IntonerLayoutPublicationBindingConfig
        {
            ServiceUri = fixture.Session.ServiceUri,
            UserUID = "user-a",
            Target = Target,
            LocalSavedLayoutId = Guid.NewGuid(),
        };

        await Assert.ThrowsAsync<IntonerSavedLayoutChangedException>(() =>
            fixture.Publisher.PrepareAsync(fixture.Session, binding, 0, null, CancellationToken.None));

        Assert.Empty(fixture.Configuration.GetBindings(fixture.Session.ServiceUri, "user-a"));
    }

    private static ApiConnectionSession NewSession(string uid = "user-a")
        => new(null!, "wss://example.test", new ConnectionDto(new UserData(uid)),
            new ServerStorage(), null!);

    private sealed class Fixture : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), $"lightless-publisher-{Guid.NewGuid():N}");

        internal Fixture()
        {
            Directory.CreateDirectory(_directory);
            Configuration = new IntonerLayoutConfigService(_directory);
            Sessions = new ApiConnectionSessionSource(NullLogger<ApiConnectionSessionSource>.Instance, null!);
            Sessions.SetCurrent(Session);
            var api = (ApiController)RuntimeHelpers.GetUninitializedObject(typeof(ApiController));
            typeof(ApiController).GetField("_connectionSessionSource", BindingFlags.NonPublic | BindingFlags.Instance)!
                .SetValue(api, Sessions);
            // These operations must be rejected before reaching Intoner, uploads or the network.
            Publisher = new IntonerLayoutPublisher(null!, null!, null!, null!, null!, Configuration, api);
            Gate = (SemaphoreSlim)typeof(IntonerLayoutPublisher)
                .GetField("_mutationGate", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(Publisher)!;
        }

        internal ApiConnectionSession Session { get; } = NewSession();
        internal ApiConnectionSessionSource Sessions { get; }
        internal IntonerLayoutConfigService Configuration { get; }
        internal IntonerLayoutPublisher Publisher { get; }
        internal SemaphoreSlim Gate { get; }

        internal IntonerLayoutPublicationBindingConfig SelectPublishedLayout()
        {
            var layout = Guid.NewGuid();
            Configuration.Select(Session.ServiceUri, "user-a", Target, layout);
            Configuration.RecordPublication(Session.ServiceUri, "user-a", Target, layout, 1, new string('a', 64), 7);
            return Configuration.GetBinding(Session.ServiceUri, "user-a", Target)!;
        }

        public void Dispose()
        {
            Session.End();
            Configuration.Dispose();
            Gate.Dispose();
            Directory.Delete(_directory, recursive: true);
        }
    }
}
