using Microsoft.Extensions.Logging;

namespace Formbase.Host.Tests;

/// <summary>Every line a host logs, with the exception it carried, kept for a test to read.</summary>
internal sealed class CapturedLog : ILoggerProvider
{
    private readonly List<string> _lines = [];
    private readonly List<Exception> _exceptions = [];

    public IReadOnlyList<string> Lines { get { lock (_lines) { return [.. _lines]; } } }

    public IReadOnlyList<Exception> Exceptions { get { lock (_lines) { return [.. _exceptions]; } } }

    public ILogger CreateLogger(string categoryName) => new Sink(categoryName, this);

    public void Dispose()
    {
    }

    private sealed class Sink(string category, CapturedLog log) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (log._lines)
            {
                log._lines.Add($"{category}: {formatter(state, exception)}");
                if (exception is not null)
                {
                    log._exceptions.Add(exception);
                }
            }
        }
    }
}
