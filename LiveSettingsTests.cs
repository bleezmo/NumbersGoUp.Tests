using Microsoft.Extensions.Configuration;
using NumbersGoUpBase.Services;
using NumbersGoUpBase.Utils;

namespace NumbersGoUp.Tests
{
    /// <summary>The settings NGUInterface saves for live, in a temporary folder.</summary>
    public sealed class LiveSettingsTests : IDisposable
    {
        private readonly string _dir = Directory.CreateTempSubdirectory("live-settings-").FullName;
        private string FilePath => Path.Combine(_dir, "sub", "live_settings.json");

        public void Dispose() => Directory.Delete(_dir, true);

        private IConfiguration AppSettings() => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
        {
            [LiveSettings.FILE_KEY] = FilePath,
            ["FixedCash:Enabled"] = "false",
            ["FixedCash:Share"] = "0.20",
            ["FixedCash:DailyRate"] = "0.07",
        }).Build();

        private FixedCashSettings Read() => FixedCashSettings.From(new ConfigurationBuilder().AddConfiguration(AppSettings()).AddLiveSettings(AppSettings()).Build());

        [Fact]
        public void WithoutAFile_AppSettingsApply()
        {
            Assert.Equal((false, 0.20), (Read().Enabled, Read().Share));
        }

        [Fact]
        public void ASavedShare_ReplacesAppSettings_AndLeavesTheRest()
        {
            Assert.Equal(FilePath, LiveSettings.SaveFixedCash(AppSettings(), 0.35));

            Assert.Equal((true, 0.35, 0.07), (Read().Enabled, Read().Share, Read().DailyRate));
            Assert.Equal(new[] { FilePath }, Directory.GetFiles(Path.GetDirectoryName(FilePath)));
        }

        [Fact]
        public void SavingZero_TurnsItOff()
        {
            LiveSettings.SaveFixedCash(AppSettings(), 0.35);
            LiveSettings.SaveFixedCash(AppSettings(), 0);

            Assert.False(Read().Enabled);
        }

        [Fact]
        public void TheMinuteBarSwitch_IsSaved_AndKeepsTheCashPercentage()
        {
            MinuteBarSettings Bars() => MinuteBarSettings.From(new ConfigurationBuilder().AddConfiguration(AppSettings()).AddLiveSettings(AppSettings()).Build());
            Assert.False(Bars().DailyDownload); // not in these settings

            LiveSettings.SaveFixedCash(AppSettings(), 0.35);
            LiveSettings.SaveDailyMinuteBars(AppSettings(), true);
            Assert.Equal((true, true, 0.35), (Bars().DailyDownload, Read().Enabled, Read().Share));

            LiveSettings.SaveDailyMinuteBars(AppSettings(), false);
            LiveSettings.SaveFixedCash(AppSettings(), 0.10);
            Assert.Equal((false, true, 0.10), (Bars().DailyDownload, Read().Enabled, Read().Share));
        }

        [Fact]
        public void Saving_LeavesAnUnreadableFileAlone()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
            File.WriteAllText(FilePath, "{ \"FixedCash\": ");

            Assert.ThrowsAny<System.Text.Json.JsonException>(() => LiveSettings.SaveDailyMinuteBars(AppSettings(), true));

            Assert.Equal("{ \"FixedCash\": ", File.ReadAllText(FilePath));
        }

        [Fact]
        public void AnUnreadableFile_StopsTheApp_RatherThanTradingWithoutIt()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
            File.WriteAllText(FilePath, "{ \"FixedCash\": ");

            Assert.Throws<InvalidDataException>(() => Read());
        }

        [Fact]
        public void TheDefaultFile_IsWithTheOtherLocalData()
        {
            Assert.Equal(Path.Combine(NumbersGoUpPaths.DataDirectory(), "live_settings.json"), LiveSettings.FilePath(new ConfigurationBuilder().Build()));
        }
    }
}
