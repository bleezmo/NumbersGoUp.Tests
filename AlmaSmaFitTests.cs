using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NumbersGoUp.Local;
using NumbersGoUp.Models;
using NumbersGoUp.Services;
using NumbersGoUp.Utils;

namespace NumbersGoUp.Tests
{
    /// <summary>The degree-4 polynomial fit and the cycles found in what's left (AlmaSmaAnalysis).</summary>
    public class AlmaSmaAnalysisTests
    {
        private const int N = AlmaSmaAnalysis.WINDOW;
        /// <summary>-1 at the oldest bar, 0 at the newest (only used to build test trends).</summary>
        private static double X(int i) => (i - (N - 1.0)) / (N - 1.0);
        /// <summary>The Legendre variable: -1 at the oldest bar, +1 at the newest.</summary>
        private static double T(int i) => 2.0 * i / (N - 1) - 1;
        private static double[] Series(Func<int, double> f) => Enumerable.Range(0, N).Select(f).ToArray();
        private static double Wave(int i, double period, double amplitude, double phase) => amplitude * Math.Cos(2 * Math.PI * i / period + phase);

        [Theory]
        [InlineData(0, 0.3, 1)]
        [InlineData(1, 0.3, 0.3)]
        [InlineData(2, 0.5, -0.125)]           // (3t² - 1) / 2
        [InlineData(3, 0.5, -0.4375)]          // (5t³ - 3t) / 2
        [InlineData(4, 0.5, -0.2890625)]       // (35t⁴ - 30t² + 3) / 8
        [InlineData(4, 1, 1)]                  // every Pk(1) = 1
        [InlineData(3, -1, -1)]                // Pk(-1) = (-1)^k
        public void LegendrePolynomials(int k, double t, double expected)
        {
            Assert.Equal(expected, AlmaSmaAnalysis.Legendre(k, t), 12);
        }

        [Fact]
        public void AnExactQuartic_IsRecoveredExactly()
        {
            double[] c = { 1.5, -2, 3, 0.5, -4 };
            var fit = AlmaSmaAnalysis.Fit(Series(i => AlmaSmaAnalysis.Evaluate(c, T(i))));

            for (var k = 0; k < 5; k++) { Assert.Equal(c[k], fit.Coefficients[k], 8); }
            Assert.Equal(c.Sum(), fit.Fitted, 8);
            Assert.Equal(1, fit.RSquared, 10);
            Assert.All(fit.Residuals, r => Assert.Equal(0, r, 8));
        }

        [Fact]
        public void AStraightLine_IsALevelAndATilt()
        {
            // From 10 (oldest) to 40 (newest): average level 25, tilt ±15 at the ends, no other shape.
            var fit = AlmaSmaAnalysis.Fit(Series(i => 10 + 30.0 * i / (N - 1)));

            Assert.Equal(25, fit.Coefficients[0], 8);
            Assert.Equal(15, fit.Coefficients[1], 8);
            Assert.All(fit.Coefficients.Skip(2), c => Assert.Equal(0, c, 8));
            Assert.Equal(40, fit.Fitted, 8);
        }

        [Fact]
        public void AddingAShape_ChangesOnlyItsOwnCoefficient()
        {
            // The point of the Legendre basis: a hump (P2) on top of a tilt leaves the tilt's coefficients alone.
            var tilt = AlmaSmaAnalysis.Fit(Series(i => 5 + 12 * T(i)));
            var tiltAndHump = AlmaSmaAnalysis.Fit(Series(i => 5 + 12 * T(i) - 8 * AlmaSmaAnalysis.Legendre(2, T(i))));

            Assert.Equal(tilt.Coefficients[0], tiltAndHump.Coefficients[0], 8);
            Assert.Equal(tilt.Coefficients[1], tiltAndHump.Coefficients[1], 8);
            Assert.Equal(-8, tiltAndHump.Coefficients[2], 8);
            Assert.Equal(0, tiltAndHump.Coefficients[3], 8);
            Assert.Equal(0, tiltAndHump.Coefficients[4], 8);
        }

        [Fact]
        public void TheFitIsLeastSquares_NothingLeftOverLooksLikeAnyOfTheFiveShapes()
        {
            var random = new Random(42);
            var fit = AlmaSmaAnalysis.Fit(Series(i => 20 * Math.Sin(i / 15.0) + random.NextDouble() * 10));

            for (var k = 0; k <= 4; k++)
            {
                var overlap = Enumerable.Range(0, N).Sum(i => fit.Residuals[i] * AlmaSmaAnalysis.Legendre(k, T(i)));
                Assert.Equal(0, overlap, 8);
            }
        }

