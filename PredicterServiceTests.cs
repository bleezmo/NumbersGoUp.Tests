using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NumbersGoUp.Local;
using NumbersGoUp.Models;
using NumbersGoUp.Services;

namespace NumbersGoUp.Tests
{
    /// <summary>
    /// PredicterService turns a ticker's last 7 daily metrics into buy and sell multipliers in [0, 1].
    /// The ticker's averages and standard deviations define what "normal" looks like for that stock.
    /// </summary>
    public class PredicterServiceTests : IDisposable
    {
        private readonly TempDir _dir = new();
        private readonly IStocksContextFactory _db;
        private readonly FakeBroker _broker = new();
        private readonly CapturingLoggerProvider _logs;
        private readonly PredicterService _predicter;

        private static readonly DateTime LastMarketDay = new(2026, 12, 16);

        public PredicterServiceTests()
        {
            var connectionString = SqliteDatabase.GetConnectionString(TestConfig.Create(("ConnectionStrings:sqlite", $"Data Source={_dir.File("stocks.db")};Pooling=False")));
            SqliteDatabase.Initialize(connectionString, NullLogger.Instance, CancellationToken.None).GetAwaiter().GetResult();
            var services = new ServiceCollection();
            services.AddDbContextFactory<SqliteStocksContext>(o => SqliteDatabase.Configure(o, connectionString));
            services.AddSingleton<IStocksContextFactory, SqliteStocksContextFactory>();
            _db = services.BuildServiceProvider().GetRequiredService<IStocksContextFactory>();
            _broker.LastMarketDay = new MarketDay { TradingTimeOpen = LastMarketDay.AddHours(6.5) };
            var loggerFactory = CapturingLoggerProvider.CreateFactory(out _logs);
            _predicter = new PredicterService(new LocalJobCancellation(CancellationToken.None), loggerFactory.CreateLogger<PredicterService>(), _broker, _db, TestConfig.Create());
        }

        public void Dispose() => _dir.Dispose();

        /// <summary>"Normal" for this ticker: averages of 0 with standard deviations of 10 (Alma velocity: 5).</summary>
        private static Ticker NormalTicker(string symbol = "MSFT") => new()
        {
            Symbol = symbol,
            SMASMAAvg = 0, SMASMAStDev = 10,
            SMA2SMAAvg = 0, SMA2SMAStDev = 10,
            AlmaSmaAvg = 0, AlmaSmaStDev = 10,
            AlmaVelStDev = 5, SMAVelStDev = 5
        };

        /// <summary>Seven metrics, newest first.</summary>
        private static BarMetric[] Metrics(double smaSma, double sma2Sma, params double[] almaDesc)
        {
            if (almaDesc.Length == 1) { almaDesc = Enumerable.Repeat(almaDesc[0], 7).ToArray(); }
            return almaDesc.Select((alma, i) => new BarMetric { SMASMA = smaSma, SMA2SMA = sma2Sma, AlmaSMA = alma, BarDay = LastMarketDay.AddDays(-i).AddHours(6) }).ToArray();
        }

        // Ideal setups for each signal (see the formula in PredicterService.Predict).
        private static BarMetric[] IdealBuy() => Metrics(smaSma: 0, sma2Sma: -20, -20);  // longer SMA and Alma depressed, Alma flat
        private static BarMetric[] IdealSell() => Metrics(smaSma: 0, sma2Sma: 20, 20);   // longer SMA and Alma stretched, Alma flat

        private double Buy(BarMetric[] metrics, Ticker ticker = null) => _predicter.Predict(ticker ?? NormalTicker(), metrics, buy: true);
        private double Sell(BarMetric[] metrics, Ticker ticker = null) => _predicter.Predict(ticker ?? NormalTicker(), metrics, buy: false);

        // ---------- The formula ----------

        [Fact]
        public void IdealBuySetup_GivesAFullBuyAndNoSell()
        {
            Assert.Equal(1, Buy(IdealBuy()), 10);
            Assert.Equal(0, Sell(IdealBuy()), 10);
        }

        [Fact]
        public void IdealSellSetup_GivesAFullSellAndNoBuy()
        {
            Assert.Equal(1, Sell(IdealSell()), 10);
            Assert.Equal(0, Buy(IdealSell()), 10);
        }

