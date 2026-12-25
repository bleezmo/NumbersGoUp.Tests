using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NumbersGoUp.Local;
using NumbersGoUp.Models;
using NumbersGoUp.Utils;
using NumbersGoUpBase.Services;
using System.Globalization;
using System.Net;
using System.Text;

namespace NumbersGoUp.Tests
{
    public class TickerPickTests
    {
        private const string HEADER = "Ticker,Name,Sector,Asset Class,Market Value,Weight (%),Notional Value,Quantity,Price,Location,Exchange,Currency,FX Rate,Market Currency,Accrual Date";

        private static string Row(string symbol, string sector, double marketValue, string assetClass = "Equity", string location = "United States", string exchange = "NASDAQ", string name = null) =>
            $"\"{symbol}\",\"{name ?? symbol + " INC"}\",\"{sector}\",\"{assetClass}\",\"{marketValue.ToString("#,##0.00", CultureInfo.InvariantCulture)}\",\"0.01\",\"0\",\"1\",\"1\",\"{location}\",\"{exchange}\",\"USD\",\"1.00\",\"USD\",\"-\"";

        /// <summary>An iShares-style download: fund lines, a blank line, the holdings table, a blank line and the legal notes.</summary>
        private static string Download(params string[] rows) =>
            "iShares Core S&P Total U.S. Stock Market ETF\nFund Holdings as of,\"Dec 18, 2026\"\nInception Date,\"Jan 20, 2004\"\n\n"
            + HEADER + "\n" + string.Join("\n", rows) + "\n\n\"The content contained herein is owned or licensed by BlackRock.\"\nHoldings subject to change.\n";

        /// <summary>A letters-only symbol: the prefix and <paramref name="i"/> in three base-26 letters.</summary>
        private static string Sym(char prefix, int i) => $"{prefix}{(char)('A' + i / 676 % 26)}{(char)('A' + i / 26 % 26)}{(char)('A' + i % 26)}";

        private static FundHolding H(string symbol, string sector, double marketValue) => new(symbol, symbol + " INC", sector, "Equity", "United States", "NYSE", marketValue);

        // ---- Parsing ----

        [Fact]
        public void Parse_ReadsTheHoldingsTable_WithQuotedThousandsSeparators()
        {
            var (holdings, asOf) = TickerPickSelection.Parse(new StringReader(Download(
                Row("AAPL", "Information Technology", 6_545_478_398.56, name: "APPLE"),
                Row("JPM", "Financials", 1_234.5, name: "JPMORGAN CHASE & CO, INC"))));

            Assert.Equal("Dec 18, 2026", asOf);
            Assert.Equal(2, holdings.Count);
            Assert.Equal(new FundHolding("AAPL", "APPLE", "Information Technology", "Equity", "United States", "NASDAQ", 6_545_478_398.56), holdings[0]);
            Assert.Equal(("JPM", "JPMORGAN CHASE & CO, INC", 1_234.5), (holdings[1].Symbol, holdings[1].Name, holdings[1].MarketValue));
        }

        [Fact]
        public void Parse_WithoutAHoldingsTable_Throws()
        {
            Assert.Throws<InvalidDataException>(() => TickerPickSelection.Parse(new StringReader("<html>Service unavailable</html>")));
        }

        // ---- Choosing ----

        [Fact]
        public void Eligible_KeepsOnlyUsListedEquitiesWithPlainSymbols()
        {
            var (holdings, _) = TickerPickSelection.Parse(new StringReader(Download(
                Row("AAPL", "Information Technology", 100),
                Row("SPOT", "Communication", 90, location: "Sweden"),
                Row("BRK B", "Financials", 80),
                Row("-", "Health Care", 70),
                Row("2200964D", "Health Care", 60),
                Row("OMAB", "Health Care", 50, exchange: "NO MARKET (E.G. UNLISTED)"),
                Row("ESH7", "Cash and/or Derivatives", 40, assetClass: "Futures", location: "-"),
                Row("XTSLA", "Cash and/or Derivatives", 30, assetClass: "Money Market"),
                Row("ZERO", "Industrials", 0),
                Row("MSFT", "Information Technology", 20))));

            Assert.Equal(new[] { "AAPL", "MSFT" }, TickerPickSelection.Eligible(holdings).Select(h => h.Symbol));
        }

