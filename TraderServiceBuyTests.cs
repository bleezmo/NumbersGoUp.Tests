using Microsoft.Extensions.Logging;
using NumbersGoUp.Models;

namespace NumbersGoUp.Tests
{
    public class TraderServiceBuyTests
    {
        private static Quote Quote(string symbol, double price) => new() { Symbol = symbol, Price = price };

        [Fact]
        public async Task Buy_PlacesLimitAtTheLowestOfBarAverageCloseAndQuote()
        {
            using var h = new TraderTestHarness();
            // Bar average (O+H+L+C)/4 = 101, close 104, quote 102: the bar average wins.
            var aapl = h.AddTicker("AAPL", close: 104, open: 100, high: 110, low: 90);
            h.Broker.Quotes["AAPL"] = Quote("AAPL", 102);
            h.Decide(aapl, diff: 600, buyMultiplier: 0.8);

            await h.Trader.Run();

            Assert.Equal((OrderSide.Buy, "AAPL", 5.0, (double?)101), Assert.Single(h.Broker.Placed)); // floor(600 / 101)
            var order = Assert.Single(h.Orders());
            Assert.Equal((OrderSide.Buy, 101.0, 5.0, 505.0, 0.8, 0, 0.0), (order.Side, order.TargetPrice, order.Qty, order.AppliedAmt, order.Multiplier, order.DaysFromLastBuy, order.AvgEntryPrice));
            Assert.Equal(("ACCT", aapl.Id, "9000"), (order.Account, order.TickerId, order.BrokerOrderId));
        }

        [Fact]
        public async Task Buy_UsesQuoteWhenItIsBelowTheBarPrice()
        {
            using var h = new TraderTestHarness();
            var aapl = h.AddTicker("AAPL", close: 50);
            h.Broker.Quotes["AAPL"] = Quote("AAPL", 49);
            h.Decide(aapl, 600);

            await h.Trader.Run();

            Assert.Equal((12.0, (double?)49), (h.Broker.Placed[0].Qty, h.Broker.Placed[0].Limit));
        }

        [Fact]
        public async Task Buy_RecordsAverageEntryOfAnExistingPosition()
        {
            using var h = new TraderTestHarness();
            var aapl = h.AddTicker("AAPL", 50);
            h.Decide(aapl, 200, TraderTestHarness.HeldPosition("AAPL", 4, averagePrice: 45, lastPrice: 50));

            await h.Trader.Run();

            Assert.Equal(45, Assert.Single(h.Orders()).AvgEntryPrice);
        }

        [Theory]
        [InlineData(106, false)] // 6% above the bar price: too volatile
        [InlineData(94, false)]  // 6% below
        [InlineData(104.9, true)]
        public async Task Buy_IsCancelledWhenTheQuoteMovedMoreThanFivePercent(double quote, bool expectBuy)
        {
            using var h = new TraderTestHarness();
            var aapl = h.AddTicker("AAPL", close: 100);
            h.Broker.Quotes["AAPL"] = Quote("AAPL", quote);
            h.Decide(aapl, 600);

            await h.Trader.Run();

            Assert.Equal(expectBuy, h.Broker.Placed.Count == 1);
            if (!expectBuy) { Assert.True(h.Logged(LogLevel.Information, "Volatile price detected for AAPL")); }
        }

        [Fact]
        public async Task Buy_WhenTheQuoteFails_UsesTheBarPrice()
        {
            using var h = new TraderTestHarness();
            var aapl = h.AddTicker("AAPL", close: 50);
            h.Broker.QuoteFailures.Add("AAPL");
            h.Decide(aapl, 600);

            await h.Trader.Run();

            Assert.Equal((12.0, (double?)50), (h.Broker.Placed[0].Qty, h.Broker.Placed[0].Limit));
            Assert.True(h.Logged(LogLevel.Error, "Error getting quote from AAPL"));
        }

        [Fact]
        public async Task Buys_GoInPriorityOrderUntilTheBudgetIsSpent()
        {
            using var h = new TraderTestHarness(); // $1,000 cash
            var low = h.AddTicker("LOW", close: 10, performance: 10);
            var high = h.AddTicker("HIGH", close: 10, performance: 50);
            h.Decide(low, 800);  // priority 800 x 10 = 8,000
            h.Decide(high, 700); // priority 700 x 50 = 35,000

            await h.Trader.Run();

            Assert.Equal(new[] { ("HIGH", 70.0), ("LOW", 30.0) }, h.Broker.Placed.Select(p => (p.Symbol, p.Qty)));
        }

