using Microsoft.Extensions.Logging;
using NumbersGoUp.Models;
using NumbersGoUp.Services;
using NumbersGoUp.Utils;
using NumbersGoUpBase.Services;

namespace NumbersGoUp.Tests
{
    /// <summary>
    /// The cash reserve (CashReserve:Enabled): the market measure, the target and trim rate, how the rebalancer trims for it,
    /// and how the trader keeps it.
    /// </summary>
    public class CashReserveTests
    {
        private static readonly (string, string) On = ("CashReserve:Enabled", "true");
        private static readonly CashReserveSettings Defaults = new() { Enabled = true };

        // ---- Market measure ----

        private static IEnumerable<IEnumerable<(long, double)>> Market(int tickers, int days, Func<int, double> close) =>
            Enumerable.Range(0, tickers).Select(_ => Enumerable.Range(0, days).Select(d => ((long)d * 86_400_000, close(d))));

        [Fact]
        public void MarketTrend_SteadyRise_IsBullish_AndCountsTheRun()
        {
            var trend = MarketTrend.Compute(Market(25, 200, d => 100 * Math.Pow(1.002, d)));

            Assert.Equal(199, trend.Days.Length); // the first day has no return
            Assert.InRange(trend.Bullish[^1], 0.8, 1.0); // a steady trend reads about 0.46 of a band, scaled by 1/0.5
            Assert.Equal(0, trend.Bullish[MarketTrend.SLOW_DAYS - 2]); // not enough history yet
            Assert.Equal(199 - (MarketTrend.SLOW_DAYS - 1), trend.Streak[^1]);
        }

        [Fact]
        public void MarketTrend_SteadyFall_IsBearish_WithNoRun()
        {
            var trend = MarketTrend.Compute(Market(25, 200, d => 100 * Math.Pow(0.998, d)));

            Assert.InRange(trend.Bullish[^1], -1.0, -0.8);
            Assert.Equal(0, trend.Streak[^1]);
        }

        [Fact]
        public void MarketTrend_IgnoresDaysWithTooFewTickers()
        {
            Assert.Empty(MarketTrend.Compute(Market(MarketTrend.MIN_TICKERS_PER_DAY - 1, 200, d => 100 + d)).Days);
        }

        // ---- Settings, target and trim rate ----

        [Fact]
        public void Settings_AreOffByDefault_WithTheSimulatedValues()
        {
            var settings = CashReserveSettings.From(TestConfig.Create());

            Assert.False(settings.Enabled);
            Assert.Equal((0.10, 0.05, 0.005, 60, 1.0), (settings.Max, settings.Neutral, settings.DailyRate, settings.RampDays, settings.SkipWinnersFullAt));
        }

        [Fact]
        public void Settings_AreReadFromTheCashReserveSection()
        {
            var settings = CashReserveSettings.From(TestConfig.Create(On, ("CashReserve:Max", "0.2"), ("CashReserve:Neutral", "0.04"),
                ("CashReserve:DailyRate", "0.01"), ("CashReserve:RampDays", "30"), ("CashReserve:SkipWinnersFullAt", "0")));

            Assert.True(settings.Enabled);
            Assert.Equal((0.2, 0.04, 0.01, 30, 0.0), (settings.Max, settings.Neutral, settings.DailyRate, settings.RampDays, settings.SkipWinnersFullAt));
        }

        [Theory]
        [InlineData(1.0, 0.10)]
        [InlineData(0.5, 0.075)]
        [InlineData(0.0, 0.05)]
        [InlineData(-0.5, 0.025)]
        [InlineData(-1.0, 0.0)]
        [InlineData(3.0, 0.10)]
        public void TargetShare_RisesWithBullishness_AndFallsToZeroWhenFullyBearish(double bullish, double expected)
        {
            Assert.Equal(expected, CashReserve.TargetShare(bullish, Defaults), 10);
        }

        [Theory]
        [InlineData(0, 0.0)]
        [InlineData(30, 0.00125)]
        [InlineData(60, 0.005)]
        [InlineData(200, 0.005)]
        public void SellRate_GrowsWithTheSquareOfTheBullishRun(int streak, double expected)
        {
            Assert.Equal(expected, CashReserve.SellRate(streak, Defaults), 10);
        }

