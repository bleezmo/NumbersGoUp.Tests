using Microsoft.Extensions.Logging;
using NumbersGoUp.Models;

namespace NumbersGoUp.Tests
{
    public class TraderServiceSellTests
    {
        [Fact]
        public async Task Sell_PlacesLimitAtLastCloseForWholeSharesAndRecordsTheOrder()
        {
            using var h = new TraderTestHarness();
            var msft = h.AddTicker("MSFT", close: 100);
            h.AddHistory("MSFT", OrderSide.Buy, h.UtcNow.AddDays(-10.5), nextBuy: null, nextSell: null);
            h.Decide(msft, diff: -350, TraderTestHarness.HeldPosition("MSFT", quantity: 10, averagePrice: 80, lastPrice: 100), sellMultiplier: 0.7);

            await h.Trader.Run();

            Assert.Equal((OrderSide.Sell, "MSFT", 3.0, (double?)100), Assert.Single(h.Broker.Placed));
            var order = Assert.Single(h.Orders());
            Assert.Equal((OrderSide.Sell, "MSFT", msft.Id, "ACCT", "9000"), (order.Side, order.Symbol, order.TickerId, order.Account, order.BrokerOrderId));
            Assert.Equal((100.0, 3.0, 300.0, 80.0, 0.7), (order.TargetPrice, order.Qty, order.AppliedAmt, order.AvgEntryPrice, order.Multiplier));
            Assert.Equal(10, order.DaysFromLastBuy);
            Assert.Equal(h.UtcNow, order.TimeLocal);
            Assert.Equal(h.Clock.UtcNow.ToUnixTimeMilliseconds(), order.TimeLocalMilliseconds);
        }

        [Fact]
        public async Task Sell_OfTheWholeMarketValue_SellsTheEntirePositionIncludingFractions()
        {
            using var h = new TraderTestHarness();
            var msft = h.AddTicker("MSFT", 100);
            var position = TraderTestHarness.HeldPosition("MSFT", quantity: 2.5, averagePrice: 100);
            h.Decide(msft, diff: -position.MarketValue.Value, position);

            await h.Trader.Run();

            Assert.Equal(2.5, Assert.Single(h.Broker.Placed).Qty);
        }

        [Fact]
        public async Task Sell_NeverExceedsTheHeldQuantity()
        {
            using var h = new TraderTestHarness();
            var msft = h.AddTicker("MSFT", 100);
            h.Decide(msft, diff: -5_000, TraderTestHarness.HeldPosition("MSFT", quantity: 10, averagePrice: 100, lastPrice: 120));

            await h.Trader.Run();

            Assert.Equal(10, Assert.Single(h.Broker.Placed).Qty);
        }

        [Fact]
        public async Task Sell_SmallerThanOneShare_PlacesNothing()
        {
            using var h = new TraderTestHarness();
            var msft = h.AddTicker("MSFT", 100);
            h.Decide(msft, diff: -99, TraderTestHarness.HeldPosition("MSFT", 10, 100));

            await h.Trader.Run();

            h.AssertReached("Executing sells");
            Assert.Empty(h.Broker.Placed);
        }

        [Fact]
        public async Task Sell_DuringSellCooldown_IsSkipped()
        {
            using var h = new TraderTestHarness();
            var msft = h.AddTicker("MSFT", 100);
            h.AddHistory("MSFT", OrderSide.Sell, h.UtcNow.AddDays(-3), nextBuy: null, nextSell: h.UtcNow.AddDays(1));
            h.Decide(msft, -500, TraderTestHarness.HeldPosition("MSFT", 10, 100));

            await h.Trader.Run();

            h.AssertReached("Executing sells");
            Assert.Empty(h.Broker.Placed);
        }

        [Fact]
        public async Task Sell_OnTheDayTheCooldownEnds_IsAllowed()
        {
            using var h = new TraderTestHarness();
            var msft = h.AddTicker("MSFT", 100);
            // Cooldown ends later today: the check compares dates, so today counts as over.
            h.AddHistory("MSFT", OrderSide.Sell, h.UtcNow.AddDays(-7), nextBuy: null, nextSell: h.UtcNow.Date.AddHours(23));
            h.Decide(msft, -500, TraderTestHarness.HeldPosition("MSFT", 10, 100));

            await h.Trader.Run();

            Assert.Single(h.Broker.Placed);
        }

        [Fact]
        public async Task Sell_UsesOnlyThisAccountsCooldowns()
        {
            using var h = new TraderTestHarness();
            var msft = h.AddTicker("MSFT", 100);
            h.AddHistory("MSFT", OrderSide.Sell, h.UtcNow.AddDays(-3), nextBuy: null, nextSell: h.UtcNow.AddDays(5), account: "OTHER");
            h.Decide(msft, -500, TraderTestHarness.HeldPosition("MSFT", 10, 100));

            await h.Trader.Run();

            Assert.Single(h.Broker.Placed);
        }

