using WinFormsApp1.Communication;
using WinFormsApp1.Communication.Protocol;
using WinFormsApp1.Logging;
using WinFormsApp1.Models;

namespace WinFormsApp1.Services;

internal record PendingMessages(QueueStatus Status, List<DeviceMessage> Messages);

// Session operations are serialized by the caller. Only the workers access the transports.
internal sealed class DeviceManager
{
    private sealed record Worker(DeviceLink Link, CancellationTokenSource Stop, Task Task);
    private readonly Dictionary<int, Worker> _workers = [];
    private readonly RxQueue _rx = new();
    private MonitoringService? _service;
    private bool _switching;

    public bool Running => _service != null;
    public string[] Targets => _workers.Values.SelectMany(w =>
        w.Link.Addresses.Select(id => $"{w.Link.Name}@{id}")).ToArray();

    public bool RemoveFinished()
    {
        if (_switching) return false;
        var finished = _workers.Values.Where(w => w.Task.IsCompleted).ToArray();
        foreach (var worker in finished)
        {
            if (worker.Task.Exception is { } error)
                AppLog.Tag("SYSTEM").Error(error, "통신 작업 종료 오류");
            worker.Stop.Dispose();
            _workers.Remove(worker.Link.Group);
        }
        if (_workers.Count == 0) _service = null;
        return finished.Length > 0;
    }

    // On a DB refresh retain only previously active devices. A user's explicit request
    // can extend the set, including after an earlier connection failure.
    public DeviceLink[] SelectLinks(DeviceLink[] configured, DeviceEntry? selection = null,
        bool connectAll = false, bool disconnect = false)
    {
        var result = new List<DeviceLink>();
        foreach (var link in configured)
        {
            if (link.Name == "COM?") continue;
            var old = _workers.TryGetValue(link.Group, out var worker) && !worker.Task.IsCompleted
                ? worker.Link : null;
            var ids = link.Addresses.Where(id =>
            {
                if (connectAll) return true;
                if (selection?.Link.Group == link.Group && selection.Id == id) return !disconnect;
                if (old == null) return false;
                return old.Addresses.Contains(id) ||
                    (old.Addresses.Length == 1 && link.Addresses.Length == 1 && old.Name != link.Name);
            }).ToArray();
            if (ids.Length > 0) result.Add(link with { Addresses = ids });
        }
        return result.ToArray();
    }

    public async Task<PendingMessages?> ConfigureAsync(DeviceLink[] links)
    {
        _switching = true;
        try
        {
            if (links.Length == 0) return await StopAsync();
            _service ??= new MonitoringService(_rx);
            var changed = _workers.Values.Where(w => w.Task.IsCompleted || !links.Any(l => l.SameAs(w.Link))).ToArray();
            var pending = await RetireAsync(changed);
            foreach (var link in links)
            {
                if (_workers.ContainsKey(link.Group) || link.Name == "COM?") continue;
                var stop = new CancellationTokenSource();
                _workers.Add(link.Group, new(link, stop, _service.RunLinkAsync(link, stop.Token)));
            }
            return pending;
        }
        finally { _switching = false; }
    }

    public (bool Accepted, string Notice) Send(string device, Command command) =>
        _switching || _service == null
            ? (false, "통신 설정 변경 중 · 명령 미전송")
            : _service.Send(device, command);

    public QueueStatus Drain(Action<DeviceMessage> consume) => _rx.Drain(64, consume) with { Tx = _service?.GetTxStatus() ?? default };

    public Task<PendingMessages?> StopAsync()
    {
        _service = null;
        return RetireAsync(_workers.Values.ToArray());
    }

    private async Task<PendingMessages?> RetireAsync(Worker[] workers)
    {
        if (workers.Length == 0) return null;
        await Task.WhenAll(workers.Select(w => w.Stop.CancelAsync()));
        foreach (var worker in workers)
        {
            try { await worker.Task; }
            catch (Exception e) { AppLog.Tag("SYSTEM").Error(e, "통신 작업 종료 오류"); }
            worker.Stop.Dispose();
            _workers.Remove(worker.Link.Group);
        }
        var messages = new List<DeviceMessage>();
        var status = _rx.Drain(int.MaxValue, messages.Add);
        return new(status, messages);
    }
}
