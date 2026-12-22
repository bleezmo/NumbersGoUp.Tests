using Microsoft.Extensions.Logging;
using System.Text.Json.Nodes;

namespace NumbersGoUp.Tests
{
    /// <summary>SchwabService: price history, quotes, positions, fundamentals and account history.</summary>
    public class SchwabServiceMarketDataTests
    {
        private static JsonObject Candle(double? open, double close, long datetime, long volume = 1000) =>
            new() { ["open"] = open, ["close"] = close, ["high"] = close + 1, ["low"] = close - 1, ["volume"] = volume, ["datetime"] = datetime };

        private static readonly long Day1 = new DateTimeOffset(2026, 12, 14, 6, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        private static readonly long Day2 = new DateTimeOffset(2026, 12, 15, 6, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();

        [Fact]
        public async Task GetBarHistoryDay_RequestsDailyHistoryFromDate()
        {
            var api = new FakeSchwabApi();
            var (service, _, _) = api.CreateService();
            var from = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

            await service.GetBarHistoryDay("MSFT", from);

            var request = Assert.Single(api.RequestsTo("/marketdata/v1/pricehistory"));
            Assert.Equal($"?symbol=MSFT&periodType=year&period=5&frequencyType=daily&startDate={new DateTimeOffset(from).ToUnixTimeMilliseconds()}", request.Uri.Query);
        }

        [Fact]
        public async Task GetBarHistoryDay_MapsCandlesInOrderAndSkipsIncompleteOnes()
        {
            var api = new FakeSchwabApi();
            api.History["MSFT"] = new JsonObject
            {
                ["symbol"] = "MSFT",
                ["empty"] = false,
                ["candles"] = new JsonArray { Candle(101, 102, Day2, 2000), Candle(null, 99, Day2 + 1), Candle(100, 101, Day1, 1500) }
            };
            var (service, _, _) = api.CreateService();

            var bars = (await service.GetBarHistoryDay("MSFT", DateTime.UtcNow.AddDays(-30))).ToArray();

            Assert.Equal(2, bars.Length);
            Assert.Equal(new[] { Day1, Day2 }, bars.Select(b => b.BarDayMilliseconds));
            var bar = bars[1];
            Assert.Equal(("MSFT", 101.0, 102.0, 103.0, 101.0, 2000L), (bar.Symbol, bar.OpenPrice, bar.ClosePrice, bar.HighPrice, bar.LowPrice, bar.Volume));
            Assert.Equal(new DateTime(2026, 12, 15, 6, 0, 0, DateTimeKind.Utc), bar.BarDay);
            Assert.Equal(DateTimeKind.Utc, bar.BarDay.Kind);
        }

        [Fact]
        public async Task GetBarHistoryDay_ReturnsEmptyWhenSchwabHasNoData()
        {
            var (service, _, _) = new FakeSchwabApi().CreateService();

            Assert.Empty(await service.GetBarHistoryDay("NONE", DateTime.UtcNow.AddDays(-5)));
        }

        [Fact]
        public async Task GetLastTrade_MapsQuote()
        {
            var api = new FakeSchwabApi();
            api.Quotes["MSFT"] = FakeSchwabApi.Quote(412.5, Day2, lastSize: 300);
            var (service, _, _) = api.CreateService();

            var quote = await service.GetLastTrade("MSFT");

            Assert.Equal(("MSFT", 412.5, 300L, Day2), (quote.Symbol, quote.Price, quote.Size, quote.TradeTimeMilliseconds));
            Assert.Equal(new DateTime(2026, 12, 15, 6, 0, 0, DateTimeKind.Utc), quote.TradeTime);
            Assert.Equal("?symbols=MSFT&fields=quote&indicative=false", Assert.Single(api.RequestsTo("/marketdata/v1/quotes")).Uri.Query);
        }

        [Fact]
        public async Task GetLastTrade_ReturnsNullForIncompleteQuote()
        {
            var api = new FakeSchwabApi();
            api.Quotes["HALT"] = FakeSchwabApi.Quote(lastPrice: null);
            var (service, _, _) = api.CreateService();

            Assert.Null(await service.GetLastTrade("HALT"));
        }

        [Fact]
        public async Task GetLastTrade_ReturnsNullWhenSchwabOmitsTheSymbol()
        {
            // Previously threw NullReferenceException, e.g. for a delisted or renamed symbol.
            var (service, _, logs) = new FakeSchwabApi().CreateService();

            Assert.Null(await service.GetLastTrade("GONE"));
            Assert.Contains(logs.Entries, e => e.Level == LogLevel.Warning && e.Message == "No usable quote returned for GONE");
        }

        [Fact]
        public async Task GetLastTrades_SkipsSymbolsSchwabOmits()
        {
            var api = new FakeSchwabApi();
            api.Quotes["MSFT"] = FakeSchwabApi.Quote(400);
            var (service, _, logs) = api.CreateService();

            var quotes = await service.GetLastTrades(new[] { "GONE", "MSFT" });

            Assert.Equal("MSFT", Assert.Single(quotes).Symbol);
            Assert.Contains(logs.Entries, e => e.Level == LogLevel.Warning && e.Message == "No usable quote returned for GONE");
        }

        [Fact]
        public async Task GetPositions_HeldSymbolWithoutQuote_FallsBackToSchwabMarketValue()
        {
            // Previously a held symbol missing from the quotes response crashed GetPositions, and with it the whole trade run.
            var api = new FakeSchwabApi();
            api.Positions.Add(FakeSchwabApi.Position("GONE", averagePrice: 100, quantity: 10, marketValue: 900));
            api.Positions.Add(FakeSchwabApi.Position("MSFT", averagePrice: 100, quantity: 1));
            api.Quotes["MSFT"] = FakeSchwabApi.Quote(110);
            var (service, _, _) = api.CreateService();

            var positions = (await service.GetPositions()).ToDictionary(p => p.Symbol);

            var gone = positions["GONE"];
            Assert.Equal((900.0, -100.0, -0.1), (gone.MarketValue.Value, gone.UnrealizedProfitLoss.Value, gone.UnrealizedProfitLossPercent.Value));
            Assert.Null(gone.AssetLastPrice);
            Assert.Null(gone.AssetCurrentPrice);
            Assert.Equal(110.0, positions["MSFT"].MarketValue); // other positions still priced from quotes
        }

        [Fact]
        public async Task GetPositions_WithNeitherQuoteNorMarketValue_LeavesValueUnknown()
        {
            // An incomplete quote (e.g. a halted stock) used to throw InvalidOperationException.
            var api = new FakeSchwabApi();
            api.Positions.Add(FakeSchwabApi.Position("HALT", averagePrice: 50, quantity: 2));
            api.Quotes["HALT"] = FakeSchwabApi.Quote(lastPrice: null);
            var (service, _, _) = api.CreateService();

            var position = Assert.Single(await service.GetPositions());

            // The rebalancer only acts on positions with a market value, so this one is left alone.
            Assert.Equal((100.0, 2.0), (position.CostBasis, position.Quantity));
            Assert.Null(position.MarketValue);
            Assert.Null(position.UnrealizedProfitLoss);
            Assert.Null(position.UnrealizedProfitLossPercent);
        }

        [Fact]
        public async Task GetPositions_WithNoPositions_DoesNotRequestQuotes()
        {
            var api = new FakeSchwabApi();
            var (service, _, _) = api.CreateService();

            Assert.Empty(await service.GetPositions());
            Assert.Empty(api.RequestsTo("/marketdata/v1/quotes"));
        }

        [Fact]
        public async Task GetPositions_ReturnsTheSameObjectsOnEachEnumeration()
        {
            var api = new FakeSchwabApi();
            api.Positions.Add(FakeSchwabApi.Position("MSFT", 100, 1, 110));
            api.Quotes["MSFT"] = FakeSchwabApi.Quote(110);
            var (service, _, _) = api.CreateService();

            var positions = await service.GetPositions();

            Assert.Same(positions.First(), positions.First());
        }

        [Fact]
        public async Task GetLastTrades_FetchesAllSymbolsInOneCallAndSkipsIncompleteQuotes()
        {
            var api = new FakeSchwabApi();
            api.Quotes["MSFT"] = FakeSchwabApi.Quote(400);
            api.Quotes["AAPL"] = FakeSchwabApi.Quote(200);
            api.Quotes["HALT"] = FakeSchwabApi.Quote(10, tradeTime: null);
            var (service, _, _) = api.CreateService();

            var quotes = (await service.GetLastTrades(new[] { "MSFT", "AAPL", "HALT" })).ToArray();

            Assert.Equal(new[] { ("MSFT", 400.0), ("AAPL", 200.0) }, quotes.Select(q => (q.Symbol, q.Price)));
            Assert.Contains("symbols=MSFT,AAPL,HALT", Assert.Single(api.RequestsTo("/marketdata/v1/quotes")).Uri.Query);
        }

        [Fact]
        public async Task GetPositions_ComputesValuesFromAccountAndQuotes()
        {
            var api = new FakeSchwabApi();
            api.Positions.Add(FakeSchwabApi.Position("MSFT", averagePrice: 100, quantity: 10, marketValue: 1200));
            api.Positions.Add(FakeSchwabApi.Position("AAPL", averagePrice: 50, quantity: 4)); // no market value from Schwab
            api.Quotes["MSFT"] = FakeSchwabApi.Quote(120);
            api.Quotes["AAPL"] = FakeSchwabApi.Quote(40);
            var (service, _, _) = api.CreateService();

            var positions = (await service.GetPositions()).ToDictionary(p => p.Symbol);

            var msft = positions["MSFT"];
            Assert.Equal((10.0, 100.0, 1000.0, 1200.0, 200.0, 0.2, 120.0), (msft.Quantity, msft.AverageEntryPrice.Value, msft.CostBasis, msft.MarketValue.Value, msft.UnrealizedProfitLoss.Value, msft.UnrealizedProfitLossPercent.Value, msft.AssetLastPrice.Value));
            var aapl = positions["AAPL"];
            Assert.Equal(160.0, aapl.MarketValue); // quote price x quantity
            Assert.Equal(-40.0, aapl.UnrealizedProfitLoss);
            Assert.Equal(-0.2, aapl.UnrealizedProfitLossPercent.Value, 10);
        }

        [Fact]
        public async Task GetPosition_FindsBySymbol()
        {
            var api = new FakeSchwabApi();
            api.Positions.Add(FakeSchwabApi.Position("MSFT", 100, 10, 1200));
            api.Quotes["MSFT"] = FakeSchwabApi.Quote(120);
            var (service, _, _) = api.CreateService();

            Assert.Equal(10, (await service.GetPosition("MSFT")).Quantity);
            Assert.Null(await service.GetPosition("NONE"));
        }

        [Fact]
        public async Task GetPositions_WithInvalidPosition_ShutsDownRatherThanTradeOnBadData()
        {
            var api = new FakeSchwabApi();
            api.Positions.Add(FakeSchwabApi.Position("MSFT", averagePrice: null, quantity: 10));
            var (service, cancellation, logs) = api.CreateService();

            Assert.Null(await service.GetPositions());

            Assert.True(cancellation.IsCancellationRequested);
            Assert.Contains(logs.Entries, e => e.Level == LogLevel.Error && e.Message.StartsWith("Invalid position found"));
            Assert.Empty(api.RequestsTo("/marketdata/v1/quotes"));
        }

        [Fact]
        public async Task GetFinancials_ComputesEbitFromEpsAndShares()
        {
            var api = new FakeSchwabApi();
            api.Fundamentals.Add(new JsonObject { ["symbol"] = "MSFT", ["fundamental"] = new JsonObject { ["symbol"] = "MSFT", ["epsTTM"] = 12.5, ["sharesOutstanding"] = 1000 } });
            var (service, _, _) = api.CreateService();

            var financials = await service.GetFinancials("MSFT");

            Assert.Equal((12.5, 12_500.0), (financials.EPS.Value, financials.EBIT.Value));
            Assert.Equal("?symbol=MSFT&projection=fundamental", Assert.Single(api.RequestsTo("/marketdata/v1/instruments")).Uri.Query);
        }

        [Fact]
        public async Task GetSchwabFinancials_FetchesAllSymbolsInOneCall()
        {
            var api = new FakeSchwabApi();
            foreach (var (symbol, pe) in new[] { ("MSFT", 30.0), ("AAPL", 25.0) })
            {
                api.Fundamentals.Add(new JsonObject { ["symbol"] = symbol, ["fundamental"] = new JsonObject { ["symbol"] = symbol, ["peRatio"] = pe, ["marketCap"] = 1e9 } });
            }
            var (service, _, _) = api.CreateService();

            var fundamentals = (await service.GetSchwabFinancials(new[] { "MSFT", "AAPL" })).ToArray();

            Assert.Equal(new[] { ("MSFT", 30.0), ("AAPL", 25.0) }, fundamentals.Select(f => (f.Symbol, f.PeRatio)));
            Assert.Equal("?symbol=MSFT,AAPL&projection=fundamental", Uri.UnescapeDataString(Assert.Single(api.RequestsTo("/marketdata/v1/instruments")).Uri.Query));
        }

        [Fact]
        public async Task GetAccountHistory_QueriesLastMonthOfTradesAndDividends()
        {
            var api = new FakeSchwabApi();
            var (service, _, _) = api.CreateService();

            var (trades, dividends) = await service.GetAccountHistory();

            // Not implemented beyond the request yet.
            Assert.Null(trades);
            Assert.Equal(0, dividends);
            var query = System.Web.HttpUtility.ParseQueryString(Assert.Single(api.RequestsTo("/trader/v1/accounts/HASH/transactions")).Uri.Query);
            Assert.Equal("TRADE,DIVIDEND_OR_INTEREST", query["types"]);
            var start = DateTime.Parse(query["startDate"], null, System.Globalization.DateTimeStyles.AdjustToUniversal);
            var end = DateTime.Parse(query["endDate"], null, System.Globalization.DateTimeStyles.AdjustToUniversal);
            Assert.InRange((end - start).TotalDays, 28, 31);
        }

        [Fact]
        public async Task MarketData_ErrorsSurfaceAsHttpRequestException()
        {
            var api = new FakeSchwabApi();
            api.FailingPaths.Add("/marketdata/v1/pricehistory");
            var (service, _, _) = api.CreateService();

            await Assert.ThrowsAsync<HttpRequestException>(() => service.GetBarHistoryDay("MSFT", DateTime.UtcNow));
        }
    }
}