        [Theory]
        [InlineData(10)]  // one standard deviation above the ticker's usual short-SMA spread
        [InlineData(-10)] // one below
        public void ShortSmaSpreadFarFromNormal_SilencesBothSignals(double smaSma)
        {
            Assert.Equal(0, Buy(Metrics(smaSma, -20, -20)), 10);
            Assert.Equal(0, Sell(Metrics(smaSma, 20, 20)), 10);
        }

        [Fact]
        public void ShortSmaSpreadPartlyOff_WeakensTheSignal()
        {
            var buy = Buy(Metrics(smaSma: 5, sma2Sma: -20, -20));

            Assert.InRange(buy, 0.01, 0.99);
        }

        [Fact]
        public void FastMovingAlmaTrend_SilencesBothSignals()
        {
            // Alma rising 5 a day (one velocity standard deviation), still depressed today.
            var risingFast = Metrics(0, -20, -20, -25, -30, -35, -40, -45, -50);
            var fallingFast = Metrics(0, 20, 20, 25, 30, 35, 40, 45, 50);

            Assert.Equal(0, Buy(risingFast), 10);
            Assert.Equal(0, Sell(fallingFast), 10);
        }

        [Fact]
        public void SharpDeceleration_SilencesTheBuySignal()
        {
            // Alma rose then fell back (an inverted V): net velocity 0, acceleration strongly negative.
            var peakedAndFalling = Metrics(0, -20, -20, 2, 24, 46, 24, 2, -20);

            Assert.Equal(0, Buy(peakedAndFalling), 10);
        }

        [Fact]
        public void SharpAcceleration_SilencesTheSellSignal()
        {
            // A V shape: dipped then recovered. Net velocity 0, acceleration strongly positive.
            var dippedAndRising = Metrics(0, 20, 20, -2, -24, -46, -24, -2, 20);

            Assert.Equal(0, Sell(dippedAndRising), 10);
        }

        [Fact]
        public void AlmaAboveItsAverage_SilencesTheBuySignal()
        {
            Assert.Equal(0, Buy(Metrics(0, -20, 0)), 10); // Alma at its average rather than a standard deviation below
        }

        [Fact]
        public void AlmaBelowItsAverage_SilencesTheSellSignal()
        {
            Assert.Equal(0, Sell(Metrics(0, 20, 0)), 10);
        }

        [Fact]
        public void LongSmaHalfWay_GivesAHalfSignalPlusTheTrailingBoost()
        {
            // The long-SMA factor is 0.5; the boost then adds (1 - 0.5) x 0.5 x 0.525 = 0.13125.
            Assert.Equal(0.63125, Buy(Metrics(smaSma: 0, sma2Sma: -5, -20)), 10);
            Assert.Equal(0.63125, Sell(Metrics(smaSma: 0, sma2Sma: 5, 20)), 10);
        }

        [Fact]
        public void Signals_StayBetweenZeroAndOne()
        {
            var random = new Random(1234);
            for (var i = 0; i < 500; i++)
            {
                double R(double range) => (random.NextDouble() * 2 - 1) * range;
                var metrics = Metrics(R(30), R(150), Enumerable.Range(0, 7).Select(_ => R(40)).ToArray());
                _predicter.EncouragementMultiplier = R(1);

                Assert.InRange(Buy(metrics), 0, 1);
                Assert.InRange(Sell(metrics), 0, 1);
            }
        }

        [Fact]
        public void WithoutSevenMetrics_TheFormulaReturnsZero()
        {
            Assert.Equal(0, Buy(IdealBuy().Take(6).ToArray()));
            Assert.Equal(0, Sell(IdealSell().Take(6).ToArray()));
        }

        // ---------- Encouragement ----------

        [Fact]
        public void FullEncouragement_ForcesABuyAndNoSell()
        {
            _predicter.EncouragementMultiplier = 1;

            Assert.Equal(1, Buy(IdealSell()), 10);
            Assert.Equal(0, Sell(IdealSell()), 10);
        }

        [Fact]
        public void FullDiscouragement_ForcesASellAndNoBuy()
        {
            _predicter.EncouragementMultiplier = -1;

            Assert.Equal(0, Buy(IdealBuy()), 10);
            Assert.Equal(1, Sell(IdealBuy()), 10);
        }

        [Fact]
        public void PartialDiscouragement_ScalesBuysDownAndSellsUp()
        {
            var metrics = Metrics(smaSma: 5, sma2Sma: -5, -5);
            var neutralBuy = Buy(metrics);
            var neutralSell = Sell(metrics);

            _predicter.EncouragementMultiplier = -0.5;

            Assert.Equal(neutralBuy * 0.5, Buy(metrics), 10);
            Assert.Equal(neutralSell + (1 - neutralSell) * 0.5, Sell(metrics), 10);
        }