        [Fact]
        public void AFlatSeries_HasNoTrendAndNoCycles()
        {
            var fit = AlmaSmaAnalysis.Fit(Series(_ => -7));

            Assert.Equal(-7, fit.Coefficients[0], 10);
            Assert.All(fit.Coefficients.Skip(1), c => Assert.Equal(0, c, 8));
            Assert.Equal(1, fit.RSquared);
            Assert.Empty(AlmaSmaAnalysis.Cycles(fit.Residuals));
        }

        [Fact]
        public void RSquared_DropsAsTheSeriesStraysFromThePolynomial()
        {
            var smooth = AlmaSmaAnalysis.Fit(Series(i => 30 * X(i) + Wave(i, 20, 1, 0)));
            var choppy = AlmaSmaAnalysis.Fit(Series(i => 30 * X(i) + Wave(i, 20, 15, 0)));

            Assert.InRange(smooth.RSquared, 0.95, 1);
            Assert.InRange(choppy.RSquared, 0, 0.6);
        }

        [Theory]
        [InlineData(20, 5.0, 0.7)]
        [InlineData(8, 2.0, 0.7)]
        [InlineData(40, 3.0, 0.7)]
        // The shortest cycle: with only two samples per cycle, just the part in step with the samples can be seen.
        [InlineData(2, 1.0, 0.0)]
        public void FindsACyclesLengthAndSize(double period, double amplitude, double phase)
        {
            var cycle = AlmaSmaAnalysis.Cycles(Series(i => Wave(i, period, amplitude, phase))).First();

            Assert.Equal(period, cycle.PeriodDays, 6);
            Assert.Equal(amplitude, cycle.Amplitude, amplitude * 0.03);
        }

        [Theory]
        [InlineData(0.0)]   // the newest bar is at a peak
        [InlineData(0.25)]  // falling
        [InlineData(0.5)]   // at a trough
        [InlineData(0.75)]  // rising
        public void PositionSaysWhereTheNewestBarIsInTheCycle(double position)
        {
            // cos is at a peak when its angle is 0; set the angle at the newest bar to position × 360°.
            const double period = 24;
            var phase = 2 * Math.PI * position - 2 * Math.PI * (N - 1) / period;

            var cycle = AlmaSmaAnalysis.Cycles(Series(i => Wave(i, period, 4, phase))).First();

            var difference = Math.Abs(cycle.Position - position);
            Assert.True(Math.Min(difference, 1 - difference) < 0.01, $"position {cycle.Position}, expected {position}");
        }

        [Fact]
        public void ReportsTheStrongestCyclesFirst_EachOnlyOnce()
        {
            var cycles = AlmaSmaAnalysis.Cycles(Series(i => Wave(i, 8, 2, 0.3) + Wave(i, 20, 5, 1.1) + Wave(i, 40, 1, 2.0)));

            Assert.Equal(new[] { 20.0, 8.0, 40.0 }, cycles.Select(c => Math.Round(c.PeriodDays, 6)));
            Assert.Equal(3, cycles.Count);
        }

        [Fact]
        public void TheTrendIsRemovedBeforeLookingForCycles()
        {
            // A strong curved trend with a 15-bar cycle on top.
            var fit = AlmaSmaAnalysis.Fit(Series(i => 80 * X(i) * X(i) - 40 * X(i) + Wave(i, 15, 3, 0.4)));
            var cycle = AlmaSmaAnalysis.Cycles(fit.Residuals).First();

            Assert.Equal(15, cycle.PeriodDays, 6);
            Assert.Equal(3, cycle.Amplitude, 0.15);
        }

        [Fact]
        public void Spectrum_CoversEveryCycleLength_AndAgreesWithTheCyclesFound()
        {
            var series = Series(i => Wave(i, 8, 2, 0.3) + Wave(i, 20, 5, 1.1));

            var spectrum = AlmaSmaAnalysis.Spectrum(series);
            var cycles = AlmaSmaAnalysis.Cycles(series);

            Assert.Equal(60, spectrum.Count);
            Assert.Equal((120.0, 60.0), (spectrum[0].PeriodDays, spectrum[1].PeriodDays));
            Assert.Equal(2.0, spectrum[^1].PeriodDays);
            var strongest = spectrum.MaxBy(s => s.Amplitude);
            Assert.Equal((cycles[0].PeriodDays, cycles[0].Amplitude), (strongest.PeriodDays, strongest.Amplitude));
            Assert.Equal(cycles[1].Amplitude, spectrum.Single(s => s.PeriodDays == 8).Amplitude);
        }