        // ---- Rebalancer ----

        /// <summary>Two holdings of $4,500 at $100 a share and $1,000 cash in $10,000 of equity, with a buy pending for a third ticker.</summary>
        private static RebalancerTestHarness Holding(double bullish, int streak, params (string, string)[] config)
        {
            var h = new RebalancerTestHarness(config);
            h.Balance.TradableCash = 1_000;
            h.AddTicker("AAA", 90);
            h.AddTicker("BBB", 80);
            h.AddTicker("NEW", 70);
            h.Hold("AAA", 4_500);
            h.Hold("BBB", 4_500);
            h.Predicter.MarketTrend = (bullish, streak);
            return h;
        }

        [Fact]
        public async Task Off_LeavesDecisionsAlone_AndKeepsNoReserve()
        {
            using var h = Holding(bullish: 1, streak: 100);

            var decisions = await h.Run();

            Assert.Equal(0, h.Rebalancer.CashReserveTarget);
            Assert.Equal(0, h.Predicter.MarketTrendCalls);
            Assert.DoesNotContain(decisions.Values, d => d.IsReserveTrim);
            Assert.True(decisions["NEW"].Diff > 0);
        }

        [Fact]
        public async Task CashUnderTheTarget_DropsBuys_AndTrimsWholeSharesProRata()
        {
            // Fully bullish with a 20% maximum: target $2,000 against $1,000 of cash.
            using var h = Holding(bullish: 1, streak: 100, On, ("CashReserve:Max", "0.2"), ("CashReserve:DailyRate", "0.05"));

            var decisions = await h.Run();

            Assert.Equal(2_000, h.Rebalancer.CashReserveTarget, 6);
            Assert.DoesNotContain(decisions.Values, d => d.Diff > 0);
            // $1,000 short, at most 5% of equity ($500) a day: 2.5 shares each, rounded to 5 shares in all.
            var trims = decisions.Values.Where(d => d.IsReserveTrim).ToArray();
            Assert.Equal(5, trims.Sum(t => t.SellQty!.Value));
            Assert.All(trims, t => Assert.Equal(-t.SellQty!.Value * 100, t.Diff, 6));
            Assert.Equal(new[] { "AAA", "BBB" }, trims.Select(t => t.Symbol).OrderBy(s => s));
            Assert.True(h.Logged(LogLevel.Information, "Cash reserve: trimming $500.00 from 2 holdings"));
        }

        [Fact]
        public async Task Trims_RampUpOverTheBullishRun()
        {
            using var h = Holding(bullish: 1, streak: 1, On, ("CashReserve:Max", "0.2"), ("CashReserve:DailyRate", "0.05"));

            var decisions = await h.Run();

            // One day into the run the rate is 5%·(1/60)² of equity ≈ $0.14: under half a share, so nothing is sold yet.
            Assert.DoesNotContain(decisions.Values, d => d.IsReserveTrim);
            Assert.DoesNotContain(decisions.Values, d => d.Diff > 0);
        }

        [Fact]
        public async Task Winners_AreTrimmedLess_AndNotAtAllPastTheFullGain()
        {
            using var h = new RebalancerTestHarness(On, ("CashReserve:Max", "0.2"), ("CashReserve:DailyRate", "0.05"));
            h.Balance.TradableCash = 1_000;
            h.AddTicker("WIN", 90);
            h.AddTicker("LAG", 80);
            h.Hold("WIN", 4_500, unrealizedProfitLossPercent: 1.2);
            h.Hold("LAG", 4_500, unrealizedProfitLossPercent: 0.5);
            h.Predicter.MarketTrend = (1, 100);

            var decisions = await h.Run();

            var trim = Assert.Single(decisions.Values, d => d.IsReserveTrim);
            // $500 pro rata is 2.5 shares each; LAG (up 50%) gets half of that, rounded to 1 share, and WIN (up 120%) none.
            Assert.Equal(("LAG", 1.0), (trim.Symbol, trim.SellQty!.Value));
        }

