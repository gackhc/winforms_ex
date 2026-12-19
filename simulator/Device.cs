using System;
using System.Diagnostics;
using System.IO;

namespace exSimulator
{
    internal enum PartState { OFF, ON, ERROR }
    internal enum DeviceState { STOP, ON, ERROR }

    internal sealed class Part
    {
        private PartState state;
        private double seconds;
        private double temperature;
        private double lastUpdate;

        public Part(PartState initial, double degrees, int runtime)
        {
            state = initial;
            temperature = degrees;
            seconds = runtime;
        }

        public void Update(double now)
        {
            double elapsed = now - lastUpdate;
            lastUpdate = now;
            if (state == PartState.ON) seconds += elapsed;
            double target = state == PartState.ON ? 55 : state == PartState.OFF ? 22 : 85;
            temperature += (target - temperature) * (1 - Math.Exp(-elapsed / 45));
        }

        public void Cycle()
        {
            state = (PartState)(((int)state + 1) % 3);
        }

        public bool HasError { get { return state == PartState.ERROR; } }

        public void SetRunning(bool running)
        {
            if (!HasError) state = running ? PartState.ON : PartState.OFF;
        }

        public void ClearError()
        {
            if (HasError) state = PartState.OFF;
        }

        public void Write(BinaryWriter writer, byte firstChannel, bool missing)
        {
            writer.Write(firstChannel);
            writer.Write((int)state);
            writer.Write((byte)(firstChannel + 1));
            writer.Write(missing ? int.MinValue : (int)Math.Round(temperature * 100));
            writer.Write((byte)(firstChannel + 2));
            writer.Write((int)seconds);
        }

        public override string ToString()
        {
            return string.Format("{0} {1:F2} C {2}s", state, temperature, (int)seconds);
        }
    }

    internal sealed class Device
    {
        private readonly Part[] parts;
        private readonly Stopwatch clock = new Stopwatch();
        private DeviceState state = DeviceState.STOP;
        private bool missing;

        public Device(int count)
        {
            parts = new Part[count];
            parts[0] = new Part(PartState.OFF, 36.50, 45296);
            if (count >= 2) parts[1] = new Part(PartState.OFF, 82.00, 8100);
            if (count >= 3) parts[2] = new Part(PartState.OFF, 47.25, 3600);
            // The clock belongs to the parts, independent of connections and START/STOP.
            clock.Start();
        }

        private void Update()
        {
            double now = clock.Elapsed.TotalSeconds;
            foreach (var part in parts) part.Update(now);
        }

        public string Control(char key)
        {
            Update();
            if (key >= '1' && key <= '3' && state != DeviceState.ON)
                return "장비 시작 후 파트 상태를 변경하세요.";
            switch (key)
            {
                case '1': case '2': case '3':
                    if (state == DeviceState.ON && key - '1' < parts.Length) parts[key - '1'].Cycle();
                    break;
                case 'm': missing = !missing; break;
                case 'f':
                    foreach (var part in parts) part.SetRunning(false);
                    state = state == DeviceState.ERROR ? DeviceState.STOP : DeviceState.ERROR;
                    break;
            }
            var line = new System.Text.StringBuilder(state.ToString());
            for (int i = 0; i < parts.Length; i++)
                line.AppendFormat(" | 파트 {0}: {1}{2}", i + 1, parts[i], i == 0 && missing ? " (온도 누락)" : "");
            return line.ToString();
        }

        private byte[] Measurements()
        {
            Update();
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write((byte)1); // TestId
                for (int i = 0; i < parts.Length; i++)
                    parts[i].Write(writer, (byte)(1 + 3 * i), missing && i == 0);
                return stream.ToArray();
            }
        }

        private static byte[] Error(byte[] request, byte code)
        {
            return Protocol.Reply(request, 0xff, request[5], code);
        }

        public byte[] Respond(byte[] request)
        {
            byte kind = request[5];
            if ((kind < 1 || kind > 4) && kind != 0x12) return Error(request, 1);
            if (request[4] != (kind == 2 ? 1 : 0)) return Error(request, 3);
            if (kind == 1)
                return Protocol.Reply(request, 0x81, (byte)state, (byte)(state == DeviceState.ON ? 1 : 0));
            if (kind == 0x12)
            {
                Update();
                foreach (var part in parts) part.ClearError();
                if (state == DeviceState.ERROR) state = DeviceState.STOP;
                return Protocol.Reply(request, 0x92);
            }
            if (state == DeviceState.ERROR && kind != 4) return Error(request, 4);

            switch (kind)
            {
                case 2: // START
                    if (request[6] == 0) return Error(request, 5);
                    if (request[6] != 1) return Error(request, (byte)(state == DeviceState.ON ? 2 : 5));
                    if (Array.Exists(parts, p => p.HasError)) return Error(request, 6);
                    Update();
                    foreach (var part in parts) part.SetRunning(true);
                    state = DeviceState.ON;
                    return Protocol.Reply(request, 0x82, 1);
                case 3: // READ
                    if (state != DeviceState.ON) return Error(request, 2);
                    return Protocol.Reply(request, 0x83, Measurements());
                case 4: // STOP
                    Update();
                    foreach (var part in parts) part.SetRunning(false);
                    if (state != DeviceState.ERROR) state = DeviceState.STOP;
                    return Protocol.Reply(request, 0x84);
                default:
                    return Error(request, 1);
            }
        }
    }
}