        [Fact]
        public void Eligible_KeepsTheLargerHoldingOfARepeatedSymbol()
        {
            var eligible = TickerPickSelection.Eligible(new[] { H("AAA", "Energy", 5), H("AAA", "Energy", 9), H("BBB", "Energy", 7) });

            Assert.Equal(new[] { ("AAA", 9.0), ("BBB", 7.0) }, eligible.Select(h => (h.Symbol, h.MarketValue)));
        }

        [Fact]
        public void Select_TakesTheTopByWeight_ThenEachSectorsTop_WithoutDuplicates()
        {
            // Two sectors and a sector total of 4: the top 3 overall, then the top 2 of each sector.
            var holdings = new[]
            {
                H("TA", "Tech", 1000), H("TB", "Tech", 900), H("TC", "Tech", 800), H("TD", "Tech", 700),
                H("EA", "Energy", 50), H("EB", "Energy", 40), H("EC", "Energy", 30),
            };

            var picks = TickerPickSelection.Select(holdings, topCount: 3, sectorTotal: 4);

            // TA-TC by weight; Tech's top 2 (TA, TB) are already in; Energy adds EA and EB.
            Assert.Equal(new[] { "TA", "TB", "TC", "EA", "EB" }, picks.Select(p => p.Holding.Symbol));
        }

        [Fact]
        public void Select_ScoresByWeight_From100ForTheLargest_AndNeverZero()
        {
            var picks = TickerPickSelection.Select(new[] { H("BIG", "Tech", 2000), H("MID", "Tech", 500), H("TINY", "Energy", 1) }, topCount: 3, sectorTotal: 0);

            Assert.Equal(new[] { 100.0, 25.0, 0.05 }, picks.Select(p => p.Score));
            Assert.All(picks, p => Assert.InRange(p.Score, double.Epsilon, 100));
        }

        [Fact]
        public void Select_GivesBetweenTopCountAndTopCountPlusSectorTotalPicks()
        {
            // 12 sectors of 60 holdings, with weights interleaved so the top 300 spans every sector.
            var holdings = Enumerable.Range(0, 720).Select(i => H(Sym('S', i), $"Sector {i % 12}", 1_000_000 - i)).ToArray();

            var picks = TickerPickSelection.Select(holdings, topCount: 300, sectorTotal: 200);

            // 200 / 12 = 16 a sector, all already in the top 300 here.
            Assert.Equal(300, picks.Count);
            Assert.Equal(picks.Count, picks.Select(p => p.Holding.Symbol).Distinct().Count());

            // A lopsided fund: the top 300 all in one sector, so every other sector adds its 16.
            var lopsided = Enumerable.Range(0, 400).Select(i => H(Sym('B', i), "Big", 10_000_000 - i))
                .Concat(Enumerable.Range(0, 11 * 20).Select(i => H(Sym('M', i), $"Small {i % 11}", 1_000 - i))).ToArray();
            var lopsidedPicks = TickerPickSelection.Select(lopsided, topCount: 300, sectorTotal: 200);
            Assert.InRange(lopsidedPicks.Count, 300, 500);
            Assert.Equal(16, lopsidedPicks.Count(p => p.Holding.Sector == "Small 3"));
        }

        // ---- CSV ----

        [Fact]
        public void WriteCsv_RoundTripsThroughReadCsv()
        {
            var picks = TickerPickSelection.ToEntries(TickerPickSelection.Select(new[] { H("AAPL", "Information Technology", 3000), new FundHolding("JPM", "JPMORGAN, \"CHASE\"", "Financials", "Equity", "United States", "NYSE", 1000) }, 2, 0));
            var writer = new StringWriter();

            TickerPickSelection.WriteCsv(writer, picks);

            Assert.StartsWith("Ticker,Score,Sector,Name", writer.ToString());
            Assert.Equal(new[] { new TickerPickEntry("AAPL", 100, "Information Technology", "AAPL INC"), new TickerPickEntry("JPM", 33.3333, "Financials", "JPMORGAN, \"CHASE\"") },
                         TickerPickSelection.ReadCsv(new StringReader(writer.ToString())));
        }

