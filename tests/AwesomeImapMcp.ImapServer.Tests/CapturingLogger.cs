using Microsoft.Extensions.Logging;

namespace AwesomeImapMcp.ImapServer.Tests;

public sealed class CapturingLogger : ILogger
{
    private readonly List<string> _messages = [];
    private readonly List<string> _errors = [];

    public IReadOnlyList<string> Messages { get { lock (_messages) return [.. _messages]; } }

    public IReadOnlyList<string> Errors { get { lock (_messages) return [.. _errors]; } }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        var text = formatter(state, exception) + (exception is null ? "" : " " + exception);
        lock (_messages)
        {
            _messages.Add(text);
            if (logLevel >= LogLevel.Error) _errors.Add(text);
        }
    }
}

/// <summary>A <see cref="CapturingLogger"/> usable where an <c>ILogger&lt;T&gt;</c> is required.</summary>
public sealed class CapturingLogger<T> : ILogger<T>
{
    public CapturingLogger Inner { get; } = new();
    public IReadOnlyList<string> Messages => Inner.Messages;
    public IReadOnlyList<string> Errors => Inner.Errors;

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter) => Inner.Log(logLevel, eventId, state, exception, formatter);
}
