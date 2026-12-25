using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NumbersGoUp.Local;
using NumbersGoUp.Models;
using NumbersGoUp.Services;
using NumbersGoUp.Utils;

namespace NumbersGoUp.Tests
{
    /// <summary>
    /// The real DataService and TickerService against SQLite, a fixed clock and a fake broker serving generated daily
    /// bars (06:00 UTC, weekdays, like Schwab's daily candles).
    /// </summary>
    internal sealed class DataTestHarness : IDisposable
    {
        private readonly TempDir _dir = new();
        public IStocksContextFactory Db { get; }
        public FakeBroker Broker { get; } = new();
        public TestClock Clock { get; }
        public CapturingLoggerProvider Logs { get; }
        public DataService Data { get; }
        public TickerService Tickers { get; }
        public LocalRuntimeSettings Settings { get; }

        /// <summary>Tuesday 2026-12-15 06:15 Pacific.</summary>
        public static readonly DateTimeOffset Tuesday = new(2026, 12, 15, 6, 15, 0, TimeSpan.FromHours(-8));

        /// <summary>Price per bar for each symbol, by trading-day index from the lookback start; defaults to 100.</summary>
        public Dictionary<string, Func<int, double>> Prices { get; } = new();
        /// <summary>Days with no bar (e.g. a trading halt).</summary>
        public HashSet<DateTime> MissingDays { get; } = new();
        /// <summary>
        /// Whether a history request includes the start day's own bar. Schwab's answer depends on the machine's time zone:
        /// on UTC (Azure) it does, on Pacific (this machine) it doesn't.
        /// </summary>
        public bool IncludeStartDay { get; set; } = true;
        public HashSet<string> FailingSymbols { get; } = new();
        /// <summary>When set, history also includes today's unfinished bar at this price (as Schwab does during market hours).</summary>
        public double? TodayBarPrice { get; set; }

        public DataTestHarness(DateTimeOffset? now = null, int lookbackYears = 1, bool forceDataCollection = false, params (string, string)[] config)
        {
            var connectionString = SqliteDatabase.GetConnectionString(TestConfig.Create(("ConnectionStrings:sqlite", $"Data Source={_dir.File("stocks.db")};Pooling=False")));
            SqliteDatabase.Initialize(connectionString, NullLogger.Instance, CancellationToken.None).GetAwaiter().GetResult();
            var services = new ServiceCollection();
            services.AddDbContextFactory<SqliteStocksContext>(o => SqliteDatabase.Configure(o, connectionString));
            services.AddSingleton<IStocksContextFactory, SqliteStocksContextFactory>();
            Db = services.BuildServiceProvider().GetRequiredService<IStocksContextFactory>();

            Clock = new TestClock(now ?? Tuesday, TraderTestHarness.Pacific);
            var today = TimeZoneInfo.ConvertTime(Clock.UtcNow, TraderTestHarness.Pacific).Date;
            Broker.LastMarketDay = new MarketDay { TradingTimeOpen = PreviousWeekday(today).AddHours(6.5) };
            Broker.History = ServeHistory;

            Settings = new LocalRuntimeSettings(lookbackYears) { ForceDataCollection = forceDataCollection };
            var loggerFactory = CapturingLoggerProvider.CreateFactory(out var logs);
            Logs = logs;
            var cancellation = new LocalJobCancellation(CancellationToken.None);
            var configuration = TestConfig.Create(config);
            Tickers = new TickerService(Db, Settings, cancellation, loggerFactory.CreateLogger<TickerService>(), Broker, new PicksProcessor(this), configuration) { Clock = Clock };
            Data = new DataService(Broker, loggerFactory.CreateLogger<DataService>(), cancellation, Settings, Tickers, null, Db) { Clock = Clock };
        }

        public DateTime LastMarketDay => Broker.LastMarketDay.Date;
        public DateTime LookbackStart => TimeZoneInfo.ConvertTime(Clock.UtcNow, TraderTestHarness.Pacific).DateTime.AddYears(-Settings.LookbackYears);

        private static DateTime PreviousWeekday(DateTime day)
        {
            do { day = day.AddDays(-1); } while (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday);
            return day;
        }