        [Fact]
        public async Task Buys_AreCappedAtTwoPercentOfEquityPerDay()
        {
            using var h = new TraderTestHarness();
            h.Broker.Account.Balance.TradableCash = 50_000; // equity 100,000 -> 2,000 per day
            var aapl = h.AddTicker("AAPL", close: 100);
            h.Decide(aapl, 10_000);

            await h.Trader.Run();

            Assert.Equal(20, Assert.Single(h.Broker.Placed).Qty);
        }

        [Fact]
        public async Task DailyCap_RisesToAllowOneShareOfAnExpensiveHolding()
        {
            using var h = new TraderTestHarness();
            h.Broker.Account.Balance.TradableCash = 50_000;
            var big = h.AddTicker("BIG", close: 3_000);
            h.Decide(big, 10_000, TraderTestHarness.HeldPosition("BIG", 1, 3_000));

            await h.Trader.Run();

            Assert.Equal(1, Assert.Single(h.Broker.Placed).Qty);
        }

        [Fact]
        public async Task Buys_KeepTheConfiguredCashMinimum()
        {
            using var h = new TraderTestHarness(config: ("CashMinimum", "300")); // $1,000 cash -> $700 to spend
            var aapl = h.AddTicker("AAPL", close: 100);
            h.Decide(aapl, 1_000);

            await h.Trader.Run();

            Assert.Equal(7, Assert.Single(h.Broker.Placed).Qty);
        }

        [Fact]
        public async Task Buys_KeepTheCashReserve_OnTopOfTheMinimum()
        {
            using var h = new TraderTestHarness(config: ("CashMinimum", "300")); // $1,000 cash - $300 - $250 -> $450 to spend
            h.Rebalancer.ReserveTarget = 250;
            h.Decide(h.AddTicker("AAPL", close: 100), 1_000);

            await h.Trader.Run();

            Assert.Equal(4, Assert.Single(h.Broker.Placed).Qty);
        }

        [Fact]
        public async Task DailyBuyLimit_IsAShareOfTheEquityLeftAfterTheMinimum()
        {
            using var h = new TraderTestHarness(config: ("CashMinimum", "20000"));
            h.Broker.Account.Balance.TradableCash = 50_000; // 2% of 100,000 - 20,000 = 1,600
            h.Decide(h.AddTicker("AAPL", close: 100), 10_000);

            await h.Trader.Run();

            Assert.Equal(16, Assert.Single(h.Broker.Placed).Qty);
        }

        [Fact]
        public async Task NoBuys_WhenCashIsAtOrBelowTheMinimum()
        {
            using var h = new TraderTestHarness(config: ("CashMinimum", "1000"));
            var aapl = h.AddTicker("AAPL", 10);
            h.Decide(aapl, 500);

            await h.Trader.Run();

            h.AssertReached("Executing sells");
            Assert.Empty(h.Broker.Placed);
            Assert.False(h.Logged(LogLevel.Information, "Executing buys"));
        }

        [Fact]
        public async Task TodaysEarlierBuys_CountAgainstTheBudget()
        {
            using var h = new TraderTestHarness();
            var other = h.AddTicker("OTHER", 10);
            h.AddOrder(other, OrderSide.Buy, h.UtcNow.AddHours(-1), "EARLIER", appliedAmt: 400);
            var aapl = h.AddTicker("AAPL", close: 100);
            h.Decide(aapl, 1_000);

            await h.Trader.Run();

            Assert.Equal(6, Assert.Single(h.Broker.Placed).Qty); // (1,000 - 400) / 100
        }

        [Fact]
        public async Task Buy_DuringBuyCooldown_IsSkipped()
        {
            using var h = new TraderTestHarness();
            var aapl = h.AddTicker("AAPL", 10);
            h.AddHistory("AAPL", OrderSide.Buy, h.UtcNow.AddDays(-2), nextBuy: h.UtcNow.AddDays(5), nextSell: null);
            h.Decide(aapl, 500);

            await h.Trader.Run();

            h.AssertReached("Executing buys");
            Assert.Empty(h.Broker.Placed);
        }

        [Fact]
        public async Task Buy_WithZeroPrice_IsSkippedWithAnError()
        {
            using var h = new TraderTestHarness();
            var aapl = h.AddTicker("AAPL", close: 0);
            h.Decide(aapl, 500);

            await h.Trader.Run();

            h.AssertReached("Executing buys");
            Assert.Empty(h.Broker.Placed);
            Assert.True(h.Logged(LogLevel.Error, "Target price zero when buying"));
        }

        [Fact]
        public async Task Buy_SmallerThanOneShare_PlacesNothing()
        {
            using var h = new TraderTestHarness();
            var aapl = h.AddTicker("AAPL", close: 600);
            h.Decide(aapl, 500);

            await h.Trader.Run();

            h.AssertReached("Executing buys");
            Assert.Empty(h.Broker.Placed);
        }

