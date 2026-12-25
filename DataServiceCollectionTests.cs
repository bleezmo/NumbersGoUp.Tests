using Microsoft.Extensions.Logging;

namespace NumbersGoUp.Tests
{
    /// <summary>DataService price-history collection: first load, daily top-ups, stock splits and gaps.</summary>
    public class DataServiceCollectionTests
    {
        [Fact]
        public async Task EmptyHistory_CollectsTheLookbackPeriod()
        {
            using var h = new DataTestHarness();
            var ticker = h.AddTicker("MSFT");

            await h.Data.Run();

            var bars = h.Bars("MSFT");
            Assert.Equal(h.TradingDays().Count, bars.Length);
            Assert.All(bars, b => Assert.Equal(ticker.Id, b.TickerId));
            Assert.Equal(h.LastMarketDay.AddHours(6), bars.Last().BarDay);
            Assert.Equal(h.LookbackStart, Assert.Single(h.Broker.HistoryRequests).From);
        }

        [Theory]
        [InlineData(true)]  // Schwab returns the start day again (UTC machine)
        [InlineData(false)] // it doesn't (Pacific machine)
        public async Task ExistingHistory_IsToppedUpFromTheLastStoredBarWithoutDuplicates(bool includeStartDay)
        {
            using var h = new DataTestHarness { IncludeStartDay = includeStartDay };
            var ticker = h.AddTicker("MSFT");
            var days = h.TradingDays();
            h.Store(ticker, days.Take(days.Count - 3).Select(d => h.Bar("MSFT", d, 100)));

            await h.Data.Run();

            var bars = h.Bars("MSFT");
            Assert.Equal(days, bars.Select(b => b.BarDay));
            Assert.Equal(days[^4].AddDays(-60), Assert.Single(h.Broker.HistoryRequests).From); // goes back 60 days to compare prices
        }

        [Theory]
        [InlineData(5, 6)] // saved by an evening run, then sent again the next morning
        [InlineData(6, 5)]
        [InlineData(4, 7)]
        public async Task DaySentAgainWithADifferentTime_IsNotStoredTwice(int storedHour, int sentHour)
        {
            // Schwab changes the time on a day's bar: 05:00 in the evening, 06:00 the next morning. Previously the second one
            // counted as a new day, which distorted every average for the next 120 days.
            using var h = new DataTestHarness();
            var ticker = h.AddTicker("MSFT");
            var days = h.TradingDays();
            h.Store(ticker, days.Take(days.Count - 2).Select(d => h.Bar("MSFT", d.Date.AddHours(storedHour), 100)));
            var serve = h.Broker.History;
            h.Broker.History = (symbol, from) => serve(symbol, from).Select(b => h.Bar(symbol, b.BarDay.Date.AddHours(sentHour), b.ClosePrice)).ToList();

            await h.Data.Run();

            var bars = h.Bars("MSFT");
            Assert.Equal(days.Select(d => d.Date), bars.Select(b => b.BarDay.Date));
            Assert.Equal(storedHour, bars[^3].BarDay.Hour); // the stored bar stays; only the two new days are added
            Assert.Equal(new[] { sentHour, sentHour }, bars[^2..].Select(b => b.BarDay.Hour));
        }

        [Fact]
        public async Task DaySentTwiceInOneAnswer_IsStoredOnce()
        {
            using var h = new DataTestHarness();
            h.AddTicker("MSFT");
            var serve = h.Broker.History;
            h.Broker.History = (symbol, from) => serve(symbol, from).SelectMany(b => new[] { h.Bar(symbol, b.BarDay.Date.AddHours(5), b.ClosePrice), b }).ToList();

            await h.Data.Run();

            Assert.Equal(h.TradingDays().Select(d => d.Date), h.Bars("MSFT").Select(b => b.BarDay.Date));
        }

