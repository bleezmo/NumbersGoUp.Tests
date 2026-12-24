using Microsoft.Extensions.Logging.Abstractions;
using NumbersGoUp.Local;
using NumbersGoUp.Models;
using NumbersGoUp.Services;
using NumbersGoUp.Utils;
using NumbersGoUpBase.Services;
using System.Text.Json.Nodes;

namespace NumbersGoUp.Tests
{
    /// <summary>The simulator's day-by-day ticker scores: the same as live's own calculation, and without hindsight.</summary>
    public class SimPitRanksTests
    {
        private static readonly DateTime Today = DateTime.UtcNow.Date;

        /// <summary>Weekday bars on a wavy trend, from <paramref name="years"/> ago through yesterday.</summary>
        private static HistoryBar[] Bars(string symbol, double years, double growth, double wave, int seed)
        {
            var random = new Random(seed);
            var bars = new List<HistoryBar>();
            for (var d = Today.AddDays(-(int)(years * 365.25)); d < Today; d = d.AddDays(1))
            {
                if (d.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) { continue; }
                var i = bars.Count;
                var price = 50 * Math.Exp(growth * i / 252) * (1 + wave * Math.Sin(i / 40.0)) * (1 + 0.02 * (random.NextDouble() - 0.5));
                var day = DateTime.SpecifyKind(d.AddHours(6), DateTimeKind.Utc);
                bars.Add(new HistoryBar { Symbol = symbol, BarDay = day, BarDayMilliseconds = new DateTimeOffset(day).ToUnixTimeMilliseconds(), OpenPrice = price, HighPrice = price, LowPrice = price, ClosePrice = price, Volume = 1000 });
            }
            return bars.ToArray();
        }

        private record Stock(string Symbol, double Years, double Trend, double Wave, double Eps, double Shares, double RevChange, double EpsChange, double CurrentRatio, double DebtEquity, double Yield);
        private static readonly Stock[] Stocks =
        {
            new("AAA", 5.95, 0.20, 0.05, 5, 1e9, 12, 20, 1.5, 0.4, 0.01),
            new("BBB", 5.95, 0.05, 0.10, 2, 4e9, 30, 10, 0.9, 1.8, 0.03),
            new("CCC", 5.95, -0.05, 0.08, 1, 2e8, -4, -30, 3.2, 0, 0),
            new("DDD", 5.95, 0.35, 0.15, 9, 5e8, 60, 90, 2.1, -3, 0.002),
            new("LOSS", 5.95, 0.10, 0.05, -1, 1e9, 15, -200, 1.1, 0.5, 0),
            new("DEBT", 5.95, 0.10, 0.05, 3, 1e9, 15, 5, 1.1, 14, 0),
            new("YOUNG", 4.0, 0.50, 0.05, 8, 9e9, 80, 80, 4, 0.1, 0),
        };
        private static SimPitRanks.Snapshot Snap(Stock s, DateTime filed, double price) =>
            new(filed, s.Eps * s.Shares, s.Eps, (0.6 * s.RevChange) + (0.4 * Math.Min(s.EpsChange, s.RevChange)), s.CurrentRatio, s.DebtEquity, s.Yield * price);

        private sealed class Picks : ITickerPickProcessor
        {
            public Task<IEnumerable<TickerPick>> GetTickers() => Task.FromResult(Stocks.Select(s => new TickerPick { Symbol = s.Symbol, Score = 50, Sector = s.Symbol == "BBB" ? "" : "Sector " + s.Symbol }));
        }

        /// <summary>Made up so that return on equity orders the stocks differently from everything else; DDD's is negative, as its debt/equity is.</summary>
        private static double Equity(Stock s) => s.DebtEquity < 0 ? -1e9 : s.Symbol switch { "AAA" => 50e9, "BBB" => 10e9, "CCC" => 0.4e9, _ => 5e9 };

