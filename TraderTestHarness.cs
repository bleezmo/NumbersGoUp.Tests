using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NumbersGoUp.Local;
using NumbersGoUp.Models;
using NumbersGoUp.Services;
using NumbersGoUpBase.Services;

namespace NumbersGoUp.Tests
{
    /// <summary>A fixed clock in a given time zone.</summary>
    internal sealed class TestClock : TimeProvider
    {
        private readonly TimeZoneInfo _zone;
        public DateTimeOffset UtcNow { get; set; }
        public TestClock(DateTimeOffset utcNow, TimeZoneInfo zone) { UtcNow = utcNow; _zone = zone; }
        // TimeProvider requires a zero offset here; GetLocalNow() adds the zone offset itself.
        public override DateTimeOffset GetUtcNow() => UtcNow.ToUniversalTime();
        public override TimeZoneInfo LocalTimeZone => _zone;
    }

    /// <summary>An in-memory broker. Records every order it is asked to place; never trades.</summary>
    internal sealed class FakeBroker : IBrokerService
    {
        public DateTime MarketOpen { get; set; }
        public MarketDay LastMarketDay { get; set; }
        public Account Account { get; set; }
        public List<Position> Positions { get; set; } = new();
        public List<BrokerOrder> OpenOrders { get; set; } = new();
        public Dictionary<string, BrokerOrder> OrdersById { get; } = new();
        public Dictionary<string, Quote> Quotes { get; } = new();
        public HashSet<string> QuoteFailures { get; } = new();
        /// <summary>Orders that fail, by symbol. The real broker throws for these; it never returns null.</summary>
        public Dictionary<string, Exception> OrderErrors { get; } = new();
        public Action OnPlaced { get; set; }
        public static Exception Refused => new HttpRequestException("refused", null, System.Net.HttpStatusCode.BadRequest);
        public Exception PositionsError { get; set; }
        public List<(OrderSide Side, string Symbol, double Qty, double? Limit)> Placed { get; } = new();
        public List<string> OrderLookups { get; } = new();
        public int AccountCalls { get; private set; }
        private int _nextId = 9000;

        public Task Ready() => Task.CompletedTask;
        public Task<DateTime> GetMarketOpen() => Task.FromResult(MarketOpen);
        public Task<DateTime> GetMarketClose() => Task.FromResult(MarketOpen.AddHours(6.5));
        public Task<MarketDay> GetLastMarketDay() => Task.FromResult(LastMarketDay);
        public Task<Account> GetAccount() { AccountCalls++; return Task.FromResult(Account); }
        public Task<IEnumerable<Position>> GetPositions() => PositionsError != null ? Task.FromException<IEnumerable<Position>>(PositionsError) : Task.FromResult<IEnumerable<Position>>(Positions);
        public async Task<Position> GetPosition(string symbol) => (await GetPositions()).FirstOrDefault(p => p.Symbol == symbol);
        public Task<IEnumerable<BrokerOrder>> GetOpenOrders() => Task.FromResult<IEnumerable<BrokerOrder>>(OpenOrders);
        public Task<BrokerOrder> GetOrder(string brokerOrderId)
        {
            lock (OrderLookups) { OrderLookups.Add(brokerOrderId); }
            return Task.FromResult(OrdersById.GetValueOrDefault(brokerOrderId));
        }
        public Task<Quote> GetLastTrade(string symbol) =>
            QuoteFailures.Contains(symbol) ? Task.FromException<Quote>(new HttpRequestException("quote failed")) : Task.FromResult(Quotes.GetValueOrDefault(symbol));
        public Task<BrokerOrder> Buy(string symbol, double qty, double? limit = null) => Place(OrderSide.Buy, symbol, qty, limit);
        public Task<BrokerOrder> Sell(string symbol, double qty, double? limit = null) => Place(OrderSide.Sell, symbol, qty, limit);
        private Task<BrokerOrder> Place(OrderSide side, string symbol, double qty, double? limit)
        {
            Placed.Add((side, symbol, qty, limit));
            OnPlaced?.Invoke();
            return OrderErrors.TryGetValue(symbol, out var error) ? Task.FromException<BrokerOrder>(error)
                : Task.FromResult(new BrokerOrder { BrokerOrderId = (_nextId++).ToString(), OrderSide = side, Symbol = symbol });
        }
        /// <summary>Price history by symbol and start date; unset means history isn't available.</summary>
        public Func<string, DateTime, IEnumerable<HistoryBar>> History { get; set; }
        public List<(string Symbol, DateTime From)> HistoryRequests { get; } = new();
        public Task<IEnumerable<HistoryBar>> GetBarHistoryDay(string symbol, DateTime from)
        {
            lock (HistoryRequests) { HistoryRequests.Add((symbol, from)); }
            return History == null ? throw new NotSupportedException() : Task.FromResult(History(symbol, from));
        }
        public Task<IEnumerable<BrokerOrder>> GetClosedOrders(DateTime? from = null) => throw new NotSupportedException();
        public Task<Financials> GetFinancials(string symbol) => throw new NotSupportedException();
        /// <summary>Option chains by symbol; unset or missing means no options.</summary>
        public Func<string, DateTime, DateTime, int, NumbersGoUpBase.JsonModels.OptionChain> OptionChains { get; set; }
        public Exception OptionChainError { get; set; }
        public List<(string Symbol, DateTime From, DateTime To, int StrikeCount)> OptionChainRequests { get; } = new();
        public Func<string, int, IEnumerable<MinuteBar>> MinuteBars { get; set; }
        public List<(string Symbol, int Minutes, DateTimeOffset From, DateTimeOffset To)> MinuteBarRequests { get; } = new();
        public Task<IEnumerable<MinuteBar>> GetMinuteBars(string symbol, int minutes, DateTimeOffset from, DateTimeOffset to)
        {
            MinuteBarRequests.Add((symbol, minutes, from, to));
            try { return Task.FromResult(MinuteBars?.Invoke(symbol, minutes) ?? Enumerable.Empty<MinuteBar>()); }
            catch (Exception e) { return Task.FromException<IEnumerable<MinuteBar>>(e); }
        }

