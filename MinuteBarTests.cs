using Microsoft.Extensions.Logging;
using NumbersGoUp.Local;
using NumbersGoUp.Models;
using System.Text.Json.Nodes;

namespace NumbersGoUp.Tests
{
    /// <summary>Minute bars: Schwab's request and answer, which bars are kept, and the table. Nothing here calls Schwab.</summary>
    public sealed class MinuteBarTests : IDisposable
    {
        private readonly DataTestHarness _h = new(); // Tuesday 2026-12-15 06:15 Pacific
        private readonly TempDir _dir = new();
        private readonly MinuteBarStore _store;
        private readonly MinuteBarService _service;
        private readonly CapturingLoggerProvider _logs;

        public MinuteBarTests()
        {
            _store = new MinuteBarStore(_dir.File("minute_bars.db"));
            _service = new MinuteBarService(_h.Broker, _h.Db, _store, new LocalJobCancellation(CancellationToken.None), CapturingLoggerProvider.CreateFactory(out _logs).CreateLogger<MinuteBarService>()) { Clock = _h.Clock };
        }

        public void Dispose()
        {
            _h.Dispose();
            _dir.Dispose();
        }

        private static long NewYork(int year, int month, int day, int hour, int minute)
        {
            var time = new DateTime(year, month, day, hour, minute, 0);
            return new DateTimeOffset(time, TimeZoneInfo.FindSystemTimeZoneById("America/New_York").GetUtcOffset(time)).ToUnixTimeMilliseconds();
        }

        private static MinuteBar Bar(string symbol, int minutes, long time, double close = 100) => new()
        {
            Symbol = symbol, Minutes = minutes, BarTimeMilliseconds = time, OpenPrice = 99, HighPrice = close + 1, LowPrice = 98, ClosePrice = close, Volume = 500
        };

        private void AddTicker(string symbol, params DateTime[] days)
        {
            using var context = _h.Db.CreateDbContext();
            var ticker = new Ticker { Symbol = symbol };
            context.Tickers.Add(ticker);
            context.SaveChanges();
            foreach (var day in days)
            {
                var time = new DateTimeOffset(day.Year, day.Month, day.Day, 6, 0, 0, TimeSpan.Zero);
                context.HistoryBars.Add(new HistoryBar { Symbol = symbol, TickerId = ticker.Id, BarDay = time.UtcDateTime, BarDayMilliseconds = time.ToUnixTimeMilliseconds(), OpenPrice = 1, HighPrice = 1, LowPrice = 1, ClosePrice = 1, Volume = 1 });
            }
            context.SaveChanges();
        }

        [Fact]
        public async Task GetMinuteBars_AsksForRegularHours_AndMapsTheCompleteBarsInOrder()
        {
            var api = new FakeSchwabApi();
            JsonObject Candle(double? open, long time) => new() { ["open"] = open, ["high"] = 12, ["low"] = 9, ["close"] = 11, ["volume"] = 700, ["datetime"] = time };
            api.MinuteHistory["BRK/B"] = new JsonObject { ["empty"] = false, ["candles"] = new JsonArray { Candle(10.5, 120_000), Candle(null, 90_000), Candle(10, 60_000) } };
            var (service, _, _) = api.CreateService();
            var from = new DateTimeOffset(2016, 12, 25, 0, 0, 0, TimeSpan.Zero);

            var bars = (await service.GetMinuteBars("BRK/B", 5, from, from.AddYears(10))).ToArray();

            Assert.Equal($"?symbol=BRK%2FB&periodType=day&frequencyType=minute&frequency=5&startDate={from.ToUnixTimeMilliseconds()}&endDate={from.AddYears(10).ToUnixTimeMilliseconds()}&needExtendedHoursData=false",
                Assert.Single(api.RequestsTo("/marketdata/v1/pricehistory")).Uri.Query);
            Assert.Equal(new[] { 60_000L, 120_000L }, bars.Select(b => b.BarTimeMilliseconds));
            var bar = bars[0];
            Assert.Equal(("BRK/B", 5, 10.0, 12.0, 9.0, 11.0, 700L), (bar.Symbol, bar.Minutes, bar.OpenPrice, bar.HighPrice, bar.LowPrice, bar.ClosePrice, bar.Volume));
        }

        [Fact]
        public async Task GetMinuteBars_NoData_IsEmpty()
        {
            var (service, _, _) = new FakeSchwabApi().CreateService();

            Assert.Empty(await service.GetMinuteBars("NONE", 1, DateTimeOffset.UtcNow.AddDays(-5), DateTimeOffset.UtcNow));
        }

