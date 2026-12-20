using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;

namespace PaperlessAgent.Core.Diagnostics;

/// <summary>Limits of the rolling log files.</summary>
public sealed record RollingFileOptions
{
    public long MaxFileBytes { get; init; } = 5L * 1024 * 1024;

    /// <summary>Files kept in total: <c>agent.log</c> plus <c>agent.1.log</c> … .</summary>
    public int MaxFiles { get; init; } = 5;

    public LogLevel MinimumLevel { get; init; } = LogLevel.Information;
}

/// <summary>
/// Writes logs to <c>&lt;log dir&gt;\agent.log</c>, rolling over to <c>agent.1.log</c> …
/// when a file is full (total size ≤ MaxFileBytes × MaxFiles). Every line passes through
/// <see cref="LogRedactor"/>. Files are opened with read/delete sharing so they can be
/// viewed or exported while the agent runs.
/// </summary>
public sealed class RollingFileLoggerProvider : ILoggerProvider
{
    public const string FileName = "agent.log";
    private readonly string _directory;
    private readonly RollingFileOptions _options;
    private readonly Lock _gate = new();
    private readonly TimeProvider _time;
    private FileStream? _stream;
    private bool _disposed;

    public RollingFileLoggerProvider(string directory, RollingFileOptions? options = null, TimeProvider? time = null)
    {
        _directory = directory;
        _options = options ?? new RollingFileOptions();
        _time = time ?? TimeProvider.System;
    }

    public string CurrentFile => Path.Combine(_directory, FileName);

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName);

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _stream?.Dispose();
            _stream = null;
        }
    }

    internal bool IsEnabled(LogLevel level) => level != LogLevel.None && level >= _options.MinimumLevel;

    internal void Write(LogLevel level, string category, EventId eventId, string message, Exception? exception)
    {
        var line = new StringBuilder()
            .Append(_time.GetUtcNow().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture))
            .Append(' ').Append(LevelName(level))
            .Append(' ').Append(ShortCategory(category));
        if (eventId.Id != 0)
        {
            line.Append('[').Append(eventId.Id.ToString(CultureInfo.InvariantCulture)).Append(']');
        }

        line.Append(": ").Append(message);
        if (exception is not null)
        {
            line.AppendLine().Append(exception);
        }

        line.AppendLine();
        var bytes = Encoding.UTF8.GetBytes(LogRedactor.Redact(line.ToString()));

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                var stream = Open();
                if (stream.Length > 0 && stream.Length + bytes.Length > _options.MaxFileBytes)
                {
                    Roll();
                    stream = Open();
                }

                stream.Write(bytes);
                stream.Flush();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Logging must never take the agent down; drop the line.
                _stream?.Dispose();
                _stream = null;
            }
        }
    }

    private FileStream Open()
    {
        if (_stream is not null)
        {
            return _stream;
        }

        Directory.CreateDirectory(_directory);
        _stream = new FileStream(CurrentFile, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        return _stream;
    }

    private void Roll()
    {
        _stream?.Dispose();
        _stream = null;
        var oldest = Numbered(_options.MaxFiles - 1);
        if (File.Exists(oldest))
        {
            File.Delete(oldest);
        }

        for (var i = _options.MaxFiles - 2; i >= 1; i--)
        {
            var from = Numbered(i);
            if (File.Exists(from))
            {
                File.Move(from, Numbered(i + 1));
            }
        }

        if (_options.MaxFiles > 1)
        {
            File.Move(CurrentFile, Numbered(1));
        }
        else
        {
            File.Delete(CurrentFile);
        }
    }

    private string Numbered(int index) => Path.Combine(_directory, string.Create(CultureInfo.InvariantCulture, $"agent.{index}.log"));

    private static string LevelName(LogLevel level) => level switch
    {
        LogLevel.Trace => "TRC",
        LogLevel.Debug => "DBG",
        LogLevel.Information => "INF",
        LogLevel.Warning => "WRN",
        LogLevel.Error => "ERR",
        LogLevel.Critical => "CRT",
        _ => "???",
    };

    private static string ShortCategory(string category)
    {
        var dot = category.LastIndexOf('.');
        return dot >= 0 ? category[(dot + 1)..] : category;
    }

    private sealed class FileLogger(RollingFileLoggerProvider provider, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => provider.IsEnabled(logLevel);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            ArgumentNullException.ThrowIfNull(formatter);
            if (!IsEnabled(logLevel))
            {
                return;
            }

            provider.Write(logLevel, category, eventId, formatter(state, exception), exception);
        }
    }
}
