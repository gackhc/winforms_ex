using System.Globalization;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using WinFormsApp1.Logging;

namespace WinFormsApp1.Repositories;

internal sealed class SqliteHistorySink : ILogEventSink, IDisposable
{
    private readonly Channel<LogEvent> _pending = Channel.CreateBounded<LogEvent>(
        new BoundedChannelOptions(8192) { SingleReader = true });
    private readonly Logger _fallback;
    private readonly LogEventLevel _level;
    private readonly Task _worker;
    private long _lost;

    public SqliteHistorySink(string directory, LogEventLevel level)
    {
        _level = level;
        // Report database failures directly to the file, without recursively enqueueing them.
        _fallback = new LoggerConfiguration().Enrich.WithProperty("Tag", "SQL")
            .WriteTo.Sink(new DailyFileSink(directory)).CreateLogger();
        _worker = Task.Run(() => WriteLoop(directory));
    }

    public void Emit(LogEvent entry)
    {
        if (entry.Level < _level && !entry.Properties.ContainsKey("FrameHex")) return;
        if (!_pending.Writer.TryWrite(entry) && Interlocked.Increment(ref _lost) == 1)
            _fallback.Error("SQLite 기록 큐 포화 · 일부 기록 누락");
    }

    private async Task WriteLoop(string directory)
    {
        var batch = new List<LogEvent>(128);
        var reader = _pending.Reader;
        DateOnly cleaned = default;
        SqliteConnection? db = null;
        try
        {
            while (batch.Count > 0 || await reader.WaitToReadAsync().ConfigureAwait(false))
            {
                if (batch.Count == 0) await Task.Delay(40).ConfigureAwait(false);
                while (batch.Count < 128 && reader.TryRead(out var item)) batch.Add(item);
                try
                {
                    if (db == null)
                    {
                        Directory.CreateDirectory(directory);
                        db = new SqliteConnection(new SqliteConnectionStringBuilder
                        {
                            DataSource = Path.Combine(directory, "history.db"),
                            Pooling = false, DefaultTimeout = 2
                        }.ToString());
                        db.Open();
                        using var schema = db.CreateCommand();
                        schema.CommandText = """
                            PRAGMA journal_mode=WAL;
                            CREATE TABLE IF NOT EXISTS app_logs(
                                id INTEGER PRIMARY KEY, recorded_at TEXT NOT NULL,
                                level TEXT NOT NULL, tag TEXT, message TEXT NOT NULL, exception TEXT);
                            CREATE INDEX IF NOT EXISTS ix_logs_time ON app_logs(recorded_at);
                            CREATE TABLE IF NOT EXISTS protocol_frames(
                                id INTEGER PRIMARY KEY, recorded_at TEXT NOT NULL,
                                link TEXT NOT NULL, address INTEGER NOT NULL,
                                direction TEXT NOT NULL, sequence INTEGER NOT NULL,
                                data_kind INTEGER NOT NULL, crc_valid INTEGER NOT NULL, frame BLOB NOT NULL);
                            CREATE INDEX IF NOT EXISTS ix_frames_time ON protocol_frames(recorded_at);
                            CREATE INDEX IF NOT EXISTS ix_device ON protocol_frames(link,address,recorded_at);
                            """;
                        schema.ExecuteNonQuery();
                    }

                    var today = DateOnly.FromDateTime(DateTime.Today);
                    using var transaction = db.BeginTransaction();
                    foreach (var entry in batch) Insert(db, transaction, entry);
                    if (today != cleaned)
                    {
                        using var purge = db.CreateCommand();
                        purge.Transaction = transaction;
                        purge.CommandText = """
                            DELETE FROM app_logs WHERE recorded_at < $cutoff;
                            DELETE FROM protocol_frames WHERE recorded_at < $cutoff;
                            """;
                        purge.Parameters.AddWithValue("$cutoff", today.AddDays(-29).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                        purge.ExecuteNonQuery();
                    }
                    transaction.Commit();
                    cleaned = today;
                    batch.Clear();
                    long lost = Interlocked.Exchange(ref _lost, 0);
                    if (lost > 0) _fallback.Warning("SQLite 기록 재개 · 누락 {Count}건", lost);
                }
                catch (Exception e)
                {
                    db?.Dispose();
                    db = null;
                    _fallback.Error(e, "SQLite 저장 실패 · 대기 {Count}건", batch.Count);
                    if (_pending.Reader.Completion.IsCompleted || _closing)
                    {
                        _fallback.Error("종료 시 미저장 {Count}건", batch.Count + reader.Count);
                        return;
                    }
                    await Task.Delay(1000).ConfigureAwait(false);
                }
            }
        }
        finally { db?.Dispose(); }
    }

    private static void Insert(SqliteConnection db, SqliteTransaction transaction, LogEvent entry)
    {
        object? Field(string key) => (entry.Properties.GetValueOrDefault(key) as ScalarValue)?.Value;
        using var cmd = db.CreateCommand();
        cmd.Transaction = transaction;
        cmd.Parameters.AddWithValue("$time", entry.Timestamp.ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$tag", Field("Tag") ?? "SYSTEM");
        if (Field("FrameHex") is string hex)
        {
            byte[] frame = Convert.FromHexString(hex);
            cmd.CommandText = """
                INSERT INTO protocol_frames(recorded_at,link,address,direction,sequence,data_kind,crc_valid,frame)
                VALUES ($time,$link,$address,$tag,$seq,$kind,$valid,$frame)
                """;
            cmd.Parameters.AddWithValue("$link", AppLog.WithoutPort(Field("Link")?.ToString() ?? ""));
            cmd.Parameters.AddWithValue("$address", Field("Address") ?? throw new InvalidDataException("Address"));
            cmd.Parameters.AddWithValue("$seq", Field("Sequence") ?? throw new InvalidDataException("Sequence"));
            cmd.Parameters.AddWithValue("$kind", Field("Kind") ?? throw new InvalidDataException("Kind"));
            cmd.Parameters.AddWithValue("$valid", Field("CrcValid") is true ? 1 : 0);
            cmd.Parameters.AddWithValue("$frame", frame);
        }
        else
        {
            cmd.CommandText = """
                INSERT INTO app_logs(recorded_at,level,tag,message,exception)
                VALUES ($time,$level,$tag,$message,$exception)
                """;
            cmd.Parameters.AddWithValue("$level", entry.Level.ToString());
            cmd.Parameters.AddWithValue("$message", AppLog.WithoutPort(entry.RenderMessage(CultureInfo.InvariantCulture)));
            cmd.Parameters.AddWithValue("$exception", entry.Exception is null ? DBNull.Value : AppLog.WithoutPort(entry.Exception.ToString()));
        }
        cmd.ExecuteNonQuery();
    }

    private volatile bool _closing;
    public void Dispose()
    {
        _closing = true;
        _pending.Writer.TryComplete();
        _worker.GetAwaiter().GetResult();
        _fallback.Dispose();
    }
}