        [Theory]
        [InlineData(null, 1.0)]
        [InlineData(-0.3, 1.0)]
        [InlineData(0.0, 1.0)]
        [InlineData(0.25, 0.75)]
        [InlineData(0.5, 0.5)]
        [InlineData(1.0, 0.0)]
        [InlineData(2.0, 0.0)]
        public void TrimWeight_FallsLinearlyWithGain_ToNoneAtTheFullGain(double? gain, double expected)
        {
            Assert.Equal(expected, CashReserve.TrimWeight(gain, Defaults), 10);
            Assert.Equal(1.0, CashReserve.TrimWeight(gain, new CashReserveSettings { SkipWinnersFullAt = 0 }), 10);
        }

        [Fact]
        public async Task CashAtOrAboveTheTarget_TradesNormally()
        {
            using var h = Holding(bullish: 0, streak: 0, On); // neutral: 5% = $500, cash $1,000

            var decisions = await h.Run();

            Assert.Equal(500, h.Rebalancer.CashReserveTarget, 6);
            Assert.DoesNotContain(decisions.Values, d => d.IsReserveTrim);
            Assert.True(decisions["NEW"].Diff > 0);
        }

        [Fact]
        public async Task FullyBearish_KeepsNoReserve()
        {
            using var h = Holding(bullish: -1, streak: 0, On);

            await h.Run();

            Assert.Equal(0, h.Rebalancer.CashReserveTarget);
        }

        [Fact]
        public async Task MarketUnavailable_KeepsTheNeutralReserve_WithoutTrimming()
        {
            using var h = Holding(bullish: 0, streak: 0, On, ("CashReserve:Neutral", "0.2"));
            h.Predicter.MarketTrend = null;

            var decisions = await h.Run();

            Assert.Equal(2_000, h.Rebalancer.CashReserveTarget, 6);
            Assert.DoesNotContain(decisions.Values, d => d.IsReserveTrim);
            Assert.DoesNotContain(decisions.Values, d => d.Diff > 0);
            Assert.True(h.Logged(LogLevel.Error, "market bullishness unavailable"));
        }

        // ---- Gradual target and SellToFill ----

        [Fact]
        public void Settings_GradualTargetAndNoSelling_AreOffByDefault()
        {
            var settings = CashReserveSettings.From(TestConfig.Create(On));
            Assert.Equal(0, settings.DailyTargetRise);
            Assert.True(settings.SellToFill);
            settings = CashReserveSettings.From(TestConfig.Create(On, ("CashReserve:DailyTargetRise", "0.001"), ("CashReserve:SellToFill", "false")));
            Assert.Equal(0.001, settings.DailyTargetRise);
            Assert.False(settings.SellToFill);
            Assert.True(CashReserveSettings.From(TestConfig.Create(On, ("CashReserve:SellToFill", "nope"))).SellToFill);
        }

        [Fact]
        public void GradualTarget_RisesALittleADay_AndFallsAtOnce()
        {
            var settings = new CashReserveSettings { DailyTargetRise = 0.01 };
            Assert.Equal(0.05, CashReserve.TargetShare([0.0], settings), 10);
            Assert.Equal(0.07, CashReserve.TargetShare([0.0, 1, 1], settings), 10);
            Assert.Equal(0.10, CashReserve.TargetShare([0.0, 1, 1, 1, 1, 1, 1, 1], settings), 10); // no further than the full target
            Assert.Equal(0.025, CashReserve.TargetShare([0.0, 1, 1, -0.5], settings), 10);          // down straight away
            Assert.Equal(0.035, CashReserve.TargetShare([0.0, 1, 1, -0.5, 1], settings), 10);       // then climbs again from there
            Assert.Equal(0.10, CashReserve.TargetShare([-1.0, 1], Defaults), 10);                   // no limit by default
        }

        [Theory]
        [InlineData(0.001, 100)]
        [InlineData(0.0005, 200)]
        public void GradualTarget_HistoryIsLongEnoughToForgetTheStart(double rise, int least)
        {
            var settings = new CashReserveSettings { DailyTargetRise = rise };
            var random = new Random(1);
            var bullish = Enumerable.Range(0, 1500).Select(i => Math.Clamp(Math.Sin(i / 40.0) + random.NextDouble() - 0.5, -1, 1)).ToArray();
            var days = CashReserve.TargetHistoryDays(settings);
            Assert.InRange(days, least, least + 2);
            for (var last = days; last < bullish.Length; last++)
            {
                Assert.Equal(CashReserve.TargetShare(bullish[..(last + 1)], settings), CashReserve.TargetShare(bullish[(last + 1 - days)..(last + 1)], settings), 10);
            }
        }

