namespace WinFormsApp1.Models;

internal enum ConnectionState { Disconnected, Connecting, Connected }
internal enum DeviceState : byte { STOP = 0, ON = 1, ERROR = 2 }

internal enum PartState { OFF, ON, ERROR }

internal record PartData(PartState? State, decimal? Temperature, int? Seconds)
{
    public string Runtime => Seconds is int s ? $"{s / 3600:D2}:{s / 60 % 60:D2}:{s % 60:D2}" : "—";
}

internal record Reading(params PartData[] Parts);
internal record ControlResult(string Action, bool Success, string Detail);
internal record DeviceMessage(string Device, DateTime Time, string Status,
    Reading? Reading = null, ControlResult? Control = null,
    ConnectionState Connection = ConnectionState.Connected, DeviceState? State = null, long? ExpiresAt = null);
