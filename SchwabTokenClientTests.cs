using NumbersGoUpBase.Utils;
using System.Net;
using System.Text;

namespace NumbersGoUp.Tests
{
    public class SchwabTokenClientTests
    {
        private static readonly SchwabCredentials Credentials = new("app-key", "app-secret", TestConfig.NewKeyIV(), "12345678");

        private static FakeHttpHandler TokenEndpoint(string json, HttpStatusCode status = HttpStatusCode.OK) =>
            new(_ => FakeHttpHandler.Json(json, status));

        [Fact]
        public async Task RequestToken_PostsFormWithBasicAuthToTokenEndpoint()
        {
            var handler = TokenEndpoint("""{"access_token":"at","refresh_token":"rt","expires_in":1800}""");

            var (auth, error) = await SchwabTokenClient.RequestToken(Credentials,
                new[] { KeyValuePair.Create("grant_type", "refresh_token"), KeyValuePair.Create("refresh_token", "r t@1") },
                CancellationToken.None, new HttpClient(handler));

            Assert.Null(error);
            Assert.Equal(("at", "rt", 1800), (auth.access_token, auth.refresh_token, auth.expires_in));
            var request = Assert.Single(handler.Requests);
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://api.schwabapi.com/v1/oauth/token", request.Uri.ToString());
            Assert.Equal($"Basic {Convert.ToBase64String(Encoding.UTF8.GetBytes("app-key:app-secret"))}", request.Authorization);
            Assert.Equal("grant_type=refresh_token&refresh_token=r+t%401", request.Body);
        }

        [Fact]
        public async Task RequestToken_ReturnsStatusAndBodyOnError()
        {
            var handler = TokenEndpoint("""{"error":"invalid_grant"}""", HttpStatusCode.BadRequest);

            var (auth, error) = await SchwabTokenClient.RequestToken(Credentials, Array.Empty<KeyValuePair<string, string>>(), CancellationToken.None, new HttpClient(handler));

            Assert.Null(auth);
            Assert.StartsWith("400 Bad Request: ", error);
            Assert.Contains("invalid_grant", error);
        }

        [Fact]
        public async Task RequestToken_TruncatesLongErrorBodies()
        {
            var handler = TokenEndpoint(new string('x', 1000), HttpStatusCode.InternalServerError);

            var (_, error) = await SchwabTokenClient.RequestToken(Credentials, Array.Empty<KeyValuePair<string, string>>(), CancellationToken.None, new HttpClient(handler));

            Assert.True(error.Length < 400, error);
        }

        [Fact]
        public async Task RequestToken_TreatsResponseWithoutAccessTokenAsError()
        {
            var handler = TokenEndpoint("""{"refresh_token":"rt"}""");

            var (auth, error) = await SchwabTokenClient.RequestToken(Credentials, Array.Empty<KeyValuePair<string, string>>(), CancellationToken.None, new HttpClient(handler));

            Assert.Null(auth);
            Assert.Equal("Token response had no access token", error);
        }