        [Fact]
        public async Task GradualTarget_IsUsedForBuysAndTrims()
        {
            // The market jumped to fully bullish 3 days ago: $500 at neutral plus $100 a day, against $1,000 for the full target.
            using var h = Holding(bullish: 1, streak: 3, On, ("CashReserve:DailyTargetRise", "0.01"));
            h.Predicter.BullishHistory = [0, 1, 1, 1];

            await h.Run();

            Assert.Equal(800, h.Rebalancer.CashReserveTarget, 6);
            Assert.Equal(11, h.Predicter.HistoryDaysAsked);
            Assert.True(h.Logged(LogLevel.Information, "rising gradually to"));
        }

        [Fact]
        public async Task GradualTarget_Off_ReadsNoHistory()
        {
            using var h = Holding(bullish: 1, streak: 100, On);
            await h.Run();
            Assert.Null(h.Predicter.HistoryDaysAsked);
            Assert.Equal(1_000, h.Rebalancer.CashReserveTarget, 6);
        }

        [Fact]
        public async Task GradualTarget_WithoutHistory_UsesTheFullTarget()
        {
            using var h = Holding(bullish: 1, streak: 100, On, ("CashReserve:DailyTargetRise", "0.01"));
            h.Predicter.BullishHistory = null;
            await h.Run();
            Assert.Equal(1_000, h.Rebalancer.CashReserveTarget, 6);
        }

        [Fact]
        public async Task SellToFillOff_PausesBuys_ButSellsNothingForTheReserve()
        {
            // The same case as CashUnderTheTarget_DropsBuys_AndTrimsWholeSharesProRata, which trims $500.
            using var h = Holding(bullish: 1, streak: 100, On, ("CashReserve:Max", "0.2"), ("CashReserve:DailyRate", "0.05"), ("CashReserve:SellToFill", "false"));

            var decisions = await h.Run();

            Assert.Equal(2_000, h.Rebalancer.CashReserveTarget, 6);
            Assert.DoesNotContain(decisions.Values, d => d.IsReserveTrim || d.Diff > 0);
        }

        [Fact]
        public async Task SellToFillOff_KeepsNormalSells_AndTheCap()
        {
            using var h = Holding(bullish: 1, streak: 100, On, ("CashReserve:Max", "0.2"), ("CashReserve:SellToFill", "false"), ("PositionCap:Enabled", "true"));

            var decisions = await h.Run();

            Assert.Equal(-2_500, decisions["AAA"].Diff, 6); // $4,500 down to 20% of $10,000
            Assert.Equal(-2_500, decisions["BBB"].Diff, 6);
            Assert.DoesNotContain(decisions.Values, d => d.IsReserveTrim);
        }

        // ---- Waiting for a record high ----

        private static readonly (string, string) Wait = ("CashReserve:WaitForRecordHigh", "true");
        private static readonly CashReserveSettings Waiting = new() { Enabled = true, WaitForRecordHigh = true };

        [Fact]
        public void MarketTrend_CountsADayOnce_WhenTickersBarsHaveDifferentTimes()
        {
            // Schwab gives half the tickers' bars 05:00 UTC and the other half's 06:00.
            long At(int ticker, int day) => (long)day * 86_400_000 + (5 + ticker % 2) * 3_600_000;
            var trend = MarketTrend.Compute(Enumerable.Range(0, 50).Select(t => Enumerable.Range(0, 200).Select(d => (At(t, d), 100 * Math.Pow(1.002, d)))));

            Assert.Equal(199, trend.Days.Length);
            Assert.Equal(At(1, 199), trend.Days[^1]);
            Assert.Equal(199 - (MarketTrend.SLOW_DAYS - 1), trend.Streak[^1]);
        }

