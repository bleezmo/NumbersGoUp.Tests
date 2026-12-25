using Microsoft.Extensions.Logging;
using NumbersGoUp.Models;
using System.Net;
using System.Text.Json.Nodes;

namespace NumbersGoUp.Tests
{
    /// <summary>SchwabService order placement and order queries, against the fake API (no real orders).</summary>
    public class SchwabServiceOrderTests
    {
        private static JsonObject PostedOrder(FakeSchwabApi api) =>
            JsonNode.Parse(Assert.Single(api.RequestsTo("/trader/v1/accounts/HASH/orders"), r => r.Method == HttpMethod.Post).Body).AsObject();

        [Fact]
        public async Task Buy_WithLimit_PostsDayLimitOrderAndReturnsPlacedOrder()
        {
            var api = new FakeSchwabApi { NextOrderId = 555 };
            var (service, _, _) = api.CreateService();

            var order = await service.Buy("MSFT", 3, 412.125);

            Assert.Equal(("555", OrderSide.Buy, "MSFT"), (order.BrokerOrderId, order.OrderSide, order.Symbol));
            var posted = PostedOrder(api);
            Assert.Equal(("LIMIT", "NORMAL", "DAY", "SINGLE"), ((string)posted["orderType"], (string)posted["session"], (string)posted["duration"], (string)posted["orderStrategyType"]));
            Assert.Equal(412.13, (double)posted["price"]); // rounded to cents, half away from zero
            var leg = posted["orderLegCollection"].AsArray().Single();
            Assert.Equal(("BUY", 3.0, "MSFT", "EQUITY"), ((string)leg["instruction"], (double)leg["quantity"], (string)leg["instrument"]["symbol"], (string)leg["instrument"]["assetType"]));
            // The placed order is read back from the Location header.
            Assert.Single(api.RequestsTo("/trader/v1/accounts/HASH/orders/555"));
        }