        [Fact]
        public async Task Buy_RejectedByBroker_DoesNotUseUpTheBudget()
        {
            using var h = new TraderTestHarness();
            h.Broker.OrderErrors["FIRST"] = FakeBroker.Refused;
            h.Broker.OrderErrors["SECOND"] = FakeBroker.Refused;
            var first = h.AddTicker("FIRST", close: 10, performance: 90);
            var second = h.AddTicker("SECOND", close: 10, performance: 10);
            h.Decide(first, 1_000);
            h.Decide(second, 1_000);

            await h.Trader.Run();

            Assert.Equal(new[] { ("FIRST", 100.0), ("SECOND", 100.0) }, h.Broker.Placed.Select(p => (p.Symbol, p.Qty)));
            Assert.Empty(h.Orders());
            Assert.True(h.Logged(LogLevel.Error, "Failed to execute buy order for FIRST"));
        }

        [Fact]
        public async Task ARefusedBuy_DoesNotStopTheOthers()
        {
            using var h = new TraderTestHarness();
            h.Broker.OrderErrors["FIRST"] = FakeBroker.Refused;
            h.Decide(h.AddTicker("FIRST", close: 10, performance: 90), 300);
            h.Decide(h.AddTicker("SECOND", close: 10, performance: 10), 300);

            await h.Trader.Run();

            Assert.Equal(new[] { "FIRST", "SECOND" }, h.Broker.Placed.Select(p => p.Symbol));
            Assert.Equal("SECOND", Assert.Single(h.Orders()).Symbol);
            Assert.True(h.Logged(LogLevel.Error, "Schwab refused the buy order for FIRST"));
        }

        public static TheoryData<Exception> UnclearFailures => new()
        {
            new TaskCanceledException("timed out"),
            new HttpRequestException("connection lost"),
            new HttpRequestException("server error", null, System.Net.HttpStatusCode.BadGateway)
        };

        [Theory]
        [MemberData(nameof(UnclearFailures), DisableDiscoveryEnumeration = true)]
        public async Task ABuyWithoutAClearAnswer_CountsAsSpent(Exception error)
        {
            // It may have been placed: spending the same money again could overdraw the account.
            using var h = new TraderTestHarness(); // $1,000 to spend
            h.Broker.OrderErrors["FIRST"] = error;
            h.Decide(h.AddTicker("FIRST", close: 10, performance: 90), 700);
            h.Decide(h.AddTicker("SECOND", close: 10, performance: 10), 700);

            await h.Trader.Run();

            Assert.Equal(new[] { ("FIRST", 70.0), ("SECOND", 30.0) }, h.Broker.Placed.Select(p => (p.Symbol, p.Qty)));
            Assert.Equal("SECOND", Assert.Single(h.Orders()).Symbol);
            Assert.True(h.Logged(LogLevel.Error, "No clear answer to the buy order for FIRST. It may have been placed"));
        }

        [Fact]
        public async Task Buy_ForPositionWithoutPrice_StillBuysAndLogs()
        {
            using var h = new TraderTestHarness();
            var aapl = h.AddTicker("AAPL", close: 50);
            var position = TraderTestHarness.HeldPosition("AAPL", 4, 45);
            position.UnrealizedProfitLossPercent = null;
            position.AssetLastPrice = null;
            h.Decide(aapl, 200, position);

            await h.Trader.Run();

            Assert.Single(h.Broker.Placed);
            Assert.True(h.Logged(LogLevel.Error, "Could not retrieve current price. Ticker AAPL"));
        }

        [Fact]
        public async Task Buy_ForPositionWithZeroCostBasis_StillBuysAndLogs()
        {
            using var h = new TraderTestHarness();
            var aapl = h.AddTicker("AAPL", close: 50);
            var position = TraderTestHarness.HeldPosition("AAPL", 4, 45);
            position.UnrealizedProfitLossPercent = null;
            position.CostBasis = 0;
            h.Decide(aapl, 200, position);

            await h.Trader.Run();

            Assert.Single(h.Broker.Placed);
            Assert.True(h.Logged(LogLevel.Error, "Cost basis somehow zero. Ticker AAPL"));
        }

        [Fact]
        public async Task DisableBuys_SkipsBuys()
        {
            using var h = new TraderTestHarness(config: ("DisableBuys", "true"));
            var aapl = h.AddTicker("AAPL", 10);
            h.Decide(aapl, 500);

            await h.Trader.Run();

            h.AssertReached("Executing buys");
            Assert.Empty(h.Broker.Placed);
            Assert.True(h.Logged(LogLevel.Information, "Buys disabled."));
        }
    }
}