        [Theory]
        [InlineData(2026, 12, 14, 9, 29, false)]
        [InlineData(2026, 12, 14, 9, 30, true)]
        [InlineData(2026, 12, 14, 15, 59, true)]
        [InlineData(2026, 12, 14, 16, 0, false)]
        [InlineData(2026, 7, 14, 9, 30, true)]    // summer time
        [InlineData(2026, 7, 14, 9, 29, false)]
        [InlineData(2026, 11, 27, 12, 59, true)]  // the day after Thanksgiving
        [InlineData(2026, 11, 27, 13, 0, false)]
        [InlineData(2026, 11, 20, 13, 0, true)]
        [InlineData(2026, 12, 24, 13, 0, false)]
        [InlineData(2025, 7, 3, 13, 0, false)]
        [InlineData(2026, 12, 25, 10, 0, false)]  // not a market day
        [InlineData(2026, 12, 19, 10, 0, false)]  // Saturday
        public void OnlyRegularHoursOnMarketDays_AreKept(int year, int month, int day, int hour, int minute, bool kept)
        {
            var marketDays = new HashSet<DateTime> { new(2025, 7, 3), new(2026, 7, 14), new(2026, 11, 20), new(2026, 11, 27), new(2026, 12, 14), new(2026, 12, 24) };

            Assert.Equal(kept, MinuteBarService.IsRegularHours(NewYork(year, month, day, hour, minute), marketDays));
        }

        [Fact]
        public async Task Run_SavesBothLengthsForEveryTicker_AskingForTenYears()
        {
            AddTicker("AAPL", new DateTime(2026, 12, 14));
            AddTicker("MSFT", new DateTime(2026, 12, 14));
            _h.Broker.MinuteBars = (symbol, minutes) => new[] { Bar(symbol, minutes, NewYork(2026, 12, 13, 10, 0)), Bar(symbol, minutes, NewYork(2026, 12, 14, 9, 30)), Bar(symbol, minutes, NewYork(2026, 12, 14, 9, 30 + minutes)) };

            await _service.Run();

            Assert.Equal(new[] { ("AAPL", 1), ("AAPL", 5), ("MSFT", 1), ("MSFT", 5) }, _h.Broker.MinuteBarRequests.Select(r => (r.Symbol, r.Minutes)));
            Assert.All(_h.Broker.MinuteBarRequests, r => Assert.Equal(r.To.AddYears(-10), r.From));
            foreach (var minutes in new[] { 1, 5 })
            {
                Assert.Equal(new[] { NewYork(2026, 12, 14, 9, 30), NewYork(2026, 12, 14, 9, 30 + minutes) }, (await _store.Load("MSFT", minutes)).Select(b => b.BarTimeMilliseconds));
            }
        }

        [Fact]
        public async Task Run_OneFailure_DoesNotStopTheRest()
        {
            AddTicker("AAPL", new DateTime(2026, 12, 14));
            AddTicker("MSFT", new DateTime(2026, 12, 14));
            _h.Broker.MinuteBars = (symbol, minutes) => symbol == "AAPL" ? throw new HttpRequestException("down") : new[] { Bar(symbol, minutes, NewYork(2026, 12, 14, 9, 30)) };

            await _service.Run();

            Assert.Empty(await _store.Load("AAPL", 1));
            Assert.Single(await _store.Load("MSFT", 1));
            Assert.Contains(_logs.Entries, e => e.Message.Contains("2 downloads failed"));
        }

        [Fact]
        public async Task RunNew_AsksOnlyFromAWeekBeforeTheLastBar_AndForEverythingOfANewStock()
        {
            AddTicker("AAPL", new DateTime(2026, 12, 11), new DateTime(2026, 12, 14));
            AddTicker("MSFT", new DateTime(2026, 12, 11), new DateTime(2026, 12, 14));
            var friday = NewYork(2026, 12, 11, 15, 55);
            var monday = NewYork(2026, 12, 14, 9, 30);
            await _store.Initialize();
            await _store.Save(new[] { Bar("AAPL", 1, friday), Bar("AAPL", 5, friday) });
            _h.Broker.MinuteBars = (symbol, minutes) => new[] { Bar(symbol, minutes, friday, 100.1), Bar(symbol, minutes, monday, 120) };

            await _service.RunNew();

            Assert.Equal(4, _h.Broker.MinuteBarRequests.Count);
            foreach (var request in _h.Broker.MinuteBarRequests)
            {
                Assert.Equal(request.Symbol == "AAPL" ? DateTimeOffset.FromUnixTimeMilliseconds(friday).AddDays(-7) : request.To.AddYears(-10), request.From);
                Assert.Equal(new[] { (friday, 100.1), (monday, 120.0) }, (await _store.Load(request.Symbol, request.Minutes)).Select(b => (b.BarTimeMilliseconds, b.ClosePrice)));
            }
            Assert.Contains(_logs.Entries, e => e.Message.StartsWith("Saved 6 minute bars for 2 tickers")); // the bars already stored aren't counted
        }

