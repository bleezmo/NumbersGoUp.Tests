using NumbersGoUp.Local;

namespace NumbersGoUp.Tests
{
    public class LocalJobCancellationTests
    {
        [Fact]
        public async Task Shutdown_CancelsTheRunWithoutStoppingTheProcess()
        {
            using var cancellation = new LocalJobCancellation(CancellationToken.None);

            await cancellation.Shutdown();

            Assert.True(cancellation.IsCancellationRequested);
            Assert.True(cancellation.Token.IsCancellationRequested);
        }

        [Fact]
        public void OuterTokenCancelsTheRun()
        {
            using var outer = new CancellationTokenSource();
            using var cancellation = new LocalJobCancellation(outer.Token);

            outer.Cancel();

            Assert.True(cancellation.IsCancellationRequested);
        }

        [Fact]
        public void AddedTokenAlsoCancelsTheRun()
        {
            using var added = new CancellationTokenSource();
            using var cancellation = new LocalJobCancellation(CancellationToken.None);
            cancellation.AddCancellationToken(added.Token);

            added.Cancel();

            Assert.True(cancellation.IsCancellationRequested);
        }

        [Fact]
        public void Cancel_IsIdempotent()
        {
            using var cancellation = new LocalJobCancellation(CancellationToken.None);

            cancellation.Cancel();
            cancellation.Cancel();

            Assert.True(cancellation.IsCancellationRequested);
        }

        [Fact]
        public void LocalRuntimeSettings_CarriesLookbackAndForceFlag()
        {
            var settings = new LocalRuntimeSettings(6) { ForceDataCollection = true };

            Assert.Equal(6, settings.LookbackYears);
            Assert.True(settings.ForceDataCollection);
        }
    }
}
