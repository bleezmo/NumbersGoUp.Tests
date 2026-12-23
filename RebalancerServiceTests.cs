using Microsoft.Extensions.Logging;

namespace NumbersGoUp.Tests
{
    /// <summary>
    /// RebalancerService: which tickers it picks, how it splits equity between them, and when a held position is worth
    /// topping up or trimming. Defaults: $10,000 equity, $5,000 cash, buy/sell predictions 0.6/0.4.
    /// </summary>
    public class RebalancerServiceTests
    {
        // ---- Selection and weighting ----

        [Fact]
        public async Task SingleTicker_GetsAllOfTheEquity()
        {
            using var h = new RebalancerTestHarness();
            h.AddTicker("AAA", 50);

            var decisions = await h.Run();

            Assert.InRange(decisions["AAA"].Diff, 9_999, 10_000);
            Assert.Null(decisions["AAA"].Position);
        }

        [Fact]
        public async Task HigherRankedTickers_GetLargerTargets_AndTargetsSumToEquity()
        {
            using var h = new RebalancerTestHarness();
            h.AddTicker("HIGH", 90);
            h.AddTicker("MID", 60);
            h.AddTicker("LOW", 30);

            var decisions = await h.Run();

            Assert.True(decisions["HIGH"].Diff > decisions["MID"].Diff);
            Assert.True(decisions["MID"].Diff > decisions["LOW"].Diff);
            Assert.InRange(decisions.Values.Sum(d => d.Diff), 9_997, 10_000); // each target rounds down
        }

        [Fact]
        public async Task OnlyTheTopMaxTickerCountAreBought()
        {
            using var h = new RebalancerTestHarness(("MaxTickerCount", "2"));
            h.AddTicker("A", 90);
            h.AddTicker("B", 80);
            h.AddTicker("C", 70);
            h.AddTicker("D", 70);

            var decisions = await h.Run();

            Assert.Equal(new[] { "A", "B" }, decisions.Keys.OrderBy(k => k));
        }

        [Fact]
        public async Task TickersWithoutAPositiveScore_AreNotBought()
        {
            using var h = new RebalancerTestHarness();
            h.AddTicker("GOOD", 10);
            h.AddTicker("ZERO", 0);
            h.AddTicker("NEGATIVE", -5);

            Assert.Equal(new[] { "GOOD" }, (await h.Run()).Keys);
        }

        [Fact]
        public async Task HeldTickerOutsideTheTop_IsNotToppedUp()
        {
            using var h = new RebalancerTestHarness(("MaxTickerCount", "1"));
            h.AddTicker("TOP", 90);
            h.AddTicker("HELD", 50);
            h.Hold("HELD", marketValue: 100); // far under any target

            var decisions = await h.Run();

            Assert.False(decisions.ContainsKey("HELD"));
            Assert.True(decisions.ContainsKey("TOP"));
        }

        [Fact]
        public async Task HeldTickerWithZeroScore_IsSoldOffEntirely()
        {
            using var h = new RebalancerTestHarness();
            h.AddTicker("KEEP", 80);
            h.AddTicker("DROP", 0);
            h.Hold("DROP", marketValue: 2_000);

            var decisions = await h.Run();

            Assert.Equal(-2_000, decisions["DROP"].Diff);
            Assert.Same(h.Positions[0], decisions["DROP"].Position);
        }

        [Fact]
        public async Task TickerWithoutPrediction_IsSkipped()
        {
            using var h = new RebalancerTestHarness();
            h.AddTicker("OK", 50);
            h.AddTicker("NOPRED", 90, buy: null);

            var decisions = await h.Run();

            Assert.Equal(new[] { "OK" }, decisions.Keys);
        }

        [Fact]
        public async Task HeldTickerWithoutPrediction_IsReported()
        {
            using var h = new RebalancerTestHarness();
            h.AddTicker("NOPRED", 90, buy: null);
            h.Hold("NOPRED", 1_000);

            Assert.Empty(await h.Run());
            Assert.True(h.Logged(LogLevel.Error, "Position exists for NOPRED but prediction returned null"));
        }

        // ---- New positions ----

        [Fact]
        public async Task NewPositions_NeedCash()
        {
            using var h = new RebalancerTestHarness();
            h.Balance.TradableCash = 0;
            h.AddTicker("AAA", 50);

            Assert.Empty(await h.Run());
        }

        // ---- Existing positions ----

        [Fact]
        public async Task PositionWellUnderTarget_IsToppedUp()
        {
            using var h = new RebalancerTestHarness();
            h.AddTicker("AAA", 50);
            h.Hold("AAA", marketValue: 5_000);

            var decision = (await h.Run())["AAA"];

            Assert.InRange(decision.Diff, 4_999, 5_000);
            Assert.NotNull(decision.Position);
        }

