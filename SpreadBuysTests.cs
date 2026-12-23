using Microsoft.Extensions.Configuration;
using NumbersGoUp.Models;
using NumbersGoUp.Services;
using NumbersGoUpBase.Services;

namespace NumbersGoUp.Tests
{
    /// <summary>Buys shrunk to fit the cash instead of filled in order (SpreadBuys).</summary>
    public class SpreadBuysTests
    {
        private static readonly (string, string) On = ("SpreadBuys:Enabled", "true");
        private static StockRebalancer Trade(string symbol, double diff, Position? position = null) => new(new Ticker { Symbol = symbol }, diff, new Prediction()) { Position = position };

        [Theory]
        [InlineData(null, false)]
        [InlineData("false", false)]
        [InlineData("nope", false)]
        [InlineData("true", true)]
        public void IsOffUnlessTurnedOn(string? configured, bool expected) =>
            Assert.Equal(expected, SpreadBuys.IsEnabled(configured == null ? TestConfig.Create() : TestConfig.Create(("SpreadBuys:Enabled", configured))));

        [Fact]
        public void NotEnoughCash_ShrinksEveryBuyByTheSameShare_AndLeavesSellsAlone()
        {
            var held = new Position { Symbol = "B" };
            List<StockRebalancer> trades = [Trade("A", 3_000), Trade("B", 1_000, held), Trade("C", -500)];

            var result = SpreadBuys.Apply(trades, 1_000);

            Assert.Equal([("A", 750.0), ("B", 250.0), ("C", -500.0)], result.Select(r => (r.Symbol, r.Diff)));
            Assert.Same(held, result[1].Position);
            Assert.Same(trades[1].Prediction, result[1].Prediction);
            Assert.Same(trades[2], result[2]);
        }

        [Fact]
        public void EnoughCash_ChangesNothing()
        {
            List<StockRebalancer> trades = [Trade("A", 3_000), Trade("C", -500)];
            Assert.Same(trades, SpreadBuys.Apply(trades, 3_000));
        }

        [Theory]
        [InlineData(0)]
        [InlineData(-200)]
        public void NoCash_DropsTheBuys(double cash) =>
            Assert.Equal(["C"], SpreadBuys.Apply([Trade("A", 3_000), Trade("C", -500)], cash).Select(r => r.Symbol));

        /// <summary>$10,000 with $1,000 of cash, a neutral market and three stocks to buy.</summary>
        private static RebalancerTestHarness Account(params (string, string)[] config)
        {
            var h = new RebalancerTestHarness(config);
            h.Balance.TradableCash = 1_000;
            h.Predicter.MarketTrend = (0, 0);
            h.AddTicker("ONE", 90);
            h.AddTicker("TWO", 85);
            h.AddTicker("THREE", 80);
            return h;
        }

        [Fact]
        public async Task Rebalance_FitsTheBuysToTheCashAboveTheMinimumAndTheReserve()
        {
            (string, string)[] kept = [("CashMinimum", "200"), ("CashReserve:Enabled", "true"), ("CashReserve:SellToFill", "false")];
            using var ordered = Account(kept);
            using var spread = Account([On, .. kept]);

            var before = await ordered.Run();
            var after = await spread.Run();

            // $1,000 - $200 minimum - 5% of the $9,800 left = $310.
            Assert.True(before.Values.Sum(r => r.Diff) > 5_000);
            Assert.Equal(310, after.Values.Sum(r => r.Diff), 6);
            Assert.Equal(["ONE", "THREE", "TWO"], after.Keys.Order());
            Assert.All(after.Values, r => Assert.Equal(before[r.Symbol].Diff / before["ONE"].Diff, r.Diff / after["ONE"].Diff, 9));
            Assert.Equal(490, spread.Rebalancer.CashReserveTarget, 6);
        }

        [Fact]
        public async Task Rebalance_WithoutAReserve_SpreadsAllTheCash()
        {
            using var h = Account(On);
            Assert.Equal(1_000, (await h.Run()).Values.Sum(r => r.Diff), 6);
        }

        [Fact]
        public void ShippedSettings_HaveItOff() => AssertOff();
        private static void AssertOff([System.Runtime.CompilerServices.CallerFilePath] string source = "") =>
            Assert.False(SpreadBuys.IsEnabled(new ConfigurationBuilder().AddJsonFile(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "..", "NumbersGoUp", "appsettings.json"))).Build()));
    }
}
