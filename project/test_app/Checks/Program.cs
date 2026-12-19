using System.Diagnostics;
using Microsoft.Data.Sqlite;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Serilog;
using WinFormsApp1.Communication;
using WinFormsApp1.Communication.Protocol;
using WinFormsApp1.Features.Main;
using WinFormsApp1.Logging;
using WinFormsApp1.Models;
using WinFormsApp1.Services;
using WinFormsApp1.Repositories;

internal static class Program
{
    private sealed class Bus(Func<byte[], byte[]?>? respond = null) : ITransport
    {
        public List<byte> Requests { get; } = new();
        private readonly System.Threading.Channels.Channel<byte[]> _responses = System.Threading.Channels.Channel.CreateUnbounded<byte[]>();
        public Task OpenAsync(CancellationToken token) => Task.CompletedTask;
        public void Dispose() { }
        public ValueTask WriteAsync(byte[] bytes, CancellationToken token)
        {
            if (respond != null)
            {
                if (respond(bytes) is { } answer) _responses.Writer.TryWrite(answer);
                return ValueTask.CompletedTask;
            }
            Require(bytes[5] == 1 && bytes[3] != 0 && _responses.Reader.Count == 0, "STATUS request");
            byte id = bytes[2];
            Requests.Add(id);
            var response = WireFormat.Default.Encode(id, bytes[3], 129, id == 1 ? (byte)0 : (byte)2, 0);
            if (Requests.Count == 3) response[^1] ^= 1;
            _responses.Writer.TryWrite(response);
            return ValueTask.CompletedTask;
        }
        public async ValueTask<int> ReadAsync(byte[] buffer, CancellationToken token)
        {
            var data = await _responses.Reader.ReadAsync(token);
            data.CopyTo(buffer, 0);
            return data.Length;
        }
    }

