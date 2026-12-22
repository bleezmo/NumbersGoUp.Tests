using Microsoft.Extensions.Logging;
using System.Text.Json.Nodes;

namespace NumbersGoUp.Tests
{
    /// <summary>SchwabService.Ready: market days, account lookup and failure handling.</summary>
    public class SchwabServiceStartupTests
    {
        private static readonly DateTime TodayUtc = DateTime.UtcNow.Date;

        private static DateTime ExpectedLocal(DateTime date, string time) => DateTimeOffset.Parse($"{date:yyyy-MM-dd}T{time}-05:00").LocalDateTime;

        [Fact]
        public async Task Ready_FindsNextAndPreviousOpenDaysSkippingClosedOnes()
        {
            var nextOpen = TodayUtc.AddDays(3);
            var lastOpen = TodayUtc.AddDays(-4);
            var api = new FakeSchwabApi { IsOpen = d => d == nextOpen || d == lastOpen };
            var (service, _, _) = api.CreateService();

            await service.Ready();

            Assert.Equal(ExpectedLocal(nextOpen, "09:30:00"), await service.GetMarketOpen());
            Assert.Equal(ExpectedLocal(nextOpen, "16:00:00"), await service.GetMarketClose());
            Assert.Equal(ExpectedLocal(lastOpen, "09:30:00"), (await service.GetLastMarketDay()).TradingTimeOpen);
            // Today..+3 forward, then -1..-4 back.
            var dates = api.RequestsTo("/marketdata/v1/markets/equity").Select(r => System.Web.HttpUtility.ParseQueryString(r.Uri.Query)["date"]).ToArray();
            Assert.Equal(Enumerable.Range(0, 4).Select(i => TodayUtc.AddDays(i)).Concat(Enumerable.Range(1, 4).Select(i => TodayUtc.AddDays(-i))).Select(d => d.ToString("yyyy-MM-dd")), dates);
        }

        [Fact]
        public async Task Ready_UsesTodayWhenOpen()
        {
            var api = new FakeSchwabApi { IsOpen = _ => true };
            var (service, _, _) = api.CreateService();

            await service.Ready();

            Assert.Equal(ExpectedLocal(TodayUtc, "09:30:00"), await service.GetMarketOpen());
            Assert.Equal(ExpectedLocal(TodayUtc.AddDays(-1), "09:30:00").Date, (await service.GetLastMarketDay()).Date);
        }

        [Fact]
        public async Task Ready_ReadsMarketHoursUnderEitherKey()
        {
            var api = new FakeSchwabApi { IsOpen = _ => true, MarketKey = "equity" };
            var (service, _, _) = api.CreateService();

            await service.Ready();

            Assert.Equal(ExpectedLocal(TodayUtc, "09:30:00"), await service.GetMarketOpen());
        }

        [Fact]
        public async Task Ready_LogsWhenNoOpenDayFound()
        {
            var api = new FakeSchwabApi { IsOpen = _ => false };
            var (service, _, logs) = api.CreateService();

            await service.Ready();

            Assert.Contains(logs.Entries, e => e.Level == LogLevel.Error && e.Message == "Unable to retrieve current market day");
            Assert.Contains(logs.Entries, e => e.Level == LogLevel.Error && e.Message == "Unable to retrieve previous market day");
            Assert.Equal(19, api.RequestsTo("/marketdata/v1/markets/equity").Length); // 10 forward, 9 back
        }

        [Fact]
        public async Task Ready_SelectsConfiguredAccountByHash()
        {
            var api = new FakeSchwabApi();
            api.Accounts.Insert(0, new JsonObject { ["accountNumber"] = "99990000", ["hashValue"] = "OTHER" });
            var (service, _, _) = api.CreateService();

            await service.Ready();

            Assert.Equal(FakeSchwabApi.AccountNumber, (await service.GetAccount()).AccountId);
            var details = Assert.Single(api.RequestsTo("/trader/v1/accounts/HASH"));
            Assert.Equal("?fields=positions", details.Uri.Query);
            Assert.Empty(api.RequestsTo("/trader/v1/accounts/OTHER"));
        }

        [Fact]
        public async Task Ready_MatchesAccountContainedInConfiguredValue()
        {
            var api = new FakeSchwabApi();
            var (service, _, _) = api.CreateService(configuredAccount: "Brokerage-12345678");

            await service.Ready();

            Assert.Equal(FakeSchwabApi.AccountNumber, (await service.GetAccount()).AccountId);
        }