        [Fact]
        public async Task Sell_WithoutAPosition_IsSkippedWithAnError()
        {
            using var h = new TraderTestHarness();
            var msft = h.AddTicker("MSFT", 100);
            h.Decide(msft, -500, position: null);

            await h.Trader.Run();

            h.AssertReached("Executing sells");
            Assert.Empty(h.Broker.Placed);
            Assert.True(h.Logged(LogLevel.Error, "No position found for MSFT"));
        }

        [Fact]
        public async Task Sell_WithZeroClosePrice_IsSkippedWithAnError()
        {
            using var h = new TraderTestHarness();
            var msft = h.AddTicker("MSFT", close: 0);
            h.Decide(msft, -500, TraderTestHarness.HeldPosition("MSFT", 10, 100));

            await h.Trader.Run();

            h.AssertReached("Executing sells");
            Assert.Empty(h.Broker.Placed);
            Assert.True(h.Logged(LogLevel.Error, "Target price zero when selling"));
        }

        [Fact]
        public async Task Sell_RejectedByBroker_IsLoggedAndNotRecorded()
        {
            using var h = new TraderTestHarness();
            h.Broker.OrderErrors["MSFT"] = FakeBroker.Refused;
            var msft = h.AddTicker("MSFT", 100);
            h.Decide(msft, -500, TraderTestHarness.HeldPosition("MSFT", 10, 100));

            await h.Trader.Run();

            Assert.Single(h.Broker.Placed);
            Assert.Empty(h.Orders());
            Assert.True(h.Logged(LogLevel.Error, "Failed to execute sell order for MSFT"));
        }

        [Fact]
        public async Task ARefusedSell_DoesNotStopTheOtherSellsOrTheBuys()
        {
            using var h = new TraderTestHarness();
            h.Broker.OrderErrors["FIRST"] = FakeBroker.Refused;
            h.Decide(h.AddTicker("FIRST", 100), -500, TraderTestHarness.HeldPosition("FIRST", 10, 100));
            h.Decide(h.AddTicker("SECOND", 100), -500, TraderTestHarness.HeldPosition("SECOND", 10, 100));
            h.Decide(h.AddTicker("THIRD", 50), 200);

            await h.Trader.Run();

            Assert.Equal(new[] { (OrderSide.Sell, "FIRST"), (OrderSide.Sell, "SECOND"), (OrderSide.Buy, "THIRD") }, h.Broker.Placed.Select(p => (p.Side, p.Symbol)));
            Assert.Equal(new[] { "SECOND", "THIRD" }, h.Orders().Select(o => o.Symbol));
        }

        [Fact]
        public async Task StoppingTheRun_DuringAnOrder_PlacesNoMore_ButRecordsThatOne()
        {
            using var h = new TraderTestHarness();
            h.Broker.OnPlaced = () => h.Cancellation.Cancel();
            h.Decide(h.AddTicker("FIRST", 100), -500, TraderTestHarness.HeldPosition("FIRST", 10, 100));
            h.Decide(h.AddTicker("SECOND", 100), -500, TraderTestHarness.HeldPosition("SECOND", 10, 100));

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => h.Trader.Run());

            Assert.Equal("FIRST", Assert.Single(h.Broker.Placed).Symbol);
            Assert.Equal("FIRST", Assert.Single(h.Orders()).Symbol);
        }

        [Fact]
        public async Task DisableSells_SkipsSellsButStillBuys()
        {
            using var h = new TraderTestHarness(config: ("DisableSells", "true"));
            var msft = h.AddTicker("MSFT", 100);
            var aapl = h.AddTicker("AAPL", 50);
            h.Decide(msft, -500, TraderTestHarness.HeldPosition("MSFT", 10, 100));
            h.Decide(aapl, 200);

            await h.Trader.Run();

            Assert.Equal((OrderSide.Buy, "AAPL"), (Assert.Single(h.Broker.Placed).Side, h.Broker.Placed[0].Symbol));
            Assert.True(h.Logged(LogLevel.Information, "Sells disabled."));
        }

        [Fact]
        public async Task Sells_ArePlacedBeforeBuys()
        {
            using var h = new TraderTestHarness();
            var aapl = h.AddTicker("AAPL", 50);
            var msft = h.AddTicker("MSFT", 100);
            h.Decide(aapl, 200);
            h.Decide(msft, -500, TraderTestHarness.HeldPosition("MSFT", 10, 100));

            await h.Trader.Run();

            Assert.Equal(new[] { OrderSide.Sell, OrderSide.Buy }, h.Broker.Placed.Select(p => p.Side));
        }
    }
}
