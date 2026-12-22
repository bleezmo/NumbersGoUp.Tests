using NumbersGoUp.Local;

namespace NumbersGoUp.Tests
{
    public class LocalRunnerOptionsTests
    {
        // 2026-12-16 is a Wednesday, 2026-12-19 a Saturday.
        private static readonly DateTime Wednesday = new(2026, 12, 16);
        private static readonly DateTime Saturday = new(2026, 12, 19);

        [Fact]
        public void Defaults_MatchTheAzureTradeTrigger()
        {
            var options = new LocalRunnerOptions();

            Assert.Equal(new TimeSpan(9, 15, 0), options.RunTime);
            Assert.Equal("Eastern Standard Time", options.TimeZone);
            Assert.Equal(60, options.CatchUpMinutes);
            Assert.Equal(120, options.MaxRunMinutes);
            Assert.Equal(6, options.LookbackYears);
            Assert.False(options.EnableTrading);
        }

        [Fact]
        public void FromConfiguration_BindsTheLocalRunnerSection()
        {
            var options = LocalRunnerOptions.FromConfiguration(TestConfig.Create(
                ("LocalRunner:RunTime", "10:30"),
                ("LocalRunner:TimeZone", "Pacific Standard Time"),
                ("LocalRunner:CatchUpMinutes", "15"),
                ("LocalRunner:MaxRunMinutes", "30"),
                ("LocalRunner:LookbackYears", "2"),
                ("LocalRunner:EnableTrading", "true")));

            Assert.Equal((new TimeSpan(10, 30, 0), "Pacific Standard Time", 15, 30, 2, true),
                (options.RunTime, options.TimeZone, options.CatchUpMinutes, options.MaxRunMinutes, options.LookbackYears, options.EnableTrading));
        }

        [Fact]
        public void RunDays_DefaultToWeekdays()
        {
            var options = new LocalRunnerOptions();

            Assert.All(new[] { DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday }, d => Assert.True(options.IsRunDay(d)));
            Assert.False(options.IsRunDay(DayOfWeek.Saturday));
            Assert.False(options.IsRunDay(DayOfWeek.Sunday));
        }

        [Fact]
        public void RunDays_FromConfiguration_ReplaceTheDefaultsRatherThanAppending()
        {
            var options = LocalRunnerOptions.FromConfiguration(TestConfig.Create(("LocalRunner:RunDays:0", "Saturday")));

            Assert.True(options.IsRunDay(DayOfWeek.Saturday));
            Assert.False(options.IsRunDay(DayOfWeek.Monday));
        }

        [Fact]
        public void GetTimeZone_ResolvesConfiguredId()
        {
            Assert.Equal(TimeSpan.FromHours(-5), new LocalRunnerOptions().GetTimeZone().BaseUtcOffset);
        }

        [Theory]
        [InlineData(9, 14, false)] // just before
        [InlineData(9, 15, true)]  // at run time
        [InlineData(9, 45, true)]  // within catch-up
        [InlineData(10, 15, true)] // end of catch-up window
        [InlineData(10, 16, false)] // too late, e.g. woke from sleep in the afternoon
        public void IsDue_OnlyWithinCatchUpWindow(int hour, int minute, bool expected)
        {
            Assert.Equal(expected, new LocalRunnerOptions().IsDue(Wednesday.AddHours(hour).AddMinutes(minute), lastRunDate: null));
        }

        [Fact]
        public void IsDue_NotTwiceOnTheSameDay()
        {
            var options = new LocalRunnerOptions();
            var now = Wednesday.AddHours(9).AddMinutes(20);

            Assert.False(options.IsDue(now, lastRunDate: Wednesday));
            Assert.True(options.IsDue(now, lastRunDate: Wednesday.AddDays(-1)));
        }

        [Fact]
        public void IsDue_NotOnWeekends()
        {
            Assert.False(new LocalRunnerOptions().IsDue(Saturday.AddHours(9).AddMinutes(20), lastRunDate: null));
        }
    }
}
