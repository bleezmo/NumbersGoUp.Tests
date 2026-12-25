using Microsoft.Extensions.Logging;
using NumbersGoUp.Models;
using NumbersGoUpBase.Services;

namespace NumbersGoUp.Tests
{
    /// <summary>Holding a fixed share of the account in cash (FixedCash:Enabled).</summary>
    public class FixedCashTests
    {
        private static readonly (string, string) On = ("FixedCash:Enabled", "true");
        private static (string, string) Share(string share) => ("FixedCash:Share", share);

        /// <summary>Two holdings at $100 a share, one of them up 200%, in $10,000 of equity, with a buy pending for a third ticker.</summary>
        private static RebalancerTestHarness Holding(double cash, params (string, string)[] config)
        {
            var h = new RebalancerTestHarness(config);
            h.Balance.TradableCash = cash;
            h.AddTicker("AAA", 90);
            h.AddTicker("BBB", 80);
            h.AddTicker("NEW", 70);
            h.Hold("AAA", (10_000 - cash) / 2, unrealizedProfitLossPercent: 2);
            h.Hold("BBB", (10_000 - cash) / 2);
            return h;
        }

        [Fact]
        public void Settings_AreOffByDefault()
        {
            var settings = FixedCashSettings.From(TestConfig.Create());

            Assert.False(settings.Enabled);
            Assert.Equal((0.20, 0.05, 0.10), (settings.Share, settings.SellWhenShortBy, settings.DailyRate));
        }

        [Theory]
        [InlineData("0.4", 0.4)]
        [InlineData("0", 0)]
        [InlineData("0.95", 0.95)]
        [InlineData("20", 0.20)]   // meant as a percentage: must not become everything
        [InlineData("-0.1", 0.20)]
        [InlineData("lots", 0.20)]
        public void Share_IsRead_AndFallsBackWhenUnusable(string value, double expected)
        {
            Assert.Equal(expected, FixedCashSettings.From(TestConfig.Create(On, Share(value))).Share);
        }

        [Fact]
        public async Task Off_LeavesDecisionsAlone()
        {
            using var h = Holding(cash: 1_000, Share("0.4"));

            var decisions = await h.Run();

            Assert.Equal(0, h.Rebalancer.CashReserveTarget);
            Assert.DoesNotContain(decisions.Values, d => d.IsReserveTrim);
            Assert.True(decisions["NEW"].Diff > 0);
        }

        [Fact]
        public async Task WellShort_DropsBuys_AndTrimsEveryHoldingAlike()
        {
            // $1,000 short of 20%, sold in one day: 5 shares each, the big winner included.
            using var h = Holding(cash: 1_000, On, Share("0.2"));

            var decisions = await h.Run();

            Assert.Equal(2_000, h.Rebalancer.CashReserveTarget, 6);
            Assert.DoesNotContain(decisions.Values, d => d.Diff > 0);
            Assert.Equal(new[] { ("AAA", 5.0), ("BBB", 5.0) }, decisions.Values.Where(d => d.IsReserveTrim).Select(d => (d.Symbol, d.SellQty!.Value)).OrderBy(d => d.Symbol));
            Assert.True(h.Logged(LogLevel.Information, "Fixed cash: trimming $1,000.00 from 2 holdings"));
        }

        [Fact]
        public async Task SellsAtMostTheDailyRate()
        {
            using var h = Holding(cash: 0, On, Share("0.4"), ("FixedCash:DailyRate", "0.06"));

            var decisions = await h.Run();

            Assert.Equal(6, decisions.Values.Where(d => d.IsReserveTrim).Sum(d => d.SellQty!.Value)); // $600 of the $4,000 short
        }

        [Fact]
        public async Task ALittleShort_OnlyPausesBuys()
        {
            // $500 short: not more than the 5 points of equity that start sales.
            using var h = Holding(cash: 1_500, On, Share("0.2"));

            var decisions = await h.Run();

            Assert.DoesNotContain(decisions.Values, d => d.Diff > 0 || d.IsReserveTrim);
        }

        [Fact]
        public async Task CashAboveTheTarget_IsAllThatCanBeSpent()
        {
            using var h = Holding(cash: 3_000, On, Share("0.2"), ("SpreadBuys:Enabled", "true"));

            var decisions = await h.Run();

            Assert.Equal(2_000, h.Rebalancer.CashReserveTarget, 6);
            Assert.InRange(decisions.Values.Sum(d => Math.Max(d.Diff, 0)), 1, 1_000.01);
            Assert.DoesNotContain(decisions.Values, d => d.IsReserveTrim);
        }

        [Fact]
        public async Task HoldsTheSameShare_InABearishMarket_AndIgnoresTheReserve()
        {
            using var h = Holding(cash: 1_000, On, Share("0.2"), ("CashReserve:Enabled", "true"));
            h.Predicter.MarketTrend = (-1, 0);

            await h.Run();

            Assert.Equal(2_000, h.Rebalancer.CashReserveTarget, 6);
            Assert.Equal(0, h.Predicter.MarketTrendCalls);
            Assert.True(h.Logged(LogLevel.Warning, "ignored while fixed cash is on"));
        }

        [Fact]
        public async Task IsAShareOfWhatIsLeftAfterTheCashMinimum()
        {
            using var h = Holding(cash: 4_000, On, Share("0.2"), ("CashMinimum", "1000"));

            await h.Run();

            Assert.Equal(1_800, h.Rebalancer.CashReserveTarget, 6); // 20% of $9,000
        }
    }
}
