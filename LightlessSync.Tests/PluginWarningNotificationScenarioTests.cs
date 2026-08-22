using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using System.Collections.Concurrent;

namespace LightlessSync.Tests
{
    public sealed class PluginWarningNotificationScenarioTests
    {
        [Fact]
        public async Task Missing_plugin_warnings_follow_live_availability_and_are_tracked_per_user_and_plugin()
        {
            using var provider = BuildMetadataComposition();
            var descriptors = provider.GetRequiredService<IntegrationRegistry>()
                .OptionalPluginWarnings.Select(static integration => integration.OptionalPluginWarning)
                .ToArray();
            var petNamesDescriptor = descriptors.Single(static descriptor =>
                descriptor.TriggerTypes == PairChangeType.PetNames);
            var honorificDescriptor = descriptors.Single(static descriptor =>
                descriptor.TriggerTypes == PairChangeType.Honorific);
            var optionalPluginWarningIntegrations = descriptors
                .Select(static descriptor => new MutableOptionalWarningIntegration(descriptor))
                .ToArray();
            var availability =
                optionalPluginWarningIntegrations.ToDictionary(static integration =>
                    integration.OptionalPluginWarning.TriggerTypes);

            using var config = CreateConfig();
            var mediator = CreateMediator(config);
            var notifications = new ConcurrentQueue<NotificationMessage>();
            var subscriber = new ScenarioSubscriber(mediator);
            mediator.Subscribe<NotificationMessage>(subscriber, notifications.Enqueue);
            mediator.Subscribe<DrainMessage>(subscriber, static message => message.Completion.TrySetResult());
            var service = new PluginWarningNotificationService(config, optionalPluginWarningIntegrations, mediator);
            var firstUser = new UserData("warning-user-one");
            var secondUser = new UserData("warning-user-two");
            var thirdUser = new UserData("warning-user-three");

            await mediator.StartAsync(CancellationToken.None);
            mediator.StartQueueProcessing();
            try
            {
                service.NotifyForMissingPlugins(firstUser, "First Character", PairChangeType.PetNames);
                await DrainAsync(mediator);

                var firstWarning = Assert.Single(notifications);
                Assert.Equal(NotificationType.Warning, firstWarning.Type);
                Assert.Contains("First Character", firstWarning.Title, StringComparison.Ordinal);
                Assert.Contains(petNamesDescriptor.PluginName, firstWarning.Message, StringComparison.Ordinal);

                service.NotifyForMissingPlugins(firstUser with { Alias = "same-user-new-alias" }, "First Character",
                    PairChangeType.PetNames);
                await DrainAsync(mediator);
                Assert.Single(notifications);

                availability[petNamesDescriptor.TriggerTypes].IpcState = IpcConnectionState.Available;
                service.NotifyForMissingPlugins(secondUser, "Second Character", PairChangeType.PetNames);
                await DrainAsync(mediator);
                Assert.Single(notifications);

                availability[petNamesDescriptor.TriggerTypes].IpcState = IpcConnectionState.MissingPlugin;
                service.NotifyForMissingPlugins(secondUser, "Second Character", PairChangeType.PetNames);
                await DrainAsync(mediator);

                Assert.Equal(2, notifications.Count);
                var secondWarning = notifications.Last();
                Assert.Contains("Second Character", secondWarning.Title, StringComparison.Ordinal);
                Assert.Contains(petNamesDescriptor.PluginName, secondWarning.Message, StringComparison.Ordinal);

                service.NotifyForMissingPlugins(secondUser, "Second Character", PairChangeType.PetNames);
                await DrainAsync(mediator);
                Assert.Equal(2, notifications.Count);

                service.NotifyForMissingPlugins(thirdUser, "Third Character",
                    PairChangeType.PetNames | PairChangeType.Honorific);
                await DrainAsync(mediator);

                Assert.Equal(3, notifications.Count);
                var combinedWarning = notifications.Last();
                Assert.Contains("Third Character", combinedWarning.Title, StringComparison.Ordinal);
                Assert.Contains(petNamesDescriptor.PluginName, combinedWarning.Message, StringComparison.Ordinal);
                Assert.Contains(honorificDescriptor.PluginName, combinedWarning.Message, StringComparison.Ordinal);

                service.NotifyForMissingPlugins(thirdUser, "Third Character", PairChangeType.Honorific);
                await DrainAsync(mediator);
                Assert.Equal(3, notifications.Count);
            }
            finally
            {
                await mediator.StopAsync(CancellationToken.None);
            }
        }

        private static ServiceProvider BuildMetadataComposition()
        {
            var services = new ServiceCollection();
            services.AddTestSyncIntegrations();
            return services.BuildServiceProvider(true);
        }

        private static LightlessConfigService CreateConfig()
        {
            return new LightlessConfigService(Path.Combine(Path.GetTempPath(), "lightless-plugin-warning-tests",
                Guid.NewGuid().ToString("N")));
        }

        private static LightlessMediator CreateMediator(LightlessConfigService config)
        {
            return new LightlessMediator(NullLogger<LightlessMediator>.Instance,
                new PerformanceCollectorService(NullLogger<PerformanceCollectorService>.Instance, config), config);
        }

        private static async Task DrainAsync(LightlessMediator mediator)
        {
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            mediator.Publish(new DrainMessage(completion));
            await completion.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }

        private sealed class MutableOptionalWarningIntegration(OptionalPluginWarningDescriptor descriptor)
            : IOptionalPluginWarningIntegration
        {
            public OptionalPluginWarningDescriptor OptionalPluginWarning { get; } = descriptor;

            public IpcConnectionState IpcState { get; set; } = IpcConnectionState.MissingPlugin;
        }

        private sealed record DrainMessage(TaskCompletionSource Completion) : MessageBase;

        private sealed class ScenarioSubscriber(LightlessMediator mediator) : IMediatorSubscriber
        {
            public LightlessMediator Mediator { get; } = mediator;
        }
    }
}