        /// <summary>What live's service stores for the stocks, run against a fake Schwab with the given settings.</summary>
        private static async Task<Dictionary<string, double>> LiveScores(DataTestHarness h, Dictionary<string, HistoryBar[]> bars, params (string, string)[] config)
        {
            foreach (var s in Stocks) { h.Store(h.AddTicker(s.Symbol), bars[s.Symbol]); }
            await LoadBank(h, Fundamentals(), config);
            return StoredScores(h);
        }
        private static Dictionary<string, double> StoredScores(DataTestHarness h)
        {
            using var context = h.Db.CreateDbContext();
            return context.TickerBank.ToDictionary(t => t.Symbol, t => t.PerformanceVector);
        }
        private static JsonArray Fundamentals() => new(Stocks.Select(s => (JsonNode)new JsonObject { ["fundamental"] = new JsonObject
        {
            ["symbol"] = s.Symbol, ["epsTTM"] = s.Eps, ["sharesOutstanding"] = s.Shares, ["revChangeTTM"] = s.RevChange, ["epsChangePercentTTM"] = s.EpsChange,
            ["currentRatio"] = s.CurrentRatio, ["totalDebtToEquity"] = s.DebtEquity * 100, ["dividendYield"] = s.Yield * 100, ["returnOnEquity"] = s.Eps * s.Shares / Equity(s) * 100
        } }).ToArray());
        private static async Task LoadBank(DataTestHarness h, JsonArray fundamentals, params (string, string)[] config)
        {
            var (broker, cancellation, _) = new FakeSchwabApi { Fundamentals = fundamentals }.CreateService();
            using (broker)
            {
                await new SchwabTickerBankService(h.Db, h.Settings, new Picks(), cancellation, NullLogger<SchwabTickerBankService>.Instance, broker, TestConfig.Create(config)).Load();
            }
        }
        private static Dictionary<string, HistoryBar[]> AllBars() =>
            Stocks.Select((s, i) => (s.Symbol, Bars: Bars(s.Symbol, s.Years, s.Trend, s.Wave, i))).ToDictionary(x => x.Symbol, x => x.Bars);

        /// <summary>The daily load copies each pick's sector to the bank; a pick without one keeps what's stored.</summary>
        [Fact]
        public async Task LiveBankLoad_TakesTheSectorFromThePicks()
        {
            using var h = new DataTestHarness(lookbackYears: 6);
            var bars = AllBars();
            foreach (var s in Stocks) { h.Store(h.AddTicker(s.Symbol), bars[s.Symbol]); }
            using (var context = h.Db.CreateDbContext())
            {
                context.TickerBank.Single(t => t.Symbol == "AAA").Sector = "Old name";
                context.TickerBank.Single(t => t.Symbol == "BBB").Sector = "Kept";
                context.SaveChanges();
            }

            await LoadBank(h, Fundamentals(), ("TickerScore:Enabled", "true"));

            using var after = h.Db.CreateDbContext();
            Assert.Equal(Stocks.ToDictionary(s => s.Symbol, s => s.Symbol == "BBB" ? "Kept" : "Sector " + s.Symbol), after.TickerBank.ToDictionary(t => t.Symbol, t => t.Sector));
        }

        /// <summary>The tested formula in live gives exactly the scores the simulator tested.</summary>
        [Fact]
        public async Task TickerScore_InLive_MatchesTheSimulatedFormula()
        {
            using var h = new DataTestHarness(lookbackYears: 6);
            var bars = AllBars();
            var live = await LiveScores(h, bars, ("TickerScore:Enabled", "true"));

            var ranks = new SimPitRanks(Stocks.ToDictionary(s => s.Symbol, s => new[] { Snap(s, Today.AddDays(-30), bars[s.Symbol][^1].ClosePrice) with { Equity = Equity(s) } }), bars, 6,
                                        Stocks.ToDictionary(s => s.Symbol, s => bars[s.Symbol][0].BarDay)) { Formula = "trend=2,earnings=1,current=1,lowdebtfixed=1,roe=1" };
            var simulated = ranks.Scores(Today, Stocks.Select(s => s.Symbol));

            Assert.Equal((0.0, 100.0), (live.Values.Min(), live.Values.Max()));
            foreach (var s in Stocks) { Assert.Equal(live[s.Symbol], simulated[s.Symbol], 6); }
        }

