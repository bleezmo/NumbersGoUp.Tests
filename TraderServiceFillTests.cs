using NumbersGoUp.Models;

namespace NumbersGoUp.Tests
{
    /// <summary>
    /// The "previous-day metrics" step: orders placed since the last market day are looked up at the broker and, once
    /// filled, recorded as order history with the cooldowns (NextBuy/NextSell) that later runs respect.
    /// </summary>
    public class TraderServiceFillTests
    {
        // Thursday run; the last market day is Wednesday 2026-12-16.
        private static readonly DateTime PlacedYesterday = new(2026, 12, 16, 14, 20, 0, DateTimeKind.Utc);
        private static readonly DateTime FilledYesterday = new(2026, 12, 16, 14, 30, 5, DateTimeKind.Utc);

        private static BrokerOrder Filled(string id, OrderSide side, string symbol, double price, double qty, DateTime? filledAt = null) => new()
        {
            BrokerOrderId = id, OrderSide = side, Symbol = symbol, AverageFillPrice = price, FilledQuantity = qty,
            FilledAt = filledAt ?? FilledYesterday, OrderStatus = OrderStatus.FILLED
        };

        [Fact]
        public async Task FilledBuy_IsRecordedWithSevenDayBuyCooldownAndLongSellCooldown()
        {
            using var h = new TraderTestHarness();
            var msft = h.AddTicker("MSFT", 100);
            h.AddOrder(msft, OrderSide.Buy, PlacedYesterday, "B1", avgEntryPrice: 100);
            h.Broker.OrdersById["B1"] = Filled("B1", OrderSide.Buy, "MSFT", price: 110, qty: 4);

            await h.Trader.Run();

            var history = Assert.Single(h.Histories());
            Assert.Equal(("MSFT", OrderSide.Buy, 110.0, 4.0, "ACCT", "B1"), (history.Symbol, history.Side, history.AvgFillPrice, history.FillQty, history.Account, history.BrokerOrderId));
            Assert.Equal(FilledYesterday, history.TimeLocal);
            Assert.Equal(new DateTimeOffset(FilledYesterday).ToUnixTimeMilliseconds(), history.TimeLocalMilliseconds);
            Assert.Equal(FilledYesterday.AddDays(7), history.NextBuy);
            Assert.Equal(FilledYesterday.AddDays(35), history.NextSell);
            Assert.Equal(0.1, history.ProfitLossPerc, 10); // 110 / 100 - 1
        }

        [Fact]
        public async Task FilledSell_IsRecordedWithSevenDaySellCooldownAndLongBuyCooldown()
        {
            using var h = new TraderTestHarness();
            var msft = h.AddTicker("MSFT", 100);
            h.AddOrder(msft, OrderSide.Sell, PlacedYesterday, "S1", avgEntryPrice: 80);
            h.Broker.OrdersById["S1"] = Filled("S1", OrderSide.Sell, "MSFT", price: 100, qty: 2);

            await h.Trader.Run();

            var history = Assert.Single(h.Histories());
            Assert.Equal(FilledYesterday.AddDays(7), history.NextSell);
            Assert.Equal(FilledYesterday.AddDays(35), history.NextBuy);
            Assert.Equal(0.25, history.ProfitLossPerc, 10);
        }

        [Fact]
        public async Task AnOrderWithoutASchwabId_IsReported_AndTheOthersAreRecorded()
        {
            using var h = new TraderTestHarness();
            var msft = h.AddTicker("MSFT", 100);
            h.AddOrder(msft, OrderSide.Buy, PlacedYesterday, null);
            h.AddOrder(msft, OrderSide.Buy, PlacedYesterday, "B1");
            h.Broker.OrdersById["B1"] = Filled("B1", OrderSide.Buy, "MSFT", price: 110, qty: 4);

            await h.Trader.Run();

            Assert.Equal(new[] { "B1" }, h.Broker.OrderLookups);
            Assert.Equal("B1", Assert.Single(h.Histories()).BrokerOrderId);
            Assert.True(h.Logged(Microsoft.Extensions.Logging.LogLevel.Error, "order for MSFT has no Schwab order id"));
        }