        [Fact]
        public async Task ChangedPrices_AreFoundWhenDaysAreSentWithADifferentTime()
        {
            using var h = new DataTestHarness();
            var ticker = h.AddTicker("SPLIT");
            var days = h.TradingDays();
            h.Store(ticker, days.Take(days.Count - 1).Select(d => h.Bar("SPLIT", d.Date.AddHours(5), 300)));
            h.Prices["SPLIT"] = _ => 100;

            await h.Data.Run();

            Assert.True(h.Logged(LogLevel.Warning, "Schwab changed the past prices of SPLIT"));
            Assert.Equal(days.Count, h.Bars("SPLIT").Length);
            Assert.All(h.Bars("SPLIT"), b => Assert.Equal(100, b.ClosePrice));
        }

        [Fact]
        public async Task TodaysUnfinishedBar_IsNotStored()
        {
            // A run during market hours: Schwab includes today's in-progress bar.
            using var h = new DataTestHarness { TodayBarPrice = 123 };
            h.AddTicker("MSFT");

            await h.Data.Run();

            var bars = h.Bars("MSFT");
            Assert.Equal(h.LastMarketDay.AddHours(6), bars.Last().BarDay);
            Assert.DoesNotContain(bars, b => b.ClosePrice == 123);
        }

        [Fact]
        public async Task TodaysBar_IsStoredWithItsFinalValuesOnTheNextRun()
        {
            // Previously a partial bar stored mid-day counted as up to date and was never replaced.
            // Monday 11:00 Pacific, during the session: the last completed session is Friday.
            var monday = new DateTimeOffset(2026, 12, 14, 11, 0, 0, TimeSpan.FromHours(-8));
            using var h = new DataTestHarness(monday) { TodayBarPrice = 123 };
            h.AddTicker("MSFT");
            await h.Data.Run();
            Assert.DoesNotContain(h.Bars("MSFT"), b => b.ClosePrice == 123);

            // Tuesday before the open (not Wednesday, which reloads the ticker list): Monday is now the last
            // completed session, with a final close of 125.
            h.Clock.UtcNow = DataTestHarness.Tuesday.ToUniversalTime();
            h.Broker.LastMarketDay = new NumbersGoUp.Models.MarketDay { TradingTimeOpen = monday.Date.AddHours(6.5) };
            h.TodayBarPrice = null;
            var days = h.TradingDays();
            h.Prices["MSFT"] = i => i == days.Count - 1 ? 125 : 100;
            await h.Data.Run();

            var last = h.Bars("MSFT").Last();
            Assert.Equal((monday.Date.AddHours(6), 125.0), (last.BarDay, last.ClosePrice));
        }

        [Fact]
        public async Task UpToDateHistory_IsNotRequested()
        {
            using var h = new DataTestHarness();
            var ticker = h.AddTicker("MSFT");
            h.Store(ticker, h.TradingDays().Select(d => h.Bar("MSFT", d, 100)));

            await h.Data.Run();

            Assert.Empty(h.Broker.HistoryRequests);
        }

        [Fact]
        public async Task ChangedPastPrices_ReplaceTheWholeHistory()
        {
            using var h = new DataTestHarness();
            var ticker = h.AddTicker("SPLIT");
            var days = h.TradingDays();
            h.Store(ticker, days.Take(days.Count - 3).Select(d => h.Bar("SPLIT", d, 300)));
            h.Prices["SPLIT"] = _ => 100; // Schwab now reports split-adjusted prices for the whole history

            await h.Data.Run();

            Assert.True(h.Logged(LogLevel.Warning, "Schwab changed the past prices of SPLIT"));
            var bars = h.Bars("SPLIT");
            Assert.Equal(days.Count, bars.Length);
            Assert.All(bars, b => Assert.Equal(100, b.ClosePrice));
            Assert.Equal(new[] { days[^4].AddDays(-60), h.LookbackStart }, h.Broker.HistoryRequests.Select(r => r.From));
        }

