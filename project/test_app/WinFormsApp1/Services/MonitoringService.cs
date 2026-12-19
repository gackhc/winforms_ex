using System.Collections.Concurrent;
using System.Net.Sockets;
using WinFormsApp1.Communication;
using WinFormsApp1.Communication.Protocol;
using WinFormsApp1.Logging;
using WinFormsApp1.Models;

namespace WinFormsApp1.Services;

internal sealed class MonitoringService(RxQueue rx)
{
    private readonly ConcurrentDictionary<string, (byte Address, TxScheduler Scheduler, ProtocolClient Client)> _routes = new();

    public (bool Accepted, string Notice) Send(string device, Command command)
    {
        if (command is not (Command.Start or Command.Stop or Command.ClearError))
            throw new ArgumentOutOfRangeException(nameof(command));
        if (!_routes.TryGetValue(device, out var route))
            return (false, $"{device} · 연결되지 않아 명령을 보내지 않았습니다.");
        return route.Scheduler.Controls.Submit(new(device, route.Address, command));
    }

    public TxStatus GetTxStatus()
    {
        int controls = 0, status = 0, reads = 0, active = 0;
        foreach (var route in _routes.Values.DistinctBy(r => r.Scheduler))
        {
            controls += route.Scheduler.Controls.Count;
            status += route.Scheduler.PendingStatus;
            reads += route.Scheduler.PendingReads;
            if (route.Client.InFlight) active++;
        }
        return new(controls, status, reads, active);
    }

    public Task RunAsync(IEnumerable<DeviceLink> links, CancellationToken token) =>
        Task.WhenAll(links.Select(link => RunLinkAsync(link, token)));

    internal Task RunLinkAsync(DeviceLink link, CancellationToken token) =>
        Task.Run(() => MonitorAsync(link, link.Group, token));