        [Fact]
        public void RecordHighs_AreClosesAboveEveryEarlierOne_MatchedByDate()
        {
            static long Day(int d, int hour) => (long)d * 86_400_000 + hour * 3_600_000;
            var closes = new[] { 100.0, 120, 110, 120, 121, 119, 130 }.Select((c, d) => (Day(d, 6), c)).Reverse(); // any order

            var records = MarketTrend.RecordHighs(Enumerable.Range(2, 6).Select(d => Day(d, 5)).ToArray(), closes);

            // Days 2 to 7: equalling the 120 isn't a record, and day 7 has no close.
            Assert.Equal(new[] { false, false, true, false, true, false }, records);
        }

        [Fact]
        public void WaitForRecordHigh_IsOffByDefault()
        {
            Assert.False(CashReserveSettings.From(TestConfig.Create(On)).WaitForRecordHigh);
            Assert.True(CashReserveSettings.From(TestConfig.Create(On, Wait)).WaitForRecordHigh);
        }

        public static TheoryData<string, (double, bool)[], double, bool> RecordCases => new()
        {
            { "no bearish day yet", new[] { (0.5, false), (1.0, false) }, 0.10, false },
            { "bearish: spent as it deepens", new[] { (1.0, false), (-0.5, false) }, 0.025, true },
            { "bearish: not rebuilt as it eases", new[] { (1.0, false), (-0.8, false), (-0.2, false) }, 0.01, true },
            { "bullish again without a record", new[] { (1.0, false), (-0.5, false), (1.0, false) }, 0, true },
            { "a record while still bearish", new[] { (-0.5, true), (1.0, false) }, 0, true },
            { "a record on a neutral day", new[] { (-0.5, false), (0.0, true), (1.0, false) }, 0, true },
            { "bullish with a record", new[] { (-0.5, false), (1.0, false), (1.0, true) }, 0.10, false },
            { "days after the record", new[] { (-0.5, false), (1.0, true), (0.5, false) }, 0.075, false },
            { "bearish again after the record", new[] { (-0.5, false), (1.0, true), (-0.5, false), (1.0, false) }, 0, true },
        };

        [Theory]
        [MemberData(nameof(RecordCases))]
        public void RecordTarget_StaysEmptyUntilTheFirstBullishRecord(string name, (double, bool)[] days, double expected, bool waiting)
        {
            var target = CashReserve.TargetShare(days, Waiting);

            Assert.True(Math.Abs(expected - target.Share) < 1e-10, $"{name}: {target.Share}");
            Assert.Equal(waiting, target.Waiting);
        }

        [Fact]
        public void RecordTarget_RisesGraduallyFromTheRecord()
        {
            var settings = new CashReserveSettings { WaitForRecordHigh = true, DailyTargetRise = 0.01 };
            (double, bool)[] Days(int after) => new[] { (1.0, false), (-1.0, false), (1.0, false), (1.0, true) }.Concat(Enumerable.Repeat((1.0, false), after)).ToArray();

            Assert.Equal(0.01, CashReserve.TargetShare(Days(0), settings).Share, 10);
            Assert.Equal(0.04, CashReserve.TargetShare(Days(3), settings).Share, 10);
            Assert.Equal(0.10, CashReserve.TargetShare(Days(20), settings).Share, 10);
        }

        [Fact]
        public async Task Rebalance_BuysWithAllCash_WhileWaitingForARecord()
        {
            using var h = Holding(bullish: 1, streak: 100, On, Wait, ("CashReserve:Max", "0.2"));
            h.Predicter.RecordHistory = new[] { (1.0, true), (-0.5, false), (1.0, false) };

            var decisions = await h.Run();

            Assert.Equal(0, h.Rebalancer.CashReserveTarget);
            Assert.True(decisions["NEW"].Diff > 0);
            Assert.DoesNotContain(decisions.Values, d => d.IsReserveTrim);
            Assert.Equal(CashReserve.RecordHistoryDays(CashReserveSettings.From(TestConfig.Create())), h.Predicter.RecordDaysAsked);
            Assert.True(h.Logged(LogLevel.Information, "waiting for a record S&P 500 close"));
        }

