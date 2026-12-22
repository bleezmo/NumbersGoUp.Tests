using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NumbersGoUp.Local;
using NumbersGoUp.Models;
using NumbersGoUp.Services;
using NumbersGoUpBase.JsonModels;
using System.Text.Json;
using System.Text.Json.Nodes;
using static NumbersGoUp.Tests.OptionChainFixtures;

namespace NumbersGoUp.Tests
{
    /// <summary>SchwabService.GetOptionChain: the request and reading Schwab's response.</summary>
    public class SchwabServiceOptionChainTests
    {
        private static readonly DateTime June17 = new(2027, 6, 17);

        [Fact]
        public async Task RequestsCallsAndPutsForTheDateRange()
        {
            var api = new FakeSchwabApi();
            var (service, _, _) = api.CreateService();

            await service.GetOptionChain("BRK/B", new DateTime(2027, 6, 16), new DateTime(2027, 9, 16), 10);

            var request = Assert.Single(api.RequestsTo("/marketdata/v1/chains"));
            Assert.Equal("?symbol=BRK%2FB&contractType=ALL&strikeCount=10&fromDate=2027-06-16&toDate=2027-09-16", request.Uri.Query);
        }

        [Fact]
        public async Task ReadsEveryContractWithItsExpiration()
        {
            var api = new FakeSchwabApi();
            api.Chains["MSFT"] = Chain("MSFT", 424.55, Strikes("MSFT", June17, 420, 430).Concat(Strikes("MSFT", new DateTime(2027, 7, 16), 420)).ToArray());
            var (service, _, _) = api.CreateService();

            var chain = await service.GetOptionChain("MSFT", June17, June17.AddDays(92), 10);

            Assert.Equal(("MSFT", 424.55), (chain.Symbol, chain.UnderlyingPrice));
            Assert.Equal(6, chain.Contracts.Count);
            Assert.Equal(4, chain.Contracts.Count(c => c.ExpirationDate == June17));
            var call = chain.Contracts.Single(c => c.ExpirationDate == June17 && c.Contract.PutCall == "CALL" && c.Contract.StrikePrice == 420);
            Assert.Equal(("MSFT  270617C00420000", 5.2, 5.4, 19L, 17L, 42L, 3L), (call.Contract.Symbol, call.Contract.Bid!.Value, call.Contract.Ask!.Value, call.Contract.BidSize, call.Contract.AskSize, call.Contract.OpenInterest, call.Contract.TotalVolume));
        }

        [Fact]
        public async Task NoChain_ReturnsNull()
        {
            var (service, _, _) = new FakeSchwabApi().CreateService();

            Assert.Null(await service.GetOptionChain("NOOPT", June17, June17.AddDays(92), 10));
        }

        [Fact]
        public void Parse_SkipsMalformedExpirationKeys()
        {
            var json = Chain("MSFT", 100, Strikes("MSFT", June17, 100));
            json["callExpDateMap"]!["not-a-date"] = new JsonObject { ["100.0"] = new JsonArray() };

            var chain = OptionChain.Parse(json.ToJsonString(), new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

            Assert.Equal(2, chain.Contracts.Count);
        }
    }

    /// <summary>OptionSpreadService against SQLite with a fake broker: nothing here calls Schwab.</summary>
    public sealed class OptionSpreadServiceTests : IDisposable
    {
        private readonly DataTestHarness _h = new(); // Tuesday 2026-12-15 06:15 Pacific
        private readonly OptionSpreadService _service;
        private static readonly DateTime Today = new(2026, 12, 15);
        private static readonly DateTime Target = new(2027, 6, 15);
        private static readonly DateTime June17 = new(2027, 6, 17);
        private static readonly DateTime July16 = new(2027, 7, 16);

        public OptionSpreadServiceTests()
        {
            _service = new OptionSpreadService(_h.Broker, _h.Db, new LocalJobCancellation(CancellationToken.None), CapturingLoggerProvider.CreateFactory(out _logs).CreateLogger<OptionSpreadService>()) { Clock = _h.Clock };
        }

        private readonly CapturingLoggerProvider _logs;

        public void Dispose() => _h.Dispose();

        private void Serve(string symbol, OptionChain chain) => ServeAll(s => s == symbol ? chain : null);

        private void ServeAll(Func<string, OptionChain> chains) => _h.Broker.OptionChains = (s, _, _, _) => chains(s);

