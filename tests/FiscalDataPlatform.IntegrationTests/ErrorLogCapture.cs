using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace FiscalDataPlatform.IntegrationTests;

internal sealed class ErrorLogCapture(LogLevel minimumLevel = LogLevel.Error) : ILoggerProvider, ILogger
{
    private readonly ConcurrentQueue<Entry> _entries = new();

    internal IEnumerable<Entry> Entries => _entries;

    public ILogger CreateLogger(string categoryName) => this;

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => logLevel >= minimumLevel && logLevel != LogLevel.None;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel))
        {
            return;
        }

        var properties = (state as IEnumerable<KeyValuePair<string, object?>>)?.ToArray() ?? [];
        var traceId = properties.FirstOrDefault(property => property.Key == "TraceId").Value as string;
        var activityType = properties.FirstOrDefault(property => property.Key == "ActivityType").Value as string;
        _entries.Enqueue(new Entry(eventId, formatter(state, exception), traceId, activityType, exception, properties));
    }

    public void Dispose() { }

    internal sealed record Entry(EventId EventId, string Message, string? TraceId, string? ActivityType, Exception? Exception,
        IReadOnlyList<KeyValuePair<string, object?>> Properties);
}