        [Fact]
        public void ReadCsv_ReadsTheOldTwoColumnFile_SkippingRepeats()
        {
            var picks = TickerPickSelection.ReadCsv(new StringReader("\uFEFFTicker,Score\r\nmsft,100\r\nAAPL,90\r\nMSFT,5\r\n,7\r\n"));

            Assert.Equal(new[] { new TickerPickEntry("MSFT", 100), new TickerPickEntry("AAPL", 90) }, picks);
        }

        // ---- The TickerPicks table ----

        private static async Task<SqliteTickerPickStore> NewStore(TempDir dir)
        {
            var connectionString = $"Data Source={dir.File("stocks.db")};Pooling=False";
            await SqliteDatabase.Initialize(connectionString, NullLogger.Instance, CancellationToken.None);
            return new SqliteTickerPickStore(connectionString);
        }

        [Fact]
        public async Task Store_SavesAndLoadsInOrder_ReplacingTheList()
        {
            using var dir = new TempDir();
            var store = await NewStore(dir);
            Assert.Empty(await store.Load());
            Assert.Null(await store.LastUpdatedUtc());

            await store.Save(new[] { new TickerPickEntry("ZZZ", 1), new TickerPickEntry("AAA", 50, "Tech", "AAA INC") });
            await store.Save(new[] { new TickerPickEntry("MSFT", 100), new TickerPickEntry("ZZZ", 9), new TickerPickEntry("AAPL", 90) });

            Assert.Equal(new[] { new TickerPickEntry("MSFT", 100), new TickerPickEntry("ZZZ", 9), new TickerPickEntry("AAPL", 90) }, await store.Load());
            Assert.InRange((await store.LastUpdatedUtc())!.Value, DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddMinutes(1));
        }

        [Fact]
        public async Task Store_RefusesARepeatedSymbol_AndKeepsTheList()
        {
            using var dir = new TempDir();
            var store = await NewStore(dir);
            await store.Save(new[] { new TickerPickEntry("MSFT", 100) });

            await Assert.ThrowsAsync<InvalidOperationException>(() => store.Save(new[] { new TickerPickEntry("AAPL", 1), new TickerPickEntry("AAPL", 2) }));

            Assert.Equal(new[] { new TickerPickEntry("MSFT", 100) }, await store.Load());
        }

        [Fact]
        public async Task TheTrader_ReadsItsPicksFromTheTable()
        {
            using var dir = new TempDir();
            var store = await NewStore(dir);
            await store.Save(new[] { new TickerPickEntry("MSFT", 100, "Tech"), new TickerPickEntry("ADM", 0.5) });

            var picks = await new StoreTickerPickProcessor(store, new LocalJobCancellation(CancellationToken.None), NullLogger<StoreTickerPickProcessor>.Instance).GetTickers();

            Assert.Equal(new[] { ("MSFT", 100.0), ("ADM", 0.5) }, picks.Select(t => (t.Symbol, t.Score)));
        }

        // ---- Sectors ----

        private static async Task AddStocks(TempDir dir, params (string Symbol, string Sector)[] stocks)
        {
            await using var context = Context(dir);
            context.Tickers.AddRange(stocks.Select(s => new Ticker { Symbol = s.Symbol, Sector = s.Sector, PerformanceVector = 42 }));
            context.TickerBank.AddRange(stocks.Select(s => new BankTicker { Symbol = s.Symbol, Sector = s.Sector, PerformanceVector = 42 }));
            await context.SaveChangesAsync();
        }
        private static SqliteStocksContext Context(TempDir dir)
        {
            var options = new DbContextOptionsBuilder<SqliteStocksContext>();
            SqliteDatabase.Configure(options, $"Data Source={dir.File("stocks.db")};Pooling=False");
            return new SqliteStocksContext(options.Options);
        }
        private static async Task AssertStocks(TempDir dir, params (string, string, double)[] expected)
        {
            await using var context = Context(dir);
            Assert.Equal(expected, context.Tickers.OrderBy(t => t.Symbol).AsEnumerable().Select(t => (t.Symbol, t.Sector, t.PerformanceVector)));
            Assert.Equal(expected, context.TickerBank.OrderBy(t => t.Symbol).AsEnumerable().Select(t => (t.Symbol, t.Sector, t.PerformanceVector)));
        }

