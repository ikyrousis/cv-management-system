using CVManagement.Abstractions;
using CVManagement.Data;
using CVManagement.Services;
using CVManagement.Tests.Doubles;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CVManagement.Tests.Integration;

/// Test log sink: records (category, level, rendered message) for every logger the host creates.
internal sealed class CapturingProvider : ILoggerProvider
{
    public List<(string Category, LogLevel Level, string Message)> Entries { get; } = [];

    /// The host keeps logging while a test reads, so readers get a copy.
    public IReadOnlyList<(string Category, LogLevel Level, string Message)> Snapshot()
    {
        lock (Entries)
        {
            return Entries.ToArray();
        }
    }

    public ILogger CreateLogger(string categoryName) => new Collector(this, categoryName);

    public void Dispose()
    {
    }

    private sealed class Collector(CapturingProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
            => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            where TState : notnull
        {
            lock (owner.Entries)
            {
                owner.Entries.Add((category, logLevel, formatter(state, exception) + " " + exception));
            }
        }
    }
}

/// The caller of another client, on a host whose whole log is kept.
internal sealed class LoggedApi : IAsyncDisposable
{
    private readonly CapturingProvider _log = new();
    private readonly WebApplicationFactory<Program> _host;
    private readonly int _started;

    public LoggedApi(SqlApiFixture fixture, HttpClient caller)
    {
        _host = fixture.Factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<IEmailService>(new RecordingEmailService());
            services.AddSingleton<ILoggerFactory>(new LoggerFactory([_log]));
        }));
        Client = _host.CreateClient();
        Client.DefaultRequestHeaders.Authorization = caller.DefaultRequestHeaders.Authorization;
        _started = _log.Snapshot().Count;
    }

    public HttpClient Client { get; }

    public IServiceProvider Services => _host.Services;

    /// What DatabaseFailureLog wrote since the start, word for word. No other logger: EF Core, for one, can
    /// warn in the middle of any test, when the model cache that all hosts share is full and it builds the
    /// model again.
    public string[] DatabaseFailures => _log.Snapshot().Skip(_started).Where(e => e.Category == typeof(DatabaseFailureLog).FullName)
        .Select(e => $"{e.Level}: {e.Message.Trim()}").ToArray();

    /// One line for each stored value that was refused since the start.
    public string[] RefusedValues => _log.Snapshot().Skip(_started).Where(e => e.Category == typeof(DecryptionFailureLog).FullName)
        .Select(e => $"{e.Level}: {e.Message.Trim()}").ToArray();

    /// Every line that the app's logging settings let through: the framework's only from Warning up.
    public string WholeLog => string.Join('\n', _log.Snapshot()
        .Where(e => e.Level >= LogLevel.Warning || !e.Category.StartsWith("Microsoft.", StringComparison.Ordinal)).Select(e => e.Message));

    public ValueTask DisposeAsync() => _host.DisposeAsync();
}
