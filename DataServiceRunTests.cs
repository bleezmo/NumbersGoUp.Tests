using Microsoft.Extensions.Logging;
using NumbersGoUp.Models;
using NumbersGoUp.Services;
using NumbersGoUp.Utils;

namespace NumbersGoUp.Tests
{
    /// <summary>
    /// DataService.Run as a whole, and the ticker refresh and averages it runs. Both used to run one day a week
    /// (Wednesday and Thursday) to keep Azure Functions runs short; locally they run every day.
    /// </summary>
    public class DataServiceRunTests
    {
        private static DateTimeOffset Day(int dayOfMonth) => new(2026, 12, dayOfMonth, 6, 15, 0, TimeSpan.FromHours(-8));

        // ---------- Averages ----------

        [Theory]
        [InlineData(14)] // Monday
        [InlineData(15)]
        [InlineData(16)]
        [InlineData(17)]
        [InlineData(18)] // Friday
        public async Task TickerAveragesAreRecalculatedEveryDay(int dayOfMonth)
        {
            // Averages need 375 metrics, so two years of history.
            var now = Day(dayOfMonth);
            using var h = new DataTestHarness(now, lookbackYears: 2);
            h.AddTicker("MSFT");
            h.Prices["MSFT"] = i => 100 + 10 * Math.Sin(i * 2 * Math.PI / 63); // a ~3-month wave

            await h.Data.Run();

            var ticker = h.Ticker("MSFT");
            Assert.Equal(now.UtcDateTime, ticker.LastCalculatedAvgs);
            Assert.Equal(now.ToUnixTimeMilliseconds(), ticker.LastCalculatedAvgsMillis);
            Assert.True(ticker.SMASMAStDev > 0 && ticker.AlmaSmaStDev > 0 && ticker.AlmaVelStDev > 0, $"SMASMAStDev {ticker.SMASMAStDev}, AlmaSmaStDev {ticker.AlmaSmaStDev}, AlmaVelStDev {ticker.AlmaVelStDev}");
            Assert.True(h.Logged(LogLevel.Information, "Completed calculation of averages"));
        }

        [Fact]
        public async Task WithTooLittleHistory_TheTickerIsReportedAndSkipped()
        {
            using var h = new DataTestHarness(lookbackYears: 1);
            h.AddTicker("NEWISH");

            await h.Data.Run();

            Assert.True(h.Logged(LogLevel.Error, "Insufficient bar metric history for NEWISH"));
            Assert.Null(h.Ticker("NEWISH").LastCalculatedAvgs);
        }

        // ---------- Ticker refresh (from ticker_picks.csv and the ticker bank) ----------

        [Theory]
        [InlineData(14)]
        [InlineData(15)]
        [InlineData(17)]
        [InlineData(18)]
        public async Task TickerListIsRefreshedEveryDay(int dayOfMonth)
        {
            // Not only on Wednesdays: a new pick in the bank is added, and an unpicked, unheld ticker is removed.
            using var h = new DataTestHarness(Day(dayOfMonth));
            h.AddTicker("OLD");
            h.Picks.Clear();
            AddToBank(h, "NEW", 60);
            h.Picks.Add(new TickerPick { Symbol = "NEW", Score = 80 });

            await h.Tickers.LoadTickers();

            using var context = h.Db.CreateDbContext();
            var ticker = Assert.Single(context.Tickers.ToArray());
            Assert.Equal("NEW", ticker.Symbol);
            Assert.Equal(0.1 * 80 + 0.9 * 60, ticker.PerformanceVector, 10);
        }

        [Fact]
        public async Task PickedTickerInTheBank_GetsTheBlendedScoreWithoutDecay()
        {
            using var h = new DataTestHarness();
            h.AddTicker("MSFT", 50);

            await h.Tickers.LoadTickers();
            await h.Tickers.LoadTickers();

            Assert.Equal(50, h.Ticker("MSFT").PerformanceVector, 10);
        }

        private static void AddToBank(DataTestHarness h, string symbol, double performance)
        {
            using var context = h.Db.CreateDbContext();
            context.TickerBank.Add(new BankTicker { Symbol = symbol, PerformanceVector = performance });
            context.SaveChanges();
        }

        /// <summary>A ticker last scored <paramref name="daysAgo"/> days before the harness clock.</summary>
        private static void SetLastScored(DataTestHarness h, string symbol, double performance, double daysAgo)
        {
            using var context = h.Db.CreateDbContext();
            var ticker = context.Tickers.Single(t => t.Symbol == symbol);
            ticker.PerformanceVector = performance;
            ticker.LastCalculatedPerformance = h.Clock.UtcNow.UtcDateTime.AddDays(-daysAgo);
            context.SaveChanges();
        }

