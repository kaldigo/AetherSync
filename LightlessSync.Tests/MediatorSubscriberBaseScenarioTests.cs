using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Tests
{
    public sealed class MediatorSubscriberBaseScenarioTests
    {
        [Fact]
        public void Zone_switch_end_does_not_run_every_subscriber_on_the_framework_thread()
        {
            Assert.False(new ZoneSwitchEndMessage().KeepThreadContext);
        }

        [Fact]
        public void Construction_does_not_call_virtual_members_on_the_subscriber()
        {
            _ = new ConstructionSensitiveSubscriber(new FormattingLogger());
        }

        private sealed class ConstructionSensitiveSubscriber : MediatorSubscriberBase
        {
            private bool _initialized;

            public ConstructionSensitiveSubscriber(ILogger logger) : base(logger, null!)
            {
                _initialized = true;
            }

            public override string ToString()
            {
                return _initialized
                    ? nameof(ConstructionSensitiveSubscriber)
                    : throw new InvalidOperationException("Subscriber is not initialized.");
            }
        }

        private sealed class FormattingLogger : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull
            {
                return null;
            }

            public bool IsEnabled(LogLevel logLevel)
            {
                return true;
            }

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                _ = formatter(state, exception);
            }
        }
    }
}