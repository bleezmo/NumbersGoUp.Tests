using Microsoft.Extensions.Logging;
using NumbersGoUp.Local;

namespace NumbersGoUp.Tests
{
    public class SchwabAuthorizationTests
    {
        private static (ILogger logger, CapturingLoggerProvider logs) Logger()
        {
            var factory = CapturingLoggerProvider.CreateFactory(out var logs);
            return (factory.CreateLogger("test"), logs);
        }

        private static string TokenAged(TempDir dir, TimeSpan age)
        {
            var path = dir.File("token");
            File.WriteAllText(path, "x");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow - age);
            return path;
        }

        [Fact]
        public void LogTokenExpiry_FreshToken_LogsNothing()
        {
            using var dir = new TempDir();
            var (logger, logs) = Logger();

            SchwabAuthorization.LogTokenExpiry(TestConfig.Create(("SchwabRefreshTokenFile", TokenAged(dir, TimeSpan.FromDays(1)))), logger);

            Assert.Empty(logs.Entries);
        }

        [Fact]
        public void LogTokenExpiry_WarnsInTheLastTwoDays()
        {
            using var dir = new TempDir();
            var (logger, logs) = Logger();

            SchwabAuthorization.LogTokenExpiry(TestConfig.Create(("SchwabRefreshTokenFile", TokenAged(dir, TimeSpan.FromDays(5.5)))), logger);

            var entry = Assert.Single(logs.Entries);
            Assert.Equal(LogLevel.Warning, entry.Level);
            Assert.Contains("expires in about", entry.Message);
            Assert.Contains("SchwabLocalAuth", entry.Message);
        }

        [Fact]
        public void LogTokenExpiry_ErrorsWhenExpired()
        {
            using var dir = new TempDir();
            var (logger, logs) = Logger();

            SchwabAuthorization.LogTokenExpiry(TestConfig.Create(("SchwabRefreshTokenFile", TokenAged(dir, TimeSpan.FromDays(8)))), logger);

            Assert.Equal(LogLevel.Error, Assert.Single(logs.Entries).Level);
        }

        [Fact]
        public void LogTokenExpiry_ErrorsWhenNoToken()
        {
            using var dir = new TempDir();
            var (logger, logs) = Logger();

            SchwabAuthorization.LogTokenExpiry(TestConfig.Create(("SchwabRefreshTokenFile", dir.File("missing"))), logger);

            var entry = Assert.Single(logs.Entries);
            Assert.Equal(LogLevel.Error, entry.Level);
            Assert.Contains("No Schwab refresh token found", entry.Message);
        }

        [Fact]
        public async Task Check_WithoutToken_FailsWithoutCallingSchwab()
        {
            using var dir = new TempDir();
            var factory = CapturingLoggerProvider.CreateFactory(out _);

            Assert.Equal(1, await SchwabAuthorization.Check(TestConfig.Create(("SchwabRefreshTokenFile", dir.File("missing"))), factory));
        }
    }
}