        [Theory]
        [InlineData(0.15, 2)] // a spin-off that Schwab restated a day after two new days were stored, as with CTVA
        [InlineData(0.97, 20)] // a special dividend, as with COST
        [InlineData(0.99, 1)]
        public async Task PricesRestatedAfterTheChangeWasStored_AreReplaced(double factor, int daysSince)
        {
            using var h = new DataTestHarness();
            var ticker = h.AddTicker("SPIN");
            var days = h.TradingDays();
            var change = days.Count - 1 - daysSince;
            h.Store(ticker, days.Take(days.Count - 1).Select((d, i) => h.Bar("SPIN", d, i < change ? 100 : 100 * factor)));
            h.Prices["SPIN"] = _ => 100 * factor;

            await h.Data.Run();

            Assert.True(h.Logged(LogLevel.Warning, "Schwab changed the past prices of SPIN"));
            Assert.Equal(days, h.Bars("SPIN").Select(b => b.BarDay));
            Assert.All(h.Bars("SPIN"), b => Assert.Equal(100 * factor, b.ClosePrice));
            await using var context = h.Db.CreateDbContext();
            Assert.Equal(days.Count - 119, context.BarMetrics.Count(m => m.Symbol == "SPIN")); // recalculated from the new prices
            Assert.All(context.BarMetrics.Where(m => m.Symbol == "SPIN"), m => Assert.Equal(0, m.ProfitLossPerc, 6));
        }

        [Fact]
        public async Task TinyDifferences_AreNotAChange()
        {
            using var h = new DataTestHarness();
            var ticker = h.AddTicker("MSFT");
            var days = h.TradingDays();
            h.Store(ticker, days.Take(days.Count - 1).Select(d => h.Bar("MSFT", d, 100.4)));

            await h.Data.Run();

            Assert.Equal(new[] { 100.4, 100.0 }, h.Bars("MSFT").Select(b => b.ClosePrice).Distinct());
            Assert.Single(h.Broker.HistoryRequests);
        }

        [Theory]
        [InlineData(true)]  // the full history can't be fetched
        [InlineData(false)] // or comes back mostly missing
        public async Task ChangedPrices_WithoutAFullHistory_KeepTheStoredOne(bool fails)
        {
            using var h = new DataTestHarness();
            var ticker = h.AddTicker("SPLIT");
            var days = h.TradingDays();
            h.Store(ticker, days.Take(days.Count - 1).Select(d => h.Bar("SPLIT", d, 300)));
            h.Prices["SPLIT"] = _ => 100;
            var serve = h.Broker.History;
            h.Broker.History = (symbol, from) => from > h.LookbackStart ? serve(symbol, from) : fails ? throw new HttpRequestException("down") : serve(symbol, days[^20]);

            await h.Data.Run();

            Assert.Equal(days.Count - 1, h.Bars("SPLIT").Count(b => b.ClosePrice == 300));
            Assert.Contains(h.Logs.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("SPLIT"));
        }

        [Fact]
        public async Task ChangeOlderThanTheDailyCheck_IsFoundWhenCheckingAllHistory()
        {
            using var h = new DataTestHarness();
            var spin = h.AddTicker("SPIN");
            var same = h.AddTicker("MSFT");
            var days = h.TradingDays();
            h.Store(spin, days.Select((d, i) => h.Bar("SPIN", d, i < 100 ? 200 : 100)));
            h.Store(same, days.Select(d => h.Bar("MSFT", d, 100)));

            await h.Data.Run();
            Assert.Empty(h.Broker.HistoryRequests); // up to date

            h.Data.CheckAllHistory = symbol => symbol == "MSFT";
            await h.Data.Run();
            Assert.Equal("MSFT", Assert.Single(h.Broker.HistoryRequests).Symbol);
            Assert.Contains(h.Bars("SPIN"), b => b.ClosePrice == 200);

            h.Data.CheckAllHistory = _ => true;
            await h.Data.Run();

            Assert.All(h.Bars("SPIN"), b => Assert.Equal(100, b.ClosePrice));
            Assert.Equal(days, h.Bars("SPIN").Select(b => b.BarDay));
            Assert.Equal(days, h.Bars("MSFT").Select(b => b.BarDay));
            Assert.Single(h.Logs.Entries, e => e.Message.Contains("Schwab changed the past prices"));
        }

