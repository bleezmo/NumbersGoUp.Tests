using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace NumbersGoUp.Tests
{
    /// <summary>TradeRunner reads Program.RunType/RunOnce statics, so these tests run one at a time.</summary>
    [Collection(nameof(TradeRunnerTests))]
    public class TradeRunnerTests : IDisposable
    {
        private readonly string _runType = Program.RunType;
        private readonly bool _runOnce = Program.RunOnce;

        public void Dispose()
        {
            Program.RunType = _runType;
            Program.RunOnce = _runOnce;
        }

        private sealed class FakeLifetime : IHostApplicationLifetime
        {
            public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public CancellationToken ApplicationStarted => CancellationToken.None;
            public CancellationToken ApplicationStopping => CancellationToken.None;
            public CancellationToken ApplicationStopped => CancellationToken.None;
            public void StopApplication() => Stopped.TrySetResult();
        }

        private static (TradeRunner runner, FakeLifetime lifetime, CapturingLoggerProvider logs) Create(TempDir dir, params (string, string)[] extraConfig)
        {
            var config = TestConfig.Create(new[]
            {
                ("ConnectionStrings:sqlite", $"Data Source={dir.File("stocks.db")}"),
                ("SchwabRefreshTokenFile", dir.File("refresh_token")),
                ("NUMBERS_GO_UP_EXTERNAL", "ExternalFiles"),
            }.Concat(extraConfig).ToArray());
            var lifetime = new FakeLifetime();
            var loggerFactory = CapturingLoggerProvider.CreateFactory(out var logs);
            return (new TradeRunner(config, new TestHostEnvironment(), loggerFactory, lifetime), lifetime, logs);
        }

        [Fact]
        public async Task MigrateRun_CreatesDatabaseThenStopsTheApp()
        {
            using var dir = new TempDir();
            Program.RunType = Program.MIGRATE_RUN;
            Program.RunOnce = true;
            var (runner, lifetime, logs) = Create(dir);

            await runner.StartAsync(CancellationToken.None);
            await lifetime.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await runner.StopAsync(CancellationToken.None);

            Assert.True(File.Exists(dir.File("stocks.db")));
            Assert.Contains(logs.Entries, e => e.Message == "Database schema is up to date.");
            Assert.DoesNotContain(logs.Entries, e => e.Message.StartsWith("Starting local"));
        }

        [Fact]
        public async Task RunOnce_RunsTheJobImmediatelyThenStopsTheApp()
        {
            using var dir = new TempDir();
            Program.RunType = Program.TRADE_RUN;
            Program.RunOnce = true;
            var (runner, lifetime, logs) = Create(dir, ("LocalRunner:EnableTrading", "false"));

            await runner.StartAsync(CancellationToken.None);
            await lifetime.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await runner.StopAsync(CancellationToken.None);

            Assert.Contains(logs.Entries, e => e.Message.StartsWith("Completed local trade run"));
        }

        [Fact]
        public async Task Scheduled_WaitsForRunTimeAndStopsCleanly()
        {
            using var dir = new TempDir();
            Program.RunType = Program.RUN_BOTH;
            Program.RunOnce = false;
            // Only run on a day that isn't today, so nothing runs during the test.
            var notToday = TimeZoneInfo.ConvertTime(DateTime.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time")).AddDays(3).DayOfWeek;
            var (runner, lifetime, logs) = Create(dir, ("LocalRunner:RunDays:0", notToday.ToString()));

            await runner.StartAsync(CancellationToken.None);
            for (var i = 0; i < 100 && !logs.Entries.Any(e => e.Message.StartsWith("Local runner scheduled for")); i++) { await Task.Delay(100); }
            await runner.StopAsync(CancellationToken.None);

            Assert.Contains(logs.Entries, e => e.Message.StartsWith("Local runner scheduled for 09:15 Eastern Standard Time (run type 'both', trading disabled)"));
            Assert.DoesNotContain(logs.Entries, e => e.Message.StartsWith("Starting local"));
            Assert.DoesNotContain(logs.Entries, e => e.Level == LogLevel.Critical);
            Assert.False(lifetime.Stopped.Task.IsCompleted); // the scheduler doesn't stop the app itself
        }

        [Fact]
        public async Task StartupFailure_IsLoggedAsCritical()
        {
            using var dir = new TempDir();
            Program.RunType = Program.RUN_BOTH;
            Program.RunOnce = true;
            File.WriteAllText(dir.File("stocks.db"), "this is not a sqlite database");
            var (runner, lifetime, logs) = Create(dir);

            await runner.StartAsync(CancellationToken.None);
            await lifetime.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await runner.StopAsync(CancellationToken.None);

            Assert.Contains(logs.Entries, e => e.Level == LogLevel.Critical && e.Message == "Local runner failed");
        }
    }
}
