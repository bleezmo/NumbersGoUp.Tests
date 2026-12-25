using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace NumbersGoUp.Tests
{
    internal static class TestConfig
    {
        public static IConfiguration Create(params (string Key, string Value)[] values) =>
            new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => KeyValuePair.Create(v.Key, v.Value))).Build();

        /// <summary>A random AES-256 key and IV in the "key:iv" base64 format the apps use.</summary>
        public static string NewKeyIV() =>
            $"{Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))}:{Convert.ToBase64String(RandomNumberGenerator.GetBytes(16))}";

        /// <summary>Complete Schwab settings using the local (schwab_*) names, plus a token file in the given folder.</summary>
        public static IConfiguration Schwab(string keyIV, string tokenFile, string accountNumber = "12345678") => Create(
            ("schwab_appkey", "app-key"),
            ("schwab_appsecret", "app-secret"),
            ("schwab_keyiv", keyIV),
            ("SchwabAccountNumber", accountNumber),
            ("SchwabRefreshTokenFile", tokenFile));
    }

    /// <summary>A temporary folder deleted at the end of the test.</summary>
    internal sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ngu-tests-" + Guid.NewGuid().ToString("N"));
        public TempDir() => Directory.CreateDirectory(Path);
        public string File(string name) => System.IO.Path.Combine(Path, name);
        public void Dispose()
        {
            // Use Pooling=False for databases in here, so their files are closed by now. Don't clear all pools: that closes connections
            // tests running in parallel are using.
            try { Directory.Delete(Path, recursive: true); } catch (IOException) { }
        }
    }

    internal record RecordedRequest(HttpMethod Method, Uri Uri, string Authorization, string Body);

    /// <summary>Records requests and answers them from a routing function. Never touches the network.</summary>
    internal sealed class FakeHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;
        public ConcurrentQueue<RecordedRequest> Requests { get; } = new();

        public FakeHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) => _respond = respond;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Enqueue(new RecordedRequest(request.Method, request.RequestUri, request.Headers.Authorization?.ToString(), body));
            return _respond(request);
        }

        public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    internal sealed class FakeHttpClientFactory : IHttpClientFactory
    {
        private readonly HttpMessageHandler _handler;
        public FakeHttpClientFactory(HttpMessageHandler handler) => _handler = handler;
        public HttpClient CreateClient(string name) => new(_handler, disposeHandler: false);
    }

    internal sealed class TestHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "NumbersGoUp.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    /// <summary>Captures log messages so tests can assert on what was logged.</summary>
    internal sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<(LogLevel Level, string Category, string Message)> Entries { get; } = new();
        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);
        public void Dispose() { }

        public static ILoggerFactory CreateFactory(out CapturingLoggerProvider provider)
        {
            var captured = new CapturingLoggerProvider();
            provider = captured;
            return LoggerFactory.Create(b => b.AddProvider(captured).SetMinimumLevel(LogLevel.Trace));
        }

        private sealed class Logger : ILogger
        {
            private readonly CapturingLoggerProvider _provider;
            private readonly string _category;
            public Logger(CapturingLoggerProvider provider, string category) { _provider = provider; _category = category; }
            public IDisposable BeginScope<TState>(TState state) => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter) =>
                _provider.Entries.Enqueue((logLevel, _category, formatter(state, exception)));
        }
    }
}