    private static async Task CheckBus()
    {
        using var bus = new Bus();
        var link = DeviceLink.Parse("RS485:COM9@1,2")[0] with
            { Format = WireFormat.Default with { PollMs = 10000, TimeoutMs = 100 } };
        var rx = new RxQueue();
        using var stop = new CancellationTokenSource(4000);
        try
        {
            await new MonitoringService(rx).PollAsync(link,
                new ProtocolClient(bus, "RS485#0", link.Format, pollStatus: true), stop.Token);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        var messages = new List<DeviceMessage>();
        rx.Drain(20, messages.Add);
        Require(bus.Requests.SequenceEqual(new byte[] { 1, 2, 1, 2 }) && messages.Count == 4 &&
            messages[0].State == DeviceState.STOP && messages[1].State == DeviceState.ERROR &&
            messages[2].ExpiresAt == messages[0].ExpiresAt && messages[3].ExpiresAt > messages[1].ExpiresAt,
            "RS485 polling, CRC rejection and independent expiry");
        Console.WriteLine("PASS RS485 polling and per-device expiry");
    }

    private static async Task CheckReadStatus()
    {
        var format = WireFormat.Default with { PollMs = 100, TimeoutMs = 100, HeartbeatTimeoutMs = 800 };
        var link = DeviceLink.Parse("RS485:COM9@1")[0] with { Format = format };
        int statuses = 0, reads = 0;
        var timer = Stopwatch.StartNew();
        using var bus = new Bus(request =>
        {
            byte seq = request[3];
            if (request[5] == format.StatusTx)
            {
                statuses++;
                Require(statuses == 1 || (statuses == 2 && reads == 34), "unexpected STATUS while ON");
                return format.Encode(1, seq, format.StatusRx, 1, 1);
            }
            Require(request[5] == format.ReadTx, "expected READ");
            reads++;
            if (reads == 34)
            {
                Require(timer.ElapsedMilliseconds >= 3000, "test must cross the STATUS period");
                return null;
            }
            var data = new byte[format.ReadLength];
            data[0] = (byte)(reads == 35 ? 2 : 1);
            data[1] = (byte)(reads == 35 ? 0 : 1);
            for (byte i = 0; i < 6; i++) data[2 + 5 * i] = (byte)(i + 1);
            return format.Encode(1, seq, format.ReadRx, data);
        });
        var rx = new RxQueue();
        using var stop = new CancellationTokenSource(4600);
        try
        {
            await new MonitoringService(rx).PollAsync(link,
                new ProtocolClient(bus, "RS485#0", format, pollStatus: true), stop.Token);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        var messages = new List<DeviceMessage>();
        rx.Drain(100, messages.Add);
        Require(statuses == 2 && reads == 35 && messages.Count(m => m.Reading != null) == 33 &&
            messages.Last() is { State: DeviceState.ERROR, Reading: null }, "READ recovery and ERROR");
        Console.WriteLine("PASS RS485 READ refresh, no periodic STATUS while ON, timeout recovery and ERROR");
    }

    private static void Require(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException(reason);
    }

    [STAThread]
    private static async Task Main(string[] args)
    {
        if (args.Contains("--probe-rx"))
        {
            await ProbeRxDelay();
            return;
        }
        string directory = Path.Combine(AppContext.BaseDirectory, "test-logs", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string FileFor(int offset) => Path.Combine(directory, DateTime.Today.AddDays(offset).ToString("yyyy-MM-dd") + ".log");
        File.WriteAllText(FileFor(-30), "old");
        File.WriteAllText(FileFor(-29), "keep");
        Log.Logger = AppLog.Create(directory);
        try
        {
            AppLog.Tag("SYSTEM").Information("테스트 시작");
            AppLog.Tag("RS485").Error(new IOException("Port COM73."), "포트 오류 {Device}", "COM73@1");
            AppLog.Tag("TX").ForContext("FrameHex", "AA550101000185E1").ForContext("CrcValid", true)
                .ForContext("Address", 1).ForContext("Sequence", 1).ForContext("Kind", 1)
                .Debug("{Link} test", "COM73");
            Require(File.Exists(FileFor(-29)) && !File.Exists(FileFor(-30)), "retention");
            CheckSettings(directory);
            CheckView(directory);
            SynchronizationContext.SetSynchronizationContext(null);
            await CheckQueue();
            CheckTxQueue();
            CheckScheduler();
            await CheckNoRetry();
            await LiveSettingsCheck.Run(directory);
            await CheckDevices();
            await CheckBus();
            await CheckReadStatus();
        }
        finally { Log.CloseAndFlush(); }

        using var db = new SqliteConnection($"Data Source={Path.Combine(directory, "history.db")};Mode=ReadOnly");
        db.Open();
        long Count(string sql)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = sql;
            return (long)cmd.ExecuteScalar()!;
        }
        Require(Count("SELECT count(*) FROM app_logs WHERE tag='SYSTEM' AND message='테스트 시작'") == 1, "SQL system");
        Require(Count("SELECT count(*) FROM app_logs WHERE tag='QUEUE' AND level='Error'") > 0, "SQL queue");
        Require(Count("SELECT count(DISTINCT link) FROM protocol_frames WHERE direction='HB' AND data_kind=129 AND sequence=0") == 3, "SQL heartbeat");
        Require(Count("SELECT count(*) FROM protocol_frames WHERE direction='TX' AND data_kind=33 AND address=9 AND sequence=1") == 1, "SQL changed offsets");
        Require(Count("SELECT count(*) FROM protocol_frames WHERE direction='RX' AND crc_valid=0") > 0, "SQL CRC");
        Require(Count("SELECT count(*) FROM protocol_frames WHERE direction='TX' AND data_kind=2 AND length(frame)=9") > 0, "SQL start");
        Require(Count("SELECT count(*) FROM protocol_frames WHERE direction='RX' AND data_kind=131 AND length(frame)=40 AND crc_valid=1") > 0, "SQL read");
        Console.WriteLine("PASS SQLite application events, both links, TX/RX, heartbeat, CRC and exit flush");

        var text = File.ReadAllText(FileFor(0));
        Require(!text.Contains("COM73") &&
            Count("SELECT count(*) FROM app_logs WHERE message LIKE '%COM73%' OR exception LIKE '%COM73%'") == 0 &&
            Count("SELECT count(*) FROM protocol_frames WHERE link LIKE '%COM73%'") == 0 &&
            Count("SELECT count(*) FROM protocol_frames WHERE link='SERIAL'") == 1, "COM number persisted");
        Console.WriteLine("PASS no local COM number in text, exception or packet storage");
        Require(Regex.IsMatch(text, @"^\[\d\d:\d\d:\d\d\.\d{3}\] \[INF\] \[SYSTEM\] 테스트 시작"), "format");
        foreach (var part in new[] { "[WRN] [QUEUE]", "[ERR] [QUEUE]", "[INF] [QUEUE]", "[WRN] [PART2]" })
            Require(text.Contains(part), part);
        Console.WriteLine("PASS log format, retention, queue alerts and device logs: " + directory);
    }

    // Diagnostic only: future scheduling policies may allow TX while RX is full.
    private static async Task CheckNoRetry()
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        string endpoint = server.LocalEndpoint.ToString()!;
        server.Stop();
        var rx = new RxQueue();
        var service = new MonitoringService(rx);
        using var timeout = new CancellationTokenSource(9000);
        await service.RunAsync(DeviceLink.Parse(endpoint), timeout.Token).WaitAsync(TimeSpan.FromSeconds(5));
        var messages = new List<DeviceMessage>();
        rx.Drain(10, messages.Add);
        Require(messages.Count == 2 && messages.Last().Status.StartsWith("연결 실패"), "single connection failure");
        var manager = new DeviceManager();
        var bus = DeviceLink.Parse("RS485:COM9@1,2")[0];
        Require(manager.SelectLinks([bus], new(bus, 2)).Single().Addresses.SequenceEqual(new byte[] { 2 }), "bus selection");
        Console.WriteLine("PASS no retry after failure and selected bus address");
    }

    private static async Task ProbeRxDelay()
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var rx = new RxQueue(2);
        var service = new MonitoringService(rx);
        using var stop = new CancellationTokenSource(6000);
        var session = service.RunAsync(DeviceLink.Parse(server.LocalEndpoint.ToString()!), stop.Token);
        try
        {
            using var peer = await server.AcceptTcpClientAsync(stop.Token);
            while (rx.Drain(0, _ => { }).Count < 2) await Task.Delay(10, stop.Token);
            var result = service.Send($"{server.LocalEndpoint}@1", Command.ClearError);
            Require(result.Accepted, result.Notice);
            var frame = new byte[8];
            var stream = peer.GetStream();
            await stream.ReadExactlyAsync(frame, stop.Token);
            Require(frame[5] == 0x12, "unexpected command");
            Require(service.Send($"{server.LocalEndpoint}@1", Command.Stop).Accepted, "second TX");
            Require(service.GetTxStatus() is { Controls: 1, InFlight: 1 }, "TX queue vs in-flight");
            var codec = WireFormat.Default;
            await stream.WriteAsync(codec.Encode(2, frame[3], 0x92), stop.Token);
            await Task.Delay(80, stop.Token);
            Require(!stream.DataAvailable, "wrong address released TX");
            await stream.WriteAsync(codec.Encode(1, frame[3], 0x92), stop.Token);
            await stream.ReadExactlyAsync(frame, stop.Token).AsTask().WaitAsync(TimeSpan.FromMilliseconds(650));
            Require(frame[5] == 4, "second TX blocked by UI");
            await stream.WriteAsync(codec.Encode(1, frame[3], 0x84), stop.Token);
            Console.WriteLine("PASS RX full, wrong address ignored, ACK released next TX before drain");
        }
        finally { stop.Cancel(); await session; }
    }