        /// <summary>Off, explicitly or by leaving the section out, gives the old scores whatever the other TickerScore settings say.</summary>
        [Fact]
        public async Task TickerScore_Off_ChangesNothing()
        {
            var bars = AllBars();
            using var h1 = new DataTestHarness(lookbackYears: 6);
            using var h2 = new DataTestHarness(lookbackYears: 6);
            using var h3 = new DataTestHarness(lookbackYears: 6);
            var before = await LiveScores(h1, bars);
            Assert.Equal(before, await LiveScores(h2, AllBars(), ("TickerScore:Enabled", "false"), ("TickerScore:PriceTrend", "9"), ("TickerScore:PickWeight", "1")));
            Assert.NotEqual(before, await LiveScores(h3, AllBars(), ("TickerScore:Enabled", "true")));
        }

        /// <summary>Without the day's download there is no return on equity, so the last scores stay instead of being worked out without it.</summary>
        [Fact]
        public async Task TickerScore_WhenTheDownloadFails_KeepsTheLastScores()
        {
            using var h = new DataTestHarness(lookbackYears: 6);
            var before = await LiveScores(h, AllBars(), ("TickerScore:Enabled", "true"));
            await LoadBank(h, new JsonArray((JsonNode)null), ("TickerScore:Enabled", "true"));
            Assert.Equal(before, StoredScores(h));
        }

        [Fact]
        public async Task Scores_MatchLivesOwnCalculation()
        {
            using var h = new DataTestHarness(lookbackYears: 6);
            var bars = AllBars();
            var live = await LiveScores(h, bars);

            var ranks = new SimPitRanks(Stocks.ToDictionary(s => s.Symbol, s => new[] { Snap(s, Today.AddDays(-30), bars[s.Symbol][^1].ClosePrice) }), bars, 6,
                                        Stocks.ToDictionary(s => s.Symbol, s => bars[s.Symbol][0].BarDay));
            var simulated = ranks.Scores(Today, Stocks.Select(s => s.Symbol));

            Assert.Equal(100, live.Values.Max(), 6);
            Assert.Equal(new[] { "DEBT", "LOSS", "YOUNG" }, live.Where(x => x.Value == 0 && x.Key != live.Where(y => y.Key is "AAA" or "BBB" or "CCC" or "DDD").MinBy(y => y.Value).Key).Select(x => x.Key).OrderBy(x => x));
            foreach (var s in Stocks) { Assert.Equal(live[s.Symbol], simulated[s.Symbol], 6); }
        }

        private static readonly string[] Three = { "AAA", "BBB", "DDD" };
        private static (Dictionary<string, SimPitRanks.Snapshot[]> Snaps, Dictionary<string, HistoryBar[]> Bars) Data()
        {
            var bars = Stocks.Select((s, i) => (s.Symbol, Bars: Bars(s.Symbol, s.Years, s.Trend, s.Wave, i))).ToDictionary(x => x.Symbol, x => x.Bars);
            return (Stocks.ToDictionary(s => s.Symbol, s => new[] { Snap(s, Today.AddYears(-2), 50) }), bars);
        }

        [Fact]
        public void Scores_IgnoreFilingsAndPricesFromTheDayOnwards()
        {
            var day = Today.AddYears(-1);
            var (snaps, bars) = Data();
            var before = new SimPitRanks(snaps, bars, 6).Scores(day, Three);
            snaps["AAA"] = snaps["AAA"].Append(new SimPitRanks.Snapshot(day, 1e15, 500, 900, 9, 0, 0)).ToArray();
            foreach (var bar in bars["BBB"].Where(b => b.BarDay >= day)) { bar.ClosePrice = bar.OpenPrice = bar.HighPrice = bar.LowPrice = 9999; }
            var ranks = new SimPitRanks(snaps, bars, 6);

            Assert.Equal(before, ranks.Scores(day, Three));
            Assert.NotEqual(before, ranks.Scores(day.AddDays(3), Three));
        }

        [Fact]
        public void Scores_AreScaledWithinTheGroupOnly()
        {
            var (snaps, bars) = Data();
            var ranks = new SimPitRanks(snaps, bars, 6);
            var group = ranks.Scores(Today, Three);
            var wider = ranks.Scores(Today, Three.Append("CCC"));

            Assert.Equal(Three, group.Keys);
            Assert.Equal(0, group.Values.Min(), 6);
            Assert.True(wider.Where(x => x.Key != "CCC").Min(x => x.Value) > 0);
        }