        [Fact]
        public void PartialEncouragement_ScalesBuysUpAndSellsDown()
        {
            var metrics = Metrics(smaSma: 5, sma2Sma: -5, -5);
            var neutralBuy = Buy(metrics);
            var neutralSell = Sell(metrics);

            _predicter.EncouragementMultiplier = 0.5;

            Assert.Equal(neutralBuy + (1 - neutralBuy) * 0.5, Buy(metrics), 10);
            Assert.Equal(neutralSell * 0.5, Sell(metrics), 10);
        }

        // ---------- Predict(ticker): loading data ----------

        private void Store(Ticker ticker, BarMetric[] metricsDesc)
        {
            using var context = _db.CreateDbContext();
            context.Tickers.Add(ticker);
            foreach (var metric in metricsDesc)
            {
                var millis = new DateTimeOffset(metric.BarDay, TimeSpan.Zero).ToUnixTimeMilliseconds();
                var bar = new HistoryBar { Symbol = ticker.Symbol, Ticker = ticker, BarDay = metric.BarDay, BarDayMilliseconds = millis, ClosePrice = 100 };
                metric.Symbol = ticker.Symbol;
                metric.BarDayMilliseconds = millis;
                metric.HistoryBar = bar;
                context.AddRange(bar, metric);
            }
            context.SaveChanges();
        }

        [Fact]
        public async Task Predict_UsesTheSevenMostRecentMetricsAndRoundsToThreePlaces()
        {
            var ticker = NormalTicker();
            var metrics = Metrics(smaSma: 3, sma2Sma: -7, -12);
            Store(ticker, metrics);
            // Older history must be ignored.
            using (var context = _db.CreateDbContext())
            {
                var old = new HistoryBar { Symbol = "MSFT", TickerId = ticker.Id, BarDay = LastMarketDay.AddDays(-30), BarDayMilliseconds = 1 };
                context.AddRange(old, new BarMetric { Symbol = "MSFT", HistoryBar = old, BarDay = old.BarDay, BarDayMilliseconds = 1, SMASMA = 999, AlmaSMA = 999 });
                context.SaveChanges();
            }

            var prediction = await _predicter.Predict(ticker);

            Assert.Equal(Math.Round(Buy(metrics), 3, MidpointRounding.AwayFromZero), prediction.BuyMultiplier);
            Assert.Equal(Math.Round(Sell(metrics), 3, MidpointRounding.AwayFromZero), prediction.SellMultiplier);
            Assert.Equal(LastMarketDay.AddHours(6), prediction.RecentBarMetric.BarDay);
            Assert.NotNull(prediction.RecentBarMetric.HistoryBar);
        }

        [Fact]
        public async Task Predict_IgnoresOtherSymbols()
        {
            var msft = NormalTicker("MSFT");
            Store(msft, IdealBuy());
            Store(NormalTicker("AAPL"), IdealSell());

            var prediction = await _predicter.Predict(msft);

            Assert.Equal((1.0, 0.0), (prediction.BuyMultiplier, prediction.SellMultiplier));
        }

        [Theory]
        [InlineData(nameof(Ticker.AlmaSmaStDev))]
        [InlineData(nameof(Ticker.AlmaVelStDev))]
        [InlineData(nameof(Ticker.SMASMAStDev))]
        [InlineData(nameof(Ticker.SMAVelStDev))]
        public async Task Predict_RequiresTheTickersAveragesToHaveBeenCalculated(string missing)
        {
            var ticker = NormalTicker();
            typeof(Ticker).GetProperty(missing).SetValue(ticker, 0.0);
            Store(ticker, IdealBuy());

            Assert.Null(await _predicter.Predict(ticker));
        }

        [Fact]
        public async Task Predict_WithFewerThanSevenMetrics_ReturnsNull()
        {
            var ticker = NormalTicker();
            Store(ticker, IdealBuy().Take(6).ToArray());

            Assert.Null(await _predicter.Predict(ticker));
            Assert.Contains(_logs.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("retrieved 6 results"));
        }

        [Fact]
        public async Task Predict_WithNoMetrics_ReturnsNullAndFlagsTheTicker()
        {
            Assert.Null(await _predicter.Predict(NormalTicker()));
            Assert.Contains(_logs.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("Assume ticker is no longer valid"));
        }