        [Fact]
        public async Task CreateHttpClient_DecompressesGzipResponses()
        {
            // Schwab gzips some error bodies; without decompression they were logged as binary garbage.
            var body = """{"error":"invalid_grant"}""";
            using var compressed = new MemoryStream();
            using (var gzip = new System.IO.Compression.GZipStream(compressed, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
            {
                gzip.Write(Encoding.UTF8.GetBytes(body));
            }
            var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var server = Task.Run(async () =>
            {
                using var socket = await listener.AcceptTcpClientAsync();
                using var stream = socket.GetStream();
                var buffer = new byte[4096];
                var request = "";
                while (!request.Contains("\r\n\r\n")) { request += Encoding.ASCII.GetString(buffer, 0, await stream.ReadAsync(buffer)); }
                var header = $"HTTP/1.1 400 Bad Request\r\nContent-Type: application/json\r\nContent-Encoding: gzip\r\nContent-Length: {compressed.Length}\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(header));
                await stream.WriteAsync(compressed.ToArray());
            });

            try
            {
                using var client = SchwabTokenClient.CreateHttpClient();
                using var response = await client.GetAsync($"http://127.0.0.1:{port}/");
                Assert.Equal(body, await response.Content.ReadAsStringAsync());
                await server;
            }
            finally
            {
                listener.Stop();
            }
        }

        [Fact]
        public async Task ExchangeCodeAndSave_SendsAuthorizationCodeGrantAndSavesEncryptedRefreshToken()
        {
            using var dir = new TempDir();
            var keyIV = TestConfig.NewKeyIV();
            var config = TestConfig.Schwab(keyIV, dir.File("token"));
            var handler = TokenEndpoint("""{"access_token":"at","refresh_token":"new-refresh"}""");

            var (path, accessToken, error) = await SchwabTokenClient.ExchangeCodeAndSave(config, "C0.code@", "https://127.0.0.1/schwabauth", CancellationToken.None, new HttpClient(handler));

            Assert.Null(error);
            Assert.Equal(dir.File("token"), path);
            Assert.Equal("at", accessToken);
            Assert.Equal("new-refresh", RefreshTokenCrypto.DecryptFromBase64(File.ReadAllText(path), keyIV));
            Assert.Equal("grant_type=authorization_code&code=C0.code%40&redirect_uri=https%3A%2F%2F127.0.0.1%2Fschwabauth", Assert.Single(handler.Requests).Body);
        }

        [Fact]
        public async Task ExchangeCodeAndSave_OnFailure_LeavesExistingTokenUntouched()
        {
            using var dir = new TempDir();
            var keyIV = TestConfig.NewKeyIV();
            File.WriteAllText(dir.File("token"), "existing");
            var handler = TokenEndpoint("""{"error":"invalid_grant"}""", HttpStatusCode.BadRequest);

            var (path, accessToken, error) = await SchwabTokenClient.ExchangeCodeAndSave(TestConfig.Schwab(keyIV, dir.File("token")), "bad", "https://127.0.0.1/schwabauth", CancellationToken.None, new HttpClient(handler));

            Assert.Null(path);
            Assert.Null(accessToken);
            Assert.StartsWith("Token exchange failed: 400", error);
            Assert.Equal("existing", File.ReadAllText(dir.File("token")));
        }

        [Fact]
        public async Task ExchangeCodeAndSave_WithoutRefreshToken_Fails()
        {
            using var dir = new TempDir();
            var handler = TokenEndpoint("""{"access_token":"at"}""");

            var (path, _, error) = await SchwabTokenClient.ExchangeCodeAndSave(TestConfig.Schwab(TestConfig.NewKeyIV(), dir.File("token")), "code", "https://127.0.0.1/schwabauth", CancellationToken.None, new HttpClient(handler));

            Assert.Null(path);
            Assert.Equal("Token exchange failed: no refresh token returned", error);
            Assert.False(File.Exists(dir.File("token")));
        }

        private static FakeHttpHandler Accounts(string json, HttpStatusCode status = HttpStatusCode.OK) => new(_ => FakeHttpHandler.Json(json, status));

        [Fact]
        public async Task VerifyAccount_FindsConfiguredAccountUsingBearerToken()
        {
            var handler = Accounts("""[{"accountNumber":"99990000","hashValue":"A"},{"accountNumber":"12345678","hashValue":"B"}]""");

            var (ok, message) = await SchwabTokenClient.VerifyAccount(Credentials, "access", CancellationToken.None, new HttpClient(handler));

            Assert.True(ok);
            Assert.Equal("Verified access to account ****5678.", message);
            var request = Assert.Single(handler.Requests);
            Assert.Equal("https://api.schwabapi.com/trader/v1/accounts/accountNumbers", request.Uri.ToString());
            Assert.Equal("Bearer access", request.Authorization);
        }

        [Fact]
        public async Task VerifyAccount_MatchesTheWaySchwabServiceDoes()
        {
            // SchwabService matches with configured.Contains(account), so a configured value containing the number matches.
            var credentials = Credentials with { AccountNumber = "XXXX-12345678" };

            var (ok, _) = await SchwabTokenClient.VerifyAccount(credentials, "access", CancellationToken.None, new HttpClient(Accounts("""[{"accountNumber":"12345678"}]""")));

            Assert.True(ok);
        }

        [Fact]
        public async Task VerifyAccount_ReportsMissingAccountWithoutRevealingNumber()
        {
            var (ok, message) = await SchwabTokenClient.VerifyAccount(Credentials, "access", CancellationToken.None, new HttpClient(Accounts("""[{"accountNumber":"11112222"}]""")));

            Assert.False(ok);
            Assert.Equal("Configured account ****5678 is not among the 1 account(s) this token can access.", message);
            Assert.DoesNotContain("12345678", message);
        }

        [Fact]
        public async Task VerifyAccount_RequiresConfiguredAccountNumber()
        {
            var (ok, message) = await SchwabTokenClient.VerifyAccount(Credentials with { AccountNumber = null }, "access", CancellationToken.None, new HttpClient(Accounts("""[{"accountNumber":"1"}]""")));

            Assert.False(ok);
            Assert.Contains("SchwabAccountNumber is not configured", message);
        }

        [Fact]
        public async Task VerifyAccount_ReportsHttpFailure()
        {
            var (ok, message) = await SchwabTokenClient.VerifyAccount(Credentials, "access", CancellationToken.None, new HttpClient(Accounts("{}", HttpStatusCode.Unauthorized)));

            Assert.False(ok);
            Assert.Equal("Account lookup failed: 401 Unauthorized", message);
        }

        [Theory]
        [InlineData("12345678", "****5678")]
        [InlineData("1234", "****")]
        [InlineData(null, "****")]
        public void Mask_ShowsOnlyLastFourDigits(string accountNumber, string expected)
        {
            Assert.Equal(expected, SchwabTokenClient.Mask(accountNumber));
        }

        [Theory]
        [InlineData(36, "1.5 days")]
        [InlineData(5, "5.0 hours")]
        public void FormatSpan_UsesDaysAboveOneDay(double hours, string expected)
        {
            Assert.Equal(expected, SchwabTokenClient.FormatSpan(TimeSpan.FromHours(hours)));
        }
    }
}