        [Fact]
        public void HasFullHistory_GoesByTheListingDateWhenKnown()
        {
            var (snaps, bars) = Data();
            var ranks = new SimPitRanks(snaps, bars, 6, new Dictionary<string, DateTime> { ["YOUNG"] = Today.AddYears(-20) });
            Assert.True(ranks.HasFullHistory("YOUNG", Today));
            Assert.False(new SimPitRanks(snaps, bars, 6).HasFullHistory("YOUNG", Today));
            Assert.False(new SimPitRanks(snaps, bars, 6, new Dictionary<string, DateTime> { ["YOUNG"] = bars["YOUNG"][0].BarDay }).HasFullHistory("YOUNG", Today));
        }

        [Fact]
        public void Scores_UseSplitAdjustedDividendsWhenGiven()
        {
            // Reported dividends of 10 a share from before a 10:1 split; the bars, and the dividends file, are after it.
            var (snaps, bars) = Data();
            snaps["AAA"] = snaps["AAA"].Select(s => s with { DividendsPerShare = 1000 }).ToArray();
            var reported = new SimPitRanks(snaps, bars, 6).Scores(Today, Three);
            var adjusted = new SimPitRanks(snaps, bars, 6, null, new SimDividends(new[] { ("AAA", Today.AddMonths(-2), 0.01), ("BBB", Today.AddMonths(-2), 1.5) })).Scores(Today, Three);
            Assert.True(adjusted["AAA"] - adjusted["BBB"] < reported["AAA"] - reported["BBB"]);
        }

        [Fact]
        public void TrendFile_GivesTheSameScores_AndRefusesOtherData()
        {
            using var dir = new TempDir();
            var (snaps, bars) = Data();
            var start = Today.AddDays(-5);
            var direct = new SimPitRanks(snaps, bars, 6);
            for (var pass = 0; pass < 2; pass++) // written, then read
            {
                var filed = new SimPitRanks(snaps, bars, 6);
                filed.UseTrendFile(dir.File("t.bin"), start, 5, Stocks.Select(s => s.Symbol).ToArray());
                for (var i = 0; i < 5; i++) { Assert.Equal(direct.Scores(start.AddDays(i), Three), filed.Scores(start.AddDays(i), Three)); }
            }
            bars["AAA"][0].ClosePrice += 1;
            Assert.Throws<InvalidDataException>(() => new SimPitRanks(snaps, bars, 6).UseTrendFile(dir.File("t.bin"), start, 5, Stocks.Select(s => s.Symbol).ToArray()));
        }

        [Fact]
        public void RankShares_GoFromZeroToOne_AndTreatMissingAsAverage()
        {
            Assert.Equal(new[] { 0, 1, 0.5, 0.5, 0.5 }, SimPitRanks.RankShares(new double?[] { -3, 1000, 2, null, 2 }));
            Assert.Equal(new[] { 0.5, 0.5 }, SimPitRanks.RankShares(new double?[] { 7, null }));
        }

        [Fact]
        public void QualityFormula_RanksByProfitability_NotSize()
        {
            var (_, bars) = Data();
            SimPitRanks.Snapshot Firm(double earnings, double assets) => new(Today.AddYears(-1), earnings, 1, 0, 1, 0, 0, assets / 2, assets, earnings);
            var snaps = new Dictionary<string, SimPitRanks.Snapshot[]> { ["AAA"] = new[] { Firm(100e9, 5000e9) }, ["BBB"] = new[] { Firm(1e9, 4e9) }, ["DDD"] = new[] { Firm(5e9, 50e9) }, ["LOSS"] = new[] { Firm(-1e9, 5e9) } };
            var ranks = new SimPitRanks(snaps, bars, 6) { Formula = "quality" };
            var scores = ranks.Scores(Today, snaps.Keys);

            Assert.Equal(0, scores["AAA"], 6);   // the biggest earner, but the least profitable for its size
            Assert.Equal(50, scores["DDD"], 6);
            Assert.Equal(100, scores["BBB"], 6);
            Assert.Equal(0, scores["LOSS"], 6);
            Assert.True(ranks.IsEligible("AAA", Today));
            Assert.False(ranks.IsEligible("LOSS", Today));
            Assert.Throws<InvalidOperationException>(() => ranks.IsEligible("AAA", Today.AddDays(1)));
        }