        [Fact]
        public async Task Rebalance_KeepsTheReserve_OnceThereIsARecord()
        {
            using var h = Holding(bullish: 1, streak: 100, On, Wait, ("CashReserve:Max", "0.2"), ("CashReserve:SellToFill", "false"));
            h.Predicter.RecordHistory = new[] { (-0.5, false), (1.0, true) };

            var decisions = await h.Run();

            Assert.Equal(2_000, h.Rebalancer.CashReserveTarget, 6);
            Assert.DoesNotContain(decisions.Values, d => d.Diff > 0 || d.IsReserveTrim);
        }

        [Fact]
        public async Task Rebalance_KeepsTheUsualTarget_ButNeverTrims_WhenRecordsAreUnavailable()
        {
            using var h = Holding(bullish: 1, streak: 100, On, Wait, ("CashReserve:Max", "0.2"), ("CashReserve:DailyRate", "0.05"));

            var decisions = await h.Run();

            Assert.Equal(2_000, h.Rebalancer.CashReserveTarget, 6);
            Assert.DoesNotContain(decisions.Values, d => d.Diff > 0 || d.IsReserveTrim);
            Assert.True(h.Logged(LogLevel.Error, "record closes are unavailable"));
        }

        [Fact]
        public async Task Rebalance_DoesNotAskForRecords_UnlessItWaitsForThem()
        {
            using var h = Holding(bullish: 1, streak: 100, On);
            await h.Run();
            Assert.Null(h.Predicter.RecordDaysAsked);

            using var off = Holding(bullish: 1, streak: 100, Wait);
            await off.Run();
            Assert.Null(off.Predicter.RecordDaysAsked);
            Assert.Equal(0, off.Rebalancer.CashReserveTarget);
        }

        // ---- Trader ----

        [Fact]
        public async Task Trader_SellsTheTrimsShares_DespiteTheSellCooldown_AndMarksTheOrder()
        {
            using var h = new TraderTestHarness();
            var msft = h.AddTicker("MSFT", close: 100);
            h.AddHistory("MSFT", OrderSide.Sell, h.UtcNow.AddDays(-3), nextBuy: null, nextSell: h.UtcNow.AddDays(4));
            h.Rebalancer.Decisions.Add(new StockRebalancer(msft, -300, new Prediction { SellMultiplier = 0.4 })
            {
                Position = TraderTestHarness.HeldPosition("MSFT", 10, 80, 101), SellQty = 3, IsReserveTrim = true
            });

            await h.Trader.Run();

            Assert.Equal((OrderSide.Sell, "MSFT", 3.0, (double?)100), Assert.Single(h.Broker.Placed));
            Assert.Equal(CashReserve.TRIM_ORDER_MULTIPLIER, Assert.Single(h.Orders()).Multiplier);
        }

        [Fact]
        public async Task Trader_DoesNotBuyIntoTheReserve()
        {
            using var h = new TraderTestHarness();
            h.Broker.Account.Balance.TradableCash = 1_500;
            h.Rebalancer.ReserveTarget = 1_000;
            var msft = h.AddTicker("MSFT", close: 100);
            h.Decide(msft, 1_500);

            await h.Trader.Run();

            Assert.Equal(5, Assert.Single(h.Broker.Placed).Qty); // $500 above the reserve
        }

        [Fact]
        public async Task FilledReserveTrim_StartsNoCooldowns()
        {
            using var h = new TraderTestHarness();
            var msft = h.AddTicker("MSFT", 100);
            var placed = new DateTime(2026, 12, 16, 14, 20, 0, DateTimeKind.Utc);
            h.AddOrder(msft, OrderSide.Sell, placed, "T1", avgEntryPrice: 80, multiplier: CashReserve.TRIM_ORDER_MULTIPLIER);
            h.Broker.OrdersById["T1"] = new BrokerOrder
            {
                BrokerOrderId = "T1", OrderSide = OrderSide.Sell, Symbol = "MSFT", AverageFillPrice = 100, FilledQuantity = 2,
                FilledAt = placed.AddMinutes(10), OrderStatus = OrderStatus.FILLED
            };

            await h.Trader.Run();

            var history = Assert.Single(h.Histories());
            Assert.Equal(((DateTime?)null, (DateTime?)null), (history.NextBuy, history.NextSell));
            Assert.Equal(0.25, history.ProfitLossPerc, 10);
        }
    }
}
