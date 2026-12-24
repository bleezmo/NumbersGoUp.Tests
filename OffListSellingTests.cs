using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using NumbersGoUp.Models;
using NumbersGoUp.Utils;
using NumbersGoUpBase.Services;

namespace NumbersGoUp.Tests
{
    /// <summary>
    /// The steadily rising sell signal of holdings far down the ranking. The list is the top 2 and the push starts past rank 3:
    /// LIST1 and LIST2 are on the list, NEAR is off it at rank 3, and FAR is at rank 4. $10,000 of equity.
    /// </summary>
    public class OffListSellingTests
    {
        private static readonly (string, string) On = ("OffListSelling:Enabled", "true");
        private static readonly DateTimeOffset Monday = new(2026, 11, 2, 14, 15, 0, TimeSpan.Zero);

        private static RebalancerTestHarness Harness(params (string, string)[] config) => Harness(3, config);
        private static RebalancerTestHarness Harness(int pastRank, params (string, string)[] config)
        {
            var h = new RebalancerTestHarness([("MaxTickerCount", "2"), ("OffListSelling:PastRank", $"{pastRank}"), .. config]);
            h.AddTicker("LIST1", 90);
            h.AddTicker("LIST2", 80);
            h.AddTicker("NEAR", 30, buy: 0, sell: 0);
            h.AddTicker("FAR", 10, buy: 0, sell: 0);
            return h;
        }

        /// <summary>One run on a day, by a new rebalancer as when the app starts.</summary>
        private static async Task<Dictionary<string, StockRebalancer>> RunOn(RebalancerTestHarness h, DateTimeOffset day)
        {
            h.Restart(h.OffListHoldings);
            h.Rebalancer.Clock = new TestClock(day, TimeZoneInfo.Utc);
            return await h.Run();
        }

        /// <summary>The market days until a symbol is first sold, running every weekday.</summary>
        private static async Task<(int Day, StockRebalancer? Sell)> FirstSell(RebalancerTestHarness h, string symbol, int most = 100)
        {
            var date = Monday;
            for (var day = 1; day <= most; day++, date = date.AddDays(date.DayOfWeek == DayOfWeek.Friday ? 3 : 1))
            {
                if ((await RunOn(h, date)).TryGetValue(symbol, out var r) && r.Diff < 0) { return (day, r); }
            }
            return (0, null);
        }

        private static async Task<int> Days(RebalancerTestHarness h, string symbol) => (await h.OffListHoldings.Load()).SingleOrDefault(o => o.Symbol == symbol)?.Days ?? 0;

        [Fact]
        public void Settings_AreOffByDefault_PastRank100By001()
        {
            var settings = OffListSellingSettings.From(TestConfig.Create());
            Assert.False(settings.Enabled);
            Assert.Equal(100, settings.PastRank);
            Assert.Equal(0.01, settings.DailyIncrease);
            Assert.Equal(0.0025, settings.SellOutBelow);
            Assert.Equal(0.5, settings.SellOutSignal);
        }

        [Theory]
        [InlineData("50", "0.02", 50, 0.02)]
        [InlineData("0", "0", 100, 0.01)]
        [InlineData("-5", "-0.01", 100, 0.01)]
        [InlineData("abc", "abc", 100, 0.01)]
        [InlineData("100", "5", 100, 0.01)] // would sell everything at once: use the default
        [InlineData("100", "NaN", 100, 0.01)]
        public void Settings_IgnoreValuesThatCannotBeMeant(string rank, string increase, int expectedRank, double expectedIncrease)
        {
            var settings = OffListSellingSettings.From(TestConfig.Create(On, ("OffListSelling:PastRank", rank), ("OffListSelling:DailyIncrease", increase)));
            Assert.Equal(expectedRank, settings.PastRank);
            Assert.Equal(expectedIncrease, settings.DailyIncrease);
        }

