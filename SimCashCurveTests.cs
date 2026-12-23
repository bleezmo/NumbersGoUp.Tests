using NumbersGoUp.Services;

namespace NumbersGoUp.Tests
{
    /// <summary>The simulator's curved rise of the cash reserve target (SimBullCashCurve).</summary>
    public class SimCashCurveTests
    {
        private const double Max = 0.10;
        private const int Days = 200;
        /// <summary>A bearish day without a reserve, then a market that is fully bullish for good.</summary>
        private static double[] Bullish(string curve, int days = 260) =>
            SimPredicterService.CurvedTargets([0, .. Enumerable.Repeat(Max, days)], [0, .. Enumerable.Range(1, days)], Max, curve, Days);

        [Theory]
        [InlineData("level:2", 2)]
        [InlineData("climb:2", 2)]
        [InlineData("run:2", 2)]
        [InlineData("level:3", 3)]
        [InlineData("climb:3", 3)]
        [InlineData("run:3", 3)]
        public void FromNothing_EveryCurve_StartsSmall_SpeedsUp_AndIsFullAfter200Days(string curve, double power)
        {
            var targets = Bullish(curve);
            foreach (var day in new[] { 1, 50, 100, 150, 199, 200 }) { Assert.Equal(Max * Math.Pow(day / 200.0, power), targets[day], 9); }
            Assert.True(targets[199] < Max);
            Assert.All(targets[200..], t => Assert.Equal(Max, t, 9));
        }

        [Fact]
        public void AStraightCurve_IsTheConstantRise()
        {
            var random = new Random(3);
            var market = Enumerable.Range(0, 1500).Select(i => Max * Math.Clamp(Math.Sin(i / 90.0) + random.NextDouble() - 0.5, 0, 1)).ToArray();
            var constant = (double[])market.Clone();
            for (var i = 1; i < constant.Length; i++) { constant[i] = Math.Min(constant[i], constant[i - 1] + 0.0005); }
            var curved = SimPredicterService.CurvedTargets(market, new int[market.Length], Max, "level:1", Days);
            for (var i = 0; i < constant.Length; i++) { Assert.Equal(constant[i], curved[i], 9); }
        }

        [Fact]
        public void AfterAFall_TheCurvesDiffer_InWhereTheyGoOnFrom()
        {
            // 150 bullish days, a dip to a 2% target while the market stays bullish, then fully bullish again.
            double[] market = [0, .. Enumerable.Repeat(Max, 150), 0.02, .. Enumerable.Repeat(Max, 250)];
            int[] streak = [0, .. Enumerable.Range(1, 401)];
            double[] Run(string curve) => SimPredicterService.CurvedTargets(market, streak, Max, curve, Days);
            foreach (var curve in new[] { "level:2", "climb:2", "run:2" }) { Assert.Equal(0.02, Run(curve)[151], 9); } // down at once
            // By level: as at 2% on the way up, which is day 89.4 of the curve, so full 110.6 days later.
            Assert.Equal(Max * Math.Pow((200 * Math.Sqrt(0.2) + 10) / 200, 2), Run("level:2")[161], 9);
            Assert.True(Run("level:2")[261] < Max);
            Assert.Equal(Max, Run("level:2")[262], 9);
            // By climb: from the start again, full 200 days later.
            Assert.Equal(0.02 + 0.08 * Math.Pow(10 / 200.0, 2), Run("climb:2")[161], 9);
            Assert.Equal(Max, Run("climb:2")[351], 9);
            // By run: still at the speed of a 152-day run.
            Assert.Equal(0.02 + Max * (Math.Pow(161 / 200.0, 2) - Math.Pow(151 / 200.0, 2)), Run("run:2")[161], 9);
        }

        [Fact]
        public void ARunCurve_WaitsUntilTheMarketIsBullish() =>
            Assert.Equal([0, 0, 0, Max / 40000], SimPredicterService.CurvedTargets([0, 0.01, 0.02, 0.06], [0, 0, 0, 1], Max, "run:2", Days), new Near());

        private sealed class Near : IEqualityComparer<double>
        {
            public bool Equals(double x, double y) => Math.Abs(x - y) < 1e-12;
            public int GetHashCode(double x) => 0;
        }
    }
}