        [Fact]
        public async Task Sell_WithLimit_PostsSellInstruction()
        {
            var api = new FakeSchwabApi();
            var (service, _, _) = api.CreateService();

            var order = await service.Sell("AAPL", 2, 199.994);

            Assert.Equal(OrderSide.Sell, order.OrderSide);
            var posted = PostedOrder(api);
            Assert.Equal(("LIMIT", 199.99), ((string)posted["orderType"], (double)posted["price"]));
            Assert.Equal("SELL", (string)posted["orderLegCollection"][0]["instruction"]);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task WithoutLimit_PostsMarketOrder(bool buy)
        {
            var api = new FakeSchwabApi();
            var (service, _, _) = api.CreateService();

            _ = buy ? await service.Buy("MSFT", 1) : await service.Sell("MSFT", 1);

            var posted = PostedOrder(api);
            Assert.Equal("MARKET", (string)posted["orderType"]);
            Assert.Equal(buy ? "BUY" : "SELL", (string)posted["orderLegCollection"][0]["instruction"]);
        }

        [Fact]
        public async Task Orders_OmitNullFields()
        {
            var api = new FakeSchwabApi();
            var (service, _, _) = api.CreateService();

            await service.Buy("MSFT", 1, 10);

            var posted = PostedOrder(api);
            Assert.False(posted.ContainsKey("closeTime"));
            Assert.False(posted.ContainsKey("status"));
            Assert.False(posted.ContainsKey("orderActivityCollection"));
        }

        [Fact]
        public async Task Buy_WhenSchwabRejects_ThrowsAndDoesNotReadBack()
        {
            var api = new FakeSchwabApi { PlaceOrderStatus = HttpStatusCode.BadRequest };
            var (service, _, _) = api.CreateService();

            await Assert.ThrowsAsync<HttpRequestException>(() => service.Buy("MSFT", 1, 10));

            Assert.DoesNotContain(api.Requests, r => r.Method == HttpMethod.Get && r.Uri.AbsolutePath.StartsWith("/trader/v1/accounts/HASH/orders/"));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AnAcceptedOrderThatCannotBeReadBack_IsStillReturned(bool buy)
        {
            var api = new FakeSchwabApi { NextOrderId = 555 };
            api.FailingPaths.Add("/trader/v1/accounts/HASH/orders/555");
            var (service, _, logs) = api.CreateService();

            var order = buy ? await service.Buy("MSFT", 1, 10) : await service.Sell("MSFT", 1, 10);

            Assert.Equal(("555", buy ? OrderSide.Buy : OrderSide.Sell, "MSFT"), (order.BrokerOrderId, order.OrderSide, order.Symbol));
            Assert.Contains(logs.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("was accepted but could not be read back. Using order id 555"));
        }

        [Theory]
        [InlineData("/trader/v1/accounts/HASH/orders/555", "555")]
        [InlineData(null, null)]
        public async Task AnAcceptedOrder_IsReturned_WhateverItsLocation(string location, string id)
        {
            var api = new FakeSchwabApi { NextOrderId = 555, OrderLocation = _ => location };
            var (service, _, _) = api.CreateService();

            var order = await service.Buy("MSFT", 1, 10);

            Assert.Equal((id, "MSFT"), (order.BrokerOrderId, order.Symbol));
        }

        [Fact]
        public async Task GetOpenOrders_ReturnsOnlyWorkingOrdersFromTheLastDay()
        {
            var api = new FakeSchwabApi();
            var statuses = new[] { "ACCEPTED", "NEW", "QUEUED", "WORKING", "PENDING_ACTIVATION", "FILLED", "CANCELED", "REJECTED", "EXPIRED" };
            for (var i = 0; i < statuses.Length; i++) { api.Orders.Add(FakeSchwabApi.Order(i, statuses[i], "BUY", $"S{i}")); }
            var (service, _, _) = api.CreateService();

            var orders = (await service.GetOpenOrders()).ToArray();

            Assert.Equal(new[] { "S0", "S1", "S2", "S3", "S4" }, orders.Select(o => o.Symbol));
            Assert.All(orders, o => Assert.Equal(OrderStatus.NOT_FILLED, o.OrderStatus));
            var query = System.Web.HttpUtility.ParseQueryString(Assert.Single(api.RequestsTo("/trader/v1/accounts/HASH/orders"), r => r.Method == HttpMethod.Get).Uri.Query);
            var from = DateTime.Parse(query["fromEnteredTime"], null, System.Globalization.DateTimeStyles.AdjustToUniversal);
            var to = DateTime.Parse(query["toEnteredTime"], null, System.Globalization.DateTimeStyles.AdjustToUniversal);
            Assert.Equal(24, (to - from).TotalHours, 3);
            Assert.InRange(to, DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddMinutes(1));
            Assert.Matches(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z$", query["toEnteredTime"]);
        }

        [Fact]
        public async Task GetOpenOrders_SkipsAndLogsOrdersItCannotMap()
        {
            var api = new FakeSchwabApi();
            api.Orders.Add(FakeSchwabApi.Order(1, "WORKING", "SELL_SHORT", "BAD"));
            api.Orders.Add(FakeSchwabApi.Order(2, "WORKING", "BUY", "GOOD"));
            var (service, _, logs) = api.CreateService();

            var orders = (await service.GetOpenOrders()).ToArray();

            Assert.Equal("GOOD", Assert.Single(orders).Symbol);
            Assert.Contains(logs.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("SELL_SHORT"));
        }

        [Fact]
        public async Task GetClosedOrders_RequestsFilledOrdersForTheLastYearByDefault()
        {
            var api = new FakeSchwabApi();
            api.Orders.Add(FakeSchwabApi.Order(7, "FILLED", "SELL", "MSFT", closeTime: "2026-12-15T15:00:00+0000"));
            var (service, _, _) = api.CreateService();

            var order = Assert.Single(await service.GetClosedOrders());

            Assert.Equal(("7", OrderSide.Sell, OrderStatus.FILLED), (order.BrokerOrderId, order.OrderSide, order.OrderStatus));
            Assert.Equal(new DateTime(2026, 12, 15, 15, 0, 0, DateTimeKind.Utc), order.FilledAt);
            var query = System.Web.HttpUtility.ParseQueryString(api.RequestsTo("/trader/v1/accounts/HASH/orders").Single().Uri.Query);
            Assert.Equal("FILLED", query["status"]);
            var from = DateTime.Parse(query["fromEnteredTime"], null, System.Globalization.DateTimeStyles.AdjustToUniversal);
            Assert.InRange(from, DateTime.UtcNow.AddYears(-1).AddMinutes(-1), DateTime.UtcNow.AddYears(-1).AddMinutes(1));
        }

        [Fact]
        public async Task GetClosedOrders_SkipsAndLogsOrdersItCannotMap()
        {
            var api = new FakeSchwabApi();
            api.Orders.Add(FakeSchwabApi.Order(1, "FILLED", "BUY_TO_COVER", "BAD"));
            api.Orders.Add(FakeSchwabApi.Order(2, "FILLED", "SELL", "GOOD"));
            var (service, _, logs) = api.CreateService();

            Assert.Equal("GOOD", Assert.Single(await service.GetClosedOrders()).Symbol);
            Assert.Contains(logs.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("BUY_TO_COVER"));
        }

        [Fact]
        public async Task GetClosedOrders_UsesGivenStart()
        {
            var api = new FakeSchwabApi();
            var (service, _, _) = api.CreateService();

            await service.GetClosedOrders(new DateTime(2026, 12, 1, 14, 30, 0, DateTimeKind.Utc));

            var query = System.Web.HttpUtility.ParseQueryString(api.RequestsTo("/trader/v1/accounts/HASH/orders").Single().Uri.Query);
            Assert.Equal("2026-12-01T14:30:00.000Z", query["fromEnteredTime"]);
        }

        [Fact]
        public async Task GetOrder_ReadsOrderById()
        {
            var api = new FakeSchwabApi();
            api.OrdersById["42"] = FakeSchwabApi.Order(42, "FILLED", "BUY", "MSFT", price: 12.5);
            var (service, _, _) = api.CreateService();

            var order = await service.GetOrder("42");

            Assert.Equal(("42", "MSFT", OrderStatus.FILLED, 12.5), (order.BrokerOrderId, order.Symbol, order.OrderStatus, order.AverageFillPrice));
        }

        [Fact]
        public async Task GetOrder_ReturnsNullAndLogsForUnmappableOrder()
        {
            var api = new FakeSchwabApi();
            api.OrdersById["43"] = FakeSchwabApi.Order(43, "FILLED", "EXCHANGE", "MSFT");
            var (service, _, logs) = api.CreateService();

            Assert.Null(await service.GetOrder("43"));
            Assert.Contains(logs.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("EXCHANGE"));
        }

        [Fact]
        public async Task GetOrder_UnknownId_Throws()
        {
            var (service, _, _) = new FakeSchwabApi().CreateService();

            await Assert.ThrowsAsync<HttpRequestException>(() => service.GetOrder("999"));
        }
    }
}