        public Task<NumbersGoUpBase.JsonModels.OptionChain> GetOptionChain(string symbol, DateTime from, DateTime to, int strikeCount)
        {
            OptionChainRequests.Add((symbol, from, to, strikeCount));
            if (OptionChainError != null) { return Task.FromException<NumbersGoUpBase.JsonModels.OptionChain>(OptionChainError); }
            return Task.FromResult(OptionChains?.Invoke(symbol, from, to, strikeCount));
        }
        public Task<IEnumerable<MarketDay>> GetMarketDays(int year, int? month = null) => throw new NotSupportedException();
        public Task<(Dictionary<string, List<AccountHistoryEvent>> trades, double dividends)> GetAccountHistory() => throw new NotSupportedException();
        public void Dispose() { }
    }

    /// <summary>Returns the rebalance decisions a test sets, instead of running the prediction model.</summary>
    internal sealed class FakeRebalancer : RebalancerService
    {
        public List<StockRebalancer> Decisions { get; } = new();
        /// <summary>The cash reserve the trader should keep, as the real rebalancer would report it.</summary>
        public double ReserveTarget { set => CashReserveTarget = value; }
        public (IEnumerable<Position> Positions, Balance Balance)? LastCall { get; private set; }
        public FakeRebalancer(IConfiguration configuration) : base(NullLogger<PredicterService>.Instance, null, configuration, null) { }
        public override Task<IEnumerable<StockRebalancer>> Rebalance(IEnumerable<Position> positions, Balance balance)
        {
            LastCall = (positions, balance);
            return Task.FromResult<IEnumerable<StockRebalancer>>(Decisions);
        }
    }

    /// <summary>TraderService wired to a fake broker, fake rebalancer, real SQLite database and a fixed clock.</summary>
    internal sealed class TraderTestHarness : IDisposable
    {
        public const string AccountId = "ACCT";
        public static readonly TimeZoneInfo Pacific = TimeZoneInfo.FindSystemTimeZoneById("Pacific Standard Time");

        private readonly TempDir _dir = new();
        public IStocksContextFactory Db { get; }
        public FakeBroker Broker { get; } = new();
        public FakeRebalancer Rebalancer { get; }
        public TestClock Clock { get; }
        public CapturingLoggerProvider Logs { get; }
        public TraderService Trader { get; }
        public LocalJobCancellation Cancellation { get; } = new(CancellationToken.None);

        /// <summary>Thursday 2026-12-17 06:15 Pacific (9:15 Eastern), market opening at 06:30.</summary>
        public static readonly DateTimeOffset DefaultNow = new(2026, 12, 17, 6, 15, 0, TimeSpan.FromHours(-8));

        public TraderTestHarness(DateTimeOffset? now = null, params (string Key, string Value)[] config)
        {
            var connectionString = SqliteDatabase.GetConnectionString(TestConfig.Create(("ConnectionStrings:sqlite", $"Data Source={_dir.File("stocks.db")};Pooling=False")));
            SqliteDatabase.Initialize(connectionString, NullLogger.Instance, CancellationToken.None).GetAwaiter().GetResult();
            var services = new ServiceCollection();
            services.AddDbContextFactory<SqliteStocksContext>(o => SqliteDatabase.Configure(o, connectionString));
            services.AddSingleton<IStocksContextFactory, SqliteStocksContextFactory>();
            Db = services.BuildServiceProvider().GetRequiredService<IStocksContextFactory>();

            var configuration = TestConfig.Create(config);
            Clock = new TestClock(now ?? DefaultNow, Pacific);
            var localNow = TimeZoneInfo.ConvertTime(Clock.UtcNow, Pacific);
            Broker.MarketOpen = localNow.Date.AddHours(6.5);
            Broker.LastMarketDay = new MarketDay { TradingTimeOpen = localNow.Date.AddDays(-1).AddHours(6.5), TradingTimeClose = localNow.Date.AddDays(-1).AddHours(13) };
            Broker.Account = new Account { AccountId = AccountId, Balance = new Balance { TradableCash = 1_000, TradeableEquity = 100_000, LastEquity = 100_000 } };
            Rebalancer = new FakeRebalancer(configuration);

            var loggerFactory = CapturingLoggerProvider.CreateFactory(out var logs);
            Logs = logs;
            var dataService = new DataService(Broker, loggerFactory.CreateLogger<DataService>(), Cancellation, new LocalRuntimeSettings(6), null, null, Db);
            Trader = new TraderService(configuration, Cancellation, new TestHostEnvironment(), loggerFactory.CreateLogger<TraderService>(), Broker, Rebalancer, dataService, Db)
            {
                Clock = Clock
            };
        }

