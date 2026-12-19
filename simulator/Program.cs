using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

[assembly: System.Reflection.AssemblyFileVersion("1.0.3.0")]

namespace exSimulator
{
    internal static class Program
    {
        private static readonly List<Bus> buses = new List<Bus>();
        private static int nextPort = 9000;

        public static int Main(string[] args)
        {
            // Private IPC entry point for the elevated COM manager.
            if (args.Length == 2 && args[0] == "--pair-host")
                return VirtualPorts.Host(args[1]);

            Console.OutputEncoding = new UTF8Encoding(false);
            Console.WriteLine("exSimulator   |   한 자리 메뉴는 즉시 선택 · 두 자리 번호가 있는 목록은 Enter로 확정");
            try
            {
                while (true)
                {
                    Console.WriteLine("\n[메인 메뉴]");
                    Console.WriteLine("0. 장비 목록 (현황)   1. 장비 추가   2. 장비별 명령   3. 장비 삭제   4. 종료");
                    try
                    {
                        switch (ReadNumber(4))
                        {
                            case 0: ListDevices(); break;
                            case 1: Add(); break;
                            case 2: Command(); break;
                            case 3: Delete(); break;
                            case 4: return 0;
                        }
                    }
                    catch (EndOfStreamException) { return 0; }
                    catch (Exception e) { Console.WriteLine("처리 실패 · " + e.Message); }
                }
            }
            finally
            {
                foreach (var bus in buses) Close(bus);
                Console.WriteLine("시뮬레이터 종료");
            }
        }

        private static int ReadNumber(int max)
        {
            if (max >= 10)
            {
                while (true)
                {
                    Console.Write("번호 입력 후 Enter > ");
                    string line = Console.ReadLine();
                    if (line == null) throw new EndOfStreamException();
                    if (line.Length == 0) continue;
                    int number;
                    if (int.TryParse(line, out number) && number >= 0 && number <= max) return number;
                    Console.WriteLine("0부터 {0}까지의 번호를 입력하세요.", max);
                }
            }
            Console.Write("선택 > ");
            while (true)
            {
                int key = Console.IsInputRedirected ? Console.Read() : Console.ReadKey(true).KeyChar;
                if (key < 0) throw new EndOfStreamException();
                if (key == '\r' || key == '\n' || key == 0) continue;
                int digit = key - '0';
                if (digit >= 0 && digit <= max)
                {
                    Console.WriteLine(digit);
                    return digit;
                }
                Console.Write("0부터 {0}까지의 번호를 입력하세요.\n선택 > ", max);
            }
        }

        private static int Choose(string title, params string[] choices)
        {
            Console.WriteLine("\n[" + title + "]");
            for (int i = 0; i < choices.Length; i++)
                Console.WriteLine("{0}. {1}", i + 1, choices[i]);
            Console.WriteLine("0. 메인 메뉴로 돌아가기");
            return ReadNumber(choices.Length);
        }