        [Fact]
        public async Task Predict_WithStaleMetrics_ReturnsNull()
        {
            // Newest metric is two days before the last market day.
            var ticker = NormalTicker();
            var stale = IdealBuy();
            foreach (var m in stale) { m.BarDay = m.BarDay.AddDays(-2); }
            Store(ticker, stale);

            Assert.Null(await _predicter.Predict(ticker));
            Assert.Contains(_logs.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("isn't up to date"));
        }

        [Fact]
        public async Task Predict_AcceptsMetricsOneDayBehind()
        {
            // The newest bar can be the day before the last market day (e.g. data collected before the close is final).
            var ticker = NormalTicker();
            var dayBehind = IdealBuy();
            foreach (var m in dayBehind) { m.BarDay = m.BarDay.AddDays(-1); }
            Store(ticker, dayBehind);

            Assert.NotNull(await _predicter.Predict(ticker));
        }

        [Fact]
        public async Task Predict_WhenSomethingFails_LogsAndReturnsNull()
        {
            var ticker = NormalTicker();
            Store(ticker, IdealBuy());
            _broker.LastMarketDay = null; // the broker returns nothing

            Assert.Null(await _predicter.Predict(ticker));
            Assert.Contains(_logs.Entries, e => e.Level == LogLevel.Error && e.Message == "Error retrieving metrics for MSFT");
        }

        // ---------- Market trend (for the cash reserve) ----------

        /// <summary>25 tickers with a close every day, rising 0.2% a day (or falling), ending <paramref name="lastDay"/>.</summary>
        private void AddMarket(DateTime lastDay, int days, double dailyChange = 0.002)
        {
            using var context = _db.CreateDbContext();
            for (var t = 0; t < 25; t++)
            {
                var ticker = new Ticker { Symbol = $"T{t:00}" };
                context.Tickers.Add(ticker);
                for (var d = 0; d < days; d++)
                {
                    var day = lastDay.AddDays(d - days + 1).AddHours(5);
                    var close = 100 * Math.Pow(1 + dailyChange, d);
                    context.HistoryBars.Add(new HistoryBar
                    {
                        Symbol = ticker.Symbol, Ticker = ticker, BarDay = day, BarDayMilliseconds = new DateTimeOffset(day, TimeSpan.Zero).ToUnixTimeMilliseconds(),
                        OpenPrice = close, HighPrice = close, LowPrice = close, ClosePrice = close
                    });
                }
            }
            context.SaveChanges();
        }

        [Fact]
        public async Task MarketTrend_RisingMarket_IsBullishWithARun()
        {
            _predicter.Clock = new TestClock(new DateTimeOffset(2026, 12, 17, 14, 0, 0, TimeSpan.Zero), TimeZoneInfo.Utc);
            AddMarket(new DateTime(2026, 12, 16), days: 300);

            var trend = await _predicter.GetMarketTrend();

            Assert.NotNull(trend);
            Assert.InRange(trend.Value.Bullish, 0.8, 1.0);
            Assert.True(trend.Value.Streak > 60);
        }

        [Fact]
        public async Task MarketTrend_FallingMarket_IsBearish()
        {
            _predicter.Clock = new TestClock(new DateTimeOffset(2026, 12, 17, 14, 0, 0, TimeSpan.Zero), TimeZoneInfo.Utc);
            AddMarket(new DateTime(2026, 12, 16), days: 300, dailyChange: -0.002);

            var trend = await _predicter.GetMarketTrend();

            Assert.InRange(trend!.Value.Bullish, -1.0, -0.8);
            Assert.Equal(0, trend.Value.Streak);
        }

        [Fact]
        public async Task MarketTrend_IsUnavailable_WithTooLittleHistory()
        {
            _predicter.Clock = new TestClock(new DateTimeOffset(2026, 12, 17, 14, 0, 0, TimeSpan.Zero), TimeZoneInfo.Utc);
            AddMarket(new DateTime(2026, 12, 16), days: 100);
            Assert.Null(await _predicter.GetMarketTrend());
            Assert.Contains(_logs.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("needs 120 days"));
        }