        [Fact]
        public async Task ChangeOlderThanSixtyDays_IsLeftToTheFullCheck()
        {
            // The daily collection only compares the last 60 days, so RUN_TYPE=checkprices is needed for older ones.
            using var h = new DataTestHarness();
            var ticker = h.AddTicker("OLD");
            var days = h.TradingDays();
            var cutoff = days[^2].AddDays(-61);
            h.Store(ticker, days.Take(days.Count - 1).Select(d => h.Bar("OLD", d, d < cutoff ? 200 : 100)));

            await h.Data.Run();

            Assert.False(h.Logged(LogLevel.Warning, "Schwab changed the past prices"));
            Assert.Equal(days, h.Bars("OLD").Select(b => b.BarDay));
            Assert.Contains(h.Bars("OLD"), b => b.ClosePrice == 200);
        }

        [Fact]
        public async Task SeveralChangesAtDifferentTimes_AreAllReplaced_WithoutTouchingOtherStocks()
        {
            // E.g. PCAR: a split and yearly special dividends, each changing everything before it.
            using var h = new DataTestHarness();
            var ticker = h.AddTicker("MANY");
            var other = h.AddTicker("MSFT");
            var days = h.TradingDays();
            h.Store(ticker, days.Take(days.Count - 1).Select((d, i) => h.Bar("MANY", d, i < 80 ? 155 : i < days.Count - 5 ? 102 : 100)));
            h.Store(other, days.Take(days.Count - 1).Select(d => h.Bar("MSFT", d, 100)));
            var otherIds = h.Bars("MSFT").Select(b => b.Id).ToArray();

            await h.Data.Run();

            Assert.Equal(days, h.Bars("MANY").Select(b => b.BarDay));
            Assert.All(h.Bars("MANY"), b => Assert.Equal(100, b.ClosePrice));
            Assert.Equal(otherIds, h.Bars("MSFT").Take(otherIds.Length).Select(b => b.Id));
            Assert.Single(h.Logs.Entries, e => e.Message.Contains("Schwab changed the past prices"));
        }

        [Fact]
        public async Task AfterAReplacement_TheNextRunChangesNothing()
        {
            using var h = new DataTestHarness();
            var ticker = h.AddTicker("SPLIT");
            var days = h.TradingDays();
            h.Store(ticker, days.Take(days.Count - 1).Select(d => h.Bar("SPLIT", d, 300)));
            h.Data.CheckAllHistory = _ => true;
            await h.Data.Run();
            var ids = h.Bars("SPLIT").Select(b => b.Id).ToArray();

            await h.Data.Run();

            Assert.Equal(ids, h.Bars("SPLIT").Select(b => b.Id));
            Assert.Single(h.Logs.Entries, e => e.Message.Contains("Schwab changed the past prices"));
        }

        [Fact]
        public async Task LargeMove_IsReported_AndKeptUntilSchwabRestatesThePast()
        {
            // The day of a split, before Schwab applies it to the older prices. Or a real fall.
            using var h = new DataTestHarness();
            var ticker = h.AddTicker("SPLIT");
            var days = h.TradingDays();
            h.Store(ticker, days.Take(days.Count - 1).Select(d => h.Bar("SPLIT", d, 300)));
            h.Prices["SPLIT"] = i => i < days.Count - 1 ? 300 : 100;

            await h.Data.Run();

            Assert.True(h.Logged(LogLevel.Warning, $"SPLIT moved -67% on {days[^1]:yyyy-MM-dd}"));
            Assert.Equal(new[] { 300.0, 100.0 }, h.Bars("SPLIT").Select(b => b.ClosePrice).Distinct());
            Assert.Single(h.Broker.HistoryRequests);
        }

        // ---- Gaps: history stops before a gap of more than 10 days, and the ticker leaves trading ----

        private static List<DateTime> Halt(DataTestHarness h, int afterIndex, int calendarDays)
        {
            var start = h.TradingDays()[afterIndex].Date.AddDays(1);
            var halted = Enumerable.Range(0, calendarDays).Select(i => start.AddDays(i)).ToList();
            foreach (var day in halted) { h.MissingDays.Add(day); }
            return halted;
        }

