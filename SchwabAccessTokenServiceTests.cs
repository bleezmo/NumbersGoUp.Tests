using Microsoft.Extensions.Logging;
using NumbersGoUp.Local;
using NumbersGoUpBase.Utils;
using System.Net;

namespace NumbersGoUp.Tests
{
    public class SchwabAccessTokenServiceTests
    {
        private static (SchwabAccessTokenService service, CapturingLoggerProvider logs) Create(Microsoft.Extensions.Configuration.IConfiguration config, HttpMessageHandler handler = null)
        {
            var loggerFactory = CapturingLoggerProvider.CreateFactory(out var logs);
            var service = new SchwabAccessTokenService(config, new LocalJobCancellation(CancellationToken.None), loggerFactory.CreateLogger<SchwabAccessTokenService>())
            {
                HttpClient = handler == null ? null : new HttpClient(handler)
            };
            return (service, logs);
        }

        [Fact]
        public async Task GetAccessToken_DecryptsSavedTokenAndRefreshesIt()
        {
            using var dir = new TempDir();
            var keyIV = TestConfig.NewKeyIV();
            File.WriteAllText(dir.File("token"), RefreshTokenCrypto.EncryptToBase64("saved-refresh", keyIV));
            var handler = new FakeHttpHandler(_ => FakeHttpHandler.Json("""{"access_token":"fresh-access"}"""));
            var (service, _) = Create(TestConfig.Schwab(keyIV, dir.File("token")), handler);

            Assert.Equal("fresh-access", await service.GetAccessToken());
            Assert.Equal("grant_type=refresh_token&refresh_token=saved-refresh", Assert.Single(handler.Requests).Body);
        }

        [Fact]
        public async Task GetAccessToken_WithMissingSettings_ReturnsNullWithoutCallingSchwab()
        {
            var handler = new FakeHttpHandler(_ => throw new InvalidOperationException("should not be called"));
            var (service, logs) = Create(TestConfig.Create(("schwab_appkey", "k")), handler);

            Assert.Null(await service.GetAccessToken());
            Assert.Empty(handler.Requests);
            Assert.Contains(logs.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("schwab_appsecret, schwab_keyiv"));
        }

        [Fact]
        public async Task GetAccessToken_WithNoTokenFile_PointsToSchwabLocalAuth()
        {
            using var dir = new TempDir();
            var (service, logs) = Create(TestConfig.Schwab(TestConfig.NewKeyIV(), dir.File("missing")));

            Assert.Null(await service.GetAccessToken());
            Assert.Contains(logs.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("No refresh token found") && e.Message.Contains("SchwabLocalAuth"));
        }

        [Fact]
        public async Task GetAccessToken_WhenSchwabRejectsToken_LogsReasonAndReturnsNull()
        {
            using var dir = new TempDir();
            var keyIV = TestConfig.NewKeyIV();
            File.WriteAllText(dir.File("token"), RefreshTokenCrypto.EncryptToBase64("revoked", keyIV));
            var handler = new FakeHttpHandler(_ => FakeHttpHandler.Json("""{"error":"invalid_grant"}""", HttpStatusCode.BadRequest));
            var (service, logs) = Create(TestConfig.Schwab(keyIV, dir.File("token")), handler);

            Assert.Null(await service.GetAccessToken());
            Assert.Contains(logs.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("invalid_grant"));
        }

        [Fact]
        public async Task GetAccessToken_WithWrongKey_LogsAndReturnsNull()
        {
            using var dir = new TempDir();
            File.WriteAllText(dir.File("token"), RefreshTokenCrypto.EncryptToBase64("token", TestConfig.NewKeyIV()));
            var handler = new FakeHttpHandler(_ => throw new InvalidOperationException("should not be called"));
            var (service, logs) = Create(TestConfig.Schwab(TestConfig.NewKeyIV(), dir.File("token")), handler);

            Assert.Null(await service.GetAccessToken());
            Assert.Empty(handler.Requests);
            Assert.Contains(logs.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("Unable to read or decrypt"));
        }

        [Fact]
        public async Task GetAccessToken_WarnsWhenTokenIsOlderThanSevenDays()
        {
            using var dir = new TempDir();
            var keyIV = TestConfig.NewKeyIV();
            File.WriteAllText(dir.File("token"), RefreshTokenCrypto.EncryptToBase64("old", keyIV));
            File.SetLastWriteTimeUtc(dir.File("token"), DateTime.UtcNow.AddDays(-8));
            var (service, logs) = Create(TestConfig.Schwab(keyIV, dir.File("token")), new FakeHttpHandler(_ => FakeHttpHandler.Json("""{"access_token":"a"}""")));

            await service.GetAccessToken();

            Assert.Contains(logs.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("probably expired"));
        }
    }
}
