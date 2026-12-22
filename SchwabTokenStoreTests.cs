using NumbersGoUpBase.Utils;

namespace NumbersGoUp.Tests
{
    public class SchwabTokenStoreTests
    {
        [Fact]
        public void DefaultPath_IsInDotNumbersGoUpUnderUserProfile()
        {
            var expected = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".numbersgoup", "refresh_token");

            Assert.Equal(expected, SchwabTokenStore.DefaultPath());
            Assert.Equal(expected, SchwabTokenStore.WritePath(TestConfig.Create()));
        }

        [Fact]
        public void DefaultPath_IsNotUnderAppData()
        {
            // AppData is redirected for processes started by packaged apps, which split the token between launchers.
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            Assert.False(SchwabTokenStore.DefaultPath().StartsWith(appData, StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public void WritePath_UsesConfiguredFileAndExpandsEnvironmentVariables()
        {
            using var dir = new TempDir();
            Environment.SetEnvironmentVariable("NGU_TOKEN_TEST_DIR", dir.Path);
            var config = TestConfig.Create(("SchwabRefreshTokenFile", @"%NGU_TOKEN_TEST_DIR%\token"));

            Assert.Equal(dir.File("token"), SchwabTokenStore.WritePath(config));
        }

        [Fact]
        public void WritePath_ResolvesRelativePathAgainstAppDirectory()
        {
            var config = TestConfig.Create(("SchwabRefreshTokenFile", "tokens/refresh"));

            Assert.Equal(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "tokens", "refresh")), SchwabTokenStore.WritePath(config));
        }

        [Fact]
        public void ReadCandidates_WithConfiguredFile_OnlyChecksThatFile()
        {
            using var dir = new TempDir();
            var config = TestConfig.Create(("SchwabRefreshTokenFile", dir.File("token")));

            Assert.Equal(new[] { dir.File("token") }, SchwabTokenStore.ReadCandidates(config));
        }

        [Fact]
        public void ReadCandidates_Default_StartsWithDefaultPathThenLegacyLocations()
        {
            var candidates = SchwabTokenStore.ReadCandidates(TestConfig.Create());

            Assert.Equal(SchwabTokenStore.DefaultPath(), candidates[0]);
            Assert.Contains(Path.Combine(AppContext.BaseDirectory, "refresh_token"), candidates);
            Assert.Equal(candidates.Length, candidates.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        }

        [Fact]
        public void FindExisting_ReturnsNullWhenNoFileExists()
        {
            using var dir = new TempDir();

            Assert.Null(SchwabTokenStore.FindExisting(TestConfig.Create(("SchwabRefreshTokenFile", dir.File("missing")))));
        }

        [Fact]
        public void Write_CreatesFolderAndReplacesExistingFile()
        {
            using var dir = new TempDir();
            var path = Path.Combine(dir.Path, "nested", "token");

            SchwabTokenStore.Write(path, "first");
            SchwabTokenStore.Write(path, "second");

            Assert.Equal("second", File.ReadAllText(path));
            Assert.False(File.Exists(path + ".tmp"));
            Assert.Equal(path, SchwabTokenStore.FindExisting(TestConfig.Create(("SchwabRefreshTokenFile", path))));
        }

        [Fact]
        public void IssuedAndRemaining_FollowFileWriteTimeAndSevenDayLifetime()
        {
            using var dir = new TempDir();
            var path = dir.File("token");
            File.WriteAllText(path, "x");
            var issued = DateTime.UtcNow.AddDays(-5);
            File.SetLastWriteTimeUtc(path, issued);

            Assert.Equal(issued, SchwabTokenStore.IssuedUtc(path).Value, TimeSpan.FromSeconds(1));
            Assert.InRange(SchwabTokenStore.Remaining(path).Value, TimeSpan.FromDays(2) - TimeSpan.FromMinutes(1), TimeSpan.FromDays(2) + TimeSpan.FromMinutes(1));
        }

        [Fact]
        public void Remaining_IsNegativeForExpiredToken_AndNullForMissingFile()
        {
            using var dir = new TempDir();
            var path = dir.File("token");
            File.WriteAllText(path, "x");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-8));

            Assert.True(SchwabTokenStore.Remaining(path) < TimeSpan.Zero);
            Assert.Null(SchwabTokenStore.Remaining(dir.File("missing")));
            Assert.Null(SchwabTokenStore.IssuedUtc(null));
        }

        [Fact]
        public void DataDirectory_IsDotNumbersGoUp()
        {
            Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".numbersgoup"), NumbersGoUpPaths.DataDirectory());
        }
    }
}
