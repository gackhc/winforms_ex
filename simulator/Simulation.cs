using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Ports;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Threading;

namespace exSimulator
{
    internal sealed class Unit
    {
        public readonly byte Address;
        public readonly int Parts;
        private readonly Device device;
        private bool trace, drop, corrupt;
        public volatile bool Heartbeat = true;

        public Unit(byte address, int parts)
        {
            Address = address;
            Parts = parts;
            device = new Device(parts);
        }

        public string Status()
        {
            lock (device) return device.Control('s');
        }

        public string Execute(int action, int part)
        {
            lock (device)
            {
                switch (action)
                {
                    case 1: return device.Control((char)('0' + part));
                    case 2: return device.Control('f');
                    case 3: return device.Control('m');
                    case 4: drop = true; return "다음 응답을 한 번 생략합니다.";
                    case 5: corrupt = true; return "다음 응답에 CRC 오류를 넣습니다.";
                    case 6: trace = !trace; return "HEX 출력 " + (trace ? "켜짐" : "꺼짐");
                    case 7: Heartbeat = !Heartbeat; return "하트비트 " + (Heartbeat ? "켜짐" : "꺼짐");
                    default: throw new ArgumentOutOfRangeException("action");
                }
            }
        }

        public byte[] Reply(byte[] request)
        {
            lock (device)
            {
                if (trace) Console.WriteLine("ID={0} RX {1}", Address, BitConverter.ToString(request));
                byte[] response = device.Respond(request);
                if (drop) { drop = false; return null; }
                if (corrupt) { corrupt = false; response[response.Length - 1] ^= 1; }
                if (trace) Console.WriteLine("ID={0} TX {1}", Address, BitConverter.ToString(response));
                return response;
            }
        }

        public byte[] StatusBeat()
        {
            lock (device)
            {
                var frame = device.Respond(new byte[] { 0xaa, 0x55, Address, 0, 0, 1 });
                if (trace) Console.WriteLine("ID={0} HB {1}", Address, BitConverter.ToString(frame));
                return frame;
            }
        }
    }

    internal sealed class Bus : IDisposable
    {
        public readonly Dictionary<byte, Unit> Units = new Dictionary<byte, Unit>();
        public VirtualPorts Ports;
        public string Mode, Name, AppPort;
        public int Baud;
        private volatile bool stopping, connected;
        private volatile bool serialWriteTimedOut;
        private readonly ManualResetEventSlim ready = new ManualResetEventSlim();
        private Thread worker;
        private volatile Exception failure;
        public bool Failed { get { return failure != null; } }
        private readonly byte[] Input = new byte[512];
        public string Endpoint
        {
            get { return Mode == "TCP/IP" ? "TCP/IP 127.0.0.1:" + Name :
                Mode + " 앱=" + AppPort + " " + Baud + "bps"; }
        }
        public string State
        {
            get
            {
                var error = failure;
                if (error != null)
                {
                    string detail = Mode == "TCP/IP" ? error.Message :
                        Regex.Replace(error.Message, @"\b" + Regex.Escape(Name) + @"\b",
                            "시뮬레이터 포트", RegexOptions.IgnoreCase);
                    return "통신 실패 (" + detail + ")";
                }
                if (Mode == "TCP/IP") return connected ? "연결됨" : "연결 대기";
                return serialWriteTimedOut ? "포트 열림 · 송신 지연" : "포트 열림";
            }
        }

        public void Start()
        {
            worker = new Thread(Run) { IsBackground = true };
            worker.Start();
            ready.Wait();
            if (Failed) throw new IOException(failure.Message);
        }

        public void Dispose()
        {
            stopping = true;
            if (worker != null && worker.IsAlive) worker.Join();
            ready.Dispose();
            if (Ports != null) Ports.Dispose();
        }

        private void Run()
        {
            try
            {
                if (Mode == "TCP/IP") RunTcp(int.Parse(Name));
                else RunSerial(Name, Mode == "RS-485");
            }
            catch (Exception ex)
            {
                failure = ex;
                if (ready.IsSet) Console.WriteLine("{0} | {1}", Endpoint, State);
            }
            finally { ready.Set(); }
        }

        private byte[] Reply(byte[] frame)
        {
            lock (Units)
            {
                Unit unit;
                return Units.TryGetValue(frame[2], out unit) ? unit.Reply(frame) : null;
            }
        }

