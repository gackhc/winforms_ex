using System.IO.Ports;
using WinFormsApp1.Communication.Protocol;
using System.Net.Sockets;

namespace WinFormsApp1.Communication;

internal enum LinkType { TCP, RS232, RS485 }

internal record SerialOptions(int DataBits = 8, Parity Parity = Parity.None, StopBits Stop = StopBits.One,
    Handshake Flow = Handshake.None);

internal record PartDefinition(string Name, string? Channels = null);

internal sealed record DeviceLink(string Name, Uri? Tcp, byte[] Addresses, LinkType Type, int? BaudRate)
{

    public Dictionary<byte, (string Code, string Name)> Templates { get; init; } = new();
    public string Template(byte id) => Templates.TryGetValue(id, out var model) ? model.Code : Type.ToString();
    private static readonly PartDefinition[] StandardParts = [new("파트 1"), new("파트 2")];
    public Dictionary<byte, PartDefinition[]> PartDefinitions { get; init; } = new();
    public PartDefinition[] Parts(byte id) => PartDefinitions.GetValueOrDefault(id, StandardParts);

    public WireFormat ReadFormat(byte id)
    {
        string channels = string.Concat(Parts(id).Select((part, i) => part.Channels ??
            (Format.ChannelHex.Length >= (i + 1) * 6 ? Format.ChannelHex.Substring(i * 6, 6) : "010203040506070809".Substring(i * 6, 6))));
        return (Format with { ChannelHex = channels }).Validate();
    }

    public int Group { get; init; }
    public WireFormat Format { get; init; } = WireFormat.Default;
    public SerialOptions Serial { get; init; } = new();
    public string Display => $"{Type}:{Name}{(Tcp == null ? ":" + BaudRate : "")}@{string.Join(",", Addresses)}";
    public bool SameAs(DeviceLink other) => Display == other.Display && Group == other.Group &&
        Format == other.Format && Serial == other.Serial &&
        Addresses.All(id => Templates.GetValueOrDefault(id) == other.Templates.GetValueOrDefault(id) &&
            Parts(id).SequenceEqual(other.Parts(id)));

    // One worker owns a physical link, including all addresses on one RS-485 bus.
    public static DeviceLink[] Parse(string input, bool allowUnassigned = false)
    {
        var links = new Dictionary<string, DeviceLink>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in input.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            string[] fields = part.Split('@', 2, StringSplitOptions.TrimEntries);
            byte[] addresses = (fields.Length == 1 ? "1" : fields[1]).Split(',')
                .Select(value => byte.TryParse(value, out var id) && id is >= 1 and <= 247
                    ? id : throw new FormatException("장비 식별 번호는 1~247 사이의 정수입니다.")).ToArray();
            if (addresses.Distinct().Count() != addresses.Length)
                throw new FormatException("같은 연결에 장비 식별 번호가 중복되었습니다.");

            string endpoint = fields[0];
            LinkType? specified = null;
            foreach (var type in Enum.GetValues<LinkType>())
            {
                if (!endpoint.StartsWith(type + ":", StringComparison.OrdinalIgnoreCase)) continue;
                specified = type;
                endpoint = endpoint[(type.ToString().Length + 1)..].Trim();
                break;
            }
            int? baudRate = null;
            if (specified is LinkType.RS232 or LinkType.RS485 ||
                (specified == null && System.Text.RegularExpressions.Regex.IsMatch(endpoint, @"^COM[1-9][0-9]*(:|$)", System.Text.RegularExpressions.RegexOptions.IgnoreCase)))
            {
                string[] serial = endpoint.Split(':', 2, StringSplitOptions.TrimEntries);
                endpoint = serial[0];
                if (!allowUnassigned && endpoint.Equals("COM?", StringComparison.OrdinalIgnoreCase))
                    throw new FormatException("COM?를 현재 PC에서 장비가 연결된 포트로 변경하세요.");
                baudRate = serial.Length == 1 ? 9600 :
                    int.TryParse(serial[1], out int speed) && speed > 0 ? speed :
                    throw new FormatException("Baudrate는 양의 정수로 지정하세요. 예: RS485:COM10:19200@1,2");
            }
            var name = endpoint.ToUpperInvariant();
            Uri? tcp = null;
            bool unassigned = allowUnassigned && name == "COM?" && baudRate.HasValue;
            if (!unassigned && !System.Text.RegularExpressions.Regex.IsMatch(name, "^COM[1-9][0-9]*$"))
            {
                if (!Uri.TryCreate("tcp://" + endpoint, UriKind.Absolute, out tcp) ||
                    tcp.Port < 1 || tcp.PathAndQuery != "/" || tcp.Fragment != "" || tcp.UserInfo != "")
                    throw new FormatException("연결 예시  127.0.0.1:9000; COM10@1,2");
                name = tcp.Authority;
            }
            var mode = specified ?? (tcp != null ? LinkType.TCP :
                addresses.Length == 1 ? LinkType.RS232 : LinkType.RS485);
            if ((mode == LinkType.TCP) != (tcp != null))
                throw new FormatException("TCP는 IP:포트, RS232와 RS485는 COM 포트를 입력하세요.");
            if (mode == LinkType.RS232 && addresses.Length != 1)
                throw new FormatException("RS232는 포트 하나에 장비 식별 번호 하나만 지정하세요.");
            string key = unassigned ? $"unassigned-{links.Count}" : name;
            if (!links.TryAdd(key, new DeviceLink(name, tcp, addresses, mode, baudRate) { Group = links.Count }))
                throw new FormatException("같은 포트의 장비 식별 번호는 @1,2처럼 묶어서 입력하세요.");
        }
        if (links.Count == 0) throw new FormatException("연결할 장비를 입력하세요.");
        return links.Values.ToArray();
    }
}

internal interface ITransport : IDisposable
{
    Task OpenAsync(CancellationToken token);
    ValueTask WriteAsync(byte[] bytes, CancellationToken token);
    ValueTask<int> ReadAsync(byte[] buffer, CancellationToken token);
}

internal sealed class TcpTransport(Uri endpoint) : ITransport
{
    private readonly TcpClient _client = new() { NoDelay = true };
    public async Task OpenAsync(CancellationToken token) =>
        await _client.ConnectAsync(endpoint.DnsSafeHost, endpoint.Port, token);
    public ValueTask WriteAsync(byte[] bytes, CancellationToken token) =>
        _client.GetStream().WriteAsync(bytes.AsMemory(), token);
    public ValueTask<int> ReadAsync(byte[] buffer, CancellationToken token) =>
        _client.GetStream().ReadAsync(buffer.AsMemory(), token);
    public void Dispose() => _client.Dispose();
}

internal sealed class SerialTransport(DeviceLink link) : ITransport
{
    private readonly SerialPort _port = new(link.Name, link.BaudRate!.Value, link.Serial.Parity,
        link.Serial.DataBits, link.Serial.Stop)
        { ReadTimeout = 100, WriteTimeout = link.Format.TimeoutMs, Handshake = link.Serial.Flow };

    public Task OpenAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _port.Open();
        return Task.CompletedTask;
    }

    public ValueTask WriteAsync(byte[] bytes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _port.Write(bytes, 0, bytes.Length);
        return ValueTask.CompletedTask;
    }

    public ValueTask<int> ReadAsync(byte[] buffer, CancellationToken token)
    {
        // Windows serial reads use a finite timeout so cancellation leaves no outstanding read.
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try { return ValueTask.FromResult(_port.Read(buffer, 0, buffer.Length)); }
            catch (TimeoutException) { }
        }
    }

    public void Dispose() => _port.Dispose();
}