        [Fact]
        public async Task MarketTrend_IsUnavailable_WhenTheDataIsOverAWeekOld()
        {
            _predicter.Clock = new TestClock(new DateTimeOffset(2026, 12, 30, 14, 0, 0, TimeSpan.Zero), TimeZoneInfo.Utc);
            AddMarket(new DateTime(2026, 12, 16), days: 300);

            Assert.Null(await _predicter.GetMarketTrend());
            Assert.Contains(_logs.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("out of date"));
        }
        [Fact]
        public async Task MarketBullishHistory_EndsToday_AndLeavesOutTheWarmUp()
        {
            _predicter.Clock = new TestClock(new DateTimeOffset(2026, 12, 17, 14, 0, 0, TimeSpan.Zero), TimeZoneInfo.Utc);
            AddMarket(new DateTime(2026, 12, 16), days: 300);

            var trend = await _predicter.GetMarketTrend();
            var history = await _predicter.GetMarketBullishHistory(50);

            Assert.Equal(50, history.Length);
            Assert.Equal(trend!.Value.Bullish, history[^1], 10);
            // 300 days of closes give 299 returns; the first 119 of those have no 120-day average yet.
            history = await _predicter.GetMarketBullishHistory(1000);
            Assert.Equal(299 - 119, history.Length);
            Assert.All(history, b => Assert.True(b > 0));
        }

        [Fact]
        public async Task MarketBullishHistory_IsUnavailable_WithTooLittleHistory()
        {
            _predicter.Clock = new TestClock(new DateTimeOffset(2026, 12, 17, 14, 0, 0, TimeSpan.Zero), TimeZoneInfo.Utc);
            AddMarket(new DateTime(2026, 12, 16), days: 100);
            Assert.Null(await _predicter.GetMarketBullishHistory(50));
        }

        private static HistoryBar IndexBar(DateTime day, double close) =>
            new() { Symbol = PredicterService.RECORD_INDEX, BarDay = day, BarDayMilliseconds = new DateTimeOffset(day, TimeSpan.Zero).ToUnixTimeMilliseconds(), ClosePrice = close };

        [Fact]
        public async Task MarketRecordHistory_MarksTheIndexsAllTimeHighs()
        {
            _predicter.Clock = new TestClock(new DateTimeOffset(2026, 12, 17, 14, 0, 0, TimeSpan.Zero), TimeZoneInfo.Utc);
            AddMarket(new DateTime(2026, 12, 16), days: 300);
            // An old high of 200, first beaten two days before the last one. Bars at 06:00 against 05:00 for the tickers, and today's unfinished one.
            _broker.History = (symbol, from) => symbol != "$SPX" ? throw new InvalidOperationException(symbol) :
                Enumerable.Range(0, 400).Select(i => (Day: new DateTime(2026, 12, 17, 6, 0, 0, DateTimeKind.Utc).AddDays(i - 399), I: i))
                    .Select(x => IndexBar(x.Day, x.I == 0 ? 200 : x.I == 396 ? 201 : x.I == 399 ? 300 : 150)).ToArray();

            var history = await _predicter.GetMarketRecordHistory(50);

            Assert.Equal(await _predicter.GetMarketBullishHistory(50), history.Select(d => d.Bullish));
            Assert.Equal(47, Assert.Single(Enumerable.Range(0, 50), i => history[i].RecordHigh)); // December 14 of the days to the 16th
            Assert.Equal(new DateTime(1990, 1, 1), _broker.HistoryRequests[0].From);
        }

        [Theory]
        [InlineData("fails")]
        [InlineData("empty")]
        [InlineData("starts too late")]
        [InlineData("ends too early")]
        public async Task MarketRecordHistory_IsUnavailable_WithoutTheIndexsPrices(string problem)
        {
            _predicter.Clock = new TestClock(new DateTimeOffset(2026, 12, 17, 14, 0, 0, TimeSpan.Zero), TimeZoneInfo.Utc);
            AddMarket(new DateTime(2026, 12, 16), days: 300);
            var last = new DateTime(2026, 12, problem == "ends too early" ? 15 : 16, 6, 0, 0, DateTimeKind.Utc);
            _broker.History = (_, _) => problem switch
            {
                "fails" => throw new HttpRequestException("history failed"),
                "empty" => Array.Empty<HistoryBar>(),
                _ => Enumerable.Range(0, problem == "starts too late" ? 40 : 400).Select(i => IndexBar(last.AddDays(-i), 100)).Reverse().ToArray()
            };

            Assert.Null(await _predicter.GetMarketRecordHistory(50));
            Assert.Contains(_logs.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("price history of $SPX"));
        }
    }
}
