using Microsoft.Extensions.Logging;
using NumbersGoUp.Models;
using NumbersGoUp.Utils;
using NumbersGoUpBase.Services;
using System.Text.Json.Nodes;

namespace NumbersGoUp.Tests
{
    /// <summary>The daily ticker bank refresh: which stocks stay in the bank, and what happens when Schwab's data is incomplete.</summary>
    public class SchwabTickerBankTests
    {
        private sealed class Picks(string[] symbols) : ITickerPickProcessor
        {
            public Task<IEnumerable<TickerPick>> GetTickers() => Task.FromResult(symbols.Select(s => new TickerPick { Symbol = s, Score = 50 }));
        }

        private sealed class Bank : IDisposable
        {
            private readonly DataTestHarness _h = new(lookbackYears: 3);
            public FakeSchwabApi Api { get; } = new();
            public CapturingLoggerProvider Logs { get; private set; }

            /// <summary>Gives a stock a price history and fundamentals at Schwab.</summary>
            public void Listed(string symbol, Action<JsonObject> change = null, double growth = 0.2)
            {
                var start = DateTime.Today.AddYears(-3).AddDays(5);
                Api.History[symbol] = FakeSchwabApi.DailyHistory(Enumerable.Range(0, (DateTime.Today - start).Days).Select(i => (start.AddDays(i), 50 * Math.Exp(growth * i / 365) * (1 + (0.03 * Math.Sin(i / 9.0))))));
                Api.Fundamentals.Add(FakeSchwabApi.Fundamental(symbol, change));
            }
            /// <summary>Scores run from 0 to 100 within the bank, so the worst stock always gets 0. This one takes that place.</summary>
            public void ListWorst() => Listed("WORST", f => { f["epsTTM"] = 0.1; f["currentRatio"] = 0.5; f["totalDebtToEquity"] = 300; f["returnOnEquity"] = 1; }, growth: 0.01);
            public void Unlist(string symbol) => Api.Fundamentals.Remove(Api.Fundamentals.Single(f => (string)f["symbol"] == symbol));

            public async Task Load(params string[] picks)
            {
                var (broker, cancellation, _) = Api.CreateService();
                using var loggers = CapturingLoggerProvider.CreateFactory(out var logs);
                Logs = logs;
                using (broker)
                {
                    await new SchwabTickerBankService(_h.Db, _h.Settings, new Picks(picks), cancellation, loggers.CreateLogger<SchwabTickerBankService>(), broker, TestConfig.Create(("TickerScore:Enabled", "true"))).Load();
                }
            }
            public BankTicker[] Stored() { using var context = _h.Db.CreateDbContext(); return context.TickerBank.OrderBy(t => t.Symbol).ToArray(); }
            public Dictionary<string, double> Scores() => Stored().ToDictionary(t => t.Symbol, t => t.PerformanceVector);
            public void Dispose() => _h.Dispose();
        }

        [Fact]
        public async Task ANewPick_IsStoredWithSchwabsFundamentals_AndScored()
        {
            using var bank = new Bank();
            bank.Listed("AAA", f => { f["revChangeTTM"] = 10; f["epsChangePercentTTM"] = 5; });
            bank.ListWorst();

            await bank.Load("AAA", "WORST");

            var stored = bank.Stored();
            Assert.Equal(new[] { "AAA", "WORST" }, stored.Select(t => t.Symbol));
            var a = stored[0];
            // Schwab gives debt/equity and dividend yield in percent.
            Assert.Equal((0.4, 0.02, 1.5, 5.0, 1e11, 20.0), (a.DebtEquityRatio, a.DividendYield, a.CurrentRatio, a.EPS, a.MarketCap, a.PERatio));
            Assert.Equal((5e9, 1e9), (a.Earnings, a.Shares));
            Assert.Equal((0.6 * 10) + (0.4 * 5), a.Growth, 10);
            Assert.True(a.PriceChangeAvg > 0, $"price change {a.PriceChangeAvg}");
            Assert.Equal(new[] { 100.0, 0.0 }, stored.Select(t => t.PerformanceVector));
        }

