using Microsoft.Extensions.Configuration;
using NumbersGoUp.Models;
using NumbersGoUp.Services;

namespace NumbersGoUp.Tests
{
    /// <summary>The five-figure ticker bank score and its settings. That live and the simulator agree on it is in SimPitRanksTests.</summary>
    public class TickerScoreTests
    {
        private static BankTicker Firm(string symbol, double trend = 1, double earnings = 1e9, double current = 1, double debt = 1) =>
            new() { Symbol = symbol, PriceChangeAvg = trend, Earnings = earnings, CurrentRatio = current, DebtEquityRatio = debt };
        private static double[] Score(TickerScoreSettings settings, params BankTicker[] firms) => TickerScore.Calculate(firms, _ => 10, settings);
        private static TickerScoreSettings Only(double trend = 0, double earnings = 0, double current = 0, double debt = 0, double roe = 0) =>
            new() { PriceTrend = trend, Earnings = earnings, CurrentRatio = current, LowDebt = debt, ReturnOnEquity = roe };

        [Fact]
        public void Settings_AreOffByDefault_WithTheTestedWeights()
        {
            var s = TickerScoreSettings.From(TestConfig.Create());
            Assert.False(s.Enabled);
            Assert.Equal((0.5, 2.0, 1.0, 1.0, 1.0, 1.0), (s.PickWeight, s.PriceTrend, s.Earnings, s.CurrentRatio, s.LowDebt, s.ReturnOnEquity));
        }

        [Fact]
        public void Settings_IgnoreWhatCannotBeMeant()
        {
            var s = TickerScoreSettings.From(TestConfig.Create(("TickerScore:Enabled", "yes please"), ("TickerScore:PickWeight", "-1"), ("TickerScore:PriceTrend", "abc"), ("TickerScore:Earnings", "NaN"), ("TickerScore:LowDebt", "3")));
            Assert.False(s.Enabled);
            Assert.Equal((0.5, 2.0, 1.0, 3.0), (s.PickWeight, s.PriceTrend, s.Earnings, s.LowDebt));
            Assert.Equal(1, TickerScoreSettings.From(TestConfig.Create(("TickerScore:PickWeight", "50"))).PickWeight);
        }

        [Fact]
        public void Settings_WithNoWeightAtAll_UseTheDefaults()
        {
            var s = TickerScoreSettings.From(TestConfig.Create(("TickerScore:Enabled", "true"), ("TickerScore:PriceTrend", "0"), ("TickerScore:Earnings", "0"),
                                                               ("TickerScore:CurrentRatio", "0"), ("TickerScore:LowDebt", "0"), ("TickerScore:ReturnOnEquity", "0")));
            Assert.True(s.Enabled);
            Assert.Equal((2.0, 1.0), (s.PriceTrend, s.ReturnOnEquity));
        }

