using Microsoft.Extensions.Logging;

namespace Payments.Sattleme.Tests.Support;

/// <summary>What the shop logged: each entry's level, category, message and exception.</summary>
public sealed class LogSink : ILoggerProvider
{
    private readonly Lock _lock = new();
    private readonly List<LogEntry> _entries = [];

    /// <summary>The entries, in order.</summary>
    public IReadOnlyList<LogEntry> Entries {
        get {
            lock (_lock)
                return [.. _entries];
        }
    }

    /// <inheritdoc />
    public ILogger CreateLogger(string categoryName)
    {
        return new Logger(this, categoryName);
    }

    /// <inheritdoc />
    public void Dispose()
    {
    }

    /// <summary>The messages of <paramref name="level" />.</summary>
    public IList<string> Messages(LogLevel level)
    {
        return [.. Entries.Where(entry => entry.Level == level).Select(entry => entry.Message)];
    }

    /// <summary>Everything logged, as one text (messages, exceptions, their messages).</summary>
    public string All()
    {
        return string.Join('\n', Entries.Select(entry => $"{entry.Level} {entry.Category}: {entry.Message} {entry.Exception}"));
    }

    private void Add(LogEntry entry)
    {
        lock (_lock)
            _entries.Add(entry);
    }

    private sealed class Logger(LogSink sink, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            return true;
        }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            ArgumentNullException.ThrowIfNull(formatter);
            sink.Add(new LogEntry(logLevel, category, formatter(state, exception), exception));
        }
    }
}

/// <summary>A log entry.</summary>
public sealed record LogEntry(LogLevel Level, string Category, string Message, Exception? Exception);