    private static void CheckSettings(string directory)
    {
        var settings = new CommunicationSettings(directory);
        var links = DeviceLink.Parse("TCP:192.168.1.20:9000@3; RS232:COM4:115200@7; RS485:COM6:19200@1,2; RS485:COM7:19200@1");
        settings.Save(links);
        string actual = new CommunicationSettings(directory).Load()!;
        Require(actual == "TCP:192.168.1.20:9000@3; RS232:COM4:115200@7; RS485:COM6:19200@1,2; RS485:COM7:19200@1", actual);
        try { DeviceLink.Parse("RS232:COM?:9600@1"); throw new Exception("COM placeholder accepted"); }
        catch (FormatException) { }
        settings.Save(DeviceLink.Parse(actual, allowUnassigned: true));
        Require(settings.Load() == actual, "restore COM numbers");
        Require(DeviceLink.Parse("COM5@1,2").Single().BaudRate == 9600, "default rate");
        Require(DeviceLink.Parse("RS232:COM8:115200@7").Single().BaudRate == 115200, "port rate");
        string siteA = Path.Combine(directory, "catalog-test");
        string siteB = Path.Combine(directory, "other-site");
        Directory.CreateDirectory(siteB);
        var other = new CommunicationSettings(siteA);
        var defaults = other.ReadDefaults();
        Require(defaults.Length == 9, "templates");
        using (var db = new SqliteConnection($"Data Source={Path.Combine(siteA, "device_catalog.db")};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "INSERT INTO device_templates VALUES ('MODEL-A','공용 장비 A','TCP',9600)";
            cmd.ExecuteNonQuery();
        }
        var first = DeviceLink.Parse("TCP:127.0.0.1:9000@1")[0];
        first.Templates[1] = ("MODEL-A", "공용 장비 A");
        var second = DeviceLink.Parse("TCP:127.0.0.2:9001@2")[0];
        second.Templates[2] = first.Templates[1];
        var entries = DeviceCatalog.Change([first], null, second);
        other.Save([entries[0], entries[1] with { Group = 1 }]);
        var loaded = other.Read().Links;
        Require(loaded.Length == 2 && loaded[1].Name == "127.0.0.2:9001" &&
            loaded[0].Template(1) == loaded[1].Template(2), "separate registrations");
        var bus = DeviceLink.Parse("RS485:COM6:9600@1,2")[0];
        Require(DeviceCatalog.AllocateId([bus], null, "COM6") == 3 &&
            DeviceCatalog.AllocateId([bus], new(bus, 2), "COM6") == 2 &&
            DeviceCatalog.AllocateId([bus], null, "COM7") == 1, "automatic ID");
        var fullBus = bus with { Addresses = Enumerable.Range(1, 247).Select(i => (byte)i).ToArray() };
        try { DeviceCatalog.AllocateId([fullBus], null, "COM6"); throw new Exception("full bus accepted"); }
        catch (FormatException) { }
        var changed = DeviceCatalog.Change([bus], new(bus, 1), DeviceLink.Parse("RS485:COM6:9600@3")[0]);
        Require(changed.Single().Addresses.SequenceEqual(new byte[] {3, 2}), "edit bus");
        Require(DeviceCatalog.Change(changed, new(changed[0], 3), null).Single().Addresses.Single() == 2, "delete one");
        File.Copy(Path.Combine(siteA, "device_catalog.db"), Path.Combine(siteB, "device_catalog.db"));
        var remote = new CommunicationSettings(siteB);
        Require(remote.ReadDefaults().Any(d => d.Code == "MODEL-A") && remote.Read().Links.Length == 0,
            "shared catalog must exclude registrations");
        remote.Save([second]);
        Require(other.Read().Links.Length == 2 && remote.Read().Links.Single().Template(2) == "MODEL-A", "site isolation");
        remote.Save([]);
        Require(remote.Read().Links.Length == 0 && remote.ReadDefaults().Length == 10, "delete last registration");
        Console.WriteLine("PASS common catalog, independent site registrations and deletion");
        using var dialog = new DeviceDialog(other.ReadDefaults(), loaded, new(loaded[1], 2));
        Require(dialog.Controls[0].Controls.OfType<TextBox>().Single().Text == "127.0.0.2", "load dialog");
        using var add = new DeviceDialog(defaults, [bus], null) { Opacity = 0, ShowInTaskbar = false };
        add.Show();
        var panel = (TableLayoutPanel)add.Controls[0];
        var mode = (ComboBox)panel.GetControlFromPosition(1, 0)!;
        Require(mode.Items[0]?.ToString() == "기본장비 Type 1 TCP/IP" &&
            mode.Items[1]?.ToString() == "기본장비 Type 2 TCP/IP" &&
            mode.Items[2]?.ToString() == "기본장비 Type 3 TCP/IP", "template names");
        foreach (int index in new[] { 0, 3, 6, 0 })
        {
            mode.SelectedIndex = index;
            for (int r = 2; r < 6; r++)
            {
                bool visible = (index == 0) == (r < 4);
                Require(panel.GetControlFromPosition(0, r)!.Visible == visible &&
                    panel.GetControlFromPosition(1, r)!.Visible == visible &&
                    (panel.GetRowHeights()[r] > 0) == visible, "transport visibility");
            }
            if (index == 6)
            {
                panel.GetControlFromPosition(1, 4)!.Text = "COM6";
                Require(panel.GetControlFromPosition(1, 1)!.Text == "3 (자동)", "ID preview");
            }
        }
        add.Close();
        Console.WriteLine("PASS transport visibility and automatic ID");
        Console.WriteLine("PASS TCP IP/port, RS232 and grouped RS485 settings with COM numbers");
    }

    private static void CheckView(string directory)
    {
        using var form = new MainForm();
        form.InitializeMonitor(directory);
        Require(form.Text == "모니터링 ex", "application title");
        Require(form.Controls[0].Controls.OfType<ListView>().Single().Items[1].SubItems[5].Text == "COM4", "restore");
        IMainView view = form;
        var grid = form.Controls[0].Controls.OfType<DataGridView>().Single();
        Require(grid.Rows.Count == 10 && grid.Rows[0].Cells[2].Value?.ToString() == "미연결" &&
            grid.Rows[1].Cells[4].Value?.ToString() == "파트 2", "restore offline parts");
        view.SetEndpoints([]);
        Require(grid.Rows.Count == 0, "delete offline devices");
        view.SetEndpoints(DeviceLink.Parse("RS485:COM8:9600@1,2"));
        Require(grid.Rows.Count == 4 && grid.Rows[2].Cells[0].Value?.ToString() == "COM8@2" &&
            grid.Rows[2].Cells[3].Value?.ToString() == "-", "add offline devices");
        var mixed = new CommunicationSettings(Path.Combine(directory, "mixed"));
        var bus = DeviceLink.Parse("RS485:COM8:9600@1,2,3")[0];
        bus.Templates[1] = ("RS485-1", "single");
        bus.Templates[3] = ("RS485-3", "triple");
        mixed.Save([bus]);
        var link = mixed.Read().Links.Single();
        view.SetEndpoints([link]);
        Require(grid.Rows.Count == 6 && grid.Rows[1].Cells[0].Value?.ToString() == "COM8@2" &&
            grid.Rows[5].Cells[4].Value?.ToString() == "파트 3", "mixed part rows");
        foreach (byte id in link.Addresses)
        {
            var format = link.ReadFormat(id);
            var payload = new byte[2 + id * 15];
            payload[0] = payload[1] = 1;
            for (byte channel = 1; channel <= id * 3; channel++)
            {
                payload[2 + (channel - 1) * 5] = channel;
                payload[3 + (channel - 1) * 5] = (byte)(channel % 3 == 1 ? 1 : channel);
            }
            var reading = format.Parse(payload);
            Require(reading.Parts.Length == id, "mixed part decoding");
            view.Display(new($"COM8@{id}", DateTime.Now, "ON", reading, State: DeviceState.ON));
        }
        Require(grid.Rows.Count == 6 && grid.Rows[5].Cells[7].Value?.ToString() == "00:00:09", "third part measurement");
        Console.WriteLine("PASS 1/2/3 parts on shared bus, offline rows and decoded readings");
        form.Opacity = 0;
        form.ShowInTaskbar = false;
        form.Show();
        var list = form.Controls[0].Controls.OfType<ListView>().Single();
        var target = form.Controls[0].Controls.OfType<FlowLayoutPanel>()
            .SelectMany(panel => panel.Controls.OfType<ComboBox>()).Single();
        var commands = target.Parent!.Controls.OfType<Button>().ToArray();
        list.Items[1].Selected = true;
        Require((string?)target.SelectedItem == "COM8@2" && commands.All(b => !b.Visible), "offline selection");
        view.SetRunning(true);
        view.SetTargets(["COM8@2"]);
        view.Display(new("COM8@2", DateTime.Now, "ON", State: DeviceState.ON));
        Require(commands.Length == 3 && commands.All(b => b.Visible), "online controls");
        list.Items[0].Selected = true;
        Require((string?)target.SelectedItem == "COM8@1" && commands.All(b => !b.Visible), "offline controls");
        list.Items[1].Selected = true;
        view.Display(new("COM8@2", DateTime.Now, "연결 실패", Connection: ConnectionState.Disconnected));
        Require(commands.All(b => !b.Visible), "failure controls");
        view.SetTargets([]);
        view.SetRunning(false);
        form.Hide();
        Console.WriteLine("PASS selected target sync and disconnected button visibility");
        view.SetEndpoints(DeviceLink.Parse("RS232:COM9:9600@1"));
        Require(grid.Rows.Count == 2 && grid.Rows[0].Cells[0].Value?.ToString() == "COM9@1", "edit offline device");
        Console.WriteLine("PASS offline status rows on restore, add, edit and delete");
        view.SetRunning(true);
        view.Display(new("COM9@1", DateTime.Now, "ON", new(
            new(PartState.ON, 36.5m, 45296), new(PartState.ERROR, 82m, 8100)), State: DeviceState.ON, ExpiresAt: Environment.TickCount64 + 15000));
        view.DisplayQueue(new(5, 5, Pressure.Full, 1, 1, new(2, 1, 3, 1)));
        Require(form.Controls[0].Controls.OfType<Label>().Any(l => l.Text.Contains("RX 큐 5/5") &&
            l.Text.Contains("TX 큐 6") && l.Text.Contains("송수신 중 1")), "RX/TX counters");
        Require(form.Controls[0].Controls.OfType<Label>().Any(l => l.Text.Contains("포화")), "queue label");
        Require(form.Controls[0].Controls.OfType<DataGridView>().Single().Rows.Count == 2, "device rows");
        var row = form.Controls[0].Controls.OfType<DataGridView>().Single().Rows[0];
        Require(row.Cells[3].Value?.ToString() == "ON", "valid status");
        const string mismatch = "Read 응답 길이 불일치";
        view.Display(new("COM9@1", DateTime.Now, mismatch, State: DeviceState.ON,
            ExpiresAt: Environment.TickCount64 + 15000));
        Require(row.Cells[3].Value?.ToString() == "ON" && row.Cells[8].Value?.ToString() == mismatch &&
            row.Cells[6].Value?.ToString() == "-", "READ error keeps last status visible");
        view.Display(new("COM9@1", DateTime.Now, "하트비트 대기"));
        Require(row.Cells[2].Value?.ToString() == "연결됨" && row.Cells[3].Value?.ToString() == "-", "unknown status");
        view.SetRunning(false);
        Require(row.Cells[2].Value?.ToString() == "연결 해제" && row.Cells[3].Value?.ToString() == "-", "disconnected");
        Console.WriteLine("PASS WinForms rows, independent connection and pressure notice");
    }

    private static async Task CheckQueue()
    {
        var queue = new RxQueue(5);
        DeviceMessage Sample(int i) => new("test", DateTime.Now, i.ToString());
        for (int i = 0; i < 5; i++) await queue.PublishAsync(Sample(i), default);
        var blocked = queue.PublishAsync(Sample(5), default);
        Require(!blocked.IsCompleted, "must block");
        var items = new List<string>();
        var full = queue.Drain(3, m => items.Add(m.Status));
        Require(full is { Peak: Pressure.Full, FullCount: 1, Waiting: 1 }, "pressure");
        await blocked.WaitAsync(TimeSpan.FromSeconds(2));
        queue.Drain(10, m => items.Add(m.Status));
        Require(string.Join(",", items) == "0,1,2,3,4,5", "FIFO");

        using var timeout = new CancellationTokenSource(10000);
        var producers = Enumerable.Range(0, 8).Select(id => Task.Run(async () =>
        {
            for (int j = 0; j < 100; j++) await queue.PublishAsync(Sample(id * 100 + j), timeout.Token);
        })).ToArray();
        var observed = new HashSet<string>();
        while (observed.Count < 800)
        {
            timeout.Token.ThrowIfCancellationRequested();
            queue.Drain(5, m => Require(observed.Add(m.Status), "duplicate"));
            await Task.Yield();
        }
        await Task.WhenAll(producers);
        for (int i = 0; i < 5; i++) await queue.PublishAsync(Sample(i), default);
        var pending = queue.PublishAsync(Sample(6), timeout.Token);
        timeout.Cancel();
        try { await pending; throw new Exception("expected cancellation"); }
        catch (OperationCanceledException) { }
        Require(queue.Drain(10, _ => { }).Waiting == 0, "waiting count");
        Console.WriteLine("PASS FIFO, saturation, cancellation and 800/800 concurrent messages");
    }

    private static void CheckScheduler()
    {
        var scheduler = new TxScheduler(DeviceLink.Parse("RS485:COM9@1,2")[0]);
        void Expect(long now, Command command, byte id)
        {
            var item = scheduler.TakeNext(now);
            Require(item?.Command == command && item?.Address == id, $"Expected {command}@{id}, got {item}");
        }

        Expect(100, Command.Status, 1);
        scheduler.Controls.Submit(new("dev2", 2, Command.Start));
        scheduler.Controls.Submit(new("dev1", 1, Command.Stop));
        Expect(101, Command.Start, 2);
        scheduler.RequestStatus(2);
        Expect(102, Command.Stop, 1);
        scheduler.RequestStatus(1);
        Expect(103, Command.Read, 1);
        Expect(104, Command.Status, 2);
        Expect(105, Command.Read, 2);
        Expect(106, Command.Status, 1);
        Expect(7100, Command.Read, 1);
        Expect(7100, Command.Status, 1);
        Expect(7100, Command.Read, 2);
        Expect(7100, Command.Status, 2);
        Require(scheduler.TakeNext(7100) == null, "duplicate periodic work");
        scheduler = new TxScheduler(DeviceLink.Parse("RS485:COM9@1,2,3,4")[0], id => id == 1);
        Expect(0, Command.Status, 2);
        Expect(0, Command.Read, 1);
        for (int i = 1; i <= 8; i++)
        {
            Expect(i * 1000, Command.Status, (byte)(i % 3 + 2));
            Expect(i * 1000, Command.Read, 1);
        }
        var tcp = new TxScheduler(DeviceLink.Parse("127.0.0.1:9000")[0]);
        tcp.RequestStatus(1);
        Require(tcp.TakeNext(100)?.Command == Command.Read && tcp.TakeNext(101) == null, "TCP heartbeat only");
        Console.WriteLine("PASS control FIFO, alternating STATUS/READ, offline IDs, deduplication and TCP");
    }

    private static void CheckTxQueue()
    {
        var tx = new TxQueue();
        for (byte i = 1; i <= TxQueue.Capacity; i++)
            Require(tx.Submit(new("test", i, Command.Stop)).Accepted, "TX admission");
        Require(!tx.Submit(new("test", 1, Command.Start)).Accepted, "TX overflow");
        tx.Close();
        for (byte i = 1; i <= TxQueue.Capacity; i++)
            Require(tx.TryTake(out var entry) && entry.Address == i, "TX order");
        Require(!tx.Submit(new("test", 1, Command.Start)).Accepted, "closed queue");
        Console.WriteLine("PASS TX FIFO, explicit overflow rejection and close");
    }

    private static async Task CheckDevices()
    {
        Require(DeviceLink.Parse("COM10@1,2").Single().Addresses.SequenceEqual(new byte[] {1,2}), "bus");
        var children = new List<Process>();
        string exe = Path.GetFullPath("../../simulator/bin/Release/exSimulator.exe");
        try
        {
            var endpoints = new List<string>();
            var simulator = Process.Start(new ProcessStartInfo(exe)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8
            })!;
            children.Add(simulator);
            using var startup = new CancellationTokenSource(5000);
            for (int i = 0; i < 2; i++)
            {
                simulator.StandardInput.WriteLine("112");
                while (await simulator.StandardOutput.ReadLineAsync(startup.Token) is string line)
                {
                    var match = Regex.Match(line, @"장비 활성화 \| TCP/IP (127\.0\.0\.1:\d+)");
                    if (!match.Success) continue;
                    endpoints.Add(match.Groups[1].Value + "@1");
                    break;
                }
                Require(endpoints.Count == i + 1, "simulator startup");
            }
            _ = simulator.StandardOutput.ReadToEndAsync();
            var queue = new RxQueue();
            using var stop = new CancellationTokenSource(90000);
            var service = new MonitoringService(queue);
            var work = service.RunAsync(DeviceLink.Parse(string.Join(";", endpoints)), stop.Token);
            try
            {
                var idle = new HashSet<string>();
                while (idle.Count < 2)
                {
                    await Task.Delay(30, stop.Token);
                    queue.Drain(32, m =>
                    {
                        if (m.State == null) return;
                        Require(m.State == DeviceState.STOP && m.Reading == null, "automatic START");
                        idle.Add(m.Device);
                    });
                }
                async Task Until(Func<DeviceMessage, bool> predicate)
                {
                    bool done = false;
                    while (!done)
                    {
                        await Task.Delay(20, stop.Token);
                        queue.Drain(32, m =>
                        {
                            if (m.Device == endpoints[1])
                            {
                                Require(m.State is null or DeviceState.STOP && m.Control == null,
                                    "unselected device was changed");
                            }
                            else if (predicate(m)) done = true;
                        });
                    }
                }
                async Task Send(Command action, bool expected = true)
                {
                    Require(service.Send(endpoints[0], action).Accepted, "TX rejected");
                    await Until(m =>
                    {
                        if (m.Control == null) return false;
                        Require(m.Control.Success == expected, m.Status);
                        return true;
                    });
                }
                await Send(Command.Start);
                await Until(m => m.Reading?.Parts is [
                    { State: PartState.ON, Temperature: > 22m and < 55m, Seconds: >= 45296 },
                    { State: PartState.ON, Temperature: > 55m and <= 82m, Seconds: >= 8100 }]);
                long lastBeat = 0;
                await Until(m => (lastBeat = m.ExpiresAt - 15000 ?? 0) > 0);
                simulator.StandardInput.WriteLine("2\n1\n7");
                await Until(m => m.State == null && m.Connection == ConnectionState.Connected && m.Status.Contains("하트비트"));
                long elapsed = Environment.TickCount64 - lastBeat;
                Require(elapsed is >= 15000 and < 16500, "heartbeat expiry: " + elapsed);
                Console.WriteLine($"PASS heartbeat expiry {elapsed}ms");
                simulator.StandardInput.WriteLine("2\n1\n7");
                await Until(m => m.State == DeviceState.ON);
                simulator.StandardInput.WriteLine("2\n1\n5");
                await Until(m => m.Status.Contains("시간 초과"));
                await Until(m => m.State == DeviceState.ON);
                simulator.StandardInput.WriteLine("2\n1\n1\n2");
                await Until(m => m.Reading?.Parts[1].State == PartState.ERROR);
                await Send(Command.Start, false);
                await Send(Command.ClearError);
                await Until(m => m.Reading is { Parts: [{ State: PartState.ON }, { State: PartState.OFF }] });
                await Send(Command.Start);
                await Until(m => m.Reading is { Parts: [{ State: PartState.ON }, { State: PartState.ON }] });
                await Send(Command.Stop);
                await Until(m => m.State == DeviceState.STOP);
                await Until(m => m.State == DeviceState.STOP);
                simulator.StandardInput.WriteLine("2\n1\n2");
                await Until(m => m.State == DeviceState.ERROR);
                await Send(Command.ClearError);
                await Until(m => m.State == DeviceState.STOP);
                await Send(Command.Start);
                await Until(m => m.State == DeviceState.ON);
                Console.WriteLine("PASS manual TX start/stop, selected address, heartbeat loss and recovery");
            }
            finally
            {
                stop.Cancel();
                await work.WaitAsync(TimeSpan.FromSeconds(5));
            }
            // Probe the simulator directly after disconnect. No implicit STOP should have been sent.
            using var reconnect = new TcpTransport(DeviceLink.Parse(endpoints[0]).Single().Tcp!);
            using var timeout = new CancellationTokenSource(3000);
            await reconnect.OpenAsync(timeout.Token);
            var probeClient = new ProtocolClient(reconnect, endpoints[0]);
            await probeClient.RunAsync(async ct =>
                Require(await probeClient.ExchangeAsync(1, Command.Status, ct) is [1, 1], "implicit STOP"), timeout.Token);
            Console.WriteLine("PASS two TCP devices, CRC rejection, timeout, STATUS recovery and shutdown");
        }
        finally
        {
            foreach (var child in children)
            {
                if (!child.HasExited)
                {
                    child.StandardInput.WriteLine("4");
                    if (!child.WaitForExit(2000)) child.Kill();
                }
                child.Dispose();
            }
        }
    }
}