        [Theory]
        [InlineData("NumbersGoUp")]
        [InlineData("NGUInterface/NGUInterface")]
        public void ShippedSettings_AreOn_AtTheTestedValues_WithAListOf25(string project) => AssertShippedSettings(project);
        // The live settings, found from this source file, so it works wherever the tests are built.
        private static void AssertShippedSettings(string project, [System.Runtime.CompilerServices.CallerFilePath] string source = "")
        {
            var configuration = new ConfigurationBuilder().AddJsonFile(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "..", project, "appsettings.json"))).Build();
            Assert.Equal("25", configuration["MaxTickerCount"]);
            var settings = OffListSellingSettings.From(configuration);
            Assert.True(settings.Enabled);
            Assert.Equal(100, settings.PastRank);
            Assert.Equal(0.01, settings.DailyIncrease);
            Assert.Equal(0.0025, settings.SellOutBelow);
            Assert.Equal(0.5, settings.SellOutSignal);
        }

        [Theory]
        [InlineData(0, 1, 0.01)]
        [InlineData(0.2, 30, 0.5)]
        [InlineData(0.9, 30, 1)]
        [InlineData(1.2, 30, 1.2)] // never lowers a signal
        public void SellSignal_IsRaisedByTheDays_UpToOne(double signal, int days, double expected) =>
            Assert.Equal(expected, OffListSelling.SellSignal(signal, days, new OffListSellingSettings()), 10);

        [Theory]
        [InlineData("0.001", "0.3", 0.001, 0.3)]
        [InlineData("0", "1", 0, 1)]            // 0 turns selling out off
        [InlineData("0.25", "0", 0.0025, 0.5)]  // meant 0.25%: use the default
        [InlineData("-1", "50", 0.0025, 0.5)]
        [InlineData("abc", "NaN", 0.0025, 0.5)]
        public void Settings_IgnoreSellOutValuesThatCannotBeMeant(string below, string signal, double expectedBelow, double expectedSignal)
        {
            var settings = OffListSellingSettings.From(TestConfig.Create(On, ("OffListSelling:SellOutBelow", below), ("OffListSelling:SellOutSignal", signal)));
            Assert.Equal(expectedBelow, settings.SellOutBelow);
            Assert.Equal(expectedSignal, settings.SellOutSignal);
        }

        /// <summary>The first day a symbol is sold out, running 70 weekdays.</summary>
        private static async Task<int> FirstSellOut(RebalancerTestHarness h, string symbol)
        {
            var value = h.Positions.Single(p => p.Symbol == symbol).MarketValue;
            var date = Monday;
            for (var day = 1; day <= 70; day++, date = date.AddDays(date.DayOfWeek == DayOfWeek.Friday ? 3 : 1))
            {
                if ((await RunOn(h, date)).TryGetValue(symbol, out var r) && r.Diff == -value) { return day; }
            }
            return 0;
        }

        // 0.25% of the $10,000 is $25.
        [Theory]
        [InlineData(1)]   // under its target, so the usual rules would never sell it
        [InlineData(24)]
        public async Task ATinyHolding_IsSoldOutOnceItsSignalIsHigh(double value)
        {
            using var h = Harness(On);
            h.Hold("FAR", value, lastPrice: 1);
            Assert.Equal(50, await FirstSellOut(h, "FAR"));
        }

        [Fact]
        public async Task ATinyHoldingWithAHighSignalOfItsOwn_IsSoldOutAtOnce()
        {
            using var h = Harness(On);
            h.Predicter.Predictions["FAR"] = (0, 0.6, 0);
            h.Hold("FAR", 24, lastPrice: 1);
            Assert.Equal(1, await FirstSellOut(h, "FAR"));
        }

        [Theory]
        [InlineData("FAR", 26, "true", "0.0025")]   // not tiny
        [InlineData("NEAR", 24, "true", "0.0025")]  // not past the rank
        [InlineData("FAR", 24, "true", "0")]
        [InlineData("FAR", 24, "false", "0.0025")]
        public async Task OtherHoldings_AreNeverSoldOut(string symbol, double value, string enabled, string below)
        {
            using var h = Harness(("OffListSelling:Enabled", enabled), ("OffListSelling:SellOutBelow", below));
            h.Hold(symbol, value, lastPrice: 1);
            Assert.Equal(0, await FirstSellOut(h, symbol));
        }

        [Fact]
        public async Task Off_NothingIsSoldOrStored()
        {
            using var h = Harness();
            h.Hold("FAR", 1_000);

            Assert.Equal(0, (await FirstSell(h, "FAR")).Day);
            Assert.Empty(await h.OffListHoldings.Load());
            Assert.False(h.Logged(LogLevel.Information, "Off-list selling"));
        }

        [Theory]
        [InlineData(-0.3)]
        [InlineData(0)]
        [InlineData(0.5)]
        [InlineData(1.5)]
        public async Task On_SoldDownToTheTarget_OnTheFirstDayTheSignalIsEnough(double gain)
        {
            using var h = Harness(On);
            h.Hold("FAR", 1_000, gain);

            var (day, sell) = await FirstSell(h, "FAR");

            // The rule simulated: 0.01 a day, over the usual modifier for the gain, has to bring the difference past the 10% cutoff.
            var overTarget = -sell!.Diff * 100 / 1_000;
            var modifier = 2 + gain.DoubleReduce(1.1, -1, 2, -1.9);
            Assert.Equal((int)Math.Floor(10 * modifier / (overTarget * 0.01)) + 1, day);
            Assert.InRange(sell.Diff, -999, -900); // down to its small target, not to nothing
            Assert.Equal(0.01 * day, sell.Prediction.SellMultiplier, 10);
            Assert.False(sell.IsReserveTrim); // so the sell cooldown applies
        }

        [Fact]
        public async Task ALoserIsSoldBeforeAWinner()
        {
            using var loser = Harness(On);
            loser.Hold("FAR", 1_000, -0.3);
            using var winner = Harness(On);
            winner.Hold("FAR", 1_000, 1.0);

            Assert.InRange((await FirstSell(loser, "FAR")).Day, 10, 20);
            Assert.InRange((await FirstSell(winner, "FAR")).Day, 35, 50);
        }

        [Fact]
        public async Task OnlyHoldingsOffTheListAndPastTheRankAreCounted()
        {
            using var h = Harness(On);
            h.AddTicker("NOTHELD", 5, buy: 0, sell: 0);
            foreach (var symbol in new[] { "LIST1", "LIST2", "NEAR", "FAR" }) { h.Hold(symbol, 1_000); }

            Assert.Equal(0, (await FirstSell(h, "NEAR", 60)).Day);

            Assert.Equal("FAR", Assert.Single(await h.OffListHoldings.Load()).Symbol);
            Assert.True(h.Logged(LogLevel.Information, "Off-list selling: 1 holdings past rank 3, up to 60 market days in a row"));
        }

        [Fact]
        public async Task AHoldingOnTheListIsNeverPushed_EvenPastTheRank()
        {
            using var h = Harness(1, On);
            h.Hold("LIST2", 1_000);
            await RunOn(h, Monday);
            Assert.Empty(await h.OffListHoldings.Load());
        }

        [Fact]
        public async Task ASecondRunOnTheSameDay_DoesNotCountAgain()
        {
            using var h = Harness(On);
            h.Hold("FAR", 1_000);
            await RunOn(h, Monday);
            await RunOn(h, Monday.AddHours(3));
            Assert.Equal(1, await Days(h, "FAR"));
            await RunOn(h, Monday.AddDays(1));
            Assert.Equal(2, await Days(h, "FAR"));
        }

        [Fact]
        public async Task BackAboveTheRank_StartsOver()
        {
            using var h = Harness(On);
            h.Hold("FAR", 1_000);
            await RunOn(h, Monday);
            await RunOn(h, Monday.AddDays(1));
            h.SetScore("FAR", 40);
            await RunOn(h, Monday.AddDays(2));
            Assert.Equal(0, await Days(h, "FAR"));
            h.SetScore("FAR", 10);
            await RunOn(h, Monday.AddDays(3));
            Assert.Equal(1, await Days(h, "FAR"));
        }

        [Theory]
        [InlineData(3, 6)]   // a weekend
        [InlineData(10, 6)]
        [InlineData(11, 1)]  // the rule was off, or the app didn't run
        [InlineData(-1, 5)]  // the clock went back
        public void Count_GoesOnAfterAShortGap_AndStartsOverAfterALongOne(int gap, int expected)
        {
            var today = Monday.Date;
            var before = new[] { new OffListHolding { Symbol = "FAR", Days = 5, LastDay = today.AddDays(-gap) } };
            Assert.Equal(expected, Assert.Single(OffListSelling.Count(before, ["FAR"], today)).Days);
        }

        private sealed class BrokenStore(bool load) : IOffListHoldingStore
        {
            public Task<List<OffListHolding>> Load(CancellationToken cancellationToken = default) => load ? throw new InvalidOperationException("no table") : Task.FromResult(new List<OffListHolding> { new() { Symbol = "FAR", Days = 90, LastDay = Monday.Date.AddDays(-1) } });
            public Task Save(IReadOnlyList<OffListHolding> holdings, CancellationToken cancellationToken = default) => throw new InvalidOperationException("locked");
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task WithoutTheCounts_TheRestOfTheRebalanceGoesOn(bool failsOnLoad)
        {
            using var h = Harness(On);
            h.Hold("FAR", 1_000);
            h.Restart(new BrokenStore(failsOnLoad));
            h.Rebalancer.Clock = new TestClock(Monday, TimeZoneInfo.Utc);

            var result = await h.Run();

            Assert.False(result.ContainsKey("FAR"));
            Assert.True(result["LIST1"].Diff > 0);
            Assert.True(h.Logged(LogLevel.Error, "day counts could not be read or saved"));
        }

        [Fact]
        public async Task WithNowhereToKeepTheCounts_ItSaysSoAndGoesOn()
        {
            using var h = Harness(On);
            h.Hold("FAR", 1_000);
            h.Restart(null);
            Assert.True((await h.Run())["LIST1"].Diff > 0);
            Assert.True(h.Logged(LogLevel.Error, "nowhere to keep the day counts"));
        }
    }
}
