using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace exSimulator
{
    internal static class Protocol
    {
        public const int MaxPayload = 64;

        public static ushort Crc(IList<byte> bytes, int count)
        {
            int crc = 0xffff;
            for (int i = 0; i < count; i++)
            {
                crc ^= bytes[i];
                for (int bit = 0; bit < 8; bit++)
                    crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0 : 0xa001);
            }
            return (ushort)crc;
        }

        public static byte[] Reply(byte[] request, byte kind, params byte[] data)
        {
            byte[] frame = new byte[8 + data.Length];
            Array.Copy(request, frame, 4); // SOF, address and sequence
            frame[4] = (byte)data.Length;
            frame[5] = kind;
            data.CopyTo(frame, 6);
            ushort crc = Crc(frame, frame.Length - 2);
            frame[frame.Length - 2] = (byte)crc;
            frame[frame.Length - 1] = (byte)(crc >> 8);
            return frame;
        }
    }

    // One decoder per connection. Only validated frames reach the device.
    internal sealed class FrameDecoder
    {
        private readonly List<byte> buffer = new List<byte>();
        private readonly Stopwatch gap = Stopwatch.StartNew();

        public IEnumerable<byte[]> Feed(byte[] bytes, int count)
        {
            if (gap.ElapsedMilliseconds >= 1000) buffer.Clear();
            gap.Restart();
            for (int i = 0; i < count; i++) buffer.Add(bytes[i]);

            while (buffer.Count >= 2)
            {
                if (buffer[0] != 0xaa || buffer[1] != 0x55)
                {
                    buffer.RemoveAt(0);
                    continue;
                }
                if (buffer.Count < 5) yield break;
                int size = 8 + buffer[4];
                if (buffer[4] > Protocol.MaxPayload)
                {
                    buffer.RemoveAt(0);
                    continue;
                }
                if (buffer.Count < size) yield break;
                if (Protocol.Crc(buffer, size - 2) != (buffer[size - 2] | buffer[size - 1] << 8))
                {
                    buffer.RemoveAt(0);
                    continue;
                }
                byte[] frame = buffer.GetRange(0, size).ToArray();
                buffer.RemoveRange(0, size);
                yield return frame;
            }
        }
    }
}
