using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.Intoner;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Configurations;

namespace LightlessSync.Tests;

public sealed class IntonerLayoutConfigServiceTests
{
    private const string ServiceUri = "wss://example.test";
    private const string UserUid = "user-a";
    private static readonly IntonerLayoutPublicationTargetDto Target = new(
        IntonerLayoutPublicationTargetKind.Personal);

    [Fact]
    public void Bindings_are_scoped_to_the_connected_service_and_user()
    {
        using var temporaryDirectory = new TemporaryDirectory();
        using var configuration = new IntonerLayoutConfigService(temporaryDirectory.Path);
        var expectedLayout = Guid.NewGuid();
        configuration.Select(ServiceUri, UserUid, Target, expectedLayout);
        configuration.Select(ServiceUri, "user-b", Target, Guid.NewGuid());
        configuration.Select("wss://other.example.test", UserUid, Target, Guid.NewGuid());

        var binding = Assert.Single(configuration.GetBindings(ServiceUri, UserUid));

        Assert.Equal(expectedLayout, binding.LocalSavedLayoutId);
    }

    [Fact]
    public void Selecting_another_layout_clears_the_previous_publication()
    {
        using var temporaryDirectory = new TemporaryDirectory();
        using var configuration = new IntonerLayoutConfigService(temporaryDirectory.Path);
        var firstLayout = Guid.NewGuid();
        var secondLayout = Guid.NewGuid();
        var digest = new string('a', IntonerLayoutRefDto.Sha256HexLength);
        configuration.Select(ServiceUri, UserUid, Target, firstLayout);
        configuration.RecordPublication(
            ServiceUri,
            UserUid,
            Target,
            firstLayout,
            1,
            digest,
            7);

        configuration.Select(ServiceUri, UserUid, Target, secondLayout);

        var binding = Assert.IsType<IntonerLayoutPublicationBindingConfig>(
            configuration.GetBinding(ServiceUri, UserUid, Target));
        Assert.Null(binding.LastPublication);
    }

    [Fact]
    public void Publication_rejects_a_nonpositive_local_revision()
    {
        using var temporaryDirectory = new TemporaryDirectory();
        using var configuration = new IntonerLayoutConfigService(temporaryDirectory.Path);
        var layoutId = Guid.NewGuid();
        var digest = DigestFor(1);
        configuration.Select(ServiceUri, UserUid, Target, layoutId);

        Assert.Throws<ArgumentOutOfRangeException>(() => configuration.RecordPublication(
            ServiceUri,
            UserUid,
            Target,
            layoutId,
            0,
            digest,
            101));
    }

    [Fact]
    public void Recording_a_publication_replaces_the_binding()
    {
        using var temporaryDirectory = new TemporaryDirectory();
        using var configuration = new IntonerLayoutConfigService(temporaryDirectory.Path);
        var layoutId = Guid.NewGuid();
        var digest = DigestFor(1);
        configuration.Select(ServiceUri, UserUid, Target, layoutId);
        var beforeBindings = configuration.Current.PublicationBindings;
        var before = Assert.Single(beforeBindings);

        configuration.RecordPublication(
            ServiceUri,
            UserUid,
            Target,
            layoutId,
            1,
            digest,
            101);

        var afterBindings = configuration.Current.PublicationBindings;
        var after = Assert.Single(afterBindings);
        Assert.NotSame(beforeBindings, afterBindings);
        Assert.NotSame(before, after);
        Assert.Null(before.LastPublication);
        Assert.Equal(1, after.LastPublication?.LocalRevision);
        Assert.Equal(digest, after.LastPublication?.SnapshotSha256);
        Assert.Equal(101, after.LastPublication?.ServerPublicationRevision);
    }

    private static string DigestFor(long revision)
        => revision.ToString("x64", System.Globalization.CultureInfo.InvariantCulture);

    private sealed class TemporaryDirectory : IDisposable
    {
        internal TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                $"lightless-intoner-config-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
        }

        internal string Path { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (DirectoryNotFoundException)
            {
            }
        }
    }
}
