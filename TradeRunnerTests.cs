using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NumbersGoUpBase.Services;
using NumbersGoUpBase.Utils;

namespace NumbersGoUp.Tests
{
    /// <summary>TradeRunner reads Program.RunType/RunOnce statics, so these tests run one at a time.</summary>
    [Collection(nameof(TradeRunnerTests))]
    public class TradeRunnerTests : IDisposable
    {
        private readonly string _runType = Program.RunType;
        private readonly bool _runOnce = Program.RunOnce;
        private readonly string _runMode = Program.RunMode;

        public void Dispose()
        {
            Program.RunType = _runType;
            Program.RunOnce = _runOnce;
            Program.RunMode = _runMode;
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
                ("ConnectionStrings:sqlite", $"Data Source={dir.File("stocks.db")};Pooling=False"),
                ("SchwabRefreshTokenFile", dir.File("refresh_token")),
                ("NUMBERS_GO_UP_EXTERNAL", "ExternalFiles"),
            }.Concat(extraConfig).ToArray());
            var lifetime = new FakeLifetime();
            var loggerFactory = CapturingLoggerProvider.CreateFactory(out var logs);
            return (new TradeRunner(config, new TestHostEnvironment(), loggerFactory, lifetime), lifetime, logs);
        }

        /// <summary>The settings the real app starts with: live takes the cash percentage saved from NGUInterface, a simulation doesn't.</summary>
        [Theory]
        [InlineData(Program.LOCAL_MODE, true, 0.35)]
        [InlineData(Program.TEST_MODE, false, 0.20)]
        public void OnlyLive_ReadsTheCashSavedFromNGUI(string mode, bool enabled, double share)
        {
            using var dir = new TempDir();
            var file = $"--{LiveSettings.FILE_KEY}={dir.File("live_settings.json")}";
            LiveSettings.SaveFixedCash(TestConfig.Create((LiveSettings.FILE_KEY, dir.File("live_settings.json"))), 0.35);
            Program.RunMode = mode;

            using var host = Program.CreateHostBuilder(new[] { file, "--FixedCash:Enabled=false", "--FixedCash:Share=0.20" }).Build();
            var configuration = (IConfiguration)host.Services.GetService(typeof(IConfiguration));

            var settings = FixedCashSettings.From(configuration);
            Assert.Equal((enabled, share), (settings.Enabled, settings.Share));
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