        [Fact]
        public async Task FirstBuy_WithoutEntryPrice_RecordsNoGainOrLoss()
        {
            // Previously stored the fill price (e.g. 92.76) instead of a percentage.
            using var h = new TraderTestHarness();
            var orly = h.AddTicker("ORLY", 90);
            h.AddOrder(orly, OrderSide.Buy, PlacedYesterday, "B1", avgEntryPrice: 0);
            h.Broker.OrdersById["B1"] = Filled("B1", OrderSide.Buy, "ORLY", price: 92.76, qty: 5);

            await h.Trader.Run();

            var history = Assert.Single(h.Histories());
            Assert.Equal(0, history.ProfitLossPerc);
            Assert.Equal(92.76, history.AvgFillPrice); // the fill price is still kept in its own column
        }

        [Fact]
        public async Task SellBelowEntry_RecordsALoss()
        {
            using var h = new TraderTestHarness();
            var msft = h.AddTicker("MSFT", 100);
            h.AddOrder(msft, OrderSide.Sell, PlacedYesterday, "S1", avgEntryPrice: 125);
            h.Broker.OrdersById["S1"] = Filled("S1", OrderSide.Sell, "MSFT", price: 100, qty: 2);

            await h.Trader.Run();

            Assert.Equal(-0.2, Assert.Single(h.Histories()).ProfitLossPerc, 10);
        }

        [Fact]
        public async Task ExistingLongerCooldowns_AreCarriedForward()
        {
            using var h = new TraderTestHarness();
            var msft = h.AddTicker("MSFT", 100);
            // An earlier fill set cooldowns 20.5 days (buy) and 40 days (sell) after yesterday's fill.
            h.AddHistory("MSFT", OrderSide.Sell, FilledYesterday.AddDays(-30), nextBuy: FilledYesterday.AddDays(20.5), nextSell: FilledYesterday.AddDays(40));
            h.AddOrder(msft, OrderSide.Buy, PlacedYesterday, "B1", avgEntryPrice: 100);
            h.Broker.OrdersById["B1"] = Filled("B1", OrderSide.Buy, "MSFT", 100, 1);

            await h.Trader.Run();

            var history = h.Histories().Last();
            Assert.Equal(FilledYesterday.AddDays(21), history.NextBuy); // ceil(20.5) beats the default 7
            Assert.Equal(FilledYesterday.AddDays(40), history.NextSell); // 40 beats the default 35
        }

        [Fact]
        public async Task ExpiredCooldowns_DoNotExtendNewOnes()
        {
            using var h = new TraderTestHarness();
            var msft = h.AddTicker("MSFT", 100);
            h.AddHistory("MSFT", OrderSide.Buy, FilledYesterday.AddDays(-60), nextBuy: FilledYesterday.AddDays(-1), nextSell: FilledYesterday.AddDays(-1));
            h.AddOrder(msft, OrderSide.Buy, PlacedYesterday, "B1", avgEntryPrice: 100);
            h.Broker.OrdersById["B1"] = Filled("B1", OrderSide.Buy, "MSFT", 100, 1);

            await h.Trader.Run();

            var history = h.Histories().Last();
            Assert.Equal((FilledYesterday.AddDays(7), FilledYesterday.AddDays(35)), (history.NextBuy, history.NextSell));
        }

        [Fact]
        public async Task OnlyOrdersSinceTheLastMarketDayForThisAccountAreLookedUp()
        {
            using var h = new TraderTestHarness();
            var msft = h.AddTicker("MSFT", 100);
            h.AddOrder(msft, OrderSide.Buy, PlacedYesterday, "RECENT");
            h.AddOrder(msft, OrderSide.Buy, PlacedYesterday.AddDays(-2), "OLD");
            h.AddOrder(msft, OrderSide.Buy, PlacedYesterday, "OTHER_ACCOUNT", account: "OTHER");

            await h.Trader.Run();

            Assert.Equal(new[] { "RECENT" }, h.Broker.OrderLookups);
        }