    private async Task MonitorAsync(DeviceLink link, int group, CancellationToken token)
    {
        string logLink = link.Tcp == null ? $"{link.Type}#{group}" : link.Name;
        var tag = AppLog.Tag(link.Type.ToString());
        try
        {
            bool opened = false;
            try
            {
                foreach (var id in link.Addresses)
                    await rx.PublishAsync(new($"{link.Name}@{id}", DateTime.Now, "연결 중",
                        Connection: ConnectionState.Connecting), token);
                using ITransport transport = link.Tcp is null
                    ? new SerialTransport(link) : new TcpTransport(link.Tcp);
                using (var connect = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    connect.CancelAfter(3000);
                    try { await transport.OpenAsync(connect.Token); }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested)
                    {
                        throw new TimeoutException("연결 시간 초과");
                    }
                }
                opened = true;
                tag.Information("{Link} 연결 성공", logLink);
                await PollAsync(link, new ProtocolClient(transport, logLink, link.Format, link.Type == LinkType.RS485), token);
            }
            catch (Exception e) when (e is IOException or SocketException or TimeoutException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
            {
                if (token.IsCancellationRequested) return;
                string reason = opened ? "연결 끊김" : "연결 실패";
                tag.Error("{Link} {Status} · {Reason}", logLink, reason, e.Message);
                foreach (var id in link.Addresses)
                    await rx.PublishAsync(new($"{link.Name}@{id}", DateTime.Now, reason + " · " + e.Message, Connection: ConnectionState.Disconnected), token);

            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { tag.Information("{Link} 수집 종료", logLink); }
    }

    internal Task PollAsync(DeviceLink link, ProtocolClient client, CancellationToken token) =>
        client.RunAsync(ct => TransmitAsync(link, client, ct), token);

    private async Task TransmitAsync(DeviceLink link, ProtocolClient client, CancellationToken token)
    {
        bool rs485 = link.Type == LinkType.RS485;
        string waiting = rs485 ? "STATUS 응답 대기" : "하트비트 대기";
        var recovering = new HashSet<byte>();
        var scheduler = new TxScheduler(link, id => !recovering.Contains(id) && client.Latest(id)?.State == DeviceState.ON);
        var readFormats = link.Addresses.ToDictionary(id => id, link.ReadFormat);
        var previous = new Dictionary<byte, Reading>();
        var observed = new Dictionary<byte, DeviceState>();
        var log = AppLog.Tag("DEVICE");
        var tx = scheduler.Controls;
        foreach (byte id in link.Addresses) _routes[$"{link.Name}@{id}"] = (id, scheduler, client);
        try
        {
            while (!token.IsCancellationRequested)
            {
                var next = scheduler.TakeNext(Environment.TickCount64);
                if (next is not { } work)
                {
                    await Task.Delay(10, token);
                    continue;
                }
                byte id = work.Address;
                if (work.Control is { } pending)
                {
                    await ExecuteControlAsync(pending, client, token);
                    scheduler.RequestStatus(id);
                    continue;
                }

                string name = $"{link.Name}@{id}";
                DeviceMessage message;
                try
                {
                    Reading? reading = null;
                    if (work.Command == Command.Status)
                    {
                        try
                        {
                            await client.PollStatusAsync(id, token);
                            recovering.Remove(id);
                        }
                        catch (Exception e) when (e is TimeoutException or InvalidDataException or CommandRejectedException)
                        {
                            log.Warning("{Device} STATUS 조회 실패 · {Reason}", name, e.Message);
                        }
                    }
                    else if (client.Latest(id)?.State == DeviceState.ON)
                        reading = await client.PollReadAsync(id, readFormats[id], token);

                    if (client.Latest(id) is not { } beat)
                    {
                        previous.Remove(id);
                        if (observed.Remove(id)) log.Warning("{Device} 상태 수신 중단", name);
                        rx.PublishLive(new(name, DateTime.Now, waiting));
                        continue;
                    }
                    var state = beat.State;
                    if (!observed.TryGetValue(id, out var lastState) || lastState != state)
                    {
                        observed[id] = state;
                        if (state == DeviceState.ERROR) log.Error("{Device} 장비 ERROR", name);
                        else log.Information("{Device} 장비 {State}", name, state.ToString());
                    }
                    if (state != DeviceState.ON)
                    {
                        previous.Remove(id);
                        rx.PublishLive(new(name, DateTime.Now, state.ToString(), State: state, ExpiresAt: beat.Tick + link.Format.HeartbeatTimeoutMs));
                        continue;
                    }
                    if (reading == null)
                    {
                        previous.TryGetValue(id, out var current);
                        rx.PublishLive(new(name, DateTime.Now, state.ToString(), current,
                            State: state, ExpiresAt: beat.Tick + link.Format.HeartbeatTimeoutMs));
                        continue;
                    }
                    previous.TryGetValue(id, out var last);
                    for (int i = 0; i < reading.Parts.Length; i++)
                        LogChange(name, i + 1, last?.Parts[i], reading.Parts[i]);
                    previous[id] = reading;
                    message = new(name, DateTime.Now, state.ToString(),
                        reading, State: state, ExpiresAt: beat.Tick + link.Format.HeartbeatTimeoutMs);
                }
                catch (Exception e) when (e is TimeoutException or InvalidDataException or CommandRejectedException)
                {
                    log.Error("{Device} {Reason}", name, e.Message);
                    if (rs485)
                    {
                        previous.Remove(id);
                        recovering.Add(id);
                        scheduler.RequestStatus(id);
                    }
                    var confirmed = client.Latest(id);
                    message = new(name, DateTime.Now, e.Message, State: confirmed?.State,
                        ExpiresAt: confirmed?.Tick + link.Format.HeartbeatTimeoutMs);
                }
                rx.PublishLive(message);
            }
        }
        finally
        {
            tx.Close();
            foreach (byte id in link.Addresses) _routes.TryRemove($"{link.Name}@{id}", out _);
            while (tx.TryTake(out var pending))
                Report(pending, false, "연결 종료 · 미전송");
        }
    }

    private async Task ExecuteControlAsync(ControlRequest request, ProtocolClient client,
        CancellationToken token)
    {
        if (Environment.TickCount64 - request.Created >= 3000)
        {
            Report(request, false, "3초 대기 초과 · 미전송");
            return;
        }
        bool success = false;
        string detail = "응답 미확인 · 장비 상태 확인 필요";
        try
        {
            await client.ExchangeAsync(request.Address, request.Command, token);
            success = true;
            detail = "정상 응답";
        }
        catch (CommandRejectedException e) { detail = "거절 · " + e.Message; }
        catch (Exception e) when (e is TimeoutException or InvalidDataException)
        {
            detail = e.Message + " · 실행 여부 미확인";
        }
        finally
        {
            Report(request, success, detail);
        }
    }

    private void Report(ControlRequest request, bool success, string detail)
    {
        var result = new ControlResult(request.Label, success, detail);
        string text = $"{request.Device} · {result.Action} · {result.Detail}";
        var log = AppLog.Tag("CONTROL");
        if (success) log.Information("{Result}", text);
        else log.Warning("{Result}", text);
        rx.PublishLive(new(request.Device, DateTime.Now, text, Control: result));
    }

    private static void LogChange(string name, int number, PartData? before, PartData current)
    {
        var log = AppLog.Tag("PART" + number);
        if (before == null || before.State != current.State)
        {
            if (current.State is PartState.ERROR or null)
                log.Warning("{Device} 상태 {State}", name, current.State?.ToString() ?? "측정 불가");
            else log.Information("{Device} 상태 {State}", name, current.State.ToString());
        }
        if (current.Temperature == null && (before == null || before.Temperature != null))
            log.Warning("{Device} 온도 측정 불가", name);
    }
}
