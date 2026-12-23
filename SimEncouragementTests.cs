using NumbersGoUp.Models;
using NumbersGoUp.Services;
using NumbersGoUpBase.Services;
using NumbersGoUp.Utils;

namespace NumbersGoUp.Tests
{
    /// <summary>The simulator's sell encouragement for the cash reserve: the EncouragementMultiplier's logic on a bullish-run curve.</summary>
    [Collection("Simulator settings")]
    public class SimEncouragementTests : IDisposable
    {
        private readonly double _strength = SimPredicterService.BullEncourage;
        private readonly int _days = SimPredicterService.BullEncourageDays;
        public void Dispose() { SimPredicterService.BullEncourage = _strength; SimPredicterService.BullEncourageDays = _days; }

        /// <summary>A holding with no buy or sell signal of its own.</summary>
        private static (PerformanceTicker, double) Holding(string symbol, double value, double target, double score = 50, bool picked = false, double gain = 0) =>
            (new PerformanceTicker
            {
                Ticker = new Ticker { Symbol = symbol, PerformanceVector = score },
                MeetsRequirements = picked,
                TickerPrediction = new Prediction { RecentBarMetric = new BarMetric { SMASMA = 0 } },
                Position = new Position { Symbol = symbol, MarketValue = value, UnrealizedProfitLossPercent = gain }
            }, target);
        private static StockRebalancer Trade((PerformanceTicker T, double) holding, double diff) => new(holding.T.Ticker, diff, holding.T.TickerPrediction) { Position = holding.T.Position };
        private static List<StockRebalancer> None => new();

        [Theory]
        [InlineData(0, 0)]
        [InlineData(1, 0.8 / 14400)]
        [InlineData(30, 0.05)]
        [InlineData(60, 0.2)]
        [InlineData(120, 0.8)]
        [InlineData(400, 0.8)]
        public void Curve_StartsTinyAndGrowsWithTheBullishRun(int days, double expected)
        {
            SimPredicterService.BullEncourage = 0.8;
            SimPredicterService.BullEncourageDays = 120;
            Assert.Equal(expected, SimPredicterService.EncouragementCurve(days), 10);
        }

        [Fact]
        public void WeakEncouragement_SellsNothing_StrongerSells()
        {
            var holdings = new[] { Holding("A", 1000, 1000) };
            Assert.Empty(SimRebalancerService.EncourageSells(None, holdings, 0, 5000));
            Assert.Empty(SimRebalancerService.EncourageSells(None, holdings, 0.1, 5000));
            var sell = Assert.Single(SimRebalancerService.EncourageSells(None, holdings, 0.6, 5000));
            Assert.Equal(-600, sell.Diff, 6); // down to its target shrunk by 60%, as a negative EncouragementMultiplier does
        }

        [Fact]
        public void StocksThatMeetTheRequirements_ResistMore()
        {
            Assert.Empty(SimRebalancerService.EncourageSells(None, new[] { Holding("A", 1000, 1000, picked: true) }, 0.6, 5000));
        }

        [Fact]
        public void NeverSellsMoreThanTheReserveIsMissing_LowestScoreFirst()
        {
            var holdings = new[] { Holding("GOOD", 1000, 1000, 90), Holding("WEAK", 1000, 1000, 10), Holding("MID", 1000, 1000, 40) };
            var sells = SimRebalancerService.EncourageSells(None, holdings, 0.6, 700);
            Assert.Equal(new[] { ("WEAK", -600.0), ("MID", -100.0) }, sells.Select(s => (s.Symbol, Math.Round(s.Diff, 6))));
        }

        [Fact]
        public void TheDaysOwnSells_AreKeptAndCountTowardsTheReserve()
        {
            var holdings = new[] { Holding("A", 1000, 1000), Holding("B", 1000, 1000) };
            var own = new List<StockRebalancer> { Trade(holdings[0], -900) };
            Assert.Same(own, SimRebalancerService.EncourageSells(own, holdings, 0.6, 900));

            var more = SimRebalancerService.EncourageSells(own, holdings, 0.6, 1000);
            Assert.Equal(new[] { ("A", -900.0), ("B", -100.0) }, more.Select(s => (s.Symbol, Math.Round(s.Diff, 6))));
        }

        [Fact]
        public void EncouragedSell_ReplacesABuyOfTheSameStock()
        {
            var holding = Holding("A", 1000, 1000);
            var sells = SimRebalancerService.EncourageSells(new List<StockRebalancer> { Trade(holding, 200) }, new[] { holding }, 0.6, 5000);
            Assert.True(Assert.Single(sells).Diff < 0);
        }
    }
}