        [Fact]
        public void TheWindowMustBe120Values()
        {
            Assert.Throws<ArgumentException>(() => AlmaSmaAnalysis.Fit(new double[119]));
            Assert.Throws<ArgumentException>(() => AlmaSmaAnalysis.Cycles(new double[121]));
            Assert.Throws<ArgumentException>(() => AlmaSmaAnalysis.Spectrum(new double[100]));
        }
    }

    /// <summary>AlmaSmaFitService against SQLite, with metrics generated by the real DataService.</summary>
    public sealed class AlmaSmaFitServiceTests : IDisposable
    {
        private readonly DataTestHarness _h = new(lookbackYears: 1);
        private readonly CapturingLoggerProvider _logs;
        private readonly AlmaSmaFitService _service;

        public AlmaSmaFitServiceTests()
        {
            _service = new AlmaSmaFitService(_h.Db, new LocalJobCancellation(CancellationToken.None), CapturingLoggerProvider.CreateFactory(out _logs).CreateLogger<AlmaSmaFitService>());
        }

        public void Dispose() => _h.Dispose();

        private AlmaSmaFit[] Fits(string symbol)
        {
            using var context = _h.Db.CreateDbContext();
            return context.Set<AlmaSmaFit>().AsNoTracking().Where(f => f.Symbol == symbol).OrderBy(f => f.BarDayMilliseconds).ToArray();
        }

        private async Task Collect(string symbol, Func<int, double> price)
        {
            _h.AddTicker(symbol);
            _h.Prices[symbol] = price;
            await _h.Data.Run();
        }

        [Fact]
        public async Task EveryBarWithAFullWindow_GetsAFit()
        {
            await Collect("MSFT", i => 100 + 10 * Math.Sin(i * 2 * Math.PI / 30));
            var metrics = _h.Metrics("MSFT");

            await _service.Run();

            var fits = Fits("MSFT");
            Assert.Equal(metrics.Length - 119, fits.Length);
            Assert.Equal(metrics.Skip(119).Select(m => m.Id), fits.Select(f => f.BarMetricId));
            Assert.All(fits, f => Assert.Equal("MSFT", f.Symbol));
        }

        [Fact]
        public async Task EachFitUsesThe120ValuesEndingAtItsBar()
        {
            await Collect("MSFT", i => 100 + 10 * Math.Sin(i * 2 * Math.PI / 30));
            var metrics = _h.Metrics("MSFT");

            await _service.Run();

            var last = Fits("MSFT").Last();
            var expected = AlmaSmaAnalysis.Fit(metrics.TakeLast(120).Select(m => m.AlmaSMA).ToArray());
            var cycles = AlmaSmaAnalysis.Cycles(expected.Residuals);
            Assert.Equal((metrics.Last().Id, metrics.Last().BarDay), (last.BarMetricId, last.BarDay));
            Assert.Equal(expected.Coefficients, new[] { last.L0, last.L1, last.L2, last.L3, last.L4 });
            Assert.Equal(expected.Fitted, last.Fitted);
            Assert.Equal(expected.RSquared, last.RSquared);
            Assert.Equal((cycles[0].PeriodDays, cycles[0].Amplitude, cycles[0].Position), (last.Cycle1Period!.Value, last.Cycle1Amplitude!.Value, last.Cycle1Position!.Value));
        }

        [Fact]
        public async Task LaterRuns_OnlyAddNewBars()
        {
            await Collect("MSFT", i => 100 + i % 7);
            await _service.Run();
            var first = Fits("MSFT").Length;

            await _service.Run();

            Assert.Equal(first, Fits("MSFT").Length);
            Assert.Contains(_logs.Entries, e => e.Message == "Saved 0 AlmaSMA fits for 1 tickers (0 failed)");
        }

        [Fact]
        public async Task TooLittleHistory_GivesNoFits()
        {
            var ticker = _h.AddTicker("NEW");
            var days = _h.TradingDays();
            _h.Store(ticker, days.Skip(days.Count - 200).Select(d => _h.Bar("NEW", d, 100))); // 81 metrics
            await _h.Data.Run();

            await _service.Run();

            Assert.Empty(Fits("NEW"));
        }

        [Fact]
        public async Task DeletingABar_DeletesItsFit()
        {
            // E.g. a split reloads the history; the next run refits.
            await Collect("MSFT", i => 100 + i % 7);
            await _service.Run();
            var fit = Fits("MSFT").Last();

            using (var context = _h.Db.CreateDbContext())
            {
                var metric = await context.BarMetrics.SingleAsync(m => m.Id == fit.BarMetricId);
                context.HistoryBars.Remove(await context.HistoryBars.SingleAsync(b => b.Id == metric.HistoryBarId));
                await context.SaveChangesAsync();
            }

            Assert.DoesNotContain(Fits("MSFT"), f => f.Id == fit.Id);
        }
    }
}
