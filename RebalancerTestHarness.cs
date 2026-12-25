using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NumbersGoUp.Local;
using NumbersGoUp.Models;
using NumbersGoUp.Services;
using NumbersGoUpBase.Services;

namespace NumbersGoUp.Tests
{
    /// <summary>Returns fixed predictions per symbol and records the encouragement multiplier each call saw.</summary>
    internal sealed class FakePredicter : PredicterService
    {
        public Dictionary<string, (double Buy, double Sell, double SmaSma)> Predictions { get; } = new();
        public List<double> SeenEncouragement { get; } = new();
        public FakePredicter() : base(null, NullLogger<PredicterService>.Instance, null, null, TestConfig.Create()) { }
        /// <summary>The market bullishness and bullish run length the cash reserve sees; null = unavailable.</summary>
        public (double Bullish, int Streak)? MarketTrend { get; set; } = (0, 0);
        public int MarketTrendCalls { get; private set; }
        public override Task<(double Bullish, int Streak)?> GetMarketTrend() { MarketTrendCalls++; return Task.FromResult(MarketTrend); }
        /// <summary>The bullishness of recent market days, oldest first, for a gradually rising reserve target.</summary>
        public double[]? BullishHistory { get; set; }
        public int? HistoryDaysAsked { get; private set; }
        public override Task<double[]> GetMarketBullishHistory(int marketDays) { HistoryDaysAsked = marketDays; return Task.FromResult(BullishHistory!); }
        /// <summary>The same with the S&amp;P 500's record closes, for a reserve that waits for one; null = unavailable.</summary>
        public (double Bullish, bool RecordHigh)[]? RecordHistory { get; set; }
        public int? RecordDaysAsked { get; private set; }
        public override Task<(double Bullish, bool RecordHigh)[]> GetMarketRecordHistory(int marketDays) { RecordDaysAsked = marketDays; return Task.FromResult(RecordHistory!); }

        public override Task<Prediction> Predict(Ticker ticker)
        {
            SeenEncouragement.Add(EncouragementMultiplier);
            // A new object per call: the rebalancer scales the multipliers in place.
            return Task.FromResult(Predictions.TryGetValue(ticker.Symbol, out var p)
                ? new Prediction { BuyMultiplier = p.Buy, SellMultiplier = p.Sell, RecentBarMetric = new BarMetric { Symbol = ticker.Symbol, SMASMA = p.SmaSma } }
                : null);
        }
    }

    /// <summary>The real RebalancerService with tickers in SQLite and fixed predictions.</summary>
    internal sealed class RebalancerTestHarness : IDisposable
    {
        private readonly TempDir _dir = new();
        private readonly IStocksContextFactory _db;
        public FakePredicter Predicter { get; } = new();
        public RebalancerService Rebalancer { get; private set; }
        public SqliteOffListHoldingStore OffListHoldings { get; }
        private readonly Func<IOffListHoldingStore?, RebalancerService> _create;
        public CapturingLoggerProvider Logs { get; }
        public List<Position> Positions { get; } = new();
        public Balance Balance { get; } = new() { TradeableEquity = 10_000, TradableCash = 5_000 };

        public RebalancerTestHarness(params (string Key, string Value)[] config)
        {
            var connectionString = SqliteDatabase.GetConnectionString(TestConfig.Create(("ConnectionStrings:sqlite", $"Data Source={_dir.File("stocks.db")};Pooling=False")));
            SqliteDatabase.Initialize(connectionString, NullLogger.Instance, CancellationToken.None).GetAwaiter().GetResult();
            var services = new ServiceCollection();
            services.AddDbContextFactory<SqliteStocksContext>(o => SqliteDatabase.Configure(o, connectionString));
            services.AddSingleton<IStocksContextFactory, SqliteStocksContextFactory>();
            _db = services.BuildServiceProvider().GetRequiredService<IStocksContextFactory>();

            var configuration = TestConfig.Create(config);
            var loggerFactory = CapturingLoggerProvider.CreateFactory(out var logs);
            Logs = logs;
            var cancellation = new LocalJobCancellation(CancellationToken.None);
            var tickers = new TickerService(_db, new LocalRuntimeSettings(6), cancellation, loggerFactory.CreateLogger<TickerService>(), null, null, configuration);
            OffListHoldings = new SqliteOffListHoldingStore(connectionString);
            _create = store => new RebalancerService(loggerFactory.CreateLogger<PredicterService>(), tickers, configuration, Predicter, store!);
            Rebalancer = _create(OffListHoldings);
        }

        /// <summary>A new rebalancer, as each run has, optionally keeping the off-list day counts elsewhere.</summary>
        public void Restart(IOffListHoldingStore? store) => Rebalancer = _create(store);

        public void SetScore(string symbol, double performance)
        {
            using var context = _db.CreateDbContext();
            context.Tickers.Single(t => t.Symbol == symbol).PerformanceVector = performance;
            context.SaveChanges();
        }

        public void AddTicker(string symbol, double performance, double? buy = 0.6, double sell = 0.4, double smaSma = 0)
        {
            using var context = _db.CreateDbContext();
            context.Tickers.Add(new Ticker { Symbol = symbol, PerformanceVector = performance });
            context.SaveChanges();
            if (buy.HasValue) { Predicter.Predictions[symbol] = (buy.Value, sell, smaSma); }
        }

        public Position Hold(string symbol, double marketValue, double unrealizedProfitLossPercent = 0, double lastPrice = 100)
        {
            var position = new Position
            {
                Symbol = symbol, MarketValue = marketValue, Quantity = marketValue / lastPrice, AssetLastPrice = lastPrice,
                CostBasis = marketValue / (1 + unrealizedProfitLossPercent), UnrealizedProfitLossPercent = unrealizedProfitLossPercent
            };
            Positions.Add(position);
            return position;
        }

        public async Task<Dictionary<string, StockRebalancer>> Run() => (await Rebalancer.Rebalance(Positions, Balance)).ToDictionary(r => r.Symbol);
        public bool Logged(LogLevel level, string text) => Logs.Entries.Any(e => e.Level == level && e.Message.Contains(text));
        public void Dispose() => _dir.Dispose();
    }
}