        [Fact]
        public async Task PositionSlightlyUnderTarget_IsLeftAlone()
        {
            using var h = new RebalancerTestHarness();
            h.AddTicker("AAA", 50);
            h.Hold("AAA", marketValue: 9_500); // ~5% under; changes under 10% are ignored

            Assert.Empty(await h.Run());
        }

        [Fact]
        public async Task PositionUnderTarget_IsNotToppedUpWhenCashCannotBuyAShare()
        {
            using var h = new RebalancerTestHarness();
            h.Balance.TradableCash = 99;
            h.AddTicker("AAA", 50);
            h.Hold("AAA", marketValue: 5_000, lastPrice: 100);

            Assert.Empty(await h.Run());
        }

        [Fact]
        public async Task PositionWellOverTarget_IsTrimmedWhenTheSellSignalIsStrong()
        {
            using var h = new RebalancerTestHarness();
            h.AddTicker("LEADER", 90);
            h.AddTicker("OVER", 10, buy: 0, sell: 1);
            h.Hold("OVER", marketValue: 9_000);

            var decision = (await h.Run())["OVER"];

            Assert.True(decision.Diff < -5_000, $"diff {decision.Diff}");
            Assert.True(decision.Diff > -9_000);
        }

        [Fact]
        public async Task PositionOverTarget_IsKeptWhenTheBuySignalOutweighsTheSellSignal()
        {
            using var h = new RebalancerTestHarness();
            h.AddTicker("LEADER", 90);
            h.AddTicker("OVER", 10, buy: 1, sell: 1);
            h.Hold("OVER", marketValue: 9_000);

            Assert.False((await h.Run()).ContainsKey("OVER"));
        }

        [Fact]
        public async Task LosingPositions_AreTrimmedMoreReadilyThanWinningOnes()
        {
            async Task<bool> Trimmed(double unrealized)
            {
                using var h = new RebalancerTestHarness();
                h.AddTicker("LEADER", 90);
                h.AddTicker("OVER", 10, buy: 0, sell: 0.5);
                h.Hold("OVER", marketValue: 9_000, unrealizedProfitLossPercent: unrealized);
                return (await h.Run()).ContainsKey("OVER");
            }

            Assert.True(await Trimmed(-0.5));
            Assert.False(await Trimmed(1.0));
        }

        [Theory]
        [InlineData(1.0, true)]  // strong sell signal: trimmed
        [InlineData(0.5, false)] // moderate sell signal on a flat position: held
        public async Task FlatPositionOverTarget_IsTrimmedOnlyOnAStrongSellSignal(double sell, bool trimmed)
        {
            using var h = new RebalancerTestHarness();
            h.AddTicker("LEADER", 90);
            h.AddTicker("OVER", 10, buy: 0, sell: sell);
            h.Hold("OVER", marketValue: 9_000, unrealizedProfitLossPercent: 0);

            Assert.Equal(trimmed, (await h.Run()).ContainsKey("OVER"));
        }

        [Fact]
        public async Task PositionWithoutMarketValue_IsReportedAndLeftAlone()
        {
            using var h = new RebalancerTestHarness();
            h.AddTicker("HALT", 50);
            h.Hold("HALT", 1_000).MarketValue = null;

            Assert.Empty(await h.Run());
            Assert.True(h.Logged(LogLevel.Error, "Unable to rebalance HALT. Position unavailable"));
        }

        [Fact]
        public async Task PositionWithoutATicker_IsReported()
        {
            using var h = new RebalancerTestHarness();
            h.AddTicker("AAA", 50);
            h.Hold("UNKNOWN", 1_000);

            await h.Run();

            Assert.True(h.Logged(LogLevel.Error, "Ticker not found for position UNKNOWN. Manual intervention required"));
        }

        // ---- Guards ----

        [Fact]
        public async Task NoEquity_ReturnsNothing()
        {
            using var h = new RebalancerTestHarness();
            h.Balance.TradeableEquity = 0.5;
            h.AddTicker("AAA", 50);

            Assert.Empty(await h.Run());
            Assert.True(h.Logged(LogLevel.Error, "No equity available"));
            Assert.Empty(h.Predicter.SeenEncouragement);
        }

        [Fact]
        public async Task NoTickers_ReturnsNothing()
        {
            using var h = new RebalancerTestHarness();

            Assert.Empty(await h.Run());
            Assert.True(h.Logged(LogLevel.Error, "Total Performance calculation error"));
        }

        // ---- Encouragement and the cash minimum ----