        [Fact]
        public async Task RunningTwiceInADay_RecordsEachFillOnce()
        {
            using var h = new TraderTestHarness();
            var msft = h.AddTicker("MSFT", 100);
            h.AddOrder(msft, OrderSide.Buy, PlacedYesterday, "B1", avgEntryPrice: 100);
            h.Broker.OrdersById["B1"] = Filled("B1", OrderSide.Buy, "MSFT", 110, 4);

            await h.Trader.Run();
            await h.Trader.Run();

            Assert.Single(h.Histories());
            Assert.Equal(new[] { "B1" }, h.Broker.OrderLookups); // the second run doesn't ask Schwab again
            Assert.True(h.Logged(Microsoft.Extensions.Logging.LogLevel.Information, "Skipping 1 order(s) already recorded"));
        }

        [Fact]
        public async Task AlreadyRecordedFills_DoNotBlockNewOnes()
        {
            using var h = new TraderTestHarness();
            var msft = h.AddTicker("MSFT", 100);
            h.AddOrder(msft, OrderSide.Buy, PlacedYesterday, "OLD_FILL", avgEntryPrice: 100);
            h.AddOrder(msft, OrderSide.Sell, PlacedYesterday, "NEW_FILL", avgEntryPrice: 100);
            using (var context = h.Db.CreateDbContext())
            {
                context.OrderHistories.Add(new DbOrderHistory { Symbol = "MSFT", Account = TraderTestHarness.AccountId, BrokerOrderId = "OLD_FILL", TimeLocal = FilledYesterday });
                context.SaveChanges();
            }
            h.Broker.OrdersById["OLD_FILL"] = Filled("OLD_FILL", OrderSide.Buy, "MSFT", 100, 1);
            h.Broker.OrdersById["NEW_FILL"] = Filled("NEW_FILL", OrderSide.Sell, "MSFT", 120, 1);

            await h.Trader.Run();

            Assert.Equal(new[] { "NEW_FILL" }, h.Broker.OrderLookups);
            Assert.Equal(new[] { "OLD_FILL", "NEW_FILL" }, h.Histories().Select(x => x.BrokerOrderId));
        }

        [Fact]
        public async Task AnotherAccountsHistory_DoesNotHideAFill()
        {
            using var h = new TraderTestHarness();
            var msft = h.AddTicker("MSFT", 100);
            h.AddOrder(msft, OrderSide.Buy, PlacedYesterday, "B1", avgEntryPrice: 100);
            using (var context = h.Db.CreateDbContext())
            {
                context.OrderHistories.Add(new DbOrderHistory { Symbol = "MSFT", Account = "OTHER", BrokerOrderId = "B1", TimeLocal = FilledYesterday });
                context.SaveChanges();
            }
            h.Broker.OrdersById["B1"] = Filled("B1", OrderSide.Buy, "MSFT", 110, 4);

            await h.Trader.Run();

            Assert.Single(h.Histories(), x => x.Account == TraderTestHarness.AccountId && x.BrokerOrderId == "B1");
        }

        [Fact]
        public async Task UnfilledOrMissingOrders_AreNotRecorded()
        {
            using var h = new TraderTestHarness();
            var msft = h.AddTicker("MSFT", 100);
            h.AddOrder(msft, OrderSide.Buy, PlacedYesterday, "WORKING");
            h.AddOrder(msft, OrderSide.Buy, PlacedYesterday, "NO_PRICE");
            h.AddOrder(msft, OrderSide.Buy, PlacedYesterday, "UNKNOWN");
            h.Broker.OrdersById["WORKING"] = new BrokerOrder { BrokerOrderId = "WORKING", Symbol = "MSFT", AverageFillPrice = 100, OrderStatus = OrderStatus.NOT_FILLED };
            h.Broker.OrdersById["NO_PRICE"] = new BrokerOrder { BrokerOrderId = "NO_PRICE", Symbol = "MSFT", FilledAt = FilledYesterday };

            await h.Trader.Run();

            Assert.Equal(3, h.Broker.OrderLookups.Count); // all three were checked
            Assert.Empty(h.Histories());
        }
    }
}