        [Fact]
        public void QualityTrendFormula_AlsoCountsThePriceTrend()
        {
            var (snaps, bars) = Data();
            var same = snaps.ToDictionary(s => s.Key, s => new[] { new SimPitRanks.Snapshot(Today.AddYears(-1), 1e9, 1, 0, 1, 0, 0, 1e9, 1e9, 1e9) });
            var quality = new SimPitRanks(same, bars, 6) { Formula = "quality" }.Scores(Today, Three);
            var withTrend = new SimPitRanks(same, bars, 6) { Formula = "qualitytrend" }.Scores(Today, Three);
            Assert.Single(quality.Values.Distinct());
            Assert.Equal(3, withTrend.Values.Distinct().Count());
        }

        [Theory]
        [InlineData(60, 100, true, 60)]
        [InlineData(60, 0, true, 20)]
        [InlineData(60, 50, true, 40)]
        [InlineData(60, 100, false, 0)]
        public void ScaledPick_KeepsBetweenAThirdAndAllOfThePickScore(double pick, double score, bool eligible, double expected) =>
            Assert.Equal(expected, SimTrader.ScaledPick(pick, score, eligible), 10);

        [Fact]
        public void LoadSnapshots_ReadsTheOptionalFigures()
        {
            using var dir = new TempDir();
            File.WriteAllLines(dir.File("s.csv"), new[] { "header", "OLD,2024-01-30,10,1,2,3,4,5", "NEW,2024-01-30,10,1,2,3,4,5,100,,,50,200,30,", "GAP,2024-01-30,10,1,2,3,4,5,100,,,50,,30," });
            var snaps = SimPitRanks.LoadSnapshots(dir.File("s.csv"));
            Assert.Equal((null, null, null), (snaps["OLD"][0].Equity, snaps["OLD"][0].Assets, snaps["OLD"][0].CashFlow));
            Assert.Equal((50.0, 200.0, 30.0), (snaps["NEW"][0].Equity, snaps["NEW"][0].Assets, snaps["NEW"][0].CashFlow));
            Assert.Null(snaps["GAP"][0].Assets);
        }

        [Fact]
        public void RankedFormula_IsNotSquashedByOneGiant()
        {
            // GIANT earns 1000 times the others. BIG earns twice what SMALL does and is otherwise the same; OTHER differs in everything.
            var (_, bars) = Data();
            var allBars = new Dictionary<string, HistoryBar[]> { ["GIANT"] = bars["AAA"], ["BIG"] = bars["AAA"], ["SMALL"] = bars["AAA"], ["OTHER"] = bars["DDD"] };
            SimPitRanks.Snapshot Firm(double earnings) => new(Today.AddYears(-1), earnings, 1, 5, 1, 0.5, 0);
            var snaps = new Dictionary<string, SimPitRanks.Snapshot[]>
            {
                ["GIANT"] = new[] { Firm(1000e9) }, ["BIG"] = new[] { Firm(2e9) }, ["SMALL"] = new[] { Firm(1e9) },
                ["OTHER"] = new[] { Firm(0.5e9) with { Growth = 9, CurrentRatio = 2, DebtEquity = 0.1, DividendsPerShare = 1 } }
            };
            double Gap(string formula)
            {
                var scores = new SimPitRanks(snaps, allBars, 6) { Formula = formula }.Scores(Today, snaps.Keys);
                return scores["BIG"] - scores["SMALL"];
            }
            Assert.InRange(Gap("live"), 0, 0.5);
            Assert.True(Gap("ranked") > 10);
        }

