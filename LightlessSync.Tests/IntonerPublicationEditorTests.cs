using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto;
using LightlessSync.API.Dto.Intoner;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.Services.Intoner;
using LightlessSync.WebAPI.SignalR;
using IntonerApi = global::Intoner.Objects.Api;

namespace LightlessSync.Tests;

public sealed class IntonerPublicationEditorTests
{
    private static readonly IntonerLayoutPublicationTargetDto Personal = new(IntonerLayoutPublicationTargetKind.Personal);
    private static readonly IntonerLayoutPublicationTargetDto Syncshell = new(IntonerLayoutPublicationTargetKind.Syncshell, "group");
    private static readonly Guid LayoutA = Guid.NewGuid();
    private static readonly Guid LayoutB = Guid.NewGuid();
    private static readonly IntonerApi.SavedObjectLayoutInfo[] Layouts =
    [
        new(LayoutA, "A", 1, DateTime.UnixEpoch, DateTime.UnixEpoch),
        new(LayoutB, "B", 2, DateTime.UnixEpoch, DateTime.UnixEpoch),
    ];

    [Fact]
    public void Observation_restores_binding_but_does_not_overwrite_the_draft_description()
    {
        using var fixture = new Fixture();
        fixture.Configuration.Select(fixture.Session.ServiceUri, "user-a", Syncshell, LayoutB);
        fixture.Observe(target: Syncshell);
        Assert.Equal(LayoutB, fixture.Editor.Current.Draft!.LayoutId);
        fixture.Editor.EditDescription("My edit");

        fixture.Observe(target: Syncshell, revision: 9, description: "Another moderator's description");

        Assert.Equal("My edit", fixture.Editor.Current.Draft!.Description);
        Assert.Equal(9, fixture.Editor.Current.Draft.ServerRevision);
    }

