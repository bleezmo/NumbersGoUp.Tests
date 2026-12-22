using NumbersGoUp.Models;

namespace NumbersGoUp.Tests
{
    /// <summary>DataService metric generation: one metric per bar once 120 bars of history exist.</summary>
    public class DataServiceMetricsTests
    {
        private const int Window = 120;

        [Fact]
        public async Task EachBarWithAFullWindow_GetsOneMetricLinkedToIt()
        {
            using var h = new DataTestHarness();
            h.AddTicker("MSFT");

            await h.Data.Run();

            var bars = h.Bars("MSFT");
            var metrics = h.Metrics("MSFT");
            Assert.Equal(bars.Length - (Window - 1), metrics.Length);
            Assert.Equal(bars.Skip(Window - 1).Select(b => b.Id), metrics.Select(m => m.HistoryBarId));
            Assert.All(metrics, m => Assert.Equal((m.HistoryBar.BarDay, m.HistoryBar.BarDayMilliseconds, "MSFT"), (m.BarDay, m.BarDayMilliseconds, m.Symbol)));
        }

        [Fact]
        public async Task FewerThanAWindowOfBars_ProducesNoMetrics()
        {
            using var h = new DataTestHarness();
            var ticker = h.AddTicker("NEW");
            var days = h.TradingDays();
            h.Store(ticker, days.Skip(days.Count - (Window - 1)).Select(d => h.Bar("NEW", d, 100)));

            await h.Data.Run();

            Assert.Empty(h.Metrics("NEW"));
        }

        [Fact]
        public async Task FlatPrices_GiveZeroForEveryMetric()
        {
            using var h = new DataTestHarness();
            h.AddTicker("FLAT");

            await h.Data.Run();

            Assert.All(h.Metrics("FLAT"), m => Assert.Equal(
                (0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0),
                (m.AlmaSMA, m.SMASMA, m.SMA2SMA, m.ProfitLossPerc, m.WeekTrend, m.VolAlmaSMA, m.Volatility, m.VolatilitySMA)));
        }

        [Fact]
        public async Task RisingPrices_GivePositiveTrendMetrics()
        {
            using var h = new DataTestHarness();
            h.AddTicker("UP");
            h.Prices["UP"] = i => 100 + i;

            await h.Data.Run();

            var latest = h.Metrics("UP").Last();
            Assert.True(latest.SMASMA > 0 && latest.SMA2SMA > 0 && latest.AlmaSMA > 0 && latest.WeekTrend > 0,
                $"SMASMA {latest.SMASMA}, SMA2SMA {latest.SMA2SMA}, AlmaSMA {latest.AlmaSMA}, WeekTrend {latest.WeekTrend}");
            // The short averages sit further above the 120-day average than the 80-day one does.
            Assert.True(latest.AlmaSMA > latest.SMASMA && latest.SMASMA > latest.SMA2SMA);
        }

        [Fact]
        public async Task SteadyRise_GivesTheExactSmaSpreads()
        {
            // Prices rising 1 a day: an n-day average lags the newest price by (n-1)/2, and the 120-day band is
            // 2.5 standard deviations of 120 evenly spaced values. SMASMA uses the 40-day average, SMA2SMA the 80-day.
            using var h = new DataTestHarness();
            h.AddTicker("UP");
            h.Prices["UP"] = i => 100 + i;

            await h.Data.Run();

            var latest = h.Metrics("UP").Last();
            var band = 2.5 * Math.Sqrt((Window * Window - 1) / 12.0);
            Assert.Equal((Window - 40) / 2.0 / band * 100, latest.SMASMA, 6);
            Assert.Equal((Window - 80) / 2.0 / band * 100, latest.SMA2SMA, 6);
        }

        [Fact]
        public async Task FallingPrices_GiveNegativeTrendMetrics()
        {
            using var h = new DataTestHarness();
            h.AddTicker("DOWN");
            h.Prices["DOWN"] = i => 1_000 - i;

            await h.Data.Run();

            var latest = h.Metrics("DOWN").Last();
            Assert.True(latest.SMASMA < 0 && latest.SMA2SMA < 0 && latest.AlmaSMA < 0 && latest.ProfitLossPerc < 0);
        }

        [Fact]
        public async Task ProfitLoss_IsThePercentChangeAcrossTheWindow()
        {
            using var h = new DataTestHarness();
            h.AddTicker("UP");
            h.Prices["UP"] = i => 100 + i;

            await h.Data.Run();

            var bars = h.Bars("UP");
            var latest = h.Metrics("UP").Last();
            var newest = bars[^1].ClosePrice;
            var oldest = bars[^Window].ClosePrice;
            Assert.Equal((newest - oldest) * 100 / oldest, latest.ProfitLossPerc, 10);
        }

        [Fact]
        public async Task SteadyPriceSwings_ShowAsVolatility()
        {
            using var h = new DataTestHarness();
            h.AddTicker("SWING");
            h.Prices["SWING"] = i => i % 2 == 0 ? 100 : 102;

            await h.Data.Run();

            var latest = h.Metrics("SWING").Last();
            Assert.True(latest.Volatility > 0);
        }

        [Fact]
        public async Task LaterRuns_OnlyAddMetricsForNewBars()
        {
            using var h = new DataTestHarness();
            var ticker = h.AddTicker("MSFT");
            await h.Data.Run();
            var first = h.Metrics("MSFT").ToDictionary(m => m.Id, m => m.SMASMA);

            // Three newer bars arrive.
            var last = h.Bars("MSFT").Last().BarDay;
            h.Store(ticker, Enumerable.Range(1, 3).Select(i => h.Bar("MSFT", last.AddDays(i), 100)));
            await h.Data.Run();

            var metrics = h.Metrics("MSFT");
            Assert.Equal(first.Count + 3, metrics.Length);
            Assert.All(first, kv => Assert.Equal(kv.Value, metrics.Single(m => m.Id == kv.Key).SMASMA));
            Assert.Equal(metrics.Length, metrics.Select(m => m.HistoryBarId).Distinct().Count());
        }

        [Fact]
        public async Task GetLastMetric_ReturnsTheNewestWithItsBarAndTicker()
        {
            using var h = new DataTestHarness();
            h.AddTicker("MSFT");
            await h.Data.Run();

            var metric = await h.Data.GetLastMetric("MSFT");

            Assert.Equal(h.LastMarketDay.AddHours(6), metric.BarDay);
            Assert.Equal("MSFT", metric.HistoryBar.Ticker.Symbol);
            Assert.Null(await h.Data.GetLastMetric("NONE"));
        }
    }
}