        [Fact]
        public async Task RunNew_AfterASplit_DownloadsTheStocksWholeHistoryAgain()
        {
            AddTicker("AAPL", new DateTime(2026, 11, 20), new DateTime(2026, 12, 11), new DateTime(2026, 12, 14));
            var old = NewYork(2026, 11, 20, 10, 0);
            var friday = NewYork(2026, 12, 11, 15, 55);
            await _store.Initialize();
            foreach (var minutes in MinuteBarService.BarLengths) { await _store.Save(new[] { Bar("AAPL", minutes, old, 200), Bar("AAPL", minutes, friday, 200) }); }
            _h.Broker.MinuteBars = (symbol, minutes) => new[] { Bar(symbol, minutes, old, 100), Bar(symbol, minutes, friday, 100), Bar(symbol, minutes, NewYork(2026, 12, 14, 9, 30), 101) };

            await _service.RunNew();

            Assert.Equal(4, _h.Broker.MinuteBarRequests.Count);
            Assert.Equal(2, _h.Broker.MinuteBarRequests.Count(r => r.From == r.To.AddYears(-10)));
            Assert.Equal(new[] { 100.0, 100.0, 101.0 }, (await _store.Load("AAPL", 1)).Select(b => b.ClosePrice));
        }

        [Theory]
        [InlineData(new[] { 100.0, 100, 100 }, new[] { 100.0, 100, 100 }, false)]
        [InlineData(new[] { 100.0, 100, 100 }, new[] { 100.3, 100, 100.2 }, false)] // small corrections
        [InlineData(new[] { 100.0, 100, 100 }, new[] { 100.0, 150, 100 }, false)]   // one corrected bar
        [InlineData(new[] { 100.0, 100, 100 }, new[] { 50.0, 50, 50 }, true)]
        [InlineData(new[] { 100.0, 100, 100 }, new[] { 1000.0, 1000, 1000 }, true)]
        [InlineData(new double[0], new[] { 50.0 }, false)]
        public void PricesChanged_NoticesAdjustedHistories(double[] stored, double[] downloaded, bool changed)
        {
            static IEnumerable<MinuteBar> Bars(double[] closes) => closes.Select((close, i) => Bar("AAPL", 1, i * 60_000L, close));

            Assert.Equal(changed, MinuteBarService.PricesChanged(Bars(stored), Bars(downloaded)));
        }

        [Fact]
        public async Task ManyFailuresInARow_StopTheDownload()
        {
            foreach (var symbol in new[] { "AAPL", "MSFT", "NVDA", "ORCL" }) { AddTicker(symbol, new DateTime(2026, 12, 14)); }
            _h.Broker.MinuteBars = (_, _) => throw new HttpRequestException("down");

            await Assert.ThrowsAsync<InvalidOperationException>(() => _service.RunNew());

            Assert.Equal(5, _h.Broker.MinuteBarRequests.Count);
        }

        [Fact]
        public async Task SavingAgain_ReplacesTheSameBar_AndKeepsOlderOnes()
        {
            await _store.Initialize();
            await _store.Save(new[] { Bar("MSFT", 1, 1000, 50), Bar("MSFT", 1, 2000, 60), Bar("MSFT", 5, 2000, 70) });
            await _store.Initialize();

            await _store.Save(new[] { Bar("MSFT", 1, 2000, 61), Bar("MSFT", 1, 3000, 62) });

            Assert.Equal(new[] { (1000L, 50.0), (2000L, 61.0), (3000L, 62.0) }, (await _store.Load("MSFT", 1)).Select(b => (b.BarTimeMilliseconds, b.ClosePrice)));
            var kept = Assert.Single(await _store.Load("MSFT", 5));
            Assert.Equal((70.0, 71.0, 98.0, 99.0, 500L), (kept.ClosePrice, kept.HighPrice, kept.LowPrice, kept.OpenPrice, kept.Volume));
        }
    }
}