        [Fact]
        public async Task Ready_WhenAccountNotFound_ShutsDownTheRun()
        {
            var api = new FakeSchwabApi();
            var (service, cancellation, logs) = api.CreateService(configuredAccount: "55550000");

            await Assert.ThrowsAnyAsync<OperationCanceledException>(service.Ready);

            Assert.True(cancellation.IsCancellationRequested);
            Assert.Contains(logs.Entries, e => e.Level == LogLevel.Error && e.Message == "Could not find account!");
        }

        [Theory]
        [InlineData(null)]
        [InlineData(" ")]
        public async Task Ready_WhenAccountNumberNotConfigured_FailsClearlyBeforeCallingAccounts(string configured)
        {
            // Previously a NullReferenceException.
            var api = new FakeSchwabApi();
            var (service, cancellation, logs) = api.CreateService(configuredAccount: configured);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(service.Ready);

            Assert.True(cancellation.IsCancellationRequested);
            Assert.Contains(logs.Entries, e => e.Level == LogLevel.Error && e.Message.StartsWith("SchwabAccountNumber is not configured"));
            Assert.Empty(api.RequestsTo("/trader/v1/accounts"));
        }

        [Fact]
        public async Task Ready_IgnoresAccountsWithoutANumber()
        {
            var api = new FakeSchwabApi();
            api.Accounts.Insert(0, new JsonObject { ["hashValue"] = "NO_NUMBER" });
            var (service, _, _) = api.CreateService();

            await service.Ready();

            Assert.Equal(FakeSchwabApi.AccountNumber, (await service.GetAccount()).AccountId);
        }

        [Fact]
        public async Task Ready_WhenAccountNotFound_DoesNotRequestAccountDetails()
        {
            var api = new FakeSchwabApi();
            var (service, _, _) = api.CreateService(configuredAccount: "55550000");

            await Assert.ThrowsAnyAsync<OperationCanceledException>(service.Ready);

            Assert.DoesNotContain(api.Requests, r => r.Uri.AbsolutePath.StartsWith("/trader/v1/accounts/") && r.Uri.AbsolutePath != "/trader/v1/accounts/accountNumbers");
        }

        [Fact]
        public async Task Ready_WhenAccountDetailsMissing_ShutsDownTheRun()
        {
            var api = new FakeSchwabApi { OmitSecuritiesAccount = true };
            var (service, cancellation, logs) = api.CreateService();

            await service.Ready();

            Assert.True(cancellation.IsCancellationRequested);
            Assert.Contains(logs.Entries, e => e.Level == LogLevel.Error && e.Message == "Account retrieval failed!");
        }

        [Fact]
        public async Task Ready_WhenSchwabErrors_Throws()
        {
            var api = new FakeSchwabApi();
            api.FailingPaths.Add("/trader/v1/accounts/accountNumbers");
            var (service, _, _) = api.CreateService();

            await Assert.ThrowsAsync<HttpRequestException>(service.Ready);
        }

        [Fact]
        public async Task Ready_SendsBearerTokenAndJsonAcceptOnEveryCall()
        {
            var api = new FakeSchwabApi();
            var (service, _, _) = api.CreateService(accessToken: "abc");

            await service.Ready();

            Assert.NotEmpty(api.Requests);
            Assert.All(api.Requests, r => Assert.Equal("Bearer abc", r.Authorization));
            Assert.All(api.Requests, r => Assert.Equal("api.schwabapi.com", r.Uri.Host));
        }

        [Fact]
        public async Task Ready_ConcurrentFirstCallsInitializeOnce()
        {
            var api = new FakeSchwabApi();
            var (service, _, _) = api.CreateService();

            await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Task.Run(service.Ready)));

            Assert.Single(api.RequestsTo("/trader/v1/accounts/accountNumbers"));
        }

        [Fact]
        public async Task GetAccount_MapsBalances()
        {
            var api = new FakeSchwabApi { CashBalance = -25.5, LiquidationValue = 1234.5 };
            var (service, _, _) = api.CreateService();

            var account = await service.GetAccount();

            Assert.Equal((-25.5, 1234.5, 1234.5, 0.0), (account.Balance.TradableCash, account.Balance.TradeableEquity, account.Balance.LastEquity, account.Balance.BuyingPower));
        }

        [Fact]
        public async Task GetMarketDays_IsNotSupported()
        {
            var (service, _, _) = new FakeSchwabApi().CreateService();

            await Assert.ThrowsAsync<NotImplementedException>(() => service.GetMarketDays(2026));
        }

        [Fact]
        public async Task Dispose_CanBeCalledAfterUse()
        {
            var (service, _, _) = new FakeSchwabApi().CreateService();
            await service.Ready();

            service.Dispose();
        }
    }
}