        [Theory]
        [InlineData(null, 0.0)]
        [InlineData("0.5", 0.5)]
        [InlineData("5", 1.0)]   // clamped
        [InlineData("-5", -1.0)] // clamped
        public async Task Encouragement_ComesFromConfigurationWhenCashIsHealthy(string configured, double expected)
        {
            using var h = new RebalancerTestHarness(configured == null ? Array.Empty<(string, string)>() : new[] { ("EncouragementMultiplier", configured) });
            h.AddTicker("AAA", 50);

            await h.Run();

            Assert.Equal(expected, Assert.Single(h.Predicter.SeenEncouragement));
        }

        [Theory]
        [InlineData(250, null, -0.75)]   // 25% of the minimum held
        [InlineData(0, null, -1.0)]
        [InlineData(250, "-0.9", -0.9)]  // a more negative configured value wins
        public async Task Encouragement_TurnsNegativeBelowTheCashMinimum(double cash, string configured, double expected)
        {
            var config = new List<(string, string)> { ("CashMinimum", "1000") };
            if (configured != null) { config.Add(("EncouragementMultiplier", configured)); }
            using var h = new RebalancerTestHarness(config.ToArray());
            h.Balance.TradableCash = cash;
            h.AddTicker("AAA", 50);

            await h.Run();

            Assert.Equal(expected, Assert.Single(h.Predicter.SeenEncouragement), 10);
        }

        [Theory]
        [InlineData(-1, null, -0.002)]     // $1 overdraft on $10,000: barely matters
        [InlineData(-250, null, -0.5)]     // 2.5% of equity
        [InlineData(-500, null, -1.0)]     // 5% of equity: full strength
        [InlineData(-5_000, null, -1.0)]   // capped
        [InlineData(-1, "-0.9", -0.9)]     // a more negative configured value wins
        public async Task Overdraft_WithoutCashMinimum_ScalesWithItsSize(double cash, string configured, double expected)
        {
            using var h = new RebalancerTestHarness(configured == null ? Array.Empty<(string, string)>() : new[] { ("EncouragementMultiplier", configured) });
            h.Balance.TradableCash = cash;
            h.AddTicker("AAA", 50);

            await h.Run();

            Assert.Equal(expected, Assert.Single(h.Predicter.SeenEncouragement), 10);
        }

        [Fact]
        public async Task OneDollarOverdraft_DoesNotSellAPosition()
        {
            // Previously a $1 overdraft cut the equity to invest to ~$20, so a held position on a sell signal was sold off.
            using var h = new RebalancerTestHarness();
            h.Balance.TradableCash = -1;
            h.AddTicker("AAA", 50, buy: 0, sell: 1);
            h.Hold("AAA", marketValue: 10_000);

            Assert.Empty(await h.Run());
        }

        [Fact]
        public async Task LargeOverdraft_SellsEnoughToCoverIt_LowestValueFirst()
        {
            // Previously a large overdraft was treated as normal and nothing was sold to cover it.
            using var h = new RebalancerTestHarness();
            h.Balance.TradableCash = -2_000; // 20% of equity
            h.AddTicker("WEAK", 20);
            h.AddTicker("STRONG", 80);
            h.Hold("WEAK", 2_500);
            h.Hold("STRONG", 6_000);

            var decisions = await h.Run();

            Assert.Equal(new[] { "WEAK" }, decisions.Keys);
            Assert.Equal(-2_500, decisions["WEAK"].Diff);
        }

        [Fact]
        public async Task NegativeEncouragement_ShrinksTheEquityToInvest()
        {
            using var h = new RebalancerTestHarness(("CashMinimum", "1000"));
            h.Balance.TradableCash = 250; // encouragement -0.75 -> invest 25% of the $9,000 left after the minimum
            h.AddTicker("AAA", 50, buy: 0, sell: 1);
            h.Hold("AAA", 9_750);

            Assert.InRange((await h.Run())["AAA"].Diff, 2_249 - 9_750, 2_250 - 9_750);
        }

        // ---- The cash minimum is set aside: neither equity nor cash ----

        private static readonly (string, string)[] CapAndReserve = [("PositionCap:Enabled", "true"), ("CashReserve:Enabled", "true"), ("CashReserve:SellToFill", "false")];

        private static RebalancerTestHarness MixedHoldings(double equity, double cash, params (string, string)[] config)
        {
            var h = new RebalancerTestHarness(CapAndReserve.Concat(config).ToArray());
            h.Balance.TradeableEquity = equity;
            h.Balance.TradableCash = cash;
            h.Predicter.MarketTrend = (0, 0);
            h.AddTicker("CAPPED", 90);
            h.AddTicker("SMALL", 80);
            h.AddTicker("WEAK", 10, buy: 0, sell: 1);
            h.AddTicker("NEW", 85);
            h.Hold("CAPPED", 3_000);
            h.Hold("SMALL", 200);
            h.Hold("WEAK", 2_800);
            return h;
        }