    [Fact]
    public async Task Preview_keeps_the_draft_and_server_revision_it_was_prepared_for()
    {
        using var fixture = new Fixture();
        fixture.Observe(target: Syncshell);
        fixture.Editor.EditDescription("Draft description");
        var (preparing, request) = await fixture.PrepareAsync();
        fixture.Observe(target: Syncshell, revision: 9);
        request.Complete();
        await preparing;
        Assert.False(fixture.Editor.Current.Failed, fixture.Editor.Current.Message);

        var preview = fixture.Editor.Current.Preview!;
        Assert.Equal("Draft description", preview.Description);
        Assert.Equal(7, preview.ExpectedServerPublicationRevision);
        await fixture.Editor.PublishAsync();
        var published = (await fixture.Environment.NextMutationAsync()).Publication!;
        Assert.Equal(preview.OperationId, published.OperationId);
        Assert.Equal(preview.ExpectedServerPublicationRevision, published.ExpectedPublicationRevision);
        Assert.Equal(preview.Description, published.Description);
        Assert.Equal(preview.Snapshot.NormalizedBytes, published.SnapshotBytes);
        Assert.Null(fixture.Editor.Current.Preview);
        Assert.Equal("Published revision 10.", fixture.Editor.Current.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Editing_the_draft_invalidates_a_ready_preview(bool editDescription)
    {
        using var fixture = new Fixture();
        fixture.Observe();
        var (preparing, request) = await fixture.PrepareAsync();
        request.Complete();
        await preparing;
        Assert.NotNull(fixture.Editor.Current.Preview);

        if (editDescription)
            fixture.Editor.EditDescription("Edited");
        else
            fixture.Editor.SelectLayout(LayoutB);

        Assert.Null(fixture.Editor.Current.Preview);
        Assert.Equal(string.Empty, fixture.Editor.Current.Message);
    }

    [Fact]
    public async Task A_stale_completion_cannot_replace_new_work_or_its_preview()
    {
        using var fixture = new Fixture();
        fixture.Observe();
        var (first, firstRequest) = await fixture.PrepareAsync();
        fixture.Editor.SelectLayout(LayoutB);
        Assert.True(firstRequest.Token.IsCancellationRequested);
        var (second, secondRequest) = await fixture.PrepareAsync();

        firstRequest.Complete(); // Intoner may finish despite cancellation.
        await first;
        Assert.True(fixture.Editor.Current.IsRunning);
        Assert.Null(fixture.Editor.Current.Preview);

        secondRequest.Complete();
        await second;
        Assert.Equal(LayoutB, fixture.Editor.Current.Preview!.LocalSavedLayoutId);
        Assert.False(fixture.Editor.Current.IsRunning);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Changing_account_or_target_cancels_work_and_resets_the_draft(bool changeAccount)
    {
        using var fixture = new Fixture();
        fixture.Observe();
        fixture.Editor.EditDescription("Old draft");
        fixture.Editor.SelectLayout(LayoutB);
        var (preparing, request) = await fixture.PrepareAsync();

        var session = changeAccount ? NewSession("user-b") : fixture.Session;
        fixture.Editor.Observe(session, Syncshell, 0, "New owner", Layouts);
        request.Complete();
        await preparing;

        Assert.True(request.Token.IsCancellationRequested);
        Assert.Equal(LayoutA, fixture.Editor.Current.Draft!.LayoutId);
        Assert.Equal("New owner", fixture.Editor.Current.Draft.Description);
        Assert.Null(fixture.Editor.Current.Preview);
        Assert.False(fixture.Editor.Current.IsRunning);
        Assert.Empty(fixture.Editor.Current.Message);
        if (changeAccount)
            session.End();
    }

    [Fact]
    public async Task Losing_the_selected_saved_layout_invalidates_its_preview()
    {
        using var fixture = new Fixture();
        fixture.Observe();
        var (preparing, request) = await fixture.PrepareAsync();
        request.Complete();
        await preparing;

        fixture.Editor.Observe(fixture.Session, Personal, 7, "Original", [Layouts[1]]);

        Assert.Equal(LayoutB, fixture.Editor.Current.Draft!.LayoutId);
        Assert.Null(fixture.Editor.Current.Preview);
    }

    [Fact]
    public async Task Reconnecting_the_same_account_also_retires_the_old_session_preview()
    {
        using var fixture = new Fixture();
        fixture.Observe();
        var (preparing, request) = await fixture.PrepareAsync();
        request.Complete();
        await preparing;
        var replacement = NewSession("user-a");

        fixture.Editor.Observe(replacement, Personal, 7, "Original", Layouts);

        Assert.Same(replacement, fixture.Editor.Current.Draft!.Session);
        Assert.Null(fixture.Editor.Current.Preview);
        replacement.End();
    }

    [Fact]
    public async Task Ending_a_session_rejects_even_a_successful_late_completion()
    {
        using var fixture = new Fixture();
        fixture.Observe();
        var (preparing, request) = await fixture.PrepareAsync();
        fixture.Session.End();
        request.Complete();
        await preparing;

        Assert.Null(fixture.Editor.Current.Preview);
        Assert.False(fixture.Editor.Current.IsRunning);
        Assert.Empty(fixture.Editor.Current.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cancel_or_dispose_retires_work_without_waiting_for_its_completion(bool dispose)
    {
        using var fixture = new Fixture();
        fixture.Observe();
        var (preparing, request) = await fixture.PrepareAsync();
        if (dispose)
            fixture.Editor.Dispose();
        else
            fixture.Editor.Cancel();
        Assert.False(fixture.Editor.Current.IsRunning);

        request.Completion.SetException(new InvalidOperationException("Late error"));
        await preparing;
        Assert.False(fixture.Editor.Current.Failed);
        Assert.Empty(fixture.Editor.Current.Message);
        Assert.Null(fixture.Editor.Current.Preview);
    }

    [Fact]
    public async Task Only_one_command_runs_and_failure_allows_a_new_attempt()
    {
        using var fixture = new Fixture();
        fixture.Observe();
        var (first, request) = await fixture.PrepareAsync();
        await fixture.Editor.PrepareAsync();
        await fixture.Editor.UnpublishAsync();
        Assert.False(fixture.Environment.Intoner.Builds.Reader.TryPeek(out _));
        Assert.False(fixture.Environment.Mutations.Reader.TryPeek(out _));

        request.Completion.SetException(new InvalidOperationException("Build failed"));
        await first;
        Assert.True(fixture.Editor.Current.Failed);
        Assert.Equal("Build failed", fixture.Editor.Current.Message);
        var (retry, retryRequest) = await fixture.PrepareAsync();
        retryRequest.Complete();
        await retry;
        Assert.False(fixture.Editor.Current.Failed);
        Assert.NotNull(fixture.Editor.Current.Preview);
    }

    [Fact]
    public async Task Audience_update_preserves_preview_and_unpublish_consumes_it()
    {
        using var fixture = new Fixture();
        fixture.Observe();
        var (preparing, request) = await fixture.PrepareAsync();
        request.Complete();
        await preparing;
        var preview = fixture.Editor.Current.Preview;
        var audience = new IntonerLayoutPersonalAudienceDto(IntonerLayoutPersonalAudience.DirectPairs, []);
        await fixture.Editor.UpdateAudienceAsync(audience);
        Assert.Same(audience, Assert.Single(fixture.Environment.Audiences));
        Assert.Same(preview, fixture.Editor.Current.Preview);

        await fixture.Editor.UnpublishAsync();
        var unpublish = await fixture.Environment.NextMutationAsync();
        Assert.Equal(HttpMethod.Delete, unpublish.Method);
        Assert.Equal("?expectedPublicationRevision=7", unpublish.Uri.Query);
        Assert.Null(fixture.Editor.Current.Preview);
    }

    private static ApiConnectionSession NewSession(string uid)
        => new(null!, "wss://example.test", new ConnectionDto(new UserData(uid)), new ServerStorage(), null!);

    private sealed class Fixture : IDisposable
    {
        internal IntonerPublicationTestEnvironment Environment { get; } = new();
        internal ApiConnectionSession Session { get; }
        internal IntonerLayoutConfigService Configuration => Environment.Configuration;
        internal IntonerPublicationEditor Editor { get; }

        internal Fixture()
        {
            Environment.Intoner.PauseBuilds = true;
            foreach (var layout in Layouts)
                Environment.Intoner.SetLayout(layout.Id, layout.Revision, layout.Name);
            Session = Environment.Connect();
            Editor = new(Environment.Publisher, Configuration, Environment.Api);
        }

        internal void Observe(IntonerLayoutPublicationTargetDto? target = null, long revision = 7, string description = "Original")
            => Editor.Observe(Session, target ?? Personal, revision, description, Layouts);

        internal async Task<(Task Operation, PublicationBuild Request)> PrepareAsync()
        {
            var operation = Editor.PrepareAsync();
            var request = await Environment.Intoner.NextBuildAsync();
            return (operation, request);
        }

        public void Dispose()
        {
            Editor.Dispose();
            Environment.Dispose();
        }
    }
}