        [Fact]
        public async Task Store_SaveSectors_FillsAndReplacesKnownSectors_AndLeavesTheRestAlone()
        {
            using var dir = new TempDir();
            var store = await NewStore(dir);
            await store.Save(new[] { new TickerPickEntry("AAA", 100), new TickerPickEntry("EPD", 5) });
            await AddStocks(dir, ("AAA", null), ("BBB", "Electronic technology"), ("CCC", "Energy"), ("EPD", "Old name"));
            var saved = await store.LastUpdatedUtc();

            var changed = await store.SaveSectors(new Dictionary<string, string> { ["AAA"] = "Industrials", ["BBB"] = "Information Technology", ["CCC"] = "Energy", ["EPD"] = "", ["ZZZ"] = "Materials" });

            Assert.Equal(2, changed);
            Assert.Equal(new[] { new TickerPickEntry("AAA", 100, "Industrials"), new TickerPickEntry("EPD", 5) }, await store.Load());
            Assert.Equal(saved, await store.LastUpdatedUtc()); // the list itself wasn't refreshed
            await AssertStocks(dir, ("AAA", "Industrials", 42), ("BBB", "Information Technology", 42), ("CCC", "Energy", 42), ("EPD", "Old name", 42));
        }

        [Fact]
        public async Task Refresh_FillsInTheSectorOfEveryStoredStockInTheFund_EvenIfItIsNotAPick()
        {
            using var dir = new TempDir();
            var (service, _, store) = await Service(dir, FUND);
            await AddStocks(dir, ("AAA", null), ("DDD", null), ("OLD", null));

            await service.Refresh(force: true);

            Assert.DoesNotContain("DDD", (await store.Load()).Select(p => p.Symbol));
            await AssertStocks(dir, ("AAA", "Tech", 42), ("DDD", "Energy", 42), ("OLD", null, 42));
        }

        [Fact]
        public void Sectors_SkipsHoldingsThatArentStocksOrHaveNoSector()
        {
            var cash = new FundHolding("XTSLA", "CASH", "Cash and/or Derivatives", "Money Market", "United States", "-", 5);

            var sectors = TickerPickSelection.Sectors(new[] { H("AAA", "Energy", 5), H("AAA", "Materials", 9), H("BBB", "", 7), H("-", "Energy", 7), H("CCC", "-", 7), cash });

            Assert.Equal(new Dictionary<string, string> { ["AAA"] = "Materials" }, sectors);
        }

        // ---- The service ----

