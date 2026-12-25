using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NumbersGoUp.Local;
using NumbersGoUp.Models;
using NumbersGoUp.Services;

namespace NumbersGoUp.Tests
{
    public class SqliteDatabaseTests
    {
        private static string ConnectionString(TempDir dir) =>
            SqliteDatabase.GetConnectionString(TestConfig.Create(("ConnectionStrings:sqlite", $"Data Source={dir.File("stocks.db")};Pooling=False")));

        private static async Task<IStocksContextFactory> CreateDatabase(TempDir dir)
        {
            var connectionString = ConnectionString(dir);
            await SqliteDatabase.Initialize(connectionString, NullLogger.Instance, CancellationToken.None);
            var services = new ServiceCollection();
            services.AddDbContextFactory<SqliteStocksContext>(o => SqliteDatabase.Configure(o, connectionString));
            services.AddSingleton<IStocksContextFactory, SqliteStocksContextFactory>();
            return services.BuildServiceProvider().GetRequiredService<IStocksContextFactory>();
        }

        [Fact]
        public void GetConnectionString_DefaultsToDotNumbersGoUpWithLongBusyTimeout()
        {
            var builder = new SqliteConnectionStringBuilder(SqliteDatabase.GetConnectionString(TestConfig.Create()));

            Assert.Equal(SqliteDatabase.DefaultDatabasePath(), builder.DataSource);
            Assert.EndsWith(Path.Combine(".numbersgoup", "stocks.db"), builder.DataSource);
            Assert.Equal(120, builder.DefaultTimeout);
        }

        [Fact]
        public void GetConnectionString_KeepsAnExplicitTimeout()
        {
            using var dir = new TempDir();
            var builder = new SqliteConnectionStringBuilder(SqliteDatabase.GetConnectionString(
                TestConfig.Create(("ConnectionStrings:sqlite", $"Data Source={dir.File("a.db")};Default Timeout=5"))));

            Assert.Equal(5, builder.DefaultTimeout);
        }

        [Fact]
        public void GetConnectionString_ExpandsVariablesAndCreatesFolder()
        {
            using var dir = new TempDir();
            Environment.SetEnvironmentVariable("NGU_DB_TEST_DIR", dir.Path);

            var builder = new SqliteConnectionStringBuilder(SqliteDatabase.GetConnectionString(
                TestConfig.Create(("ConnectionStrings:sqlite", @"Data Source=%NGU_DB_TEST_DIR%\nested\stocks.db"))));

            Assert.Equal(Path.Combine(dir.Path, "nested", "stocks.db"), builder.DataSource);
            Assert.True(Directory.Exists(Path.Combine(dir.Path, "nested")));
        }

        [Fact]
        public void GetConnectionString_ResolvesRelativePathAgainstAppDirectory()
        {
            var builder = new SqliteConnectionStringBuilder(SqliteDatabase.GetConnectionString(
                TestConfig.Create(("ConnectionStrings:sqlite", "Data Source=relative-test.db"))));

            Assert.Equal(Path.Combine(AppContext.BaseDirectory, "relative-test.db"), builder.DataSource);
        }

        [Fact]
        public void GetConnectionString_LeavesInMemoryDatabasesAlone()
        {
            var builder = new SqliteConnectionStringBuilder(SqliteDatabase.GetConnectionString(TestConfig.Create(("ConnectionStrings:sqlite", "Data Source=:memory:"))));

            Assert.Equal(":memory:", builder.DataSource);
        }

        [Fact]
        public async Task Initialize_CreatesSchemaInWalModeAndIsRepeatable()
        {
            using var dir = new TempDir();
            var connectionString = ConnectionString(dir);

            await SqliteDatabase.Initialize(connectionString, NullLogger.Instance, CancellationToken.None);
            await SqliteDatabase.Initialize(connectionString, NullLogger.Instance, CancellationToken.None);

            using var connection = new SqliteConnection(connectionString);
            connection.Open();
            string Scalar(string sql) { using var cmd = connection.CreateCommand(); cmd.CommandText = sql; return Convert.ToString(cmd.ExecuteScalar()); }
            Assert.Equal("wal", Scalar("PRAGMA journal_mode"));
            foreach (var table in new[] { "Tickers", "TickerBank", "HistoryBars", "BarMetrics", "Orders", "OrderHistories", "__EFMigrationsHistory" })
            {
                Assert.Equal("1", Scalar($"SELECT count(*) FROM sqlite_master WHERE type='table' AND name='{table}'"));
            }
        }

