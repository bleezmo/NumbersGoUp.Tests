using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NumbersGoUp.Local;
using NumbersGoUp.Models;
using NumbersGoUp.Services;
using NumbersGoUp.Utils;
using NumbersGoUpBase.Utils;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;

namespace NumbersGoUp.Tests
{
    /// <summary>
    /// The scheduled run from an empty database to its orders, with the shipped settings and every real service. Only the network
    /// is replaced: the real HTTP clients (retries included) end at a fake Schwab, so no request or order leaves this process.
    /// </summary>
    public sealed class FullRunTests : IDisposable
    {
        private const double Equity = 100_000;
        private readonly TempDir _dir = new();
        private readonly FakeSchwabApi _api = new() { CashBalance = 50_000, LiquidationValue = Equity };
        private readonly string _connectionString;
        private readonly IConfiguration _configuration;
        private CapturingLoggerProvider _logs;

        public FullRunTests()
        {
            _configuration = new ConfigurationBuilder().AddJsonFile(ShippedSettings()).AddInMemoryCollection(new Dictionary<string, string>
            {
                ["ConnectionStrings:sqlite"] = $"Data Source={_dir.File("stocks.db")};Pooling=False",
                ["SchwabAccountNumber"] = FakeSchwabApi.AccountNumber,
                ["SchwabRefreshTokenFile"] = _dir.File("refresh_token"),
                [MinuteBarStore.FILE_KEY] = _dir.File("minute_bars.db"),
                ["NUMBERS_GO_UP_EXTERNAL"] = _dir.Path,
                ["LocalRunner:LookbackYears"] = "3",
            }).Build();
            _connectionString = SqliteDatabase.GetConnectionString(_configuration);

            // Open every day, and already open today, so the test doesn't depend on when it runs.
            _api.IsOpen = _ => true;
            _api.OpensAt = date => (date.Date == DateTime.UtcNow.Date ? DateTimeOffset.Now : new DateTimeOffset(date.Date.AddHours(1))).ToString("yyyy-MM-ddTHH:mm:sszzz");
            List("UPUP", 0.30, 7);
            List("GOOD", 0.15, 11);
            List("HUGE", 0.20, 13);
            // Half of the account in one stock: over the 20% cap, so 30% has to be sold.
            var price = Price("HUGE");
            _api.Positions.Add(FakeSchwabApi.Position("HUGE", price * 0.8, Math.Round(Equity / 2 / price, 4), Equity / 2));
        }