        [Theory]
        [InlineData(7, 45)]        // a week: 5 points, as the weekly refresh used to subtract
        [InlineData(1, 50 - 5.0 / 7)]
        [InlineData(14, 40)]       // two weeks without a run: still 5 a week
        [InlineData(0, 50)]        // a rerun the same day changes nothing
        public async Task HeldTickerNoLongerPicked_LosesFivePointsAWeek(double daysAgo, double expected)
        {
            using var h = new DataTestHarness();
            h.AddTicker("HELD");
            h.Picks.Clear();
            h.Broker.Positions.Add(new Position { Symbol = "HELD", Quantity = 1 });
            SetLastScored(h, "HELD", 50, daysAgo);

            await h.Tickers.LoadTickers();

            Assert.Equal(expected, h.Ticker("HELD").PerformanceVector, 10);
        }

        [Fact]
        public async Task HeldTickerNoLongerPicked_FadesAtTheSamePaceWhetherRefreshedDailyOrWeekly()
        {
            using var h = new DataTestHarness(Day(14)); // Monday
            h.AddTicker("HELD", 50);
            h.Picks.Clear();
            h.Broker.Positions.Add(new Position { Symbol = "HELD", Quantity = 1 });
            SetLastScored(h, "HELD", 50, 0);

            // Five weekday runs plus the weekend: one week.
            foreach (var day in new[] { 15, 16, 17, 18, 21 })
            {
                h.Clock.UtcNow = Day(day).ToUniversalTime();
                await h.Tickers.LoadTickers();
            }

            Assert.Equal(45, h.Ticker("HELD").PerformanceVector, 10);
        }

        [Fact]
        public async Task HeldTickerNoLongerPicked_StopsAtZero()
        {
            using var h = new DataTestHarness();
            h.AddTicker("HELD");
            h.Picks.Clear();
            h.Broker.Positions.Add(new Position { Symbol = "HELD", Quantity = 1 });
            SetLastScored(h, "HELD", 2, 7);

            await h.Tickers.LoadTickers();

            Assert.Equal(0, h.Ticker("HELD").PerformanceVector);
        }

        [Fact]
        public async Task PickNotInTheBank_DecaysTowardTenPercentOfItsPickScore()
        {
            using var h = new DataTestHarness();
            h.AddTicker("NOBANK");
            using (var context = h.Db.CreateDbContext()) { context.TickerBank.RemoveRange(context.TickerBank); context.SaveChanges(); }
            h.Picks[0].Score = 300; // floor: 30
            SetLastScored(h, "NOBANK", 50, 7);

            await h.Tickers.LoadTickers();
            Assert.Equal(45, h.Ticker("NOBANK").PerformanceVector, 10);

            SetLastScored(h, "NOBANK", 32, 7);
            await h.Tickers.LoadTickers();
            Assert.Equal(30, h.Ticker("NOBANK").PerformanceVector, 10);
        }

        [Fact]
        public void ScoreDecay_WithNoPreviousScoreDate_IsOneDaysWorth()
        {
            var now = Day(16);

            Assert.Equal(5.0 / 7, TickerService.ScoreDecay(new Ticker(), now), 10);
            Assert.Equal(0, TickerService.ScoreDecay(new Ticker { LastCalculatedPerformance = now.UtcDateTime.AddDays(1) }, now)); // clock went backwards
        }

        // ---------- Run ----------

        [Fact]
        public async Task Failure_IsLoggedAndRethrown()
        {
            using var h = new DataTestHarness();
            h.AddTicker("MSFT");
            h.PicksError = new IOException("ticker_picks.csv is locked");

            await Assert.ThrowsAnyAsync<IOException>(h.Data.Run);

            Assert.True(h.Logged(LogLevel.Error, "Error during data processing"));
            Assert.True(h.Logged(LogLevel.Information, "Data retrieval and processing complete"));
            Assert.Empty(h.Broker.HistoryRequests);
        }

        [Fact]
        public async Task Run_NoLongerDeletesOldHistory()
        {
            // The weekly cleanup was removed; nothing older than the lookback is deleted.
            using var h = new DataTestHarness(Day(18)); // a Friday
            var ticker = h.AddTicker("MSFT");
            var ancient = h.Bar("MSFT", new DateTime(2015, 1, 5, 6, 0, 0), 50);
            h.Store(ticker, new[] { ancient });

            await h.Data.Run();

            Assert.Contains(h.Bars("MSFT"), b => b.BarDay == ancient.BarDay);
        }
    }
}
