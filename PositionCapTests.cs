using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using NumbersGoUpBase.Services;

namespace NumbersGoUp.Tests
{
    /// <summary>The single-stock cap, and the limit on sells when cash runs out while the cash reserve is on. $10,000 of equity.</summary>
    public class PositionCapTests
    {
        private static readonly (string, string) On = ("PositionCap:Enabled", "true");
        private static readonly (string, string) ReserveOn = ("CashReserve:Enabled", "true");

        [Fact]
        public void Settings_AreOffByDefault_At20Percent()
        {
            var settings = PositionCapSettings.From(TestConfig.Create());
            Assert.False(settings.Enabled);
            Assert.Equal(0.20, settings.Max);
        }

        [Theory]
        [InlineData("0.15", 0.15)]
        [InlineData("0", 0.20)]     // would sell everything: use the default
        [InlineData("-1", 0.20)]
        [InlineData("abc", 0.20)]
        [InlineData("5", 1.0)]
        public void Settings_IgnoreAMaximumThatCannotBeMeant(string configured, double expected) =>
            Assert.Equal(expected, PositionCapSettings.From(TestConfig.Create(On, ("PositionCap:Max", configured))).Max);

        [Fact]
        public void ShippedSettings_AreTheTestedCombination() => AssertShippedSettings();
        // The live settings, found from this source file, so it works wherever the tests are built.
        private static void AssertShippedSettings([System.Runtime.CompilerServices.CallerFilePath] string source = "")
        {
            var configuration = new ConfigurationBuilder().AddJsonFile(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "..", "NumbersGoUp", "appsettings.json"))).Build();
            var cap = PositionCapSettings.From(configuration);
            var reserve = CashReserveSettings.From(configuration);
            Assert.True(cap.Enabled);
            Assert.Equal(0.20, cap.Max);
            // Spread buys did better without the reserve than with it. Its other settings are kept as tested, for turning it back on.
            Assert.True(SpreadBuys.IsEnabled(configuration));
            Assert.False(reserve.Enabled);
            Assert.False(reserve.SellToFill);
            Assert.Equal(0.0005, reserve.DailyTargetRise);
        }

        /// <summary>A stock up 200% that has grown to $6,000, with a full sell signal, and a small one.</summary>
        private static RebalancerTestHarness BigWinner(params (string, string)[] config)
        {
            var h = new RebalancerTestHarness(config);
            h.Balance.TradableCash = 1_000;
            h.AddTicker("BIG", 90, buy: 0, sell: 1);
            h.AddTicker("SMALL", 80);
            h.Hold("BIG", 6_000, unrealizedProfitLossPercent: 2.0);
            h.Hold("SMALL", 3_000);
            return h;
        }

        [Fact]
        public async Task Off_ABigWinnerIsNeverTrimmed()
        {
            using var h = BigWinner();
            h.AddTicker("OTHER", 85); // more to spread the equity over, so BIG is over its target
            Assert.False((await h.Run()).TryGetValue("BIG", out var big) && big.Diff < 0);
        }

        [Fact]
        public async Task StockOverTheCap_IsSoldBackDownToIt()
        {
            using var h = BigWinner(On);

            var big = (await h.Run())["BIG"];

            Assert.Equal(-4_000, big.Diff, 6);
            Assert.Same(h.Positions[0], big.Position);
            Assert.False(big.IsReserveTrim); // so the sell cooldown applies
            Assert.True(h.Logged(LogLevel.Information, "Position cap: BIG is"));
        }

        [Theory]
        [InlineData(0, 2_000)]      // a new position
        [InlineData(1_500, 500)]    // topping one up
        public async Task Buys_StopAtTheCap(double held, double expected)
        {
            using var h = new RebalancerTestHarness(On);
            h.AddTicker("AAA", 90); // the only pick, so its target is all of the equity
            if (held > 0) { h.Hold("AAA", held); }

            Assert.Equal(expected, (await h.Run())["AAA"].Diff, 6);
        }

        [Fact]
        public async Task ALargerSellThanTheCapNeeds_IsKept()
        {
            using var h = new RebalancerTestHarness(On);
            h.AddTicker("KEEP", 80);
            h.AddTicker("DROP", 0); // a zero score sells the whole holding
            h.Hold("DROP", 3_000);

            Assert.Equal(-3_000, (await h.Run())["DROP"].Diff);
        }

        [Fact]
        public async Task StockOverTheCap_WithoutAPrediction_IsLeftAlone()
        {
            using var h = new RebalancerTestHarness(On);
            h.AddTicker("OK", 80);
            h.AddTicker("NOPRED", 90, buy: null);
            h.Hold("NOPRED", 6_000);

            Assert.False((await h.Run()).ContainsKey("NOPRED"));
        }

        [Fact]
        public async Task CapSells_CountTowardTheCashReserve()
        {
            using var h = BigWinner(On, ReserveOn, ("CashReserve:Max", "0.2"), ("CashReserve:DailyRate", "0.05"));
            h.Predicter.MarketTrend = (1, 100); // target $2,000, $1,000 short: the cap's $4,000 already covers it

            var decisions = await h.Run();

            Assert.Equal(-4_000, decisions["BIG"].Diff, 6);
            Assert.DoesNotContain(decisions.Values, d => d.IsReserveTrim);
        }

        [Fact]
        public async Task Overdraft_WithTheReserveOn_SellsOnlyEnoughToCoverIt()
        {
            // Previously the reserve skipped this limit, so an overdraft of 5% of equity sold every holding.
            using var h = new RebalancerTestHarness(ReserveOn);
            h.Predicter.MarketTrend = (0, 0);
            h.Balance.TradableCash = -600;
            h.AddTicker("WEAK", 20);
            h.AddTicker("MID", 50);
            h.AddTicker("STRONG", 80);
            h.Hold("WEAK", 2_000);
            h.Hold("MID", 3_000);
            h.Hold("STRONG", 5_600);

            var decisions = await h.Run();

            Assert.Equal(new[] { "WEAK" }, decisions.Keys);
        }
    }
}