        /// <summary>Weekday bar dates (06:00 UTC) from the lookback start through the last market day.</summary>
        public List<DateTime> TradingDays()
        {
            var days = new List<DateTime>();
            for (var d = LookbackStart.Date; d <= LastMarketDay; d = d.AddDays(1))
            {
                if (d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)) { days.Add(d.AddHours(6)); }
            }
            return days;
        }

        public HistoryBar Bar(string symbol, DateTime day, double price) => new()
        {
            Symbol = symbol, BarDay = DateTime.SpecifyKind(day, DateTimeKind.Utc), BarDayMilliseconds = new DateTimeOffset(day, TimeSpan.Zero).ToUnixTimeMilliseconds(),
            OpenPrice = price, HighPrice = price, LowPrice = price, ClosePrice = price, Volume = 1_000
        };

        private IEnumerable<HistoryBar> ServeHistory(string symbol, DateTime from)
        {
            if (FailingSymbols.Contains(symbol)) { throw new HttpRequestException($"history failed for {symbol}"); }
            var price = Prices.GetValueOrDefault(symbol, _ => 100);
            // Compare dates the way a UTC machine (include) or a Pacific machine (exclude) would see the start day.
            var days = TradingDays();
            var bars = days.Select((day, i) => (day, i))
                .Where(x => !MissingDays.Contains(x.day.Date))
                .Where(x => IncludeStartDay ? x.day >= from.Date.AddHours(6) : x.day > from.Date.AddHours(6))
                .Select(x => Bar(symbol, x.day, price(x.i)))
                .ToList();
            if (TodayBarPrice.HasValue) { bars.Add(Bar(symbol, TimeZoneInfo.ConvertTime(Clock.UtcNow, TraderTestHarness.Pacific).Date.AddHours(6), TodayBarPrice.Value)); }
            return bars;
        }

        /// <summary>
        /// Adds a ticker that the daily refresh keeps as it is: it is also a pick and a bank ticker with the same score
        /// (the refreshed score is 10% pick + 90% bank).
        /// </summary>
        public Ticker AddTicker(string symbol, double performance = 50)
        {
            using var context = Db.CreateDbContext();
            var ticker = new Ticker { Symbol = symbol, PerformanceVector = performance };
            context.Tickers.Add(ticker);
            context.TickerBank.Add(new BankTicker { Symbol = symbol, PerformanceVector = performance });
            context.SaveChanges();
            Picks.Add(new TickerPick { Symbol = symbol, Score = performance });
            return ticker;
        }

        /// <summary>The ticker_picks.csv contents the refresh sees.</summary>
        public List<TickerPick> Picks { get; } = new();
        public Exception PicksError { get; set; }

        private sealed class PicksProcessor : ITickerPickProcessor
        {
            private readonly DataTestHarness _h;
            public PicksProcessor(DataTestHarness h) => _h = h;
            public Task<IEnumerable<TickerPick>> GetTickers() => _h.PicksError != null ? Task.FromException<IEnumerable<TickerPick>>(_h.PicksError) : Task.FromResult<IEnumerable<TickerPick>>(_h.Picks.ToArray());
        }

        /// <summary>Stores bars directly, as if collected by an earlier run.</summary>
        public void Store(Ticker ticker, IEnumerable<HistoryBar> bars)
        {
            using var context = Db.CreateDbContext();
            foreach (var bar in bars) { bar.TickerId = ticker.Id; context.HistoryBars.Add(bar); }
            context.SaveChanges();
        }

        public HistoryBar[] Bars(string symbol) { using var c = Db.CreateDbContext(); return c.HistoryBars.Where(b => b.Symbol == symbol).OrderBy(b => b.BarDayMilliseconds).ToArray(); }
        public BarMetric[] Metrics(string symbol) { using var c = Db.CreateDbContext(); return c.BarMetrics.Where(b => b.Symbol == symbol).Include(b => b.HistoryBar).OrderBy(b => b.BarDayMilliseconds).ToArray(); }
        public Ticker Ticker(string symbol) { using var c = Db.CreateDbContext(); return c.Tickers.Single(t => t.Symbol == symbol); }
        public bool Logged(LogLevel level, string text) => Logs.Entries.Any(e => e.Level == level && e.Message.Contains(text));
        public void Dispose() => _dir.Dispose();
    }
}
