using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NumbersGoUp.Local;

namespace NumbersGoUp.Tests
{
    /// <summary>
    /// Runs LocalJob without touching Schwab: either trading is disabled (no broker calls), or Schwab settings are
    /// missing so sign-in fails before any request is made.
    /// </summary>
    public class LocalJobTests
    {
        private static async Task<(LocalJob job, CapturingLoggerProvider logs)> CreateJob(TempDir dir, LocalRunnerOptions options, params (string, string)[] extraConfig)
        {
            var connectionString = SqliteDatabase.GetConnectionString(TestConfig.Create(("ConnectionStrings:sqlite", $"Data Source={dir.File("stocks.db")};Pooling=False")));
            await SqliteDatabase.Initialize(connectionString, NullLogger.Instance, CancellationToken.None);
            // Point the token at an empty folder so a real token on this machine is never used.
            var config = TestConfig.Create(new[] { ("SchwabRefreshTokenFile", dir.File("refresh_token")), ("NUMBERS_GO_UP_EXTERNAL", "ExternalFiles") }.Concat(extraConfig).ToArray());
            var loggerFactory = CapturingLoggerProvider.CreateFactory(out var logs);
            return (new LocalJob(config, new TestHostEnvironment(), loggerFactory, options, connectionString), logs);
        }

        [Fact]
        public async Task TradeRun_WithTradingDisabled_SkipsTradingAndCompletes()
        {
            using var dir = new TempDir();
            var (job, logs) = await CreateJob(dir, new LocalRunnerOptions { EnableTrading = false });

            // Building the per-run service provider validates the whole dependency graph.
            await job.Run(Program.TRADE_RUN, CancellationToken.None);

            Assert.Contains(logs.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("Trading is disabled"));
            Assert.Contains(logs.Entries, e => e.Message.StartsWith("Completed local trade run"));
            Assert.DoesNotContain(logs.Entries, e => e.Level >= LogLevel.Error && e.Category == typeof(LocalJob).FullName && e.Message.Contains("failed"));
        }

        [Fact]
        public async Task Run_LogsTokenExpiryBeforeStarting()
        {
            using var dir = new TempDir();
            var (job, logs) = await CreateJob(dir, new LocalRunnerOptions());

            await job.Run(Program.TRADE_RUN, CancellationToken.None);

            Assert.Contains(logs.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("No Schwab refresh token found"));
        }

        [Fact]
        public async Task Run_WhenSchwabSignInFails_EndsTheRunWithoutThrowing()
        {
            using var dir = new TempDir();
            // No schwab_* settings: the access token service returns null and the run shuts itself down before any request.
            var (job, logs) = await CreateJob(dir, new LocalRunnerOptions());

            await job.Run(Program.RUN_BOTH, CancellationToken.None);

            Assert.Contains(logs.Entries, e => e.Message.Contains("Access token unavailable"));
            Assert.Contains(logs.Entries, e => e.Level == LogLevel.Error && e.Message == "Local both run failed");
            Assert.DoesNotContain(logs.Entries, e => e.Message.StartsWith("Completed local both run"));
        }

        [Fact]
        public async Task Run_WhenHostIsStopping_ReportsCancellation()
        {
            using var dir = new TempDir();
            var (job, logs) = await CreateJob(dir, new LocalRunnerOptions());
            using var stopping = new CancellationTokenSource();
            stopping.Cancel();

            await job.Run(Program.DATA_COLLECT_RUN, stopping.Token);

            Assert.Contains(logs.Entries, e => e.Level == LogLevel.Warning && e.Message == "Run cancelled due to shutdown.");
        }
    }
}
