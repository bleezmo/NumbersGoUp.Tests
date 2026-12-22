using NumbersGoUpBase.Utils;

namespace NumbersGoUp.Tests
{
    public class SchwabCredentialsTests
    {
        [Fact]
        public void FromConfiguration_ReadsLocalKeyNames()
        {
            var credentials = SchwabCredentials.FromConfiguration(TestConfig.Create(
                ("schwab_appkey", "k"), ("schwab_appsecret", "s"), ("schwab_keyiv", "kv"), ("SchwabAccountNumber", "123")));

            Assert.Equal(new SchwabCredentials("k", "s", "kv", "123"), credentials);
            Assert.Null(credentials.MissingSettings());
        }

        [Fact]
        public void FromConfiguration_FallsBackToFunctionsKeyNames()
        {
            var credentials = SchwabCredentials.FromConfiguration(TestConfig.Create(
                ("SchwabAppKey", "k"), ("SchwabAppSecret", "s"), ("SchwabDecryptKeyIV", "kv")));

            Assert.Equal(("k", "s", "kv"), (credentials.AppKey, credentials.AppSecret, credentials.KeyIV));
        }

        [Fact]
        public void FromConfiguration_PrefersLocalKeyNames()
        {
            var credentials = SchwabCredentials.FromConfiguration(TestConfig.Create(
                ("schwab_appkey", "local"), ("SchwabAppKey", "functions")));

            Assert.Equal("local", credentials.AppKey);
        }

        [Fact]
        public void MissingSettings_ListsEachMissingValue()
        {
            var credentials = SchwabCredentials.FromConfiguration(TestConfig.Create(("schwab_appkey", "k"), ("schwab_keyiv", " ")));

            Assert.Equal("schwab_appsecret, schwab_keyiv", credentials.MissingSettings());
        }

        [Fact]
        public void GetCallbackUrl_DefaultsToRegisteredLocalCallback()
        {
            Assert.Equal("https://127.0.0.1/schwabauth", SchwabCredentials.GetCallbackUrl(TestConfig.Create()));
        }

        [Fact]
        public void GetCallbackUrl_UsesConfiguredValue()
        {
            Assert.Equal("https://127.0.0.1:8443/cb", SchwabCredentials.GetCallbackUrl(TestConfig.Create(("SchwabCallbackUrl", "https://127.0.0.1:8443/cb"))));
        }

        [Fact]
        public void AuthorizeUrl_EscapesClientIdAndRedirect()
        {
            var url = new SchwabCredentials("key+1", "s", "kv", null).AuthorizeUrl("https://127.0.0.1/schwabauth");

            Assert.Equal("https://api.schwabapi.com/v1/oauth/authorize?client_id=key%2B1&redirect_uri=https%3A%2F%2F127.0.0.1%2Fschwabauth", url);
        }
    }
}