        public DateTime UtcNow => Clock.UtcNow.UtcDateTime;

        /// <summary>Adds a ticker with a latest daily bar (and its metric), which is where the trader gets prices.</summary>
        public Ticker AddTicker(string symbol, double close, double performance = 50, double? open = null, double? high = null, double? low = null)
        {
            using var context = Db.CreateDbContext();
            var ticker = new Ticker { Symbol = symbol, PerformanceVector = performance };
            var day = UtcNow.Date.AddDays(-1).AddHours(6);
            var bar = new HistoryBar
            {
                Symbol = symbol, Ticker = ticker, BarDay = day, BarDayMilliseconds = new DateTimeOffset(day, TimeSpan.Zero).ToUnixTimeMilliseconds(),
                OpenPrice = open ?? close, HighPrice = high ?? close, LowPrice = low ?? close, ClosePrice = close
            };
            context.AddRange(ticker, bar, new BarMetric { Symbol = symbol, HistoryBar = bar, BarDay = day, BarDayMilliseconds = bar.BarDayMilliseconds });
            context.SaveChanges();
            return ticker;
        }

        public StockRebalancer Decide(Ticker ticker, double diff, Position position = null, double buyMultiplier = 0.6, double sellMultiplier = 0.4)
        {
            var rebalancer = new StockRebalancer(ticker, diff, new Prediction { BuyMultiplier = buyMultiplier, SellMultiplier = sellMultiplier }) { Position = position };
            Rebalancer.Decisions.Add(rebalancer);
            return rebalancer;
        }

        public static Position HeldPosition(string symbol, double quantity, double averagePrice, double? lastPrice = null) => new()
        {
            Symbol = symbol,
            Quantity = quantity,
            AverageEntryPrice = averagePrice,
            CostBasis = quantity * averagePrice,
            MarketValue = quantity * (lastPrice ?? averagePrice),
            AssetLastPrice = lastPrice ?? averagePrice,
            AssetCurrentPrice = lastPrice ?? averagePrice,
            UnrealizedProfitLossPercent = ((lastPrice ?? averagePrice) / averagePrice) - 1
        };

        public void AddHistory(string symbol, OrderSide side, DateTime filledUtc, DateTime? nextBuy, DateTime? nextSell, string account = AccountId)
        {
            using var context = Db.CreateDbContext();
            context.OrderHistories.Add(new DbOrderHistory
            {
                Symbol = symbol, Side = side, Account = account, TimeLocal = filledUtc,
                TimeLocalMilliseconds = new DateTimeOffset(filledUtc, TimeSpan.Zero).ToUnixTimeMilliseconds(), NextBuy = nextBuy, NextSell = nextSell
            });
            context.SaveChanges();
        }

        public DbOrder AddOrder(Ticker ticker, OrderSide side, DateTime placedUtc, string brokerOrderId, double appliedAmt = 0, double avgEntryPrice = 0, string account = AccountId, double multiplier = 0)
        {
            using var context = Db.CreateDbContext();
            var order = new DbOrder
            {
                TickerId = ticker.Id, Symbol = ticker.Symbol, Side = side, Account = account, BrokerOrderId = brokerOrderId, AppliedAmt = appliedAmt, AvgEntryPrice = avgEntryPrice, Multiplier = multiplier,
                TimeLocal = placedUtc, TimeLocalMilliseconds = new DateTimeOffset(placedUtc, TimeSpan.Zero).ToUnixTimeMilliseconds()
            };
            context.Orders.Add(order);
            context.SaveChanges();
            return order;
        }

        public DbOrder[] Orders() { using var c = Db.CreateDbContext(); return c.Orders.OrderBy(o => o.Id).ToArray(); }
        public DbOrderHistory[] Histories() { using var c = Db.CreateDbContext(); return c.OrderHistories.OrderBy(o => o.Id).ToArray(); }
        public bool Logged(LogLevel level, string text) => Logs.Entries.Any(e => e.Level == level && e.Message.Contains(text));

        /// <summary>
        /// For "nothing was placed" tests: proves the run actually reached the sell or buy step, so the test can't pass
        /// because trading never started (e.g. "too early").
        /// </summary>
        public void AssertReached(string step) => Assert.True(Logged(LogLevel.Information, step), $"Trader never logged '{step}'");

        public void Dispose() => _dir.Dispose();
    }
}