        [Fact]
        public async Task AStockMissingFromSchwabsAnswer_ScoresZero_AndTheOthersAreStillScored()
        {
            using var bank = new Bank();
            bank.Listed("AAA"); bank.Listed("BBB"); bank.Listed("CCC", growth: 0.4); bank.ListWorst();
            await bank.Load("AAA", "BBB", "CCC", "WORST");
            Assert.True(bank.Scores()["AAA"] > 0);

            bank.Unlist("AAA");
            await bank.Load("AAA", "BBB", "CCC", "WORST");

            var scores = bank.Scores();
            Assert.Equal(0, scores["AAA"]);
            Assert.All(new[] { "BBB", "CCC" }, s => Assert.True(scores[s] > 0));

            // Back the next day: scored as before.
            bank.Listed("AAA");
            await bank.Load("AAA", "BBB", "CCC", "WORST");
            Assert.True(bank.Scores()["AAA"] > 0);
        }

        [Theory]
        [InlineData(true)]   // Schwab fails
        [InlineData(false)]  // Schwab answers with nothing
        public async Task WithoutAnyFundamentals_TheLastScoresAreKept(bool fails)
        {
            using var bank = new Bank();
            bank.Listed("AAA"); bank.ListWorst();
            await bank.Load("AAA", "WORST");
            var before = bank.Scores();

            if (fails) { bank.Api.FailingPaths.Add("/marketdata/v1/instruments"); }
            else { bank.Api.Fundamentals.Clear(); }
            await bank.Load("AAA", "WORST");

            Assert.Equal(100, before["AAA"]);
            Assert.Equal(before, bank.Scores());
            Assert.Contains(bank.Logs.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("keeping the last ticker bank scores"));
            Assert.Equal(fails, bank.Logs.Entries.Any(e => e.Level == LogLevel.Error && e.Message.Contains("Error occurred when loading ticker bank data")));
        }

        [Fact]
        public async Task AStockNoLongerPicked_StaysOnlyWhileItIsHeld()
        {
            using var bank = new Bank();
            bank.ListWorst(); bank.Listed("HELD"); bank.Listed("GONE");
            await bank.Load("WORST", "HELD", "GONE");

            bank.Unlist("GONE");
            bank.Api.Positions.Add(FakeSchwabApi.Position("HELD", 50, 10, 600));
            bank.Api.Quotes["HELD"] = FakeSchwabApi.Quote(60);
            await bank.Load("WORST");

            var scores = bank.Scores();
            Assert.Equal(new[] { "HELD", "WORST" }, scores.Keys);
            Assert.True(scores["HELD"] > 0);
        }

        [Fact]
        public async Task WithoutTheShareCount_ItIsWorkedOutFromTheMarketCap()
        {
            using var bank = new Bank();
            bank.Listed("AAA", f => { f["sharesOutstanding"] = 0; f["marketCap"] = 1e11; f["peRatio"] = 20; f["epsTTM"] = 5; }); // price 100
            bank.Listed("LOSS", f => { f["sharesOutstanding"] = 0; f["marketCap"] = 1e10; f["peRatio"] = 0; f["epsTTM"] = -2; });
            bank.Api.Quotes["LOSS"] = FakeSchwabApi.Quote(40); // no P/E for a loss, so the price comes from its quote

            await bank.Load("AAA", "LOSS");

            var stored = bank.Stored();
            Assert.Equal(new[] { 1e9, 2.5e8 }, stored.Select(t => t.Shares));
            Assert.Equal(new[] { 5e9, -5e8 }, stored.Select(t => t.Earnings));
            Assert.Equal(0, stored[1].PerformanceVector);
        }

        [Fact]
        public async Task AFailureForOneStock_IsReported_AndTheOthersAreStored()
        {
            using var bank = new Bank();
            bank.Listed("AAA"); bank.Listed("LOSS", f => { f["sharesOutstanding"] = 0; f["epsTTM"] = -2; });
            bank.Api.FailingPaths.Add("/marketdata/v1/quotes");

            await bank.Load("AAA", "LOSS");

            Assert.Equal("AAA", Assert.Single(bank.Stored()).Symbol);
            Assert.Contains(bank.Logs.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("Error loading info for bank ticker LOSS"));
        }
    }
}
