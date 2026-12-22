using Microsoft.Extensions.Logging;
using NumbersGoUp.Models;

namespace NumbersGoUp.Tests
{
    /// <summary>TraderService.Run: when it trades at all, what it hands the rebalancer, and housekeeping.</summary>
    public class TraderServiceRunTests
    {
        [Fact]
        public async Task MoreThanFourHoursBeforeTheOpen_DoesNothing()
        {
            // 02:00 Pacific; the market opens at 06:30.
            using var h = new TraderTestHarness(new DateTimeOffset(2026, 12, 17, 2, 0, 0, TimeSpan.FromHours(-8)));
            h.Decide(h.AddTicker("AAPL", 10), 500);

            await h.Trader.Run();

            Assert.Equal(0, h.Broker.AccountCalls);
            Assert.Empty(h.Broker.Placed);
            Assert.True(h.Logged(LogLevel.Information, "To early for trading."));
            Assert.True(h.Logged(LogLevel.Information, "Trades Completed"));
        }

        [Fact]
        public async Task WithinFourHoursOfTheOpen_Trades()
        {
            using var h = new TraderTestHarness(new DateTimeOffset(2026, 12, 17, 2, 31, 0, TimeSpan.FromHours(-8)));
            h.Decide(h.AddTicker("AAPL", 10), 500);

            await h.Trader.Run();

            Assert.Single(h.Broker.Placed);
        }

        [Fact]
        public async Task ZeroEquity_StopsBeforeRebalancing()
        {
            using var h = new TraderTestHarness();
            h.Broker.Account.Balance.LastEquity = 0;
            h.Decide(h.AddTicker("AAPL", 10), 500);

            await h.Trader.Run();

            Assert.Null(h.Rebalancer.LastCall);
            Assert.Empty(h.Broker.Placed);
            Assert.True(h.Logged(LogLevel.Error, "Error retrieving equity value"));
        }

        [Fact]
        public async Task PassesPositionsAndBalanceToTheRebalancer()
        {
            using var h = new TraderTestHarness();
            h.Broker.Account.Balance.TradableCash = 1_234;
            h.Broker.Account.Balance.TradeableEquity = 56_789;
            h.AddTicker("MSFT", 100);
            h.Broker.Positions.Add(TraderTestHarness.HeldPosition("MSFT", 10, 100));

            await h.Trader.Run();

            var (positions, balance) = h.Rebalancer.LastCall.Value;
            Assert.Equal("MSFT", Assert.Single(positions).Symbol);
            Assert.Equal((56_789.0, 1_234.0), (balance.TradeableEquity, balance.TradableCash));
        }

        [Fact]
        public async Task PositionWithoutMetrics_IsReported()
        {
            using var h = new TraderTestHarness();
            h.Broker.Positions.Add(TraderTestHarness.HeldPosition("ORPHAN", 1, 10));

            await h.Trader.Run();

            Assert.True(h.Logged(LogLevel.Error, "Bar metric not found for position ORPHAN"));
        }

        [Fact]
        public async Task NegativeCash_IsReported()
        {
            using var h = new TraderTestHarness();
            h.Broker.Account.Balance.TradableCash = -50;

            await h.Trader.Run();

            Assert.True(h.Logged(LogLevel.Error, "Negative cash balance!"));
        }

        [Fact]
        public async Task BrokerFailure_IsLoggedAndRethrown()
        {
            using var h = new TraderTestHarness();
            h.Broker.PositionsError = new HttpRequestException("schwab down");

            await Assert.ThrowsAsync<HttpRequestException>(h.Trader.Run);

            Assert.True(h.Logged(LogLevel.Error, "error running trades"));
            Assert.True(h.Logged(LogLevel.Information, "Trades Completed"));
        }

        [Fact]
        public async Task SymbolsWithAnOrderTodayOrStillOpen_AreLeftAlone()
        {
            using var h = new TraderTestHarness();
            var placedToday = h.AddTicker("TODAY", 10);
            var stillOpen = h.AddTicker("OPEN", 10);
            var fresh = h.AddTicker("FRESH", 10);
            h.AddOrder(placedToday, OrderSide.Buy, h.UtcNow.AddMinutes(-30), "EARLIER");
            h.Broker.OpenOrders.Add(new BrokerOrder { BrokerOrderId = "W1", Symbol = "OPEN", OrderStatus = OrderStatus.NOT_FILLED });
            h.Decide(placedToday, 100);
            h.Decide(stillOpen, 100);
            h.Decide(fresh, 100);

            await h.Trader.Run();

            Assert.Equal(new[] { "FRESH" }, h.Broker.Placed.Select(p => p.Symbol));
        }

        [Fact]
        public async Task OnWednesday_RemovesOrderRecordsOlderThanAYear()
        {
            using var h = new TraderTestHarness(new DateTimeOffset(2026, 12, 16, 6, 15, 0, TimeSpan.FromHours(-8)));
            var msft = h.AddTicker("MSFT", 100);
            h.AddHistory("MSFT", OrderSide.Buy, h.UtcNow.AddYears(-1).AddDays(-1), null, null);
            h.AddHistory("MSFT", OrderSide.Buy, h.UtcNow.AddMonths(-11), null, null);
            h.AddOrder(msft, OrderSide.Buy, h.UtcNow.AddYears(-1).AddDays(-1), "OLD");
            h.AddOrder(msft, OrderSide.Buy, h.UtcNow.AddMonths(-11), "RECENT");

            await h.Trader.Run();

            Assert.Equal(h.UtcNow.AddMonths(-11), Assert.Single(h.Histories()).TimeLocal);
            Assert.Equal("RECENT", Assert.Single(h.Orders()).BrokerOrderId);
        }

        [Fact]
        public async Task OnOtherDays_KeepsOldOrderRecords()
        {
            using var h = new TraderTestHarness(); // Thursday
            var msft = h.AddTicker("MSFT", 100);
            h.AddHistory("MSFT", OrderSide.Buy, h.UtcNow.AddYears(-2), null, null);
            h.AddOrder(msft, OrderSide.Buy, h.UtcNow.AddYears(-2), "OLD");

            await h.Trader.Run();

            h.AssertReached("Cleaning up");
            Assert.Single(h.Histories());
            Assert.Single(h.Orders());
        }

        [Fact]
        public async Task OnFriday_LogsEachRebalanceDecision()
        {
            using var h = new TraderTestHarness(new DateTimeOffset(2026, 12, 18, 6, 15, 0, TimeSpan.FromHours(-8)));
            h.Decide(h.AddTicker("MSFT", 100), -500, TraderTestHarness.HeldPosition("MSFT", 10, 100), buyMultiplier: 0.2, sellMultiplier: 0.9);

            await h.Trader.Run();

            Assert.True(h.Logged(LogLevel.Information, "Rebalancer MSFT: "));
        }

        [Fact]
        public async Task OnOtherDays_DoesNotLogRebalanceDecisions()
        {
            using var h = new TraderTestHarness();
            h.Decide(h.AddTicker("MSFT", 100), -500, TraderTestHarness.HeldPosition("MSFT", 10, 100));

            await h.Trader.Run();

            h.AssertReached("Executing sells");
            Assert.False(h.Logged(LogLevel.Information, "Rebalancer MSFT: "));
        }
    }
}