        private void RunTcp(int port)
        {
            TcpListener listener;
            while (true)
            {
                if (port > 65535) throw new IOException("사용 가능한 TCP 포트가 없습니다.");
                listener = new TcpListener(IPAddress.Loopback, port);
                listener.ExclusiveAddressUse = true;
                try { listener.Start(); break; }
                catch (SocketException e)
                {
                    listener.Stop();
                    if (e.SocketErrorCode != SocketError.AddressAlreadyInUse && e.SocketErrorCode != SocketError.AccessDenied) throw;
                    port++;
                }
            }
            Name = port.ToString();
            ready.Set();
            try
            {
                while (!stopping)
                {
                    if (!listener.Pending()) { Thread.Sleep(20); continue; }
                    using (var client = listener.AcceptTcpClient())
                    {
                        connected = true;
                        try
                        {
                            client.NoDelay = true;
                            client.SendTimeout = 1000;
                            var decoder = new FrameDecoder();
                            NetworkStream stream = client.GetStream();
                            var beat = System.Diagnostics.Stopwatch.StartNew();
                            while (client.Connected)
                            {
                                if (stopping) return;
                                if (beat.ElapsedMilliseconds >= 3000)
                                {
                                    foreach (var unit in Units.Values)
                                    {
                                        if (!unit.Heartbeat) continue;
                                        byte[] status = unit.StatusBeat();
                                        stream.Write(status, 0, status.Length);
                                    }
                                    beat.Restart();
                                }
                                if (!client.Client.Poll(20000, SelectMode.SelectRead)) continue;
                                int count = stream.Read(Input, 0, Input.Length);
                                if (count == 0) break;
                                foreach (byte[] frame in decoder.Feed(Input, count))
                                {
                                    byte[] reply = Reply(frame);
                                    if (reply != null) stream.Write(reply, 0, reply.Length);
                                }
                            }
                        }
                        catch (IOException e) { Console.WriteLine(e.Message); }
                        catch (SocketException e) { Console.WriteLine(e.Message); }
                        connected = false;
                    }
                }
            }
            finally { listener.Stop(); }
        }

        private static void OpenSerialPort(SerialPort port)
        {
            // The Windows serial enumerator can briefly hold a newly installed port.
            var elapsed = Stopwatch.StartNew();
            while (true)
            {
                try
                {
                    port.Open();
                    return;
                }
                catch (UnauthorizedAccessException error)
                {
                    if (elapsed.ElapsedMilliseconds >= 3000)
                        throw new IOException(port.PortName + "을 열 수 없습니다. 다른 프로그램에서 이 포트를 사용 중인지 확인하세요.", error);
                    Thread.Sleep(150);
                }
            }
        }

        private bool TryWriteSerialFrame(SerialPort port, byte[] frame)
        {
            try
            {
                port.Write(frame, 0, frame.Length);
                serialWriteTimedOut = false;
                return true;
            }
            catch (TimeoutException)
            {
                if (!serialWriteTimedOut)
                    Console.WriteLine("{0} | 시리얼 송신 시간 초과 · 포트는 열린 상태로 유지합니다.", Endpoint);
                serialWriteTimedOut = true;
                return false;
            }
        }

        private void RunSerial(string name, bool rs485)
        {
            using (var port = new SerialPort(name, Baud, Parity.None, 8, StopBits.One))
            {
                port.Handshake = Handshake.None;
                port.ReadTimeout = 50;
                port.WriteTimeout = 1000;
                OpenSerialPort(port);
                ready.Set();
                var decoder = new FrameDecoder();
                byte[] lastReply = null;
                var beat = Stopwatch.StartNew();
                while (!stopping)
                {
                    int count;
                    if (!rs485 && Units.Values.First().Heartbeat && beat.ElapsedMilliseconds >= 3000 && port.BytesToRead == 0 && port.BytesToWrite == 0)
                    {
                        var status = Units.Values.First().StatusBeat();
                        TryWriteSerialFrame(port, status);
                        beat.Restart();
                    }
                    try { count = port.Read(Input, 0, Input.Length); }
                    catch (TimeoutException) { continue; }
                    foreach (byte[] frame in decoder.Feed(Input, count))
                    {
                        // Some auto-direction adapters echo their own transmission.
                        if (frame[5] == 0x81 && frame[3] == 0) continue;
                        if (rs485 && lastReply != null && frame.SequenceEqual(lastReply)) continue;
                        byte[] reply = Reply(frame);
                        if (reply == null) continue;
                        if (TryWriteSerialFrame(port, reply)) lastReply = reply;
                    }
                }
            }
        }
    }
}
