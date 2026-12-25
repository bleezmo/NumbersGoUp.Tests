using Microsoft.Extensions.Logging;
using NumbersGoUp.Local;

namespace NumbersGoUp.Tests
{
    /// <summary>The order of steps in each local run type, with each step faked.</summary>
    public class LocalJobStepsTests
    {
        private readonly List<string> _steps = new();
        private readonly CapturingLoggerProvider _logs;
        private readonly ILogger _logger;
        private Exception _bankError;
        private Exception _optionsError;
        private Exception _fitsError;
        private Exception _newBarsError;

        public LocalJobStepsTests() => _logger = CapturingLoggerProvider.CreateFactory(out _logs).CreateLogger("LocalJob");

        private Task Run(string runType) => LocalJob.RunSteps(runType,
            () => { _steps.Add("bank"); return _bankError == null ? Task.CompletedTask : Task.FromException(_bankError); },
            () => { _steps.Add("data"); return Task.CompletedTask; },
            () => { _steps.Add("trade"); return Task.CompletedTask; },
            () => { _steps.Add("options"); return _optionsError == null ? Task.CompletedTask : Task.FromException(_optionsError); },
            () => { _steps.Add("fits"); return _fitsError == null ? Task.CompletedTask : Task.FromException(_fitsError); },
            () => { _steps.Add("minutebars"); return Task.CompletedTask; },
            () => { _steps.Add("newbars"); return _newBarsError == null ? Task.CompletedTask : Task.FromException(_newBarsError); },
            _logger);

        [Theory]
        [InlineData(Program.RUN_BOTH, new[] { "bank", "data", "trade", "fits", "options", "newbars" })]   // the scheduled run: options and minute bars after trading
        [InlineData(Program.DATA_COLLECT_RUN, new[] { "bank", "data", "fits", "options", "newbars" })]
        [InlineData(Program.BOOTSTRAP_RUN, new[] { "bank", "data" })]
        [InlineData(Program.TRADE_RUN, new[] { "trade" })]
        [InlineData(Program.MINUTE_BARS_RUN, new[] { "minutebars" })]        // never trades
        [InlineData(Program.CHECK_PRICES_RUN, new[] { "data", "fits" })]     // never trades
        public async Task StepsRunInOrder_BankBeforeTheTickerRefresh(string runType, string[] expected)
        {
            await Run(runType);

            Assert.Equal(expected, _steps);
        }

        [Theory]
        [InlineData("colect")]
        [InlineData("")]
        [InlineData(null)]
        public async Task AnUnknownRunType_DoesNothing(string runType)
        {
            await Assert.ThrowsAsync<ArgumentException>(() => Run(runType));

            Assert.Empty(_steps);
        }

        [Theory]
        [InlineData(Program.RUN_BOTH, new[] { "bank", "data", "trade", "fits", "options", "newbars" })]
        [InlineData(Program.DATA_COLLECT_RUN, new[] { "bank", "data", "fits", "options", "newbars" })]
        public async Task BankFailure_IsLoggedAndTheRunContinues(string runType, string[] expected)
        {
            _bankError = new HttpRequestException("fundamentals unavailable");

            await Run(runType);

            Assert.Equal(expected, _steps);
            Assert.Contains(_logs.Entries, e => e.Level == LogLevel.Error && e.Message == "Ticker bank refresh failed; continuing with the existing ticker bank");
        }

        [Fact]
        public async Task BankFailure_StopsABootstrap()
        {
            // A new database has no bank to fall back on.
            _bankError = new HttpRequestException("fundamentals unavailable");

            await Assert.ThrowsAsync<HttpRequestException>(() => Run(Program.BOOTSTRAP_RUN));
            Assert.Equal(new[] { "bank" }, _steps);
        }

        [Theory]
        [InlineData(Program.RUN_BOTH)]
        [InlineData(Program.DATA_COLLECT_RUN)]
        public async Task OptionSpreadFailure_IsLoggedAndTheRunCompletes(string runType)
        {
            _optionsError = new HttpRequestException("chains unavailable");

            await Run(runType);

            Assert.Equal(new[] { "options", "newbars" }, _steps.TakeLast(2));
            Assert.Contains(_logs.Entries, e => e.Level == LogLevel.Error && e.Message == "Option spread collection failed");
        }

        [Theory]
        [InlineData(Program.RUN_BOTH)]
        [InlineData(Program.DATA_COLLECT_RUN)]
        public async Task AlmaSmaFitFailure_IsLoggedAndTheRunContinues(string runType)
        {
            _fitsError = new InvalidOperationException("database locked");

            await Run(runType);

            Assert.Equal(new[] { "fits", "options", "newbars" }, _steps.TakeLast(3));
            Assert.Contains(_logs.Entries, e => e.Level == LogLevel.Error && e.Message == "AlmaSMA fitting failed");
        }

        [Theory]
        [InlineData(Program.RUN_BOTH)]
        [InlineData(Program.DATA_COLLECT_RUN)]
        public async Task MinuteBarFailure_IsLoggedAndTheRunCompletes(string runType)
        {
            _newBarsError = new HttpRequestException("price history unavailable");

            await Run(runType);

            Assert.Equal("newbars", _steps.Last());
            Assert.Contains(_logs.Entries, e => e.Level == LogLevel.Error && e.Message == "Minute bar download failed");
        }

        [Fact]
        public async Task PriceCheck_CompletesWhenFittingFails()
        {
            _fitsError = new InvalidOperationException("database locked");

            await Run(Program.CHECK_PRICES_RUN);

            Assert.Equal(new[] { "data", "fits" }, _steps);
            Assert.Contains(_logs.Entries, e => e.Level == LogLevel.Error && e.Message == "AlmaSMA fitting failed");
        }

        [Theory]
        [InlineData(null, "COST", true)] // no list: every stock
        [InlineData("  ", "COST", true)]
        [InlineData("COST,CTVA", "COST", true)]
        [InlineData("COST,CTVA", "MSFT", false)]
        [InlineData("COST,CTVA", "COS", false)]
        [InlineData(" cost , ctva ", "CTVA", true)]
        [InlineData("BRK/B", "BRK/B", true)]
        public void PriceCheck_IsLimitedToTheListedStocks(string symbols, string symbol, bool isChecked) =>
            Assert.Equal(isChecked, LocalJob.SymbolFilter(symbols)(symbol));

        [Fact]
        public async Task Cancellation_DuringOptionSpreads_StopsTheRun()
        {
            _optionsError = new OperationCanceledException();

            await Assert.ThrowsAsync<OperationCanceledException>(() => Run(Program.RUN_BOTH));
        }

        [Fact]
        public async Task Cancellation_DuringTheBankRefresh_StopsTheRun()
        {
            _bankError = new OperationCanceledException();

            await Assert.ThrowsAsync<OperationCanceledException>(() => Run(Program.RUN_BOTH));
            Assert.Equal(new[] { "bank" }, _steps);
        }
    }
}
