using System.Buffers.Binary;
using WinFormsApp1.Models;

namespace WinFormsApp1.Communication.Protocol;

// Each connection keeps one validated snapshot throughout an exchange.
internal sealed record WireFormat(
    string SofHex = "AA55", string Header = "ASLK", int LengthBytes = 1,
    int MaxPayload = 64, bool BigEndian = false, string CrcMode = "MODBUS",
    int CrcInit = 65535, int CrcXor = 0, bool CrcBigEndian = false, bool IncludeSof = true,
    byte TestId = 1, byte Error = 255,
    byte StatusTx = 1, byte StatusRx = 129, byte StartTx = 2, byte StartRx = 130,
    byte ReadTx = 3, byte ReadRx = 131, byte StopTx = 4, byte StopRx = 132,
    byte ClearTx = 18, byte ClearRx = 146, string ChannelHex = "010203040506",
    int ValueBytes = 4, int TemperatureScale = 100,
    int PollMs = 500, int TimeoutMs = 1000, int HeartbeatTimeoutMs = 15000)
{
    public static readonly WireFormat Default = new();
    private byte[] _sof => Convert.FromHexString(SofHex);
    private byte[] _ids => Convert.FromHexString(ChannelHex);
    private int Offset(char field) => (SofHex.Length / 2) + Header.IndexOf(field) +
        (Header.IndexOf(field) > Header.IndexOf('L') ? LengthBytes - 1 : 0);
    public int Address => Offset('A');
    public int Sequence => Offset('S');
    public int Kind => Offset('K');
    public int Payload => (SofHex.Length / 2) + 3 + LengthBytes;
    public int Trailer => CrcMode == "NONE" ? 0 : 2;
    public int ReadLength => 2 + _ids.Length * (1 + ValueBytes);
    public bool ValidState(byte state, byte testId) =>
        state <= 2 && testId == (state == 1 ? TestId : 0);

    public WireFormat Validate()
    {
        if (_sof.Length is < 1 or > 8 || !Header.Order().SequenceEqual("AKLS") ||
            LengthBytes is not (1 or 2) || ValueBytes is not (2 or 4) ||
            MaxPayload < ReadLength || MaxPayload > (LengthBytes == 1 ? 255 : 4096) ||
            CrcMode is not ("MODBUS" or "CCITT" or "NONE") ||
            CrcInit is < 0 or > 65535 || CrcXor is < 0 or > 65535 ||
            TestId == 0 || TemperatureScale <= 0 || _ids.Length is not (3 or 6 or 9) ||
            _ids.Contains((byte)0) || _ids.Distinct().Count() != _ids.Length ||
            PollMs is < 50 or > 60000 || TimeoutMs is < 50 or > 60000 ||
            HeartbeatTimeoutMs is < 500 or > 600000)
            throw new FormatException("프레임 형식, 채널 또는 시간 설정 오류");
        byte[] codes = [StatusTx, StatusRx, StartTx, StartRx, ReadTx, ReadRx, StopTx, StopRx, ClearTx, ClearRx, Error];
        if (codes.Distinct().Count() != codes.Length) throw new FormatException("명령 코드 중복");
        return this;
    }

    public (byte Tx, byte Rx, int Size) Codes(Command command) => command switch
    {
        Command.Start => (StartTx, StartRx, 1),
        Command.Stop => (StopTx, StopRx, 0),
        Command.Read => (ReadTx, ReadRx, ReadLength),
        Command.Status => (StatusTx, StatusRx, 2),
        Command.ClearError => (ClearTx, ClearRx, 0),
        _ => throw new ArgumentOutOfRangeException(nameof(command))
    };

    private static void Put(Span<byte> field, int value, bool big)
    {
        if (field.Length == 1) field[0] = checked((byte)value);
        else if (big) BinaryPrimitives.WriteUInt16BigEndian(field, (ushort)value);
        else BinaryPrimitives.WriteUInt16LittleEndian(field, (ushort)value);
    }

    private ushort Crc(ReadOnlySpan<byte> data)
    {
        int value = CrcInit;
        if (!IncludeSof) data = data[(SofHex.Length / 2)..];
        foreach (byte b in data)
        {
            if (CrcMode == "MODBUS")
            {
                value ^= b;
                for (int i = 0; i < 8; i++) value = (value >> 1) ^ ((value & 1) == 1 ? 0xa001 : 0);
            }
            else
            {
                value ^= b << 8;
                for (int i = 0; i < 8; i++) value = ((value << 1) ^ ((value & 0x8000) != 0 ? 0x1021 : 0)) & 0xffff;
            }
        }
        return (ushort)(value ^ CrcXor);
    }

    public byte[] Encode(byte address, byte seq, byte kind, params byte[] data)
    {
        if (data.Length > MaxPayload) throw new InvalidDataException("본문 길이 초과");
        var frame = new byte[Payload + data.Length + Trailer];
        _sof.CopyTo(frame, 0);
        frame[Address] = address;
        frame[Sequence] = seq;
        frame[Kind] = kind;
        Put(frame.AsSpan(Offset('L'), LengthBytes), data.Length, BigEndian);
        data.CopyTo(frame, Payload);
        if (Trailer > 0) Put(frame.AsSpan(frame.Length - 2), Crc(frame.AsSpan(0, frame.Length - 2)), CrcBigEndian);
        return frame;
    }

    public byte[]? Take(List<byte> bytes, out bool valid)
    {
        valid = false;
        while (bytes.Count >= Payload)
        {
            int length = bytes[Offset('L')];
            if (LengthBytes == 2)
            {
                int second = bytes[Offset('L') + 1];
                length = BigEndian ? length * 256 + second : second * 256 + length;
            }
            if (length > MaxPayload || !_sof.SequenceEqual(bytes.Take((SofHex.Length / 2))))
            {
                bytes.RemoveAt(0);
                continue;
            }
            int size = Payload + length + Trailer;
            if (bytes.Count < size) return null;
            var frame = bytes.GetRange(0, size).ToArray();
            valid = Trailer == 0 || Crc(frame.AsSpan(0, size - 2)) == (CrcBigEndian
                ? BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(size - 2))
                : BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(size - 2)));
            bytes.RemoveRange(0, valid ? size : 1);
            return frame;
        }
        return null;
    }

    public Reading Parse(byte[] payload)
    {
        if (payload.Length != ReadLength || !ValidState(payload[0], payload[1])) throw new InvalidDataException("READ 형식 오류");
        var ids = _ids;
        int?[] values = new int?[ids.Length];
        var seen = new HashSet<byte>();
        for (int i = 2; i < payload.Length; i += 1 + ValueBytes)
        {
            int index = Array.IndexOf(ids, payload[i]);
            if (index < 0 || !seen.Add(payload[i])) throw new InvalidDataException("채널 번호 오류");
            var field = payload.AsSpan(i + 1, ValueBytes);
            int raw = ValueBytes == 2
                ? BigEndian ? BinaryPrimitives.ReadInt16BigEndian(field) : BinaryPrimitives.ReadInt16LittleEndian(field)
                : BigEndian ? BinaryPrimitives.ReadInt32BigEndian(field) : BinaryPrimitives.ReadInt32LittleEndian(field);
            values[index] = raw == (ValueBytes == 2 ? short.MinValue : int.MinValue) ? null : raw;
        }
        PartData Part(int i)
        {
            if (values[i] is < 0 or > 2 || values[i + 2] < 0) throw new InvalidDataException("파트 값 오류");
            return new((PartState?)values[i], (decimal?)values[i + 1] / TemperatureScale, values[i + 2]);
        }
        return new(Enumerable.Range(0, ids.Length / 3).Select(i => Part(i * 3)).ToArray());
    }
}
