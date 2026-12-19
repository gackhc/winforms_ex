using System.IO.Ports;
using WinFormsApp1.Communication;
using WinFormsApp1.Repositories;
using WinFormsApp1.Services;

namespace WinFormsApp1.Features.Main;

internal sealed class DeviceDialog : Form
{
    private readonly ComboBox _type = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly TextBox _host = new();
    private readonly NumericUpDown _port = new() { Minimum = 1, Maximum = 65535 };
    private readonly ComboBox _com = new();
    private readonly ComboBox _baud = new();
    private readonly Label _id = new() { AutoSize = true, Padding = new Padding(0, 5, 0, 0) };
    public DeviceLink[] Result { get; private set; } = [];

    public DeviceDialog(TransportDefault[] defaults, DeviceLink[] links, DeviceEntry? selected)
    {
        Text = selected == null ? "장비 추가" : "장비 수정";
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        AutoScaleMode = AutoScaleMode.Font;
        ClientSize = new Size(406, 246);
        var panel = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(16), ColumnCount = 2 };
        panel.ColumnStyles.Add(new(SizeType.Absolute, 135));
        panel.ColumnStyles.Add(new(SizeType.Percent, 100));
        Controls.Add(panel);
        Action<bool> Field(string name, Control control)
        {
            int row = panel.RowCount++;
            panel.RowStyles.Add(new(SizeType.Absolute, 39));
            var label = new Label { Text = name, AutoSize = true, Anchor = AnchorStyles.Left };
            panel.Controls.Add(label, 0, row);
            control.Dock = DockStyle.Top;
            panel.Controls.Add(control, 1, row);
            return show =>
            {
                label.Visible = control.Visible = show;
                panel.RowStyles[row].Height = show ? panel.RowStyles[0].Height : 0;
            };
        }
        Field("기본 장비 / 통신 방식", _type);
        Field("장비 식별 번호", _id);
        var showHost = Field("IP 주소", _host);
        var showPort = Field("TCP 포트", _port);
        var showCom = Field("COM 포트", _com);
        var showBaud = Field("통신 속도 (bps)", _baud);
        _baud.Items.AddRange(["4800", "9600", "19200", "38400", "57600", "115200"]);
        _com.Items.AddRange(SerialPort.GetPortNames());
        panel.RowCount = 7;
        foreach (var d in defaults) _type.Items.Add($"{d.Name} {(d.Type == LinkType.TCP ? "TCP/IP" : d.Type.ToString())}");
        _type.SelectedIndexChanged += (_, _) =>
        {
            var d = defaults[_type.SelectedIndex];
            bool tcp = d.Type == LinkType.TCP;
            panel.SuspendLayout();
            showHost(tcp);
            showPort(tcp);
            showCom(!tcp);
            showBaud(!tcp);
            panel.ResumeLayout(true);
            _baud.Text = d.BaudRate.ToString();
        };
        _host.Text = "127.0.0.1";
        _port.Value = 9000;
        int initial = selected == null ? Math.Max(0, Array.FindIndex(defaults, d => d.Code == "TCP"))
            : Array.FindIndex(defaults, d => d.Code == selected.Link.Template(selected.Id));
        if (defaults.Length == 0 || initial < 0) throw new FormatException("공용 장비 정의를 확인하세요.");
        _type.SelectedIndex = initial;
        if (selected != null)
        {
            if (selected.Link.Tcp is { } tcp)
            {
                _host.Text = tcp.Host;
                _port.Value = tcp.Port;
            }
            else
            {
                _com.Text = selected.Link.Name == "COM?" ? "" : selected.Link.Name;
                _baud.Text = selected.Link.BaudRate.ToString();
            }
        }
        DeviceLink BuildLink()
        {
            var type = defaults[_type.SelectedIndex].Type;
            string host = _host.Text.Trim();
            if (type == LinkType.TCP)
            {
                if (Uri.CheckHostName(host) == UriHostNameType.Unknown)
                    throw new FormatException("올바른 IP 주소 또는 호스트 이름을 입력하세요.");
                if (host.Contains(':') && !host.StartsWith('[')) host = $"[{host}]";
            }
            else if (!System.Text.RegularExpressions.Regex.IsMatch(_com.Text.Trim(), "^COM[1-9][0-9]*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
                || !int.TryParse(_baud.Text, out int rate) || rate <= 0)
                throw new FormatException("COM 포트와 통신 속도를 확인하세요.");
            string endpoint = type == LinkType.TCP ? $"{host}:{_port.Value}" : $"{_com.Text.Trim()}:{_baud.Text.Trim()}";
            var link = DeviceLink.Parse($"{type}:{endpoint}").Single();
            byte id = DeviceCatalog.AllocateId(links, selected, link.Name);
            return link with { Addresses = [id] };
        }

        void PreviewId(object? sender, EventArgs e)
        {
            try { _id.Text = $"{BuildLink().Addresses[0]} (자동)"; }
            catch (FormatException) { _id.Text = "연결 정보 확인 필요"; }
        }
        _type.SelectedIndexChanged += PreviewId;
        _host.TextChanged += PreviewId;
        _port.ValueChanged += PreviewId;
        _com.TextChanged += PreviewId;
        _baud.TextChanged += PreviewId;
        PreviewId(null, EventArgs.Empty);

        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft };
        var cancel = new Button { Text = "취소", DialogResult = DialogResult.Cancel, Height = 32 };
        var save = new Button { Text = "저장", Height = 32 };
        buttons.Controls.AddRange([cancel, save]);
        panel.Controls.Add(buttons, 0, 6);
        panel.SetColumnSpan(buttons, 2);
        AcceptButton = save;
        CancelButton = cancel;
        save.Click += (_, _) =>
        {
            try
            {
                var link = BuildLink();
                var model = defaults[_type.SelectedIndex];
                link.Templates[link.Addresses[0]] = (model.Code, model.Name);
                Result = DeviceCatalog.Change(links, selected, link);
                DialogResult = DialogResult.OK;
            }
            catch (FormatException ex) { MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        };
    }
}