        [Fact]
        public void LongTermFormula_AddsTheCurrentRatio_AndIgnoresUnreportedOnes()
        {
            var (_, bars) = Data();
            var same = bars["AAA"];
            SimPitRanks.Snapshot Firm(double current) => new(Today.AddYears(-1), 1e9, 1, 0, current, 0, 0, 1e9, 1e9, 1e9);
            var snaps = new Dictionary<string, SimPitRanks.Snapshot[]> { ["STRONG"] = new[] { Firm(3) }, ["WEAK"] = new[] { Firm(0.5) }, ["BANK"] = new[] { Firm(0) } };
            var scores = new SimPitRanks(snaps, snaps.Keys.ToDictionary(k => k, _ => same), 6) { Formula = "longterm" }.Scores(Today, snaps.Keys);
            Assert.Equal((100.0, 0.0, 50.0), (Math.Round(scores["STRONG"], 6), Math.Round(scores["WEAK"], 6), Math.Round(scores["BANK"], 6)));
        }

        [Fact]
        public void LongTermNoCashFormula_IgnoresCashFlow_ButKeepsTheRest()
        {
            var (_, bars) = Data();
            var same = bars["AAA"];
            Dictionary<string, double> Scores(string formula, double cashOfLow)
            {
                SimPitRanks.Snapshot Firm(double earnings, double cash) => new(Today.AddYears(-1), earnings, 1, 0, 1, 0, 0, 10e9, 20e9, cash);
                var snaps = new Dictionary<string, SimPitRanks.Snapshot[]> { ["LOW"] = new[] { Firm(1e9, cashOfLow) }, ["MID"] = new[] { Firm(2e9, 2e9) }, ["HIGH"] = new[] { Firm(3e9, 3e9) } };
                return new SimPitRanks(snaps, snaps.Keys.ToDictionary(k => k, _ => same), 6) { Formula = formula }.Scores(Today, snaps.Keys);
            }
            Assert.NotEqual(Scores("longterm", 1e9)["MID"], Scores("longterm", 9e9)["MID"], 3);
            foreach (var cash in new[] { 1e9, 9e9 })
            {
                var scores = Scores("longtermnocash", cash);
                Assert.Equal((0.0, 50.0, 100.0), (Math.Round(scores["LOW"], 6), Math.Round(scores["MID"], 6), Math.Round(scores["HIGH"], 6)));
            }
        }

        [Fact]
        public void CustomFormula_WeighsTheNamedFigures()
        {
            var (_, bars) = Data();
            var same = bars["AAA"];
            // ONE is best by return on equity, TWO by earnings, SAFE by debt.
            SimPitRanks.Snapshot Firm(double earnings, double equity, double debt) => new(Today.AddYears(-1), earnings, 1, 0, 1, debt, 0, equity, 100e9, 1e9, 50e9, 5);
            var snaps = new Dictionary<string, SimPitRanks.Snapshot[]> { ["ONE"] = new[] { Firm(1e9, 1e9, 2) }, ["TWO"] = new[] { Firm(9e9, 90e9, 1) }, ["SAFE"] = new[] { Firm(2e9, 10e9, 0) } };
            string Best(string formula) => new SimPitRanks(snaps, snaps.Keys.ToDictionary(k => k, _ => same), 6) { Formula = formula }.Scores(Today, snaps.Keys).MaxBy(s => s.Value).Key;
            Assert.Equal(("ONE", "TWO", "SAFE"), (Best("roe=1"), Best("earnings=1"), Best("lowdebt=1")));
            Assert.Equal(("ONE", "TWO"), (Best("roe=3,earnings=1"), Best("roe=1,earnings=3")));
            Assert.Equal("ONE", Best("scaled:roe=3,earnings=1"));
        }

        [Fact]
        public void NamedFormula_IsTheSameAsItsWeights()
        {
            var (snaps, bars) = Data();
            Dictionary<string, double> Scores(string formula) => new SimPitRanks(snaps, bars, 6) { Formula = formula }.Scores(Today, Three);
            Assert.Equal(Scores("ranked"), Scores(SimPitRanks.NamedFormulas["ranked"]));
            Assert.All(SimPitRanks.NamedFormulas.Keys, name => Assert.False(SimPitRanks.ParseFormula(name).Scaled));
        }

        [Fact]
        public void ScaledFormula_WithLivesPartsAndWeights_GivesLivesScores()
        {
            var (snaps, bars) = Data();
            var live = new SimPitRanks(snaps, bars, 6).Scores(Today, Three);
            var scaled = new SimPitRanks(snaps, bars, 6) { Formula = "scaled:ranked" }.Scores(Today, Three);
            foreach (var symbol in Three) { Assert.Equal(live[symbol], scaled[symbol], 6); }
        }

