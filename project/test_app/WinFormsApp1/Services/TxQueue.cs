using System.Threading.Channels;
using WinFormsApp1.Communication.Protocol;
using WinFormsApp1.Logging;

namespace WinFormsApp1.Services;

internal record ControlRequest(string Device, byte Address, Command Command)
{
    public long Created { get; } = Environment.TickCount64;
    public string Label => Command switch
    {
        Command.Start => "장비 시작",
        Command.Stop => "장비 정지",
        Command.ClearError => "장비 리프레시",
        _ => throw new ArgumentOutOfRangeException(nameof(Command))
    };
}

// A queue lives for exactly one open connection. Only the polling worker consumes it.
internal sealed class TxQueue
{
    public const int Capacity = 16;
    private readonly Channel<ControlRequest> _commands = Channel.CreateBounded<ControlRequest>(
        new BoundedChannelOptions(Capacity) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    public int Count => _commands.Reader.Count;
    public void Close() => _commands.Writer.TryComplete();

    public (bool Accepted, string Notice) Submit(ControlRequest request)
    {
        string prefix = $"{request.Device} · {request.Label}";
        if (!_commands.Writer.TryWrite(request))
        {
            string reason = Count >= Capacity ? "TX 큐 포화" : "연결 종료";
            AppLog.Tag("TX").Error("{Request} 전송 거절 · {Reason}", prefix, reason);
            return (false, $"{prefix} · {reason}로 전송 거절");
        }
        int count = Count;
        if (count >= Capacity * 0.8)
        {
            AppLog.Tag("TX").Warning("{Request} TX 대기 {Count}/{Capacity}", prefix, count, Capacity);
            return (true, $"{prefix} · TX 대기 경고 {count}/{Capacity}");
        }
        return (true, $"{prefix} · 응답 대기");
    }

    public bool TryTake([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out ControlRequest? request)
        => _commands.Reader.TryRead(out request);

}