        [Fact]
        public async Task GapInHistory_StopsBeforeTheGap_LogsAnError_AndStopsTradingTheTicker()
        {
            using var h = new DataTestHarness();
            h.AddTicker("HALT", performance: 70);
            var days = h.TradingDays();
            Halt(h, afterIndex: 100, calendarDays: 15);

            await h.Data.Run();

            var bars = h.Bars("HALT");
            Assert.Equal(days.Take(101), bars.Select(b => b.BarDay)); // everything up to the gap is kept
            Assert.True(h.Logged(LogLevel.Error, $"in HALT price history ({days[100]:yyyy-MM-dd} to "));
            Assert.True(h.Logged(LogLevel.Error, $"History is frozen at {days[100]:yyyy-MM-dd} and HALT is excluded from trading."));
            Assert.Equal(0, h.Ticker("HALT").PerformanceVector);
        }

        [Fact]
        public async Task GapOfTenDaysOrLess_IsNotAGap()
        {
            using var h = new DataTestHarness();
            h.AddTicker("SHORT", performance: 70);
            Halt(h, afterIndex: 100, calendarDays: 9); // 10 days between bars

            await h.Data.Run();

            Assert.Equal(h.TradingDays().Count - h.MissingDays.Count(d => d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)), h.Bars("SHORT").Length);
            Assert.Equal(70, h.Ticker("SHORT").PerformanceVector);
            Assert.False(h.Logged(LogLevel.Error, "Gap of"));
        }

        [Fact]
        public async Task GapRightAfterTheStoredHistory_IsCaughtEvenWhenSchwabSkipsTheStartDay()
        {
            // On a Pacific machine the request starts after the last stored bar, so the gap is between the stored
            // history and the first new bar. Previously that gap went unnoticed and the history was stitched across it.
            using var h = new DataTestHarness { IncludeStartDay = false };
            var ticker = h.AddTicker("HALT", performance: 70);
            var days = h.TradingDays();
            h.Store(ticker, days.Take(201).Select(d => h.Bar("HALT", d, 100)));
            Halt(h, afterIndex: 200, calendarDays: 15);

            await h.Data.Run();

            Assert.Equal(201, h.Bars("HALT").Length);
            Assert.True(h.Logged(LogLevel.Error, "Gap of"));
            Assert.Equal(0, h.Ticker("HALT").PerformanceVector);
        }

        [Fact]
        public async Task PriceJumpAfterAHalt_IsAGapNotAChange()
        {
            using var h = new DataTestHarness();
            var ticker = h.AddTicker("HALT", performance: 70);
            var days = h.TradingDays();
            h.Store(ticker, days.Take(201).Select(d => h.Bar("HALT", d, 100)));
            Halt(h, afterIndex: 200, calendarDays: 15);
            h.Prices["HALT"] = i => i <= 200 ? 100 : 300;

            await h.Data.Run();

            Assert.False(h.Logged(LogLevel.Warning, "Schwab changed the past prices"));
            Assert.Equal(201, h.Bars("HALT").Length); // nothing deleted or reloaded
            Assert.Single(h.Broker.HistoryRequests);
        }

        [Fact]
        public async Task FrozenTicker_StaysFrozenAndReportedOnLaterRuns()
        {
            using var h = new DataTestHarness();
            var ticker = h.AddTicker("HALT", performance: 70);
            var days = h.TradingDays();
            h.Store(ticker, days.Take(201).Select(d => h.Bar("HALT", d, 100)));
            Halt(h, afterIndex: 200, calendarDays: 15);

            await h.Data.Run();
            await h.Data.Run();

            Assert.Equal(201, h.Bars("HALT").Length);
            Assert.Equal(2, h.Logs.Entries.Count(e => e.Level == LogLevel.Error && e.Message.StartsWith("Gap of")));
            Assert.Equal(0, h.Ticker("HALT").PerformanceVector);
        }

        [Fact]
        public async Task OneTickersFailure_DoesNotStopTheOthers()
        {
            using var h = new DataTestHarness();
            h.AddTicker("BAD");
            h.AddTicker("GOOD");
            h.FailingSymbols.Add("BAD");

            await h.Data.Run();

            Assert.True(h.Logged(LogLevel.Error, "Error occurred collecting history for BAD"));
            Assert.Equal(h.TradingDays().Count, h.Bars("GOOD").Length);
            Assert.NotEmpty(h.Metrics("GOOD"));
        }
    }
}
