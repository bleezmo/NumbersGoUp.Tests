using NumbersGoUp.Models;
using NumbersGoUp.Services;
using NumbersGoUpBase.JsonModels;
using System.Text.Json;

namespace NumbersGoUp.Tests
{
    public class SchwabOrderTests
    {
        private static SchwabOrder Filled(string closeTime, string executionTime = null, string instruction = "BUY") => new()
        {
            OrderId = 42,
            Status = SchwabOrderStatus.FILLED,
            CloseTime = closeTime,
            Price = 10,
            FilledQuantity = 3,
            OrderLegCollection = new[] { SchwabOrderLeg.Default(instruction, 3, "MSFT") },
            OrderActivityCollection = executionTime == null ? null : new[]
            {
                new SchwabOrderActivity { ExecutionLegs = new[] { new SchwabOrderExecutionLeg { Price = 10.5, Quantity = 3, Time = executionTime } } }
            }
        };

        [Theory]
        [InlineData("2026-12-15T14:30:05+0000")] // Schwab's format
        [InlineData("2026-12-15T14:30:05Z")]
        [InlineData("2026-12-15T09:30:05-05:00")]
        [InlineData("2026-12-15T14:30:05")] // no offset: treated as UTC
        public void FilledAt_IsUtcRegardlessOfMachineTimeZone(string closeTime)
        {
            var (order, error) = Filled(closeTime).ToBrokerOrder();

            Assert.Null(error);
            Assert.Equal(DateTimeKind.Utc, order.FilledAt.Value.Kind);
            Assert.Equal(new DateTime(2026, 12, 15, 14, 30, 5, DateTimeKind.Utc), order.FilledAt.Value);
        }

        [Fact]
        public void FilledAt_ConvertsToSameMillisecondsTheTraderStores()
        {
            var (order, _) = Filled("2026-12-15T14:30:05+0000").ToBrokerOrder();

            // TraderService stores new DateTimeOffset(FilledAt) millis and FilledAt.ToUniversalTime().
            Assert.Equal(DateTimeOffset.Parse("2026-12-15T14:30:05Z").ToUnixTimeMilliseconds(), new DateTimeOffset(order.FilledAt.Value).ToUnixTimeMilliseconds());
            Assert.Equal(order.FilledAt.Value, order.FilledAt.Value.ToUniversalTime());
        }

        [Fact]
        public void FilledAt_FallsBackToExecutionLegTime()
        {
            var (order, _) = Filled(closeTime: null, executionTime: "2026-12-15T14:31:00+0000").ToBrokerOrder();

            Assert.Equal(new DateTime(2026, 12, 15, 14, 31, 0, DateTimeKind.Utc), order.FilledAt);
            Assert.Equal(10.5, order.AverageFillPrice);
        }

        [Fact]
        public void FilledAt_IsNullWhenUnparseable()
        {
            var (order, _) = Filled("not a date").ToBrokerOrder();

            Assert.Null(order.FilledAt);
        }

        [Fact]
        public void ToBrokerOrder_MapsFilledOrder()
        {
            var (order, error) = Filled("2026-12-15T14:30:05+0000", instruction: "SELL").ToBrokerOrder();

            Assert.Null(error);
            Assert.Equal(("42", OrderSide.Sell, "MSFT", 3.0, OrderStatus.FILLED), (order.BrokerOrderId, order.OrderSide, order.Symbol, order.FilledQuantity, order.OrderStatus));
        }

        [Fact]
        public void ToBrokerOrder_MarksUnfilledOrders()
        {
            var schwabOrder = Filled("2026-12-15T14:30:05+0000");
            schwabOrder.Status = SchwabOrderStatus.WORKING;

            var (order, _) = schwabOrder.ToBrokerOrder();

            Assert.Equal(OrderStatus.NOT_FILLED, order.OrderStatus);
            Assert.Null(order.FilledAt);
        }

        [Theory]
        [InlineData("SELL_SHORT", "Invalid order instruction: SELL_SHORT")]
        public void ToBrokerOrder_RejectsUnsupportedInstructions(string instruction, string expectedError)
        {
            var (order, error) = Filled("2026-12-15T14:30:05+0000", instruction: instruction).ToBrokerOrder();

            Assert.Null(order);
            Assert.Contains(expectedError, error);
        }

        [Fact]
        public void ToBrokerOrder_RequiresLegAndInstrument()
        {
            Assert.Contains("Order leg not found", new SchwabOrder().ToBrokerOrder().Item2);
            Assert.Contains("instrument not found", new SchwabOrder { OrderLegCollection = new[] { new SchwabOrderLeg { Instruction = "BUY" } } }.ToBrokerOrder().Item2);
        }

        [Theory]
        [InlineData("BUY")]
        [InlineData("SELL")]
        public void LimitOrders_AreSingleDayEquityOrders(string instruction)
        {
            var order = instruction == "BUY" ? SchwabOrder.DefaultLimitBuy(12.34, 5, "MSFT") : SchwabOrder.DefaultLimitSell(12.34, 5, "MSFT");

            Assert.Equal(("LIMIT", "NORMAL", "DAY", "SINGLE", 12.34), (order.OrderType, order.Session, order.Duration, order.OrderStrategyType, order.Price));
            var leg = Assert.Single(order.OrderLegCollection);
            Assert.Equal((instruction, 5.0, "MSFT", "EQUITY"), (leg.Instruction, leg.Quantity, leg.Instrument.Symbol, leg.Instrument.AssetType));
        }

        [Theory]
        [InlineData("BUY")]
        [InlineData("SELL")]
        public void MarketOrders_HaveNoPrice(string instruction)
        {
            var order = instruction == "BUY" ? SchwabOrder.DefaultMarketBuy(2, "AAPL") : SchwabOrder.DefaultMarketSell(2, "AAPL");

            Assert.Equal(("MARKET", 0.0), (order.OrderType, order.Price));
            Assert.Equal(instruction, Assert.Single(order.OrderLegCollection).Instruction);
        }

        [Fact]
        public void DeserializesSchwabJson()
        {
            var json = """{"orderId":7,"status":"FILLED","closeTime":"2026-12-15T14:30:05+0000","price":1,"filledQuantity":2,"orderLegCollection":[{"instruction":"BUY","quantity":2,"instrument":{"symbol":"AAPL"}}]}""";
            var schwabOrder = JsonSerializer.Deserialize<SchwabOrder>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

            var (order, _) = schwabOrder.ToBrokerOrder();

            Assert.Equal(("7", "AAPL", new DateTime(2026, 12, 15, 14, 30, 5, DateTimeKind.Utc)), (order.BrokerOrderId, order.Symbol, order.FilledAt.Value));
        }
    }
}
