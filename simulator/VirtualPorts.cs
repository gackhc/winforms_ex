using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Security.Principal;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;

namespace exSimulator
{
    internal sealed class VirtualPorts : IDisposable
    {
        private static readonly string Setup = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "com0com", "setupc.exe");
        private readonly FileStream lease;

        public string AppPort { get; private set; }
        public string SimulatorPort { get; private set; }

        private VirtualPorts(string appPort, string simulatorPort, FileStream lease)
        {
            AppPort = appPort;
            SimulatorPort = simulatorPort;
            this.lease = lease;
        }

        public static VirtualPorts Acquire()
        {
            string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "exSimulator", "VirtualPorts");
            Directory.CreateDirectory(directory);
            using (new FileStream(Path.Combine(directory, "pool.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                var ports = ReadPortMap();
                var saved = ReadSavedPairs(directory, ports);
                foreach (var pair in saved)
                {
                    var reusable = TryLease(directory, pair);
                    if (reusable == null) continue;
                    Console.WriteLine("가상 COM 포트 재사용 · 앱={0}", reusable.AppPort);
                    return reusable;
                }
                return Create(directory, saved);
            }
        }

        public void Dispose()
        {
            lease.Dispose();
        }

        private static Dictionary<string, string> ReadPortMap()
        {
            var ports = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            using (var map = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DEVICEMAP\SERIALCOMM"))
            {
                if (map != null)
                    foreach (string device in map.GetValueNames())
                    {
                        if (!device.StartsWith(@"\Device\com0com", StringComparison.OrdinalIgnoreCase)) continue;
                        string port = map.GetValue(device) as string;
                        if (port != null) ports[device] = port;
                    }
            }
            return ports;
        }

        private static List<string[]> ReadSavedPairs(string directory, Dictionary<string, string> ports)
        {
            var pairs = new List<string[]>();
            string path = Path.Combine(directory, "pairs.txt");
            if (!File.Exists(path)) return pairs;
            foreach (string row in File.ReadLines(path))
            {
                string[] fields = row.Split('|');
                string app, simulator;
                if (fields.Length == 4 && Regex.IsMatch(fields[0], @"^COM[1-9]\d*$") &&
                    Regex.IsMatch(fields[1], @"^COM[1-9]\d*$") && fields[0] != fields[1] &&
                    ports.TryGetValue(fields[2], out app) && ports.TryGetValue(fields[3], out simulator) &&
                    fields[0] == app && fields[1] == simulator)
                    pairs.Add(fields);
            }
            return pairs;
        }

        private static VirtualPorts TryLease(string directory, string[] pair)
        {
            FileStream file;
            try
            {
                file = new FileStream(Path.Combine(directory, pair[1] + ".lock"),
                    FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex)
            {
                int error = ex.HResult & 0xffff;
                if (error != 32 && error != 33) throw;
                return null;
            }
            return new VirtualPorts(pair[0], pair[1], file);
        }

        private static void SavePair(string directory, List<string[]> saved, string[] pair)
        {
            saved.Add(pair);
            string path = Path.Combine(directory, "pairs.txt");
            string pending = Path.Combine(directory, "pairs.tmp");
            File.WriteAllLines(pending, saved.Select(row => string.Join("|", row)));
            if (File.Exists(path)) File.Replace(pending, path, null);
            else File.Move(pending, path);
        }

        private static VirtualPorts Create(string directory, List<string[]> saved)
        {
            if (!File.Exists(Setup)) throw new FileNotFoundException("com0com 설치가 필요합니다.", Setup);
            Console.WriteLine("가상 COM 포트 생성 중 · Windows 관리자 권한을 확인하세요.");
            string key = Guid.NewGuid().ToString("N");
            using (var pipe = new NamedPipeServerStream("exSimulator-" + key, PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous))
            {
                var pending = pipe.BeginWaitForConnection(null, null);
                using (var host = Process.Start(new ProcessStartInfo(Process.GetCurrentProcess().MainModule.FileName,
                    "--pair-host " + key)
                {
                    UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden
                }))
                {
                    try
                    {
                        while (!pending.AsyncWaitHandle.WaitOne(200))
                            if (host.HasExited) throw new IOException("가상 COM 관리 프로세스를 시작하지 못했습니다.");
                        pipe.EndWaitForConnection(pending);
                        string line = new StreamReader(pipe).ReadLine();
                        if (line == null || !Regex.IsMatch(line, @"^COM[1-9]\d* COM[1-9]\d*$"))
                            throw new IOException(line ?? "가상 COM 포트 생성 실패");
                        string[] names = line.Split(' ');
                        var ports = ReadPortMap();
                        string appDevice = ports.FirstOrDefault(p => p.Value == names[0]).Key;
                        string simulatorDevice = ports.FirstOrDefault(p => p.Value == names[1]).Key;
                        if (appDevice == null || simulatorDevice == null)
                            throw new IOException("가상 COM 포트의 Windows 등록 정보를 확인할 수 없습니다.");
                        var pair = new[] { names[0], names[1], appDevice, simulatorDevice };
                        var acquired = TryLease(directory, pair);
                        if (acquired == null) throw new IOException("새 가상 COM 포트 쌍이 이미 사용 중입니다.");
                        try
                        {
                            SavePair(directory, saved, pair);
                            pipe.WriteByte(1);
                            pipe.Flush();
                            host.WaitForExit();
                            if (host.ExitCode != 0) throw new IOException("가상 COM 포트 쌍을 등록하지 못했습니다.");
                            return acquired;
                        }
                        catch { acquired.Dispose(); throw; }
                    }
                    finally
                    {
                        pipe.Dispose();
                        host.WaitForExit();
                        if (host.ExitCode == 2)
                            Console.Error.WriteLine("새 포트 쌍의 정리가 보류되었습니다. COM 포트 상태를 확인하세요.");
                    }
                }
            }
        }

        private static string Command(string args)
        {
            var info = new ProcessStartInfo(Setup, "--silent " + args)
            {
                WorkingDirectory = Path.GetDirectoryName(Setup),
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true
            };
            using (var p = Process.Start(info))
            {
                string output = p.StandardOutput.ReadToEnd();
                p.WaitForExit();
                if (p.ExitCode != 0) throw new IOException("setupc " + args + " failed: " + output);
                return output;
            }
        }

        private static string Pair(string list, int index)
        {
            string[] names = new string[2];
            foreach (var line in list.Split('\n'))
            {
                var side = Regex.Match(line, @"^\s*CNC([AB])" + index + @"\s");
                if (!side.Success) continue;
                var name = Regex.Match(line, @"(?:RealPortName|PortName)=(COM[0-9]+)\b", RegexOptions.IgnoreCase);
                names[side.Groups[1].Value == "A" ? 0 : 1] = name.Success ? name.Groups[1].Value.ToUpperInvariant() : "?";
            }
            return names.Any(n => n == null) ? null : string.Join(" ", names);
        }

        private static int FreeIndex(string list)
        {
            var active = new HashSet<int>();
            foreach (Match match in Regex.Matches(list, @"(?m)^\s*CNC[AB](\d+)\s"))
                active.Add(int.Parse(match.Groups[1].Value));
            var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (int id in active)
            {
                string pair = Pair(list, id);
                if (pair == null || pair.Contains("?") && list.Contains("PortName=COM#") &&
                    Regex.IsMatch(list, @"(?m)^\s*CNC[AB]" + id + @"\s.*PortName=COM#(?!.*RealPortName=COM\d+)"))
                    throw new IOException("가상 포트 쌍 " + id + "의 구성이 완료되지 않아 추가 생성을 중단했습니다.");
                listed.UnionWith(pair.Split(' '));
            }

            // setupc can stop listing a pair before Windows has removed both endpoints.
            using (var map = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\DEVICEMAP\SERIALCOMM"))
            {
                if (map != null)
                    foreach (string device in map.GetValueNames())
                    {
                        if (!device.StartsWith(@"\Device\com0com", StringComparison.OrdinalIgnoreCase)) continue;
                        string port = map.GetValue(device) as string;
                        if (port != null && !listed.Contains(port))
                            throw new IOException(port + " 정리가 보류되어 새 쌍을 만들지 않았습니다. 연결을 해제하고 PC를 다시 시작하세요.");
                    }
            }
            // Windows can retain the previous index until the rejected removal completes.
            int index = 0;
            using (var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Services\com0com\Parameters"))
                if (key != null && key.GetSubKeyNames().Any(n => n == "CNCA0" || n == "CNCB0")) index = 1;
            while (active.Contains(index)) index++;
            return index;
        }

        public static int Host(string key)
        {
            if (!Regex.IsMatch(key, "^[a-f0-9]{32}$")) return 1;
            using (var channel = new NamedPipeClientStream(".", "exSimulator-" + key, PipeDirection.InOut,
                PipeOptions.None, TokenImpersonationLevel.Identification))
            using (var gate = new Mutex(false, @"Local\exSimulator.VirtualPorts"))
            {
                channel.Connect(10000);
                var output = new StreamWriter(channel) { AutoFlush = true };
                try { gate.WaitOne(); } catch (AbandonedMutexException) { }
                int index = -1;
                string createdPair = null;
                try
                {
                    index = FreeIndex(Command("list"));
                    string created = Command("--wait 10 install " + index + " PortName=COM# PortName=COM#");
                    createdPair = Pair(created, index);
                    if (createdPair == null) throw new IOException("setupc에서 새 쌍을 확인할 수 없습니다: " + created);

                    var timer = Stopwatch.StartNew();
                    do
                    {
                        createdPair = Pair(Command("list"), index) ?? createdPair;
                        var ports = ReadPortMap().Values;
                        var names = createdPair.Split(' ');
                        if (names[0] != names[1] && names.All(ports.Contains))
                        {
                            output.WriteLine(createdPair);
                            if (channel.ReadByte() == 1) return 0;
                            break;
                        }
                        Thread.Sleep(300);
                    } while (timer.ElapsedMilliseconds < 10000);
                    throw new IOException("가상 포트 쌍 " + index + "을 등록하지 못했습니다 (" + createdPair + ").");
                }
                catch (IOException ex)
                {
                    try { output.WriteLine("COM 관리 · " + ex.Message); } catch (IOException) { }
                    // Roll back only a new pair whose identity we confirmed. Saved pairs stay installed.
                    try
                    {
                        if (createdPair != null && Pair(Command("list"), index) == createdPair)
                        {
                            string result = Command("--wait 10 remove " + index);
                            if (Pair(Command("list"), index) != null ||
                                ReadPortMap().Values.Intersect(createdPair.Split(' ')).Any() ||
                                Regex.IsMatch(result, "reboot|restart|veto", RegexOptions.IgnoreCase))
                                return 2;
                        }
                    }
                    catch (Exception) { return 2; }
                    return 1;
                }
                finally { gate.ReleaseMutex(); }
            }
        }
    }
}