        private static string ShippedSettings([CallerFilePath] string source = "") => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "..", "NumbersGoUp", "appsettings.json"));

        private void List(string symbol, double growth, double wave)
        {
            var start = DateTime.UtcNow.Date.AddYears(-3).AddDays(5);
            var prices = Enumerable.Range(0, (DateTime.UtcNow.Date - start).Days).Select(i => (Day: start.AddDays(i), Price: Math.Round(40 * Math.Exp(growth * i / 365) * (1 + (0.03 * Math.Sin(i / wave))), 2))).ToArray();
            _api.History[symbol] = FakeSchwabApi.DailyHistory(prices);
            _api.Quotes[symbol] = FakeSchwabApi.Quote(prices[^1].Price);
            _api.Fundamentals.Add(FakeSchwabApi.Fundamental(symbol));
        }
        private double Price(string symbol) => (double)_api.History[symbol]["candles"].AsArray()[^1]["close"];

        private async Task Run(string runType = Program.RUN_BOTH, bool enableTrading = true)
        {
            await SqliteDatabase.Initialize(_connectionString, NullLogger.Instance, CancellationToken.None);
            await new SqliteTickerPickStore(_connectionString).Save([new TickerPickEntry("UPUP", 90), new TickerPickEntry("GOOD", 60), new TickerPickEntry("HUGE", 70)]);
            using var loggers = CapturingLoggerProvider.CreateFactory(out _logs);
            var options = LocalRunnerOptions.FromConfiguration(_configuration);
            options.EnableTrading = enableTrading;
            var job = new LocalJob(_configuration, new TestHostEnvironment(), loggers, options, _connectionString)
            {
                ConfigureServices = services =>
                {
                    services.ConfigureHttpClientDefaults(client => client.ConfigurePrimaryHttpMessageHandler(() => _api.Http));
                    services.AddSingleton<ISchwabAccessTokenService>(new FakeSchwabApi.StaticTokenService("token"));
                    services.AddSingleton(provider => new RateLimiter(provider.GetRequiredService<IAppCancellation>(), new TestHostEnvironment()) { SchwabIntervalMilliseconds = 0 });
                }
            };
            await job.Run(runType, CancellationToken.None);
        }

        private (string Side, string Symbol, double Qty, double Price)[] SentOrders() =>
            _api.RequestsTo("/trader/v1/accounts/HASH/orders").Where(r => r.Method == HttpMethod.Post).Select(r => JsonNode.Parse(r.Body)).Select(o =>
                ((string)o["orderLegCollection"][0]["instruction"], (string)o["orderLegCollection"][0]["instrument"]["symbol"], (double)o["orderLegCollection"][0]["quantity"], (double)o["price"])).ToArray();

        private T[] Stored<T>() where T : class
        {
            using var provider = new ServiceCollection().AddDbContextFactory<SqliteStocksContext>(o => SqliteDatabase.Configure(o, _connectionString)).BuildServiceProvider();
            using var context = provider.GetRequiredService<Microsoft.EntityFrameworkCore.IDbContextFactory<SqliteStocksContext>>().CreateDbContext();
            return context.Set<T>().ToArray();
        }
        /// <summary>Everything logged as an error, except that there's no saved sign-in (the token is faked).</summary>
        private string Problems() => string.Join("\n", _logs.Entries.Where(e => e.Level >= LogLevel.Error && !e.Message.StartsWith("No Schwab refresh token found")).Select(e => e.Message));

        [Fact]
        public async Task AFullRun_CollectsScoresAndTrades()
        {
            await Run();

            Assert.Equal("", Problems());
            Assert.Contains(_logs.Entries, e => e.Message.StartsWith("Completed local both run"));

            // Collected and scored.
            var tickers = Stored<Ticker>();
            Assert.Equal(new[] { "GOOD", "HUGE", "UPUP" }, tickers.Select(t => t.Symbol).Order());
            Assert.All(tickers, t => Assert.True(t.PerformanceVector > 0 && t.AlmaSmaStDev > 0, t.Symbol));
            Assert.True(Stored<HistoryBar>().Length > 3 * 1000);

            // The oversized holding first, down to the 20% cap, in whole shares at the last close.
            var orders = SentOrders();
            var hugePrice = Price("HUGE");
            Assert.Equal(("SELL", "HUGE", Math.Floor(Equity * 0.3 / hugePrice), hugePrice), orders[0]);
            // Then the buys: only stocks on the list, whole shares, no more than 2% of the account a day.
            var buys = orders.Skip(1).ToArray();
            Assert.NotEmpty(buys);
            Assert.All(buys, o => Assert.True(o.Side == "BUY" && o.Symbol is "UPUP" or "GOOD" && o.Qty >= 1 && o.Qty == Math.Floor(o.Qty), o.ToString()));
            Assert.InRange(buys.Sum(o => o.Qty * o.Price), Equity * 0.01, Equity * 0.02);

            // Every order is recorded with Schwab's id, for tomorrow's run.
            var stored = Stored<DbOrder>();
            Assert.Equal(orders.Select(o => (o.Symbol, o.Qty)), stored.OrderBy(o => o.Id).Select(o => (o.Symbol, o.Qty)));
            Assert.Equal(_api.OrdersById.Keys.Order(), stored.Select(o => o.BrokerOrderId).Order());
        }

        [Fact]
        public async Task ASecondRunTheSameDay_OrdersNothingTwice()
        {
            await Run();
            var first = SentOrders();

            await Run();

            var second = SentOrders().Skip(first.Length).ToArray();
            Assert.Empty(second.Select(o => o.Symbol).Intersect(first.Select(o => o.Symbol)));
            Assert.InRange(SentOrders().Where(o => o.Side == "BUY").Sum(o => o.Qty * o.Price), 0, Equity * 0.02);
        }

        [Theory]
        [InlineData(Program.DATA_COLLECT_RUN, true)]
        [InlineData(Program.RUN_BOTH, false)]
        public async Task WithoutTrading_TheRunCollects_AndSendsNoOrders(string runType, bool enableTrading)
        {
            await Run(runType, enableTrading);

            Assert.Equal(3, Stored<Ticker>().Length);
            Assert.Empty(SentOrders());
        }

        [Fact]
        public async Task AFailedOrder_IsNotSentAgain_AndTheOthersStillGoOut()
        {
            // Some requests are retried when Schwab fails. An order must not be: it may have been placed the first time.
            _api.PlaceOrderStatus = HttpStatusCode.BadGateway;

            await Run();

            var orders = SentOrders();
            Assert.Equal(("SELL", "HUGE"), (orders[0].Side, orders[0].Symbol));
            Assert.True(orders.Length > 1, "nothing was ordered after the failed sell");
            Assert.Equal(orders.Length, orders.Select(o => o.Symbol).Distinct().Count());
            Assert.Empty(Stored<DbOrder>());
            Assert.Contains(_logs.Entries, e => e.Message.StartsWith("Completed local both run"));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task MinuteBars_AreDownloadedAfterTheOrders_UnlessTurnedOff(bool on)
        {
            if (!on) { _configuration["MinuteBars:DailyDownload"] = "false"; } // on as shipped
            // The last weekday before today, 10:00 New York time.
            var day = DateTime.UtcNow.Date.AddDays(-1);
            while (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) { day = day.AddDays(-1); }
            var ten = DateTime.SpecifyKind(day.AddHours(10), DateTimeKind.Unspecified);
            var time = new DateTimeOffset(ten, TimeZoneInfo.FindSystemTimeZoneById("America/New_York").GetUtcOffset(ten));
            _api.MinuteHistory["GOOD"] = FakeSchwabApi.DailyHistory([(day, 50)]);
            _api.MinuteHistory["GOOD"]["candles"][0]["datetime"] = time.ToUnixTimeMilliseconds();

            await Run();

            Assert.Equal("", Problems());
            Assert.NotEmpty(SentOrders());
            var requests = _api.Requests.ToList();
            var minuteRequests = requests.Where(r => r.Uri.Query.Contains("frequencyType=minute")).ToArray();
            if (!on)
            {
                Assert.Empty(minuteRequests);
                Assert.False(File.Exists(_dir.File("minute_bars.db")));
                return;
            }
            Assert.Equal(6, minuteRequests.Length); // 3 stocks, 1 and 5 minutes
            Assert.True(requests.IndexOf(minuteRequests[0]) > requests.FindLastIndex(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath.EndsWith("/orders")), "minute bars were downloaded before the last order");
            Assert.Equal(time.ToUnixTimeMilliseconds(), Assert.Single(await new MinuteBarStore(_dir.File("minute_bars.db")).Load("GOOD", 1)).BarTimeMilliseconds);
        }

        public void Dispose() => _dir.Dispose();
    }
}