        private static void Add()
        {
            int mode = Choose("통신 방식", "TCP/IP", "RS-232", "RS-485");
            if (mode == 0) return;
            int parts = Choose("기본 장비", "Type 1 · 파트 1개", "Type 2 · 파트 2개", "Type 3 · 파트 3개");
            if (parts == 0) return;

            Bus shared = null;
            if (mode == 3)
            {
                var available = buses.Where(b => b.Mode == "RS-485" && !b.Failed && b.Units.Count < 247).ToList();
                if (available.Count > 0)
                {
                    var options = new List<string> { "별도 가상 포트 쌍 사용" };
                    options.AddRange(available.Select(b => "기존 버스 공유 · " + b.Endpoint));
                    int choice = Choose("RS-485 연결", options.ToArray());
                    if (choice == 0) return;
                    if (choice > 1) shared = available[choice - 2];
                }
            }
            int baud = 9600;
            if (mode != 1 && shared == null)
            {
                int[] speeds = { 9600, 19200, 38400, 57600, 115200, 4800 };
                int speed = Choose("통신 속도", speeds.Select(n => n + " bps").ToArray());
                if (speed == 0) return;
                baud = speeds[speed - 1];
            }

            var bus = shared ?? new Bus { Mode = new[] { "", "TCP/IP", "RS-232", "RS-485" }[mode], Baud = baud };
            byte id = 1;
            while (bus.Units.ContainsKey(id)) id++;
            var unit = new Unit(id, parts);
            lock (bus.Units) bus.Units.Add(id, unit);
            if (shared == null)
            {
                try
                {
                    if (mode == 1) bus.Name = nextPort.ToString();
                    else
                    {
                        bus.Ports = VirtualPorts.Acquire();
                        bus.AppPort = bus.Ports.AppPort;
                        bus.Name = bus.Ports.SimulatorPort;
                    }
                    bus.Start();
                    if (mode == 1) nextPort = int.Parse(bus.Name) + 1;
                    buses.Add(bus);
                }
                catch { Close(bus); throw; }
            }
            Console.WriteLine("\n장비 활성화 | " + Describe(bus, unit));
        }

        private static string Describe(Bus bus, Unit unit)
        {
            return bus.Endpoint + " | ID=" + unit.Address + " | Type " + unit.Parts +
                " | " + bus.State + " | " + unit.Status();
        }

        private static List<Tuple<Bus, Unit>> ListDevices(bool selecting = false)
        {
            var entries = buses.SelectMany(b => b.Units.Values.OrderBy(u => u.Address)
                .Select(u => Tuple.Create(b, u))).ToList();
            if (selecting && entries.Count > 0) return entries;
            Console.WriteLine("\n[장비 현황 · {0}대]", entries.Count);
            if (entries.Count == 0) Console.WriteLine("등록된 장비가 없습니다.");
            for (int i = 0; i < entries.Count; i++)
                Console.WriteLine("{0}. {1}", i + 1, Describe(entries[i].Item1, entries[i].Item2));
            return entries;
        }

        private static Tuple<Bus, Unit> SelectDevice()
        {
            var entries = ListDevices(true);
            if (entries.Count == 0) return null;
            int index = Choose("장비 선택", entries.Select(entry => Describe(entry.Item1, entry.Item2)).ToArray());
            return index == 0 ? null : entries[index - 1];
        }

        private static void Command()
        {
            var selected = SelectDevice();
            if (selected == null) return;
            var bus = selected.Item1;
            var unit = selected.Item2;
            var commands = new List<string> { "파트 상태 변경", "장비 오류 발생 / 해제", "파트 1 온도 누락 / 복구",
                "다음 응답 누락", "다음 응답 CRC 오류", "패킷 HEX 출력 켜기 / 끄기" };
            if (bus.Mode != "RS-485") commands.Add("하트비트 켜기 / 끄기");
            int action = Choose("장비별 명령", commands.ToArray());
            if (action == 0) return;
            int part = 0;
            if (action == 1)
            {
                part = Choose("파트 선택", Enumerable.Range(1, unit.Parts).Select(i => "파트 " + i).ToArray());
                if (part == 0) return;
            }
            Console.WriteLine(unit.Execute(action, part));
        }

        private static void Delete()
        {
            var selected = SelectDevice();
            if (selected == null || Choose("선택한 장비를 삭제할까요?", "삭제") != 1) return;
            var bus = selected.Item1;
            if (bus.Units.Count == 1)
            {
                buses.Remove(bus);
                Close(bus);
            }
            else lock (bus.Units) bus.Units.Remove(selected.Item2.Address);
            Console.WriteLine("장비 삭제 완료");
        }

        private static void Close(IDisposable bus)
        {
            try { bus.Dispose(); }
            catch (Exception e) { Console.Error.WriteLine("포트 정리 실패 · " + e.Message); }
        }
    }
}
