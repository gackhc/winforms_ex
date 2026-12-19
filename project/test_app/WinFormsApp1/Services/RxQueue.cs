using WinFormsApp1.Logging;
using WinFormsApp1.Models;

namespace WinFormsApp1.Services;

internal enum Pressure { Normal, Warning, Full }
internal record QueueStatus(int Count, int Capacity, Pressure Peak, long FullCount, int Waiting, TxStatus Tx = default);

internal sealed class RxQueue
{
    private readonly object _gate = new();
    private readonly Queue<DeviceMessage> _messages = new();
    private readonly SemaphoreSlim _slots;
    private readonly int _capacity;
    private Pressure _level, _peak;
    private long _fullCount;
    private int _waiting;

    public RxQueue(int capacity = 1024)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 2);
        _capacity = capacity;
        _slots = new(capacity, capacity);
    }

    // Each producer holds at most one pending sample. Never wait or perform I/O inside lock.
    public async Task PublishAsync(DeviceMessage message, CancellationToken token)
    {
        if (!_slots.Wait(0))
        {
            lock (_gate) _waiting++;
            try { await _slots.WaitAsync(token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                AppLog.Tag("QUEUE").Warning("{Device} 수집 중지로 대기 중인 응답 취소 · {Time:HH:mm:ss.fff}",
                    message.Device, message.Time);
                throw;
            }
            finally { lock (_gate) _waiting--; }
        }

        Enqueue(message);
    }

    // The link worker must never wait for the UI to accept an update.
    public void PublishLive(DeviceMessage message)
    {
        if (_slots.Wait(0))
        {
            Enqueue(message);
            return;
        }
        if (message.Control == null) return;

        lock (_gate)
        {
            // Preserve FIFO order among retained items. Prefer a control result over telemetry.
            bool replaced = false;
            int count = _messages.Count;
            for (int i = 0; i < count; i++)
            {
                var item = _messages.Dequeue();
                if (!replaced && item.Control == null && item.Connection == ConnectionState.Connected)
                    replaced = true;
                else _messages.Enqueue(item);
            }
            if (replaced)
            {
                _messages.Enqueue(message);
                return;
            }
        }
        AppLog.Tag("QUEUE").Warning("{Device} 큐 포화 · 제어 결과는 로그에만 기록", message.Device);
    }

    private void Enqueue(DeviceMessage message)
    {
        int count;
        Pressure change = Pressure.Normal;
        lock (_gate)
        {
            _messages.Enqueue(message);
            count = _messages.Count;
            var next = count == _capacity ? Pressure.Full :
                count >= _capacity * 0.8 ? Pressure.Warning : Pressure.Normal;
            if (next > _level)
            {
                _level = change = next;
                if (next > _peak) _peak = next;
                if (next == Pressure.Full) _fullCount++;
            }
        }

        // Pressure notifications must not compete for space in the device queue.
        if (change == Pressure.Full)
            AppLog.Tag("QUEUE").Error("메시지 큐 포화 {Count}/{Capacity}. 화면 갱신 지연", count, _capacity);
        else if (change == Pressure.Warning)
            AppLog.Tag("QUEUE").Warning("메시지 큐 사용량 경고 {Count}/{Capacity}", count, _capacity);
    }

    public QueueStatus Drain(int limit, Action<DeviceMessage> consume)
    {
        var batch = new List<DeviceMessage>();
        QueueStatus status;
        bool recovered;
        lock (_gate)
        {
            while (batch.Count < limit && _messages.TryDequeue(out var item)) batch.Add(item);
            recovered = _level != Pressure.Normal && _messages.Count <= _capacity / 2;
            if (recovered) _level = Pressure.Normal;
            status = new(_messages.Count, _capacity, _peak, _fullCount, _waiting);
            _peak = _level;
        }
        if (batch.Count > 0) _slots.Release(batch.Count);
        if (recovered) AppLog.Tag("QUEUE").Information("메시지 큐 정상 복구 {Count}/{Capacity}", status.Count, _capacity);
        foreach (var item in batch) consume(item);
        return status;
    }
}