        private static async Task<(TickerPickDownloadService Service, FakeHttpHandler Http, SqliteTickerPickStore Store)> Service(TempDir dir, string download, params (string, string)[] config)
        {
            var http = new FakeHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(download, Encoding.UTF8, "text/csv") });
            var settings = new[] { ("TickerPicks:BackupFile", dir.File("ticker_picks.previous.csv")), ("TickerPicks:TopCount", "2"), ("TickerPicks:SectorTotal", "2") }.Concat(config)
                .GroupBy(s => s.Item1).Select(g => g.Last()).ToArray(); // a test's own settings win
            var store = await NewStore(dir);
            var service = new TickerPickDownloadService(TestConfig.Create(settings), new FakeHttpClientFactory(http), store, new LocalJobCancellation(CancellationToken.None), NullLogger<TickerPickDownloadService>.Instance);
            return (service, http, store);
        }

        private static readonly string FUND = Download(Row("AAA", "Tech", 300), Row("BBB", "Tech", 200), Row("CCC", "Energy", 100), Row("DDD", "Energy", 50));
        private static readonly TickerPickEntry[] OLD = { new("OLD", 5) };

        [Fact]
        public async Task Refresh_IsOffUnlessEnabled()
        {
            using var dir = new TempDir();
            var (service, http, store) = await Service(dir, FUND);

            Assert.Null(await service.Refresh());
            Assert.Empty(http.Requests);
            Assert.Empty(await store.Load());
        }

        [Fact]
        public async Task Refresh_Forced_SavesThePicks_AndBacksUpTheOldList()
        {
            using var dir = new TempDir();
            var (service, http, store) = await Service(dir, FUND);
            await store.Save(OLD);

            var picks = await service.Refresh(force: true);

            // Top 2 (AAA, BBB), then 1 a sector (AAA, CCC).
            var expected = new[] { new TickerPickEntry("AAA", 100, "Tech", "AAA INC"), new TickerPickEntry("BBB", 66.6667, "Tech", "BBB INC"), new TickerPickEntry("CCC", 33.3333, "Energy", "CCC INC") };
            Assert.Equal(expected, picks);
            Assert.Equal(expected, await store.Load());
            Assert.Equal(new[] { "Ticker,Score,Sector,Name", "OLD,5,," }, File.ReadAllLines(dir.File("ticker_picks.previous.csv")));
            Assert.Equal(TickerPickSettings.DEFAULT_URL, Assert.Single(http.Requests).Uri.ToString());
        }

        [Fact]
        public async Task Refresh_Enabled_DownloadsOnlyOnceTheListIsOld()
        {
            using var dir = new TempDir();
            var (service, http, store) = await Service(dir, FUND, ("TickerPicks:Enabled", "true"), ("TickerPicks:RefreshDays", "7"));
            await store.Save(OLD);
            void SavedDaysAgo(int days)
            {
                using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dir.File("stocks.db")};Pooling=False");
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "UPDATE TickerPicks SET UpdatedUtc = $at";
                command.Parameters.AddWithValue("$at", DateTime.UtcNow.AddDays(-days));
                command.ExecuteNonQuery();
            }

            SavedDaysAgo(6);
            Assert.Null(await service.Refresh());
            Assert.Empty(http.Requests);

            SavedDaysAgo(8);
            Assert.NotNull(await service.Refresh());
            Assert.Single(http.Requests);
            Assert.Equal("AAA", (await store.Load())[0].Symbol);
        }

        [Fact]
        public async Task Refresh_Enabled_FillsAnEmptyList()
        {
            using var dir = new TempDir();
            var (service, _, store) = await Service(dir, FUND, ("TickerPicks:Enabled", "true"));

            Assert.NotNull(await service.Refresh());

            Assert.Equal(3, (await store.Load()).Count);
            Assert.False(File.Exists(dir.File("ticker_picks.previous.csv")));
        }

        [Fact]
        public async Task Refresh_WithTooFewPicks_KeepsTheList()
        {
            using var dir = new TempDir();
            var (service, _, store) = await Service(dir, Download(Row("AAA", "Tech", 300)), ("TickerPicks:TopCount", "300"));
            await store.Save(OLD);

            await Assert.ThrowsAsync<InvalidDataException>(() => service.Refresh(force: true));

            Assert.Equal(OLD, await store.Load());
        }

        [Fact]
        public async Task Import_ReplacesTheListWithACsv()
        {
            using var dir = new TempDir();
            var (service, _, store) = await Service(dir, FUND);
            await store.Save(OLD);
            File.WriteAllText(dir.File("picks.csv"), "Ticker,Score,Sector,Name\nMSFT,100,Tech,MICROSOFT\nADM,0.5829,,\n");

            await service.Import(dir.File("picks.csv"));

            Assert.Equal(new[] { new TickerPickEntry("MSFT", 100, "Tech", "MICROSOFT"), new TickerPickEntry("ADM", 0.5829) }, await store.Load());
            Assert.Contains("OLD,5", File.ReadAllText(dir.File("ticker_picks.previous.csv")));
        }

        [Fact]
        public async Task Import_OfAnEmptyFile_KeepsTheList()
        {
            using var dir = new TempDir();
            var (service, _, store) = await Service(dir, FUND);
            await store.Save(OLD);
            File.WriteAllText(dir.File("picks.csv"), "Ticker,Score\n");

            await Assert.ThrowsAsync<InvalidDataException>(() => service.Import(dir.File("picks.csv")));

            Assert.Equal(OLD, await store.Load());
        }

        [Fact]
        public void LegacyFilePath_IsInTheExternalFilesFolder()
        {
            using var dir = new TempDir();

            Assert.Equal(dir.File("ticker_picks.csv"), TickerPickSettings.LegacyFilePath(TestConfig.Create(("NUMBERS_GO_UP_EXTERNAL", dir.Path))));
        }
    }
}
