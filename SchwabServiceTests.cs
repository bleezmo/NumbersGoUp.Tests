using Microsoft.Extensions.Logging.Abstractions;
using NumbersGoUp.Local;
using NumbersGoUp.Utils;
using NumbersGoUpBase.Services;
using NumbersGoUpBase.Utils;
using System.Net;

namespace NumbersGoUp.Tests
{
    /// <summary>SchwabService against a fake Schwab API: sign-in at startup and access token renewal for long runs.</summary>
    public class SchwabServiceTests
    {
        private sealed class FakeTokenService : ISchwabAccessTokenService
        {
            private readonly Queue<string> _tokens;
            public int Calls { get; private set; }
            public FakeTokenService(params string[] tokens) => _tokens = new Queue<string>(tokens);
            public Task<string> GetAccessToken()
            {
                Calls++;
                return Task.FromResult(_tokens.Count > 0 ? _tokens.Dequeue() : null);
            }
        }

        private static HttpResponseMessage FakeSchwab(HttpRequestMessage request)
        {
            var path = request.RequestUri.AbsolutePath;
            if (path.StartsWith("/marketdata/v1/markets/equity"))
            {
                return FakeHttpHandler.Json("""{"equity":{"EQ":{"isOpen":true,"sessionHours":{"regularMarket":[{"start":"2026-12-16T09:30:00-05:00","end":"2026-12-16T16:00:00-05:00"}]}}}}""");
            }
            if (path == "/trader/v1/accounts/accountNumbers")
            {
                return FakeHttpHandler.Json("""[{"accountNumber":"12345678","hashValue":"HASH"}]""");
            }
            if (path == "/trader/v1/accounts/HASH")
            {
                return FakeHttpHandler.Json("""{"securitiesAccount":{"accountNumber":"12345678","positions":[],"currentBalances":{"cashBalance":100,"liquidationValue":1000}}}""");
            }
            if (path == "/trader/v1/accounts/HASH/orders")
            {
                return FakeHttpHandler.Json("[]");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static (SchwabService service, FakeHttpHandler http, LocalJobCancellation cancellation) Create(FakeTokenService tokens)
        {
            var http = new FakeHttpHandler(FakeSchwab);
            var cancellation = new LocalJobCancellation(CancellationToken.None);
            var service = new SchwabService(tokens, NullLogger<SchwabService>.Instance, cancellation,
                new RateLimiter(cancellation, new TestHostEnvironment()), new FakeHttpClientFactory(http),
                TestConfig.Create(("SchwabAccountNumber", "12345678")));
            return (service, http, cancellation);
        }

        [Fact]
        public async Task Ready_SignsInAndLoadsMarketDayAndAccount()
        {
            var tokens = new FakeTokenService("token-1");
            var (service, http, _) = Create(tokens);

            await service.Ready();
            var account = await service.GetAccount();

            Assert.Equal(1, tokens.Calls);
            Assert.Equal(("12345678", 1000.0, 100.0), (account.AccountId, account.Balance.TradeableEquity, account.Balance.TradableCash));
            Assert.All(http.Requests, r => Assert.Equal("Bearer token-1", r.Authorization));
            Assert.Equal(new DateTime(2026, 12, 16), (await service.GetMarketOpen()).Date);
        }

        [Fact]
        public async Task Ready_SchedulesRenewalAboutTwentyFiveMinutesOut()
        {
            var (service, _, _) = Create(new FakeTokenService("token-1"));

            await service.Ready();

            Assert.InRange(service.AccessTokenRenewAt, DateTime.UtcNow.AddMinutes(24), DateTime.UtcNow.AddMinutes(26));
        }

        [Fact]
        public async Task Ready_DoesNotRenewBeforeItIsDue()
        {
            var tokens = new FakeTokenService("token-1", "token-2");
            var (service, _, _) = Create(tokens);

            await service.Ready();
            await service.Ready();
            await service.GetOpenOrders();

            Assert.Equal(1, tokens.Calls);
        }

        [Fact]
        public async Task Ready_RenewsExpiringTokenAndUsesItForLaterRequests()
        {
            var tokens = new FakeTokenService("token-1", "token-2");
            var (service, http, _) = Create(tokens);
            await service.Ready();
            var requestsBeforeRenewal = http.Requests.Count;

            service.AccessTokenRenewAt = DateTime.UtcNow.AddSeconds(-1);
            await service.GetOpenOrders();

            Assert.Equal(2, tokens.Calls);
            var after = http.Requests.Skip(requestsBeforeRenewal).ToArray();
            Assert.NotEmpty(after);
            Assert.All(after, r => Assert.Equal("Bearer token-2", r.Authorization));
            Assert.True(service.AccessTokenRenewAt > DateTime.UtcNow.AddMinutes(24));
        }

        [Fact]
        public async Task Ready_ConcurrentCallersRenewOnlyOnce()
        {
            // DataService calls the broker from 10 tasks at once.
            var tokens = new FakeTokenService("token-1", "token-2", "token-3");
            var (service, _, _) = Create(tokens);
            await service.Ready();

            service.AccessTokenRenewAt = DateTime.UtcNow.AddSeconds(-1);
            await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Task.Run(service.Ready)));

            Assert.Equal(2, tokens.Calls);
        }

        [Fact]
        public async Task Ready_WhenRenewalFails_KeepsCurrentTokenAndRetriesInAMinute()
        {
            var tokens = new FakeTokenService("token-1"); // second call returns null
            var (service, http, cancellation) = Create(tokens);
            await service.Ready();
            var requestsBeforeRenewal = http.Requests.Count;

            service.AccessTokenRenewAt = DateTime.UtcNow.AddSeconds(-1);
            await service.GetOpenOrders();

            Assert.Equal(2, tokens.Calls);
            Assert.False(cancellation.IsCancellationRequested);
            Assert.All(http.Requests.Skip(requestsBeforeRenewal), r => Assert.Equal("Bearer token-1", r.Authorization));
            Assert.InRange(service.AccessTokenRenewAt, DateTime.UtcNow.AddSeconds(30), DateTime.UtcNow.AddSeconds(90));
        }

        [Fact]
        public async Task Ready_WhenInitialSignInFails_ShutsDownTheRun()
        {
            var (service, http, cancellation) = Create(new FakeTokenService());

            await Assert.ThrowsAnyAsync<OperationCanceledException>(service.Ready);

            Assert.True(cancellation.IsCancellationRequested);
            Assert.Empty(http.Requests);
        }
    }
}
