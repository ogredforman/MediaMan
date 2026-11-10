using System.Text;
using MediaMan.Core;
using Microsoft.Extensions.Options;

namespace MediaMan.Server.Hosting;

/// <summary>
/// Writes every log entry to <c>&lt;DataDirectory&gt;/logs/mediaman.log</c>, so an installed server has a log to report
/// problems with (SPEC §9). Rolls by size to <c>mediaman.1.log</c>…, keeping <see cref="DefaultMaxFiles"/> files in all.
/// It writes only what the log calls produce; never logging secrets is up to them (SPEC §9).
/// </summary>
public sealed class FileLoggerProvider : ILoggerProvider
{
    public const string FileName = "mediaman.log";
    public const long DefaultMaxBytes = 10 * 1024 * 1024;
    public const int DefaultMaxFiles = 5;

    private readonly string _directory;
    private readonly IClock _clock;
    private readonly long _maxBytes;
    private readonly int _maxFiles;
    private readonly Lock _lock = new();
    private StreamWriter? _writer;
    private bool _disposed;

    public FileLoggerProvider(IOptions<MediaManOptions> options, IClock clock)
        : this(options.Value.LogDirectory, clock, DefaultMaxBytes, DefaultMaxFiles)
    {
    }

    public FileLoggerProvider(string directory, IClock clock, long maxBytes, int maxFiles)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxFiles, 1);
        _directory = directory;
        _clock = clock;
        _maxBytes = maxBytes;
        _maxFiles = maxFiles;
    }

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName);

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            _writer?.Dispose();
            _writer = null;
        }
    }

    private void Write(string entry)
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                if (_writer is not null && _writer.BaseStream.Length >= _maxBytes)
                {
                    _writer.Dispose();
                    _writer = null;
                    Roll();
                }

                _writer ??= Open();
                _writer.Write(entry);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A full disk or a locked file must never take a request or the server down; try again next entry.
                _writer?.Dispose();
                _writer = null;
            }
        }
    }

    private StreamWriter Open()
    {
        Directory.CreateDirectory(_directory);
        var stream = new FileStream(Path.Combine(_directory, FileName), FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        return new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
    }

    /// <summary>mediaman.log → mediaman.1.log → … ; the oldest falls off.</summary>
    private void Roll()
    {
        File.Delete(PathOf(_maxFiles - 1));
        for (var i = _maxFiles - 2; i >= 0; i--)
        {
            var source = PathOf(i);
            if (File.Exists(source))
            {
                File.Move(source, PathOf(i + 1));
            }
        }
    }

    private string PathOf(int index) =>
        Path.Combine(_directory, index == 0 ? FileName : $"{Path.GetFileNameWithoutExtension(FileName)}.{index}.log");

    private sealed class FileLogger(FileLoggerProvider provider, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            var entry = new StringBuilder()
                .Append(provider._clock.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture))
                .Append(" [").Append(logLevel).Append("] ")
                .Append(category).Append(": ")
                .AppendLine(formatter(state, exception));
            if (exception is not null)
            {
                entry.AppendLine(exception.ToString());
            }

            provider.Write(entry.ToString());
        }
    }
}
