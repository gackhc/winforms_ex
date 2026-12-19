using System.Net;
using System.Net.Sockets;
using Microsoft.Data.Sqlite;
using WinFormsApp1.Communication.Protocol;
using WinFormsApp1.Features.Main;
using WinFormsApp1.Models;
using WinFormsApp1.Repositories;
using WinFormsApp1.Services;

internal sealed class LiveSettingsCheck : IMainView
{
    private string? _error;
    private string[] _devices = [];
    private readonly List<DeviceMessage> _messages = [];
    public void Display(DeviceMessage value) => _messages.Add(value);
    public void ShowError(string value) => _error = value;
    public void SetTargets(string[] devices) => _devices = devices;
    public void SetEndpoints(WinFormsApp1.Communication.DeviceLink[] links) {}
    public void SetRunning(bool running) {}
    public void DisplayQueue(QueueStatus status) {}
    public void ShowControl(string text, bool success) { if (!success) throw new Exception(text); }

    public static async Task Run(string directory)
    {
        var store = new CommunicationSettings(directory);
        var view = new LiveSettingsCheck();
        var presenter = new MainPresenter(view, new ConfigurationService(store), new DeviceManager());
        presenter.LoadSettings();
        using var first = new TcpListener(IPAddress.Loopback, 0);
        using var second = new TcpListener(IPAddress.Loopback, 0);
        using var moved = new TcpListener(IPAddress.Loopback, 0);
        first.Start();
        second.Start();
        moved.Start();
        using var limit = new CancellationTokenSource(10000);
        using var editor = new SqliteConnection($"Data Source={Path.Combine(directory, "history.db")}");
        editor.Open();
        void Edit(string sql)
        {
            using var cmd = editor.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }

        await presenter.SaveDevicesAsync(presenter.Links,
            WinFormsApp1.Communication.DeviceLink.Parse($"{first.LocalEndpoint}@4; {second.LocalEndpoint}@7"));
        var a = new DeviceEntry(presenter.Links[0], 4);
        var b = new DeviceEntry(presenter.Links[1], 7);
        await presenter.StartAsync(a);
        try
        {
            using var old = await first.AcceptTcpClientAsync(limit.Token);
            if (second.Pending() || view._devices.Length != 1) throw new Exception("unselected device opened");
            await presenter.StartAsync(b);
            using var initial = await second.AcceptTcpClientAsync(limit.Token);
            await presenter.StartAsync(b, disconnect: true);
            if (await initial.GetStream().ReadAsync(new byte[1], limit.Token) != 0 || old.Client.Poll(1000, SelectMode.SelectRead))
                throw new Exception("individual disconnect");
            await presenter.StartAsync();
            using var unchanged = await second.AcceptTcpClientAsync(limit.Token);
            Console.WriteLine("PASS selected connect, selected disconnect and connect all");
            Edit("UPDATE device_protocol SET start_tx=4 WHERE link_group=-1");
            await presenter.ReloadAsync();
            if (view._error == null || old.Client.Poll(1000, SelectMode.SelectRead))
                throw new Exception("invalid DB did not preserve working connection");
            Edit($"""
                BEGIN;
                UPDATE device_protocol SET start_tx=2 WHERE link_group=-1;
                INSERT INTO device_protocol(link_group,sof_hex,header_order,length_bytes,big_endian,
                    crc_mode,crc_big_endian,start_tx,start_rx,test_id,channels_hex,value_bytes,temperature_scale)
                    VALUES(0,'FE','KLSA',2,1,'CCITT',1,33,161,5,'0A0B0C0D0E0F',2,10);
                UPDATE communication_settings SET port={((IPEndPoint)moved.LocalEndpoint).Port},address=9 WHERE link_group=0;
                COMMIT;
                """);
            await presenter.ReloadAsync();
            using var changed = await moved.AcceptTcpClientAsync(limit.Token);
            var stream = changed.GetStream();
            await presenter.ReloadAsync();
            if (unchanged.Client.Poll(1000, SelectMode.SelectRead) || second.Pending() || moved.Pending())
                throw new Exception("unnecessary reconnect");
            if (await old.GetStream().ReadAsync(new byte[1], limit.Token) != 0)
                throw new Exception("old connection still active");
            presenter.Send(view._devices[0], Command.Start);
            var tx = new byte[9];
            await stream.ReadExactlyAsync(tx, limit.Token);
            if (Convert.ToHexString(tx) != "FE21000101090537CF") throw new Exception("TX " + Convert.ToHexString(tx));
            await stream.WriteAsync(Convert.FromHexString("FEA10001010905E3EFFE8100020009010548BC"), limit.Token);
            var read = new byte[8];
            await stream.ReadExactlyAsync(read, limit.Token);
            if (Convert.ToHexString(read) != "FE03000002090696") throw new Exception("READ " + Convert.ToHexString(read));
            var format = presenter.Links[0].Format;
            var onePart = Convert.FromHexString("01050A00010B016D0C1234");
            await stream.WriteAsync(format.Encode(9, read[format.Sequence], format.ReadRx, onePart), limit.Token);
            while (!view._messages.Any(m => m.Status.Contains("응답 길이 불일치") &&
                m.State == DeviceState.ON && m.Reading == null && m.ExpiresAt > Environment.TickCount64))
            {
                await Task.Delay(20, limit.Token);
                presenter.Refresh();
            }
            await stream.ReadExactlyAsync(read, limit.Token);
            var twoParts = Convert.FromHexString("01050A00010B016D0C12340D00010E03340F1FA4");
            await stream.WriteAsync(format.Encode(9, read[format.Sequence], format.ReadRx, twoParts), limit.Token);
            while (!view._messages.Any(m => m.Reading?.Parts[0].Temperature == 36.5m && m.Reading.Parts[1].Seconds == 8100))
            {
                await Task.Delay(20, limit.Token);
                presenter.Refresh();
            }
            Edit("DELETE FROM communication_settings WHERE link_group=0");
            await presenter.ReloadAsync();
            if (view._devices.Length != 1 || view._devices[0] != $"{second.LocalEndpoint}@7")
                throw new Exception("deleted target remained");
            Console.WriteLine("PASS live SQLite edits, invalid rollback, isolated reconnect, CCITT frame, RX decoding and deletion");
        }
        finally { await presenter.StopAsync(); }
    }
}
