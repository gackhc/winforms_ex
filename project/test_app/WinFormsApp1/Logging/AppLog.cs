using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Formatting.Display;
using System.Globalization;
using WinFormsApp1.Repositories;

namespace WinFormsApp1.Logging;

internal static class AppLog
{
    public static string DirectoryPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinFormsApp1", "Logs");

    public static ILogger Tag(string name) => Log.ForContext("Tag", name);

    // OS exception text can include the local port even when the link uses an alias.
    public static string WithoutPort(string text) =>
        System.Text.RegularExpressions.Regex.Replace(text, @"(?i)\bCOM[0-9]+\b", "SERIAL");

    public static Logger Create(string directory)
    {
#if DEBUG
        const LogEventLevel level = LogEventLevel.Debug;
#else
        const LogEventLevel level = LogEventLevel.Information;
#endif
        // Packet events reach SQLite in both builds. Release text files stay at INF.
        return new LoggerConfiguration().MinimumLevel.Debug()
            .WriteTo.Sink(new DailyFileSink(directory), level)
            .WriteTo.Sink(new SqliteHistorySink(directory, level)).CreateLogger();
    }
}

// One synchronous append at a time, including other local instances of the app.
internal sealed class DailyFileSink(string directory) : ILogEventSink, IDisposable
{
    private readonly Mutex _writer = new(false, @"Local\WinFormsApp1.DailyLog.v1");
    private readonly MessageTemplateTextFormatter _format = new(
        "[{Timestamp:HH:mm:ss.fff}] [{Level:u3}] [{Tag:l}] {Message:lj}{NewLine}{Exception}",
        CultureInfo.InvariantCulture);
    private DateOnly _cleanedOn;

    public void Emit(LogEvent entry)
    {
        using var line = new StringWriter(CultureInfo.InvariantCulture);
        _format.Format(entry, line);
        var day = DateOnly.FromDateTime(entry.Timestamp.LocalDateTime);
        var name = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".log";
        try
        {
            if (!_writer.WaitOne(TimeSpan.FromSeconds(2)))
                throw new IOException("로그 파일 쓰기 잠금 시간 초과");
        }
        catch (AbandonedMutexException) { /* Ownership transferred to this thread. */ }
        try
        {
            Directory.CreateDirectory(directory);
            File.AppendAllText(Path.Combine(directory, name), AppLog.WithoutPort(line.ToString()));
            if (_cleanedOn == day) return;
            foreach (var file in Directory.EnumerateFiles(directory, "????-??-??.log"))
            {
                if (DateOnly.TryParseExact(Path.GetFileNameWithoutExtension(file), "yyyy-MM-dd",
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) && date < day.AddDays(-29))
                    File.Delete(file);
            }
            _cleanedOn = day;
        }
        finally { _writer.ReleaseMutex(); }
    }

    public void Dispose() => _writer.Dispose();
}
