using Microsoft.Extensions.Logging;
using NumbersGoUp.Local;
using NumbersGoUp.Utils;
using NumbersGoUpBase.Services;
using NumbersGoUpBase.Utils;
using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NumbersGoUp.Tests
{
    /// <summary>
    /// An in-memory Schwab API for SchwabService tests. Each piece of state is a plain property the test can change;
    /// every request is recorded with its body. Nothing reaches the network, so Buy/Sell place no real orders.
    /// </summary>
    internal sealed class FakeSchwabApi
    {
        public const string AccountNumber = "12345678";
        public const string AccountHash = "HASH";

        /// <summary>Which days the market is open (by date). Weekdays by default.</summary>
        public Func<DateTime, bool> IsOpen { get; set; } = d => d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday);
        /// <summary>Market hours JSON nests under "EQ"; some responses use "equity" instead.</summary>
        public string MarketKey { get; set; } = "EQ";
        public JsonArray Accounts { get; set; } = new() { new JsonObject { ["accountNumber"] = AccountNumber, ["hashValue"] = AccountHash } };
        public JsonArray Positions { get; set; } = new();
        /// <summary>Return account details without the securitiesAccount object.</summary>
        public bool OmitSecuritiesAccount { get; set; }
        public double CashBalance { get; set; } = 500;
        public double LiquidationValue { get; set; } = 10_000;
        public Dictionary<string, JsonObject> Quotes { get; } = new();
        public Dictionary<string, JsonObject> History { get; } = new();
        public JsonArray Fundamentals { get; set; } = new();
        /// <summary>Option chain responses by symbol; missing symbols get Schwab's FAILED status.</summary>
        public Dictionary<string, JsonObject> Chains { get; } = new();
        public JsonArray Orders { get; set; } = new();
        public Dictionary<string, JsonObject> OrdersById { get; } = new();
        /// <summary>Status returned for order placement; 201 Created with a Location header by default.</summary>
        public HttpStatusCode PlaceOrderStatus { get; set; } = HttpStatusCode.Created;
        public long NextOrderId { get; set; } = 1001;
        /// <summary>Paths (without query) that should fail with 500.</summary>
        public HashSet<string> FailingPaths { get; } = new();

        public FakeHttpHandler Http { get; }
        public ConcurrentQueue<RecordedRequest> Requests => Http.Requests;

        public FakeSchwabApi() => Http = new FakeHttpHandler(Respond);

        public static JsonObject Quote(double? lastPrice, long? tradeTime = 1_765_000_000_000, long lastSize = 100) =>
            new() { ["quote"] = new JsonObject { ["lastPrice"] = lastPrice, ["lastSize"] = lastSize, ["tradeTime"] = tradeTime } };

        public static JsonObject Position(string symbol, double? averagePrice, double? quantity, double? marketValue = null) => new()
        {
            ["averagePrice"] = averagePrice,
            ["longQuantity"] = quantity,
            ["marketValue"] = marketValue,
            ["instrument"] = new JsonObject { ["symbol"] = symbol }
        };

        public static JsonObject Order(long id, string status, string instruction, string symbol, string closeTime = "2026-12-15T14:30:05+0000", double price = 10) => new()
        {
            ["orderId"] = id,
            ["status"] = status,
            ["closeTime"] = closeTime,
            ["price"] = price,
            ["filledQuantity"] = 1,
            ["orderLegCollection"] = new JsonArray { new JsonObject { ["instruction"] = instruction, ["quantity"] = 1, ["instrument"] = new JsonObject { ["symbol"] = symbol } } }
        };

        public RecordedRequest[] RequestsTo(string pathPrefix) => Requests.Where(r => r.Uri.AbsolutePath.StartsWith(pathPrefix)).ToArray();

        private HttpResponseMessage Respond(HttpRequestMessage request)
        {
            var path = request.RequestUri.AbsolutePath;
            var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);
            if (FailingPaths.Contains(path)) { return new HttpResponseMessage(HttpStatusCode.InternalServerError); }

            if (path == "/marketdata/v1/markets/equity")
            {
                var date = DateTime.Parse(query["date"]);
                var day = new JsonObject { ["isOpen"] = IsOpen(date) };
                if (IsOpen(date))
                {
                    // Eastern time, as Schwab returns it.
                    day["sessionHours"] = new JsonObject
                    {
                        ["regularMarket"] = new JsonArray { new JsonObject { ["start"] = $"{date:yyyy-MM-dd}T09:30:00-05:00", ["end"] = $"{date:yyyy-MM-dd}T16:00:00-05:00" } }
                    };
                }
                return Json(new JsonObject { ["equity"] = new JsonObject { [MarketKey] = day } });
            }
            if (path == "/trader/v1/accounts/accountNumbers") { return Json(Accounts); }
            if (path == $"/trader/v1/accounts/{AccountHash}")
            {
                if (OmitSecuritiesAccount) { return Json(new JsonObject()); }
                return Json(new JsonObject
                {
                    ["securitiesAccount"] = new JsonObject
                    {
                        ["accountNumber"] = AccountNumber,
                        ["positions"] = JsonNode.Parse(Positions.ToJsonString()),
                        ["currentBalances"] = new JsonObject { ["cashBalance"] = CashBalance, ["liquidationValue"] = LiquidationValue }
                    }
                });
            }
            if (path == "/marketdata/v1/quotes")
            {
                var result = new JsonObject();
                foreach (var symbol in query["symbols"].Split(','))
                {
                    if (Quotes.TryGetValue(symbol, out var quote)) { result[symbol] = JsonNode.Parse(quote.ToJsonString()); }
                }
                return Json(result);
            }
            if (path == "/marketdata/v1/pricehistory")
            {
                return History.TryGetValue(query["symbol"], out var history) ? Json(history) : Json(new JsonObject { ["candles"] = new JsonArray(), ["empty"] = true });
            }
            if (path == "/marketdata/v1/chains")
            {
                return Chains.TryGetValue(query["symbol"], out var chain) ? Json(chain) : Json(new JsonObject { ["symbol"] = query["symbol"], ["status"] = "FAILED" });
            }
            if (path == "/marketdata/v1/instruments") { return Json(new JsonObject { ["instruments"] = JsonNode.Parse(Fundamentals.ToJsonString()) }); }
            if (path == $"/trader/v1/accounts/{AccountHash}/orders")
            {
                if (request.Method == HttpMethod.Post)
                {
                    var response = new HttpResponseMessage(PlaceOrderStatus);
                    if (PlaceOrderStatus == HttpStatusCode.Created)
                    {
                        var id = NextOrderId++;
                        var placed = JsonNode.Parse(request.Content.ReadAsStringAsync().Result).AsObject();
                        placed["orderId"] = id;
                        placed["status"] = "WORKING";
                        OrdersById[id.ToString()] = placed;
                        response.Headers.Location = new Uri($"https://api.schwabapi.com/trader/v1/accounts/{AccountHash}/orders/{id}");
                    }
                    return response;
                }
                return Json(Orders);
            }
            if (path.StartsWith($"/trader/v1/accounts/{AccountHash}/orders/"))
            {
                return OrdersById.TryGetValue(path.Split('/').Last(), out var order) ? Json(order) : new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            if (path == $"/trader/v1/accounts/{AccountHash}/transactions") { return Json(new JsonArray()); }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Json(JsonNode node) => FakeHttpHandler.Json(node.ToJsonString());

        /// <summary>A SchwabService wired to this fake with rate limiting off.</summary>
        public (SchwabService service, LocalJobCancellation cancellation, CapturingLoggerProvider logs) CreateService(string accessToken = "token", string configuredAccount = AccountNumber)
        {
            var cancellation = new LocalJobCancellation(CancellationToken.None);
            var loggerFactory = CapturingLoggerProvider.CreateFactory(out var logs);
            var rateLimiter = new RateLimiter(cancellation, new TestHostEnvironment()) { SchwabIntervalMilliseconds = 0 };
            var service = new SchwabService(new StaticTokenService(accessToken), loggerFactory.CreateLogger<SchwabService>(), cancellation, rateLimiter,
                new FakeHttpClientFactory(Http), TestConfig.Create(("SchwabAccountNumber", configuredAccount)));
            return (service, cancellation, logs);
        }

        private sealed class StaticTokenService : ISchwabAccessTokenService
        {
            private readonly string _token;
            public StaticTokenService(string token) => _token = token;
            public Task<string> GetAccessToken() => Task.FromResult(_token);
        }
    }
}