        [Theory]
        [InlineData(2_000)] // plenty of cash
        [InlineData(700)]   // just over the reserve
        [InlineData(300)]   // under the reserve
        [InlineData(0)]     // exactly at the minimum
        public async Task CashMinimum_TradesLikeAnAccountWithoutThatMoney(double cash)
        {
            using var smaller = MixedHoldings(6_000 + cash, cash);
            using var withMinimum = MixedHoldings(6_000 + cash + 4_000, cash + 4_000, ("CashMinimum", "4000"));

            var expected = await smaller.Run();
            var actual = await withMinimum.Run();

            Assert.NotEmpty(expected);
            Assert.Equal(expected.Values.Select(r => (r.Symbol, r.Diff, r.SellQty)).OrderBy(r => r.Symbol), actual.Values.Select(r => (r.Symbol, r.Diff, r.SellQty)).OrderBy(r => r.Symbol));
            Assert.Equal((6_000 + cash) * 0.05, withMinimum.Rebalancer.CashReserveTarget, 6);
            Assert.Equal(smaller.Rebalancer.CashReserveTarget, withMinimum.Rebalancer.CashReserveTarget, 6);
        }

        [Fact]
        public async Task CashAtTheMinimum_IsNoCashForTheReserve_SoNothingIsBought()
        {
            // The $4,000 minimum would more than cover the 5% reserve if it counted towards it.
            using var h = MixedHoldings(10_000, 4_000, ("CashMinimum", "4000"));
            Assert.DoesNotContain((await h.Run()).Values, d => d.Diff > 0);
            Assert.True(h.Logged(LogLevel.Information, "cash $0.00 besides the $4,000.00 minimum"));
        }

        [Fact]
        public async Task CashMinimumOverTheWholeAccount_SkipsTheRebalance_InsteadOfSellingEverything()
        {
            using var h = MixedHoldings(10_000, 4_000, ("CashMinimum", "40000"));
            Assert.Empty(await h.Run());
            Assert.True(h.Logged(LogLevel.Error, "No equity available beyond the $40,000.00 cash minimum"));
        }

        [Fact]
        public async Task BelowTheCashMinimum_SellsOnlyEnoughToCoverTheShortfall_LowestValueFirst()
        {
            using var h = new RebalancerTestHarness(("CashMinimum", "1000"));
            h.Balance.TradableCash = 0; // $1,000 short; nothing should be bought
            h.AddTicker("WEAK", 20);
            h.AddTicker("MID", 50);
            h.AddTicker("STRONG", 80);
            h.AddTicker("NEW", 90);
            h.Hold("WEAK", 600);
            h.Hold("MID", 500);
            h.Hold("STRONG", 3_000);

            var decisions = await h.Run();

            // Sorted by sell value (score here): WEAK covers $600, MID the rest; STRONG is kept.
            Assert.Equal(new[] { "MID", "WEAK" }, decisions.Keys.OrderBy(k => k));
            Assert.All(decisions.Values, d => Assert.True(d.Diff < 0));
        }

        [Fact]
        public async Task BelowTheCashMinimum_SellsLosingPositionsBeforeWinningOnes()
        {
            using var h = new RebalancerTestHarness(("CashMinimum", "1000"));
            h.Balance.TradableCash = 0;
            h.AddTicker("WINNER", 50);
            h.AddTicker("LOSER", 50);
            h.Hold("WINNER", 2_000, unrealizedProfitLossPercent: 0.5); // sell value 50 x 1.5
            h.Hold("LOSER", 2_000, unrealizedProfitLossPercent: -0.5); // sell value 50 x 0.5

            // Sell value = score x (1 + unrealized P/L) x (1 - SMA signal); the lowest is sold first.
            Assert.Equal(new[] { "LOSER" }, (await h.Run()).Keys);
        }

        [Fact]
        public async Task BelowTheCashMinimum_SellsPositionsWithAHighSmaSignalFirst()
        {
            using var h = new RebalancerTestHarness(("CashMinimum", "1000"));
            h.Balance.TradableCash = 0;
            h.AddTicker("CALM", 50, smaSma: 0);
            h.AddTicker("STRETCHED", 50, smaSma: 80); // sell value 50 x (1 - 0.8)
            h.Hold("CALM", 2_000);
            h.Hold("STRETCHED", 2_000);

            Assert.Equal(new[] { "STRETCHED" }, (await h.Run()).Keys);
        }
    }
}
