using WinFormsApp1.Communication;
using WinFormsApp1.Communication.Protocol;

namespace WinFormsApp1.Services;

internal readonly record struct TxStatus(int Controls, int Status, int Reads, int InFlight)
{
    public int Count => Controls + Status + Reads;
}

// Only Controls accepts concurrent producers. The link worker owns both periodic queues.
internal sealed class TxScheduler(DeviceLink link, Func<byte, bool>? canRead = null)
{
    internal readonly record struct Work(byte Address, Command Command, ControlRequest? Control = null);

    public TxQueue Controls { get; } = new();
    private readonly PeriodicQueue? _status = link.Type == LinkType.RS485 ? new(3000) : null;
    private readonly PeriodicQueue _read = new(link.Format.PollMs);
    private bool _readNext;

    public int PendingStatus => _status?.Count ?? 0;
    public int PendingReads => _read.Count;

    public void RequestStatus(byte id) => _status?.Schedule(id, 0, force: true);

    public Work? TakeNext(long now)
    {
        foreach (byte id in link.Addresses)
        {
            bool? on = _status == null ? null : canRead?.Invoke(id);
            if (on != true) _status?.Schedule(id, now);
            if (on != false) _read.Schedule(id, now);
        }
        if (Controls.TryTake(out var request)) return new(request.Address, request.Command, request);
        // Alternate eligible requests, even when controls interrupt the polling cycle.
        if (_readNext || _status == null || _status.Count == 0)
        {
            while (_read.TryTake(now, out var readId))
            {
                if (_status != null && canRead != null && !canRead(readId)) continue;
                _readNext = false;
                return new(readId, Command.Read);
            }
        }
        if (_status != null && _status.TryTake(now, out var statusId))
        {
            _readNext = true;
            return new(statusId, Command.Status);
        }
        return null;
    }

    private sealed class PeriodicQueue(int intervalMs)
    {
        private volatile int _count;
        public int Count => _count;
        private readonly Queue<byte> _pending = new();
        private readonly Dictionary<byte, long> _due = new();

        public void Schedule(byte id, long now, bool force = false)
        {
            // A queued ID already covers a forced refresh after control.
            long due = _due.GetValueOrDefault(id);
            if (due == long.MaxValue || (!force && now < due)) return;
            _pending.Enqueue(id);
            _count = _pending.Count;
            _due[id] = long.MaxValue;
        }

        public bool TryTake(long now, out byte id)
        {
            if (!_pending.TryDequeue(out id)) return false;
            _count = _pending.Count;
            _due[id] = now + intervalMs;
            return true;
        }
    }
}