        [Fact]
        public void ShippedSettings_AreTheTestedCombination() => AssertShipped("NumbersGoUp");
        /// <summary>NGUI can run a collection too, and would otherwise store scores of the other kind.</summary>
        [NguiFact]
        public void NguiSettings_AreTheSame()
        {
            AssertShipped(NguiProject);
            // NGUI can trade too, so it has to buy the way live does.
            static IEnumerable<string> Buying(string project)
            {
                var configuration = new ConfigurationBuilder().AddJsonFile(SettingsPath(project)).Build();
                return new[] { "PositionCap", "CashReserve", "SpreadBuys" }.SelectMany(s => configuration.GetSection(s).AsEnumerable()).Select(p => $"{p.Key}={p.Value}").Order();
            }
            Assert.Equal(Buying("NumbersGoUp"), Buying(NguiProject));
        }
        private static readonly string NguiProject = Path.Combine("NGUInterface", "NGUInterface");
        /// <summary>A test that needs NGUInterface next to this folder. It's optional, so without it the test is skipped.</summary>
        private sealed class NguiFactAttribute : FactAttribute
        {
            public NguiFactAttribute() { if (!File.Exists(SettingsPath(NguiProject))) { Skip = "NGUInterface isn't next to NumbersGoUp.Tests"; } }
        }
        private static string SettingsPath(string project, [System.Runtime.CompilerServices.CallerFilePath] string source = "") =>
            Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "..", project, "appsettings.json"));
        private static void AssertShipped(string project)
        {
            var path = SettingsPath(project);
            var shipped = TickerScoreSettings.From(new ConfigurationBuilder().AddJsonFile(path).Build());
            var defaults = new TickerScoreSettings();
            Assert.True(shipped.Enabled);
            Assert.Equal((defaults.PickWeight, defaults.PriceTrend, defaults.Earnings, defaults.CurrentRatio, defaults.LowDebt, defaults.ReturnOnEquity),
                         (shipped.PickWeight, shipped.PriceTrend, shipped.Earnings, shipped.CurrentRatio, shipped.LowDebt, shipped.ReturnOnEquity));
        }

        [Fact]
        public void OneGiant_DoesNotSquashTheOthers() =>
            Assert.Equal(new[] { 0.0, 50, 100 }, Score(Only(earnings: 1), Firm("SMALL", earnings: 1e9), Firm("MID", earnings: 2e9), Firm("GIANT", earnings: 1000e9)));

        [Fact]
        public void NegativeEquity_IsTheWorstDebt_AndABankIsAverage() =>
            Assert.Equal(new[] { 100.0, 0, 50, 50 }, Score(Only(debt: 1), Firm("NONE", debt: 0), Firm("UNDER", debt: -6), Firm("SOME", debt: 2), Firm("BANK", debt: 0, current: 0)));

        [Fact]
        public void MissingFigures_CountAsAverage()
        {
            Assert.Equal(new[] { 0.0, 50, 100 }, Score(Only(current: 1), Firm("LOW", current: 0.5), Firm("BANK", current: 0), Firm("HIGH", current: 3)));
            var returns = new Dictionary<string, double> { ["LOW"] = 5, ["HIGH"] = 40, ["UNDER"] = -900 };
            var scores = TickerScore.Calculate(new[] { Firm("LOW"), Firm("HIGH"), Firm("UNDER"), Firm("UNKNOWN") }, s => returns.TryGetValue(s, out var r) ? r : null, Only(roe: 1));
            Assert.Equal(new[] { 0.0, 100, 50, 50 }, scores);
        }

        [Fact]
        public void Weights_DecideWhichFigureWins()
        {
            BankTicker rising = Firm("RISING", trend: 5, earnings: 1e9), big = Firm("BIG", trend: 1, earnings: 9e9);
            Assert.Equal(new[] { 100.0, 0 }, Score(Only(trend: 2, earnings: 1), rising, big));
            Assert.Equal(new[] { 0.0, 100 }, Score(Only(trend: 1, earnings: 2), rising, big));
        }

        [Fact]
        public void NoneOrOneOrEqualTickers_DoNotFail()
        {
            Assert.Empty(Score(new TickerScoreSettings()));
            Assert.Equal(new[] { 100.0 }, Score(new TickerScoreSettings(), Firm("ONE")));
            Assert.Equal(new[] { 100.0, 100 }, Score(new TickerScoreSettings(), Firm("ONE"), Firm("TWO")));
        }

        /// <summary>A ticker whose fund pick score is 80 and bank score 60.</summary>
        [Theory]
        [InlineData(0.1 * 80 + 0.9 * 60)]
        [InlineData(0.5 * 80 + 0.5 * 60, "TickerScore:Enabled", "true")]
        [InlineData(0.5 * 80 + 0.5 * 60, "TickerScore:Enabled", "true", "PickWeight", "0.2")]
        [InlineData(0.2 * 80 + 0.8 * 60, "PickWeight", "0.2")]
        [InlineData(0.1 * 80 + 0.9 * 60, "TickerScore:Enabled", "false", "TickerScore:PickWeight", "0.7")]
        public async Task PickWeight_ComesFromTheScoreSettingsOnlyWhenOn(double expected, params string[] config)
        {
            using var h = new DataTestHarness(config: config.Chunk(2).Select(c => (c[0], c[1])).ToArray());
            h.AddTicker("MSFT", 60);
            h.Picks[0].Score = 80;
            await h.Tickers.Load();
            Assert.Equal(expected, h.Ticker("MSFT").PerformanceVector, 10);
        }
    }
}