        [Theory]
        [InlineData("roe")]
        [InlineData("roe=1,typo=2")]
        [InlineData("roe=-1")]
        [InlineData("roe=0")]
        [InlineData("scaled:")]
        public void ParseFormula_RejectsMistakes(string formula) => Assert.Throws<ArgumentException>(() => SimPitRanks.ParseFormula(formula));

        [Fact]
        public void ScaledShares_GiveMissingValuesTheMedian() =>
            Assert.Equal(new[] { 0, 1, 0.2, 0.2 }, SimPitRanks.ScaledShares(new double?[] { 0, 10, 2, null }));

        [Fact]
        public void LowDebtFixed_PutsNegativeEquityLast_AndBanksInTheMiddle()
        {
            var (_, bars) = Data();
            var same = bars["AAA"];
            SimPitRanks.Snapshot Firm(double debt, double current, double equity) => new(Today.AddYears(-1), 1e9, 1, 0, current, debt, 0, equity);
            var snaps = new Dictionary<string, SimPitRanks.Snapshot[]>
            {
                ["NONE"] = new[] { Firm(0, 1, 1e9) }, ["SOME"] = new[] { Firm(2, 1, 1e9) }, ["BANK"] = new[] { Firm(0, 0, 1e9) }, ["UNDER"] = new[] { Firm(-5, 1, -1e9) }
            };
            Dictionary<string, double> Scores(string formula) => new SimPitRanks(snaps, snaps.Keys.ToDictionary(k => k, _ => same), 6) { Formula = formula }.Scores(Today, snaps.Keys);
            Assert.Equal(100, Scores("lowdebt=1")["UNDER"], 6); // what live does today
            Assert.Equal(new[] { "UNDER", "SOME", "NONE" }, Scores("lowdebtfixed=1").Where(s => s.Key != "BANK").OrderBy(s => s.Value).Select(s => s.Key));
            Assert.Equal((0.0, 50.0, 100.0), (Scores("lowdebtfixed=1")["UNDER"], Scores("lowdebtfixed=1")["BANK"], Scores("lowdebtfixed=1")["NONE"]));
        }

        [Fact]
        public void PriceEarningsFigures_UseTheLatestKnownValue_InEitherDirection()
        {
            var (_, bars) = Data();
            var same = bars["AAA"];
            var snaps = new[] { "DEAR", "CHEAP", "STALE", "NONE" }.ToDictionary(s => s, _ => new[] { new SimPitRanks.Snapshot(Today.AddYears(-1), 1e9, 1, 0, 1, 1, 0) });
            using var dir = new TempDir();
            string Row(string symbol, int daysAgo, double pe) => FormattableString.Invariant($"{symbol},{Today.AddDays(-daysAgo):yyyy-MM-dd},{pe}");
            // CHEAP was dear until a month ago and will be again tomorrow; STALE's value is too old to use.
            File.WriteAllLines(dir.File("pe.csv"), new[] { "symbol,from,pe", Row("DEAR", 20, 90), Row("CHEAP", 60, 500), Row("CHEAP", 20, 8), Row("CHEAP", -1, 500), Row("STALE", 150, 900) });
            var ranks = new SimPitRanks(snaps, snaps.Keys.ToDictionary(k => k, _ => same), 6) { PriceEarnings = SimPitRanks.LoadPriceEarnings(dir.File("pe.csv")), Formula = "highpe=1" };
            Assert.Equal(new Dictionary<string, double> { ["DEAR"] = 100, ["CHEAP"] = 0, ["STALE"] = 50, ["NONE"] = 50 }, ranks.Scores(Today, snaps.Keys));
            ranks.Formula = "lowpe=1";
            Assert.Equal(new Dictionary<string, double> { ["DEAR"] = 0, ["CHEAP"] = 100, ["STALE"] = 50, ["NONE"] = 50 }, ranks.Scores(Today, snaps.Keys));
            ranks.PriceEarnings = null;
            Assert.Throws<InvalidOperationException>(() => ranks.Scores(Today, snaps.Keys));
        }
    }
}