        [Fact]
        public async Task Context_RoundTripsDataAndRunsTheServicesQueries()
        {
            using var dir = new TempDir();
            var factory = await CreateDatabase(dir);
            var barDay = new DateTime(2026, 12, 15, 6, 0, 0);
            using (var context = factory.CreateDbContext())
            {
                var ticker = new Ticker { Symbol = "MSFT", PerformanceVector = 80, LastCalculated = barDay };
                context.Tickers.Add(ticker);
                context.Tickers.Add(new Ticker { Symbol = "AAPL", PerformanceVector = 0 });
                for (var i = 0; i < 3; i++)
                {
                    var day = barDay.AddDays(i);
                    var bar = new HistoryBar { Symbol = "MSFT", Ticker = ticker, BarDay = day, BarDayMilliseconds = new DateTimeOffset(day, TimeSpan.Zero).ToUnixTimeMilliseconds(), ClosePrice = 100 + i };
                    context.HistoryBars.Add(bar);
                    context.BarMetrics.Add(new BarMetric { Symbol = "MSFT", HistoryBar = bar, BarDay = day, BarDayMilliseconds = bar.BarDayMilliseconds, SMASMA = i });
                }
                context.Orders.Add(new DbOrder { Ticker = ticker, Symbol = "MSFT", Side = OrderSide.Sell, TimeLocal = barDay, TimeLocalMilliseconds = 1, Account = "acct" });
                await context.SaveChangesAsync();
            }

            using (var context = factory.CreateDbContext())
            {
                // TickerService.GetTickers / GetTickers(symbols)
                Assert.Equal(new[] { "MSFT" }, await context.Tickers.Where(t => t.PerformanceVector > 0).OrderByDescending(t => t.PerformanceVector).Select(t => t.Symbol).ToArrayAsync());
                var symbols = new[] { "AAPL", "NONE" };
                Assert.Equal("AAPL", (await context.Tickers.Where(t => symbols.Contains(t.Symbol)).SingleAsync()).Symbol);

                // DataService.GetLastMetric
                var lastMetric = await context.BarMetrics.Where(b => b.Symbol == "MSFT").OrderByDescending(m => m.BarDayMilliseconds).Take(1)
                    .Include(m => m.HistoryBar).ThenInclude(h => h.Ticker).FirstOrDefaultAsync();
                Assert.Equal(102, lastMetric.HistoryBar.ClosePrice);
                Assert.Equal("MSFT", lastMetric.HistoryBar.Ticker.Symbol);
                Assert.Equal(barDay.AddDays(2), lastMetric.BarDay);

                // TraderService order lookup with Include, and enum storage
                var order = await context.Orders.Where(o => o.TimeLocalMilliseconds > 0 && o.Account == "acct").Include(o => o.Ticker).SingleAsync();
                Assert.Equal((OrderSide.Sell, "MSFT"), (order.Side, order.Ticker.Symbol));
            }
        }

        [Fact]
        public async Task Context_EnforcesUniqueTickerSymbol()
        {
            using var dir = new TempDir();
            var factory = await CreateDatabase(dir);
            using var context = factory.CreateDbContext();
            context.Tickers.Add(new Ticker { Symbol = "DUP" });
            context.Tickers.Add(new Ticker { Symbol = "DUP" });

            await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        }

        [Fact]
        public async Task RemovingTicker_CascadesToBarsMetricsAndOrders()
        {
            // TickerService.Load removes tickers that drop out of the picks; their history must go with them, as in SQL Server.
            using var dir = new TempDir();
            var factory = await CreateDatabase(dir);
            using (var context = factory.CreateDbContext())
            {
                var ticker = new Ticker { Symbol = "DG" };
                var bar = new HistoryBar { Symbol = "DG", Ticker = ticker, BarDayMilliseconds = 1 };
                context.AddRange(ticker, bar, new BarMetric { Symbol = "DG", HistoryBar = bar }, new DbOrder { Ticker = ticker, Symbol = "DG" });
                await context.SaveChangesAsync();
            }
            using (var context = factory.CreateDbContext())
            {
                context.Tickers.Remove(await context.Tickers.SingleAsync());
                await context.SaveChangesAsync();
            }
            using (var context = factory.CreateDbContext())
            {
                Assert.Equal((0, 0, 0), (await context.HistoryBars.CountAsync(), await context.BarMetrics.CountAsync(), await context.Orders.CountAsync()));
            }
        }

        [Fact]
        public async Task ParallelWriters_WaitForTheLockInsteadOfFailing()
        {
            // DataService writes bar history from 10 tasks at once.
            using var dir = new TempDir();
            var factory = await CreateDatabase(dir);
            using (var context = factory.CreateDbContext())
            {
                context.Tickers.AddRange(Enumerable.Range(0, 10).Select(i => new Ticker { Symbol = $"T{i}" }));
                await context.SaveChangesAsync();
            }

            await Task.WhenAll(Enumerable.Range(0, 10).Select(i => Task.Run(async () =>
            {
                using var context = factory.CreateDbContext();
                var ticker = await context.Tickers.SingleAsync(t => t.Symbol == $"T{i}");
                context.HistoryBars.AddRange(Enumerable.Range(0, 500).Select(d => new HistoryBar { Symbol = ticker.Symbol, TickerId = ticker.Id, BarDayMilliseconds = d }));
                await context.SaveChangesAsync();
            })));

            using (var context = factory.CreateDbContext())
            {
                Assert.Equal(5000, await context.HistoryBars.CountAsync());
            }
        }
    }
}
