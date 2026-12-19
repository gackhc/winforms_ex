using WinFormsApp1.Communication;
using WinFormsApp1.Models;
using WinFormsApp1.Communication.Protocol;
using WinFormsApp1.Services;
using WinFormsApp1.Repositories;
using WinFormsApp1.Logging;

namespace WinFormsApp1.Features.Main;

// The designer remains available for replacing this small runtime monitor.
public partial class MainForm : IMainView
{
    private readonly ListView _devices = new()
    {
        Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true,
        MultiSelect = false, HideSelection = false, HeaderStyle = ColumnHeaderStyle.Nonclickable
    };
    private readonly Button _toggle = new() { Text = "전체 연결", Size = new Size(102, 32) };
    private readonly HashSet<string> _active = [];
    private readonly HashSet<string> _connected = [];
    private readonly Label _notice = new() { AutoSize = true, Text = "대기 중" };
    private readonly Label _queueInfo = new() { AutoSize = true };
    private readonly ComboBox _target = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 235 };
    private readonly FlowLayoutPanel _controls = new() { Dock = DockStyle.Fill, WrapContents = false };
    private readonly Label _controlResult = new() { Dock = DockStyle.Fill, AutoEllipsis = true };
    private readonly Dictionary<string, DataGridViewRow> _rows = [];
    private readonly DataGridView _grid = new()
    {
        Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false,
        AllowUserToDeleteRows = false, RowHeadersVisible = false,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        BackgroundColor = SystemColors.Window, BorderStyle = BorderStyle.FixedSingle
    };
    private bool _running, _closing;
    private long _alertUntil;

    internal void InitializeMonitor(string? settingsDirectory = null)
    {
        Text = "모니터링 ex";
        MinimumSize = new Size(930, 600);
        Size = new Size(1080, 700);
        var store = new CommunicationSettings(settingsDirectory ?? AppLog.DirectoryPath);
        var presenter = new MainPresenter(this, new ConfigurationService(store), new DeviceManager());
        foreach (var (label, width) in new[] { ("기본 장비", 190), ("통신 방식", 120), ("장비 식별 번호", 135),
                     ("IP 주소", 210), ("TCP 포트", 95), ("COM 포트", 100), ("속도 (bps)", 115) })
            _devices.Columns.Add(label, width);
        presenter.LoadSettings();
        if (presenter.Links.Any(l => l.Name == "COM?")) _notice.Text = "장비를 더블클릭해 COM 포트를 지정하세요.";
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(12), ColumnCount = 2 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 112));
        foreach (var height in new[] { 38, 154, 46, 30, 0, 28, 28 })
            layout.RowStyles.Add(height == 0 ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.Absolute, height));
        var add = new Button { Text = "장비 추가", Dock = DockStyle.Fill };
        var connect = new Button { Text = "선택 연결", Size = new Size(102, 32) };
        var disconnect = new Button { Text = "선택 해제", Size = new Size(102, 32) };
        var stopAll = new Button { Text = "전체 해제", Size = new Size(102, 32) };
        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, Margin = Padding.Empty };
        actions.Controls.AddRange([connect, disconnect, _toggle, stopAll,
            new Label { Text = "더블클릭 수정 · 우클릭 메뉴", AutoSize = true, Padding = new Padding(6, 9, 0, 0) }]);
        layout.Controls.Add(actions, 0, 0);
        layout.Controls.Add(add, 1, 0);
        layout.Controls.Add(_devices, 0, 1);
        layout.SetColumnSpan(_devices, 2);
        layout.SetColumnSpan(_controls, 2);
        _controls.Controls.Add(new Label { Text = "제어 대상", AutoSize = true, Padding = new Padding(0, 6, 4, 0) });
        _controls.Controls.Add(_target);
        foreach (var (text, command) in new[] { ("장비 시작", Command.Start),
                     ("장비 정지", Command.Stop), ("장비 리프레시", Command.ClearError) })
        {
            var button = new Button { Text = text, Size = new Size(104, 31) };
            button.Click += (_, _) =>
            {
                if (_target.SelectedItem is string device) presenter.Send(device, command);
            };
            _controls.Controls.Add(button);
        }
        _devices.SelectedIndexChanged += (_, _) =>
        {
            if (_devices.SelectedItems.Count == 1 && _devices.SelectedItems[0].Tag is DeviceEntry entry)
                _target.SelectedItem = entry.Label;
        };
        _target.SelectedIndexChanged += (_, _) =>
        {
            _controlResult.Text = "";
            UpdateControlButtons();
        };
        layout.Controls.Add(_controls, 0, 2);
        layout.Controls.Add(_controlResult, 0, 3);
        foreach (var title in new[] { "장비", "시각", "통신", "장비 상태", "파트", "파트 상태", "온도 (°C)", "운행시간", "비고" })
            _grid.Columns.Add(title, title);
        ShowDevices(presenter.Links);
        _grid.Columns[0].FillWeight = 165;
        _grid.Columns[8].FillWeight = 165;
        layout.Controls.Add(_grid, 0, 4);
        layout.Controls.Add(_notice, 0, 5);
        layout.Controls.Add(_queueInfo, 0, 6);
        foreach (Control control in new Control[] { _controlResult, _grid, _notice, _queueInfo })
            layout.SetColumnSpan(control, 2);
        Controls.Add(layout);

        components ??= new System.ComponentModel.Container();
        var timer = new System.Windows.Forms.Timer(components) { Interval = 100 };
        timer.Tick += (_, _) =>
        {
            presenter.Refresh();
            foreach (var row in _rows.Values)
            {
                if (row.Tag is not long tick || Environment.TickCount64 < tick)
                    continue;
                row.Tag = null;
                row.SetValues(row.Cells[0].Value ?? "-", "-", row.Cells[2].Value ?? "-", "-", row.Cells[4].Value ?? "-",
                    "-", "-", "-", "상태 수신 지연");
                row.DefaultCellStyle.ForeColor = Color.Firebrick;
            }
        };
        timer.Start();
        var watcher = new System.Windows.Forms.Timer(components) { Interval = 300 };
        watcher.Tick += async (_, _) =>
        {
            if (!_closing && _toggle.Enabled && IsHandleCreated) await presenter.ReloadAsync();
        };
        watcher.Start();
        async Task EditAsync(DeviceEntry? selected, bool delete = false)
        {
            if (!_toggle.Enabled || _closing) return;
            var original = presenter.Links;
            _toggle.Enabled = add.Enabled = false;
            try
            {
                DeviceLink[] result;
                if (delete)
                {
                    if (MessageBox.Show(this, $"{selected!.Label} 장비를 목록에서 삭제할까요?", "장비 삭제",
                        MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
                    result = DeviceCatalog.Change(original, selected, null);
                }
                else
                {
                    using var dialog = new DeviceDialog(store.ReadDefaults(), original, selected);
                    if (dialog.ShowDialog(this) != DialogResult.OK) return;
                    result = dialog.Result;
                }
                await presenter.SaveDevicesAsync(original, result);
            }
            catch (Exception e) { ((IMainView)this).ShowError(e.Message); }
            finally { _toggle.Enabled = add.Enabled = !_closing; }
        }
        add.Click += async (_, _) => await EditAsync(null);
        var menu = new ContextMenuStrip(components);
        DeviceEntry? target = null;
        menu.Items.Add("장비 수정", null, async (_, _) => { if (target != null && presenter.Links.Contains(target.Link)) await EditAsync(target); });
        menu.Items.Add("장비 삭제", null, async (_, _) => { if (target != null && presenter.Links.Contains(target.Link)) await EditAsync(target, true); });
        _devices.MouseDoubleClick += async (_, e) =>
        {
            if (e.Button == MouseButtons.Left && _devices.GetItemAt(e.X, e.Y)?.Tag is DeviceEntry entry)
                await EditAsync(entry);
        };
        _devices.MouseUp += (_, e) =>
        {
            if (e.Button != MouseButtons.Right || _devices.GetItemAt(e.X, e.Y) is not { } item) return;
            item.Selected = true;
            target = (DeviceEntry)item.Tag!;
            menu.Show(_devices, e.Location);
        };
        _grid.CellMouseClick += (_, e) =>
        {
            if (e.RowIndex < 0) return;
            target = FindEntry(e.RowIndex);
            if (target != null)
            {
                var item = _devices.Items.Cast<ListViewItem>().First(i => ReferenceEquals(i.Tag, target));
                item.Selected = true;
                item.EnsureVisible();
                _target.SelectedItem = target.Label;
            }
            if (e.Button != MouseButtons.Right) return;
            if (target != null) menu.Show(Cursor.Position);
        };
        _grid.CellMouseDoubleClick += async (_, e) =>
        {
            if (e.Button == MouseButtons.Left && e.RowIndex >= 0 && FindEntry(e.RowIndex) is { } entry)
                await EditAsync(entry);
        };
        DeviceEntry? FindEntry(int row) => _devices.Items.Cast<ListViewItem>()
            .Select(i => (DeviceEntry)i.Tag!).FirstOrDefault(d => d.Label == _grid.Rows[row].Cells[0].Value?.ToString());

        async Task ChangeConnectionAsync(bool all, bool remove)
        {
            if (_closing || !_toggle.Enabled) return;
            var entry = _devices.SelectedItems.Count == 1 ? (DeviceEntry?)_devices.SelectedItems[0].Tag : null;
            if (!all && entry == null) { _notice.Text = "등록 목록에서 장비를 선택하세요."; return; }
            if (presenter.Links.Length == 0) { _notice.Text = "먼저 장비를 추가하세요."; return; }
            actions.Enabled = add.Enabled = false;
            try
            {
                if (all && remove) await presenter.StopAsync();
                else await presenter.StartAsync(all ? null : entry, remove);
                if (!all && !remove && entry != null && _active.Contains(entry.Label))
                    _target.SelectedItem = entry.Label;
            }
            finally { actions.Enabled = add.Enabled = !_closing; }
        }
        connect.Click += async (_, _) => await ChangeConnectionAsync(false, false);
        disconnect.Click += async (_, _) => await ChangeConnectionAsync(false, true);
        _toggle.Click += async (_, _) => await ChangeConnectionAsync(true, false);
        stopAll.Click += async (_, _) => await ChangeConnectionAsync(true, true);
        FormClosing += async (_, e) =>
        {
            if (!_running)
            {
                e.Cancel = !_toggle.Enabled && !_closing;
                if (!e.Cancel) watcher.Stop();
                return;
            }
            e.Cancel = true;
            if (_closing) return;
            _closing = true;
            _controls.Enabled = false;
            _toggle.Enabled = false;
            await presenter.StopAsync();
            BeginInvoke(Close);
        };
    }

    private void ShowDevices(DeviceLink[] links)
    {
        var selected = _target.SelectedItem as string;
        _connected.Clear();
        _devices.Items.Clear();
        _rows.Clear();
        _grid.Rows.Clear();
        foreach (var link in links)
        foreach (byte id in link.Addresses)
        {
            var model = link.Templates.GetValueOrDefault(id);
            var item = new ListViewItem(new[] { model.Name ?? "기본장비 Type 2",
                link.Type == LinkType.TCP ? "TCP/IP" : link.Type.ToString(), id.ToString(),
                link.Tcp?.Host ?? "-", link.Tcp?.Port.ToString() ?? "-",
                link.Tcp != null ? "-" : link.Name == "COM?" ? "미지정" : link.Name,
                link.BaudRate?.ToString() ?? "-" }) { Tag = new DeviceEntry(link, id) };
            _devices.Items.Add(item);
            string device = ((DeviceEntry)item.Tag!).Label;
            bool connecting = _active.Contains(device);
            var parts = link.Parts(id);
            for (int part = 1; part <= parts.Length; part++)
            {
                var row = _grid.Rows[_grid.Rows.Add(device, "-", connecting ? "연결 중" : "미연결",
                    "-", parts[part - 1].Name, "-", "-", "-", link.Name == "COM?" ? "COM 포트 미지정" : "")];
                row.DefaultCellStyle.ForeColor = SystemColors.GrayText;
                _rows[$"{device}/{part}"] = row;
            }
        }
        _target.Items.Clear();
        foreach (ListViewItem item in _devices.Items)
            _target.Items.Add(((DeviceEntry)item.Tag!).Label);
        _target.SelectedIndex = selected == null ? -1 : _target.Items.IndexOf(selected);
        if (_target.SelectedIndex >= 0) _devices.Items[_target.SelectedIndex].Selected = true;
        UpdateControlButtons();
    }

    private void UpdateControlButtons()
    {
        bool visible = _running && _target.SelectedItem is string device &&
            _active.Contains(device) && _connected.Contains(device);
        foreach (var button in _controls.Controls.OfType<Button>()) button.Visible = visible;
    }

    void IMainView.SetEndpoints(DeviceLink[] links)
    {
        ShowDevices(links);
        _notice.ForeColor = SystemColors.ControlText;
        _notice.Text = "DB 통신 설정 적용 완료";
    }

    void IMainView.SetTargets(string[] devices)
    {
        foreach (string device in _active.Except(devices))
        {
            for (int part = 1; _rows.TryGetValue($"{device}/{part}", out var row); part++)
            {
                if (row.Cells[2].Value?.ToString() is "연결 실패" or "연결 끊김") continue;
                row.Tag = null;
                row.SetValues(device, "-", "연결 해제", "-", row.Cells[4].Value ?? "-", "-", "-", "-", "");
                row.DefaultCellStyle.ForeColor = SystemColors.GrayText;
            }
        }
        _active.Clear();
        _active.UnionWith(devices);
        _connected.IntersectWith(_active);
        if (_target.SelectedIndex < 0 && devices.Length > 0) _target.SelectedItem = devices[0];
        UpdateControlButtons();
        _controlResult.Text = "";
    }

    public void ShowControl(string text, bool success)
    {
        _controlResult.Text = text;
        _controlResult.ForeColor = success ? Color.DarkSlateBlue : Color.Firebrick;
    }

    void IMainView.SetRunning(bool running)
    {
        _running = running;
        if (!running) _connected.Clear();
        UpdateControlButtons();
        _alertUntil = 0;
        _notice.ForeColor = SystemColors.ControlText;
        _notice.Text = running ? "장비 시작/정지는 제어 대상에만 적용됩니다." : "연결 해제 · 장비는 자동 정지하지 않습니다.";
        if (!running)
        {
            foreach (var row in _rows.Values)
            {
                if (row.Cells[2].Value?.ToString() is "연결 실패" or "연결 끊김" or "미연결") continue;
                row.Tag = null;
                row.SetValues(row.Cells[0].Value ?? "-", "-", "연결 해제", "-", row.Cells[4].Value ?? "-", "-", "-", "-", "");
                row.DefaultCellStyle.ForeColor = SystemColors.GrayText;
            }
        }
    }

    void IMainView.Display(DeviceMessage message)
    {
        if (message.Connection == ConnectionState.Connected) _connected.Add(message.Device);
        else _connected.Remove(message.Device);
        if (_target.SelectedItem as string == message.Device) UpdateControlButtons();
        if (message.Control is { } control)
        {
            ShowControl(message.Status, control.Success);
        }
        var connection = message.Connection switch
        {
            ConnectionState.Connecting => "연결 중",
            ConnectionState.Connected => "연결됨",
            _ => message.Status.StartsWith("연결 실패") ? "연결 실패" : "연결 끊김"
        };
        var state = message.Connection == ConnectionState.Connected ? message.State : null;
        string note = message.Control != null ? "상태 확인 중" :
            message.Connection != ConnectionState.Connecting && message.Status != state?.ToString() ? message.Status : "";
        for (int number = 1; _rows.TryGetValue($"{message.Device}/{number}", out var row); number++)
        {
            var part = state == DeviceState.ON ? message.Reading?.Parts.ElementAtOrDefault(number - 1) : null;
            row.Tag = message.ExpiresAt;
            row.SetValues(message.Device, message.Time.ToString("HH:mm:ss.fff"), connection, state?.ToString() ?? "-", row.Cells[4].Value ?? "-",
                part?.State?.ToString() ?? "-", part?.Temperature?.ToString("F2") ?? "-", part?.Runtime ?? "-", note);
            row.DefaultCellStyle.ForeColor = state == DeviceState.ERROR || part?.State == PartState.ERROR ? Color.Firebrick : SystemColors.ControlText;
        }
    }

    void IMainView.DisplayQueue(QueueStatus status)
    {
        _queueInfo.Text = $"RX 큐 {status.Count}/{status.Capacity}    대기 {status.Waiting}    누적 포화 {status.FullCount}회" +
            $"     |     TX 큐 {status.Tx.Count}    제어 {status.Tx.Controls}    STATUS {status.Tx.Status}    READ {status.Tx.Reads}    송수신 중 {status.Tx.InFlight}";
        if (status.Peak == Pressure.Normal)
        {
            if (_alertUntil != 0 && Environment.TickCount64 >= _alertUntil)
            {
                _notice.ForeColor = SystemColors.ControlText;
                _notice.Text = "메시지 큐 정상 복구 · 최근 경고와 오류는 로그에서 확인하세요.";
                _alertUntil = 0;
            }
            return;
        }
        _alertUntil = Environment.TickCount64 + 5000;
        _notice.ForeColor = status.Peak == Pressure.Full ? Color.Firebrick : Color.DarkOrange;
        _notice.Text = status.Peak == Pressure.Full
            ? "최근 오류 · 메시지 큐 포화. 다음 조회가 지연될 수 있습니다."
            : "최근 경고 · 메시지 큐 사용량이 80%에 도달했습니다.";
    }

    void IMainView.ShowError(string text)
    {
        _notice.ForeColor = Color.Firebrick;
        _notice.Text = text;
    }
}
