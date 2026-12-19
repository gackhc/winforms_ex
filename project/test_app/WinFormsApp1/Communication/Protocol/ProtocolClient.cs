using System.Collections.Concurrent;
using System.Threading.Channels;
using WinFormsApp1.Logging;
using WinFormsApp1.Models;

namespace WinFormsApp1.Communication.Protocol;

internal enum Command { Status, Start, Read, Stop, ClearError }

internal sealed class CommandRejectedException(byte code) : Exception(code switch
{
    4 => "장비 ERROR",
    6 => "파트 ERROR",
    _ => $"장비 응답 오류 {code:X2}"
});

internal sealed class ProtocolClient(ITransport transport, string link, WireFormat? format = null, bool pollStatus = false)
{
    private byte _sequence;
    private readonly byte[] _buffer = new byte[256];

    private readonly List<byte> _pending = new(328);
    private readonly ConcurrentDictionary<byte, (DeviceState State, long Tick)> _beats = new();
    public WireFormat Format { get; } = format ?? WireFormat.Default;

    public void Invalidate(byte address) => _beats.TryRemove(address, out _);

    public async Task<Reading> PollReadAsync(byte address, WireFormat format, CancellationToken token)
    {
        var before = Latest(address);
        var data = await ExchangeAsync(address, Command.Read, token, format);
        var reading = format.Parse(data);
        var state = (DeviceState)data[0];
        if (pollStatus)
            _beats[address] = (state, Environment.TickCount64);
        else if (before is { } beat)
            // Keep the heartbeat deadline and never overwrite a newer heartbeat.
            _beats.TryUpdate(address, (state, beat.Tick), beat);
        return reading;
    }

    public async Task PollStatusAsync(byte address, CancellationToken token)
    {
        var data = await ExchangeAsync(address, Command.Status, token);
        if (!Format.ValidState(data[0], data[1])) throw new InvalidDataException("STATUS State/TestId 오류");
        _beats[address] = ((DeviceState)data[0], Environment.TickCount64);
    }

    public (DeviceState State, long Tick)? Latest(byte address) =>
        _beats.TryGetValue(address, out var beat) && Environment.TickCount64 - beat.Tick < Format.HeartbeatTimeoutMs
            ? beat : null;

    private async Task ReceiveAsync(CancellationToken token)
    {
        int count = await transport.ReadAsync(_buffer, token);
        if (count == 0) throw new EndOfStreamException("장비 연결 종료");
        for (int i = 0; i < count; i++) _pending.Add(_buffer[i]);
    }

    private bool Heartbeat(byte[] frame)
    {
        if (frame[Format.Sequence] != 0 || frame[Format.Kind] != Format.StatusRx) return false;
        int offset = Format.Payload;
        if (!pollStatus && frame.Length == offset + 2 + Format.Trailer && Format.ValidState(frame[offset], frame[offset + 1]))
            _beats[frame[Format.Address]] = ((DeviceState)frame[offset], Environment.TickCount64);
        return true;
    }

    // Each exchange installs its own mailbox before writing. Late frames cannot carry over.
    private volatile ChannelWriter<(byte[] Frame, bool Valid)>? _reply;

    public bool InFlight => _reply != null;

    public async Task RunAsync(Func<CancellationToken, Task> transmit, CancellationToken token)
    {
        using var session = CancellationTokenSource.CreateLinkedTokenSource(token);
        // Serial reads can block synchronously, so start the reader on a separate pool task.
        var reader = Task.Run(() => ReceiveLoopAsync(session.Token));
        var writer = Task.Run(() => transmit(session.Token));
        await Task.WhenAny(reader, writer);
        session.Cancel();
        try { await Task.WhenAll(reader, writer); }
        catch (OperationCanceledException) when (writer.IsCompletedSuccessfully && !token.IsCancellationRequested) { }
    }

    private async Task ReceiveLoopAsync(CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            await ReceiveAsync(token);
            while (Format.Take(_pending, out bool valid) is { } frame)
            {
                bool beat = frame[Format.Sequence] == 0 && frame[Format.Kind] == Format.StatusRx;
                TracePacket(beat ? "HB" : "RX", frame, valid);
                if (!valid) AppLog.Tag("PROTOCOL").Warning("{Link}@{Address} CRC 오류", link, frame[Format.Address]);
                if (beat)
                {
                    if (valid) Heartbeat(frame);
                }
                else if (_reply is { } inbox && !inbox.TryWrite((frame, valid)))
                    AppLog.Tag("PROTOCOL").Warning("{Link} 응답 채널 포화", link);
            }
        }
    }

    public async Task<byte[]> ExchangeAsync(byte address, Command command, CancellationToken token, WireFormat? readFormat = null)
    {
        if (_sequence == 255) _sequence = 0;
        var sequence = ++_sequence;
        var codes = (readFormat ?? Format).Codes(command);
        byte[] request = Format.Encode(address, sequence, codes.Tx, command == Command.Start ? [Format.TestId] : []);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(Format.TimeoutMs);
        var replies = Channel.CreateBounded<(byte[] Frame, bool Valid)>(
            new BoundedChannelOptions(32) { SingleReader = true, SingleWriter = true });
        _reply = replies.Writer;
        int? unexpectedLength = null;
        try
        {
            if (command is Command.Start or Command.Stop or Command.ClearError) Invalidate(address);
            await transport.WriteAsync(request, deadline.Token);
            TracePacket("TX", request);
            deadline.CancelAfter(Format.TimeoutMs);
            while (true)
            {
                deadline.Token.ThrowIfCancellationRequested();
                var (reply, valid) = await replies.Reader.ReadAsync(deadline.Token);
                // The decoder computes CRC once for stream resynchronization.
                if (!valid) continue;
                if (reply[Format.Address] != address || reply[Format.Sequence] != sequence) continue;
                var data = reply[Format.Payload..(reply.Length - Format.Trailer)];
                if (reply[Format.Kind] == Format.Error && data.Length == 2 && data[0] == codes.Tx)
                    throw new CommandRejectedException(data[1]);
                if (reply[Format.Kind] != codes.Rx) continue;
                if (data.Length != codes.Size)
                {
                    unexpectedLength = data.Length;
                    continue;
                }
                if (command == Command.Start && data[0] != Format.TestId) continue;
                if (command == Command.Read && !Format.ValidState(data[0], data[1])) continue;
                return data;
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            if (unexpectedLength is int actual)
                throw new InvalidDataException($"{command} 응답 길이 불일치 (예상 {codes.Size}바이트, 수신 {actual}바이트)");
            throw new TimeoutException($"{command} 응답 시간 초과");
        }
        finally { _reply = null; }
    }

    private void TracePacket(string tag, byte[] packet, bool valid = true)
    {
        AppLog.Tag(tag).ForContext("FrameHex", Convert.ToHexString(packet))
            .ForContext("CrcValid", valid)
            .ForContext("Address", (int)packet[Format.Address])
            .ForContext("Sequence", (int)packet[Format.Sequence])
            .ForContext("Kind", (int)packet[Format.Kind])
            .Debug("{Link} {Hex}", link, BitConverter.ToString(packet).Replace('-', ' '));
    }

}