        private static OptionChain Parse(JsonObject json) => OptionChain.Parse(json.ToJsonString(), new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

        private OptionSpread[] Spreads()
        {
            using var context = _h.Db.CreateDbContext();
            return context.Set<OptionSpread>().AsNoTracking().OrderBy(s => s.Symbol).ThenBy(s => s.SnapshotDate).ThenBy(s => s.PutCall).ThenBy(s => s.StrikePrice).ToArray();
        }

        [Theory]
        [InlineData("2026-12-15", "2027-06-15")]
        [InlineData("2026-08-31", "2027-02-28")] // no Feb 31st: the last day of February
        [InlineData("2027-01-01", "2027-07-01")]
        public void TargetIsSixMonthsAhead(string today, string target)
        {
            Assert.Equal(DateTime.Parse(target), OptionSpreadService.TargetDate(DateTime.Parse(today)));
        }

        [Fact]
        public async Task RequestsTenStrikesFromSixMonthsOut_ForEveryTicker()
        {
            _h.AddTicker("MSFT");
            _h.AddTicker("AAPL");

            await _service.Run();

            Assert.Equal(new[] { ("AAPL", Target, Target.AddDays(92), 10), ("MSFT", Target, Target.AddDays(92), 10) }, _h.Broker.OptionChainRequests);
        }

        [Fact]
        public async Task SavesTheEarliestExpirationOnOrAfterTheTarget()
        {
            _h.AddTicker("MSFT");
            Serve("MSFT", Parse(Chain("MSFT", 424.55, Strikes("MSFT", July16, 420).Concat(Strikes("MSFT", June17, 420, 430)).ToArray())));

            await _service.Run();

            var spreads = Spreads();
            Assert.Equal(4, spreads.Length);
            Assert.All(spreads, s => Assert.Equal((June17, Today, 424.55), (s.ExpirationDate, s.SnapshotDate, s.UnderlyingPrice)));
            Assert.Equal(new[] { ("CALL", 420.0), ("CALL", 430.0), ("PUT", 420.0), ("PUT", 430.0) }, spreads.Select(s => (s.PutCall, s.StrikePrice)));
        }

        [Fact]
        public async Task StoresTheBidAskSpread()
        {
            _h.AddTicker("MSFT");
            Serve("MSFT", Parse(Chain("MSFT", 424.55, Contract("MSFT", "CALL", June17, 380, 73.45, 76.2))));

            await _service.Run();

            var s = Assert.Single(Spreads());
            Assert.Equal((73.45, 76.2, 2.75), (s.Bid, s.Ask, s.Spread));
            Assert.Equal(2.75 / 74.825 * 100, s.SpreadPercent!.Value, 3);
            Assert.Equal(("MSFT  270617C00380000", 183, 19L, 17L, 3L, 42L), (s.OptionSymbol, s.DaysToExpiration, s.BidSize, s.AskSize, s.TotalVolume, s.OpenInterest));
            Assert.Equal(37.928, s.ImpliedVolatility);
            Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1797455700014).UtcDateTime, s.QuoteTime);
        }

        [Fact]
        public async Task WithoutABidOrAsk_TheSpreadPercentIsEmpty()
        {
            _h.AddTicker("THIN");
            Serve("THIN", Parse(Chain("THIN", 10, Contract("THIN", "CALL", June17, 15, 0, 0.35), Contract("THIN", "PUT", June17, 15, null, null, volatility: -999))));

            await _service.Run();

            var spreads = Spreads();
            Assert.All(spreads, s => Assert.Null(s.SpreadPercent));
            Assert.Equal(0.35, spreads.Single(s => s.PutCall == "CALL").Spread);
            Assert.Null(spreads.Single(s => s.PutCall == "PUT").ImpliedVolatility); // Schwab's -999 means unknown
        }

        [Fact]
        public async Task SkipsNonStandardAndMiniContracts_AndEarlierExpirations()
        {
            _h.AddTicker("MSFT");
            Serve("MSFT", Parse(Chain("MSFT", 100,
                Contract("MSFT", "CALL", June17, 100, 1, 1.1),
                Contract("MSFT", "CALL", June17, 105, 1, 1.1, nonStandard: true),
                Contract("MSFT", "CALL", June17, 110, 1, 1.1, mini: true),
                Contract("MSFT", "CALL", Target.AddDays(-1), 100, 1, 1.1))));

            await _service.Run();

            var s = Assert.Single(Spreads());
            Assert.Equal((June17, 100.0), (s.ExpirationDate, s.StrikePrice));
        }

        [Fact]
        public async Task ARerunTheSameDay_ReplacesTheSnapshot_AndEachDayIsKept()
        {
            _h.AddTicker("MSFT");
            Serve("MSFT", Parse(Chain("MSFT", 100, Contract("MSFT", "CALL", June17, 100, 1.0, 1.2))));
            await _service.Run();
            Serve("MSFT", Parse(Chain("MSFT", 101, Contract("MSFT", "CALL", June17, 100, 1.1, 1.2))));
            await _service.Run();

            var same = Assert.Single(Spreads());
            Assert.Equal((1.1, 101.0), (same.Bid, same.UnderlyingPrice));

            _h.Clock.UtcNow = _h.Clock.UtcNow.AddDays(1);
            await _service.Run();

            Assert.Equal(new[] { Today, Today.AddDays(1) }, Spreads().Select(s => s.SnapshotDate));
        }

        [Fact]
        public async Task TickersWithoutOptions_AndFailures_DontStopTheOthers()
        {
            _h.AddTicker("AAA");
            _h.AddTicker("BAD");
            _h.AddTicker("NOOPT");
            ServeAll(s => s switch
            {
                "AAA" => Parse(Chain("AAA", 50, Contract("AAA", "PUT", June17, 50, 2, 2.2))),
                "BAD" => throw new HttpRequestException("500 Internal Server Error"),
                _ => null
            });

            await _service.Run();

            Assert.Equal(new[] { "AAA" }, Spreads().Select(s => s.Symbol));
            Assert.Contains(_logs.Entries, e => e.Level == LogLevel.Error && e.Message == "Error collecting option spreads for BAD");
            Assert.Contains(_logs.Entries, e => e.Message == "Saved option spreads for 1 tickers (1 without options at that date, 1 failed)");
        }

        [Fact]
        public async Task Cancellation_StopsTheCollection()
        {
            using var stop = new CancellationTokenSource();
            var service = new OptionSpreadService(_h.Broker, _h.Db, new LocalJobCancellation(stop.Token), CapturingLoggerProvider.CreateFactory(out _).CreateLogger<OptionSpreadService>()) { Clock = _h.Clock };
            _h.AddTicker("AAA");
            stop.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(service.Run);
            Assert.Empty(_h.Broker.OptionChainRequests);
        }
    }
}
