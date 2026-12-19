"""Black-box checks for the built console app. Python 3, standard library only."""
import contextlib
import pathlib
import re
import socket
import struct
import subprocess
import time
import unittest

ROOT = pathlib.Path(__file__).resolve().parent
EXE = ROOT / "bin" / "Release" / "exSimulator.exe"


def crc(data):
    value = 0xFFFF
    for byte in data:
        value ^= byte
        for _ in range(8):
            value = (value >> 1) ^ (0xA001 if value & 1 else 0)
    return struct.pack("<H", value)


def packet(seq, kind, data=b"", address=1):
    raw = bytes([0xAA, 0x55, address, seq, len(data), kind]) + data
    return raw + crc(raw)


def read_exact(sock, size):
    result = b""
    while len(result) < size:
        chunk = sock.recv(size - len(result))
        if not chunk:
            raise EOFError("Simulator disconnected")
        result += chunk
    return result


def receive(sock, heartbeat=False):
    while True:
        header = read_exact(sock, 5)
        frame = header + read_exact(sock, 3 + header[4])
        if heartbeat or frame[3:6] != b"\x00\x02\x81":
            return frame


@contextlib.contextmanager
def simulator(parts=2):
    with subprocess.Popen([str(EXE)], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                          text=True, encoding="utf-8") as proc:
        def menu(*numbers):
            proc.stdin.write("".join(map(str, numbers)))
            proc.stdin.flush()
            while True:
                line = proc.stdout.readline()
                if not line or "처리 실패" in line:
                    raise RuntimeError(line or "simulator closed")
                if "장비 활성화" in line:
                    return ("127.0.0.1", int(re.search(r"127\.0\.0\.1:(\d+)", line)[1]))
                if "[메인 메뉴]" in line:
                    return None

        try:
            assert "[메인 메뉴]" in "".join(proc.stdout.readline() for _ in range(3))
            endpoint = menu(1, 1, parts)
            menu()
            with socket.create_connection(endpoint, timeout=1) as client:
                yield client, menu, endpoint
        finally:
            if proc.poll() is None:
                proc.communicate("4\n", timeout=5)
            if proc.returncode:
                raise RuntimeError("Simulator exited with code %s" % proc.returncode)


class SimulatorTest(unittest.TestCase):
    def check_exchange(self, sock, request, expected):
        sock.sendall(request)
        self.assertEqual(receive(sock), expected)

    def values(self, sock, seq):
        sock.sendall(packet(seq, 3))
        reply = receive(sock)
        self.assertEqual(reply, packet(seq, 0x83, reply[6:-2]))
        self.assertEqual(reply[6:8], bytes([1, 1]))
        result = dict(struct.iter_unpack("<Bi", reply[8:-2]))
        self.assertEqual(set(result), set(range(1, 7)))
        return result

    def check_read_state(self, sock, seq, state):
        sock.sendall(packet(seq, 3))
        reply = receive(sock)
        self.assertEqual(len(reply), 40)
        self.assertEqual(reply, packet(seq, 0x83, reply[6:-2]))
        self.assertEqual(reply[6:8], bytes([state, int(state == 1)]))

    def test_multiple_tcp(self):
        with simulator(parts=1) as (first, key, endpoint):
            second = key(1, 1, 3)
            key()
            self.assertGreater(second[1], endpoint[1])
            with socket.create_connection(second, timeout=2) as other:
                self.check_exchange(first, packet(1, 2, b"\x01"), packet(1, 0x82, b"\x01"))
                self.check_exchange(other, packet(1, 1), packet(1, 0x81, b"\x00\x00"))
                key(2, 2, 2)
                self.check_exchange(other, packet(2, 1), packet(2, 0x81, b"\x02\x00"))
                self.check_exchange(first, packet(2, 1), packet(2, 0x81, b"\x01\x01"))
                first.sendall(packet(3, 3))
                self.assertEqual(len(receive(first)), 25)

    def test_single_key_and_enter_boundary(self):
        for size in (9, 10, 11):
            number = str(size) + ("\n" if size >= 10 else "")
            output = subprocess.check_output([str(EXE)], text=True, encoding="utf-8", timeout=10,
                input="111" * size + "2" + number + "2" + "3" + number + "1" + "04")
            self.assertEqual("번호 입력 후 Enter >" in output, size >= 10)
            self.assertIn("ERROR | 파트 1", output)
            self.assertIn("장비 삭제 완료", output)
            self.assertIn(f"장비 현황 · {size - 1}대", output)

    def test_menu_delete_and_cancel(self):
        output = subprocess.check_output([str(EXE)], text=True, encoding="utf-8",
            input="9\n1\n0\n1\n1\n3\n3\n1\n0\n0\n3\n1\n1\n0\n4\n")
        self.assertIn("장비 현황 · 1대", output)
        self.assertIn("장비 삭제 완료", output)
        self.assertIn("장비 현황 · 0대", output)
        self.assertIn("0부터 4", output)

    def test_part_counts(self):
        for count in (1, 2, 3):
            with simulator(count) as (s, key, _):
                self.check_exchange(s, packet(1, 2, b"\x01"), packet(1, 0x82, b"\x01"))
                s.sendall(packet(2, 3))
                reply = receive(s)
                self.assertEqual(len(reply), 10 + 15 * count)
                self.assertEqual(reply, packet(2, 0x83, reply[6:-2]))
                values = dict(struct.iter_unpack("<Bi", reply[8:-2]))
                self.assertEqual(list(values), list(range(1, 3 * count + 1)))
                if count == 3:
                    self.assertEqual(values[7], 1)
                    self.assertTrue(2200 <= values[8] <= 5500)
                    self.assertGreaterEqual(values[9], 3600)
                    key(2, 1, 1, 3)
                    s.sendall(packet(3, 3))
                    self.assertEqual(dict(struct.iter_unpack("<Bi", receive(s)[8:-2]))[7], 2)

    def test_heartbeat(self):
        with simulator() as (s, key, _):
            s.settimeout(5)
            for _ in range(2):
                start = time.monotonic()
                self.assertEqual(receive(s, True), packet(0, 0x81, b"\0\0"))
                self.assertTrue(2.8 < time.monotonic() - start < 3.5)
            self.check_exchange(s, packet(1, 2, b"\1"), packet(1, 0x82, b"\1"))
            self.assertEqual(receive(s, True), packet(0, 0x81, b"\1\1"))
            key(2, 1, 2)
            self.assertEqual(receive(s, True), packet(0, 0x81, b"\2\0"))

    def test_document_examples(self):
        doc = (ROOT.parent / "docs" / "protocol.md").read_text(encoding="utf-8")
        frames = [bytes.fromhex(s) for s in re.findall(r"^\| (?:송신|수신) .*?\x60(AA 55 [A-F0-9 ]+)\x60", doc, re.M)]
        self.assertEqual(len(frames), 4)
        with simulator() as (s, _, _endpoint):
            self.check_exchange(s, frames[0], frames[1])
            self.assertEqual(crc(frames[3][:-2]), frames[3][-2:])
            s.sendall(frames[2])
            reply = receive(s)
            self.assertEqual(reply[:8], frames[3][:8])
            self.assertEqual(crc(reply[:-2]), reply[-2:])
            before = dict(struct.iter_unpack("<Bi", reply[8:-2]))
            time.sleep(1.1)
            after = self.values(s, 3)
            self.assertGreater(after[2], before[2])
            self.assertLess(after[5], before[5])
            for channel in (3, 6):
                self.assertGreater(after[channel], before[channel])

    def test_stream_recovery_and_address(self):
        with simulator() as (s, _, _endpoint):
            good = packet(255, 1, address=1)
            bad = good[:-1] + bytes([good[-1] ^ 1])
            s.sendall(b"\x99\xaa\x55\x11\x00\x41" + bad + packet(1, 1, address=17) + good[:1])
            time.sleep(0.06)
            s.sendall(good[1:] + packet(0, 4, address=1))
            self.assertEqual(receive(s), packet(255, 0x81, b"\0\0", 1))
            self.assertEqual(receive(s), packet(0, 0x84, address=1))

    def test_commands_and_errors(self):
        with simulator() as (s, key, _endpoint):
            def check(seq, kind, data, reply, result):
                self.check_exchange(s, packet(seq, kind, data), packet(seq, reply, result))

            check(1, 1, b"", 0x81, b"\0\0")
            self.check_read_state(s, 2, 0)
            check(3, 7, b"", 0xff, b"\x07\x01")
            check(4, 2, b"", 0xff, b"\x02\x03")
            check(5, 2, b"\0", 0xff, b"\x02\x05")
            for seq in (6, 7):
                check(seq, 2, b"\x01", 0x82, b"\x01")
            check(8, 2, b"\x02", 0xff, b"\x02\x02")
            key(2, 1, 2)
            check(9, 1, b"", 0x81, b"\x02\x00")
            self.check_read_state(s, 10, 2)
            key(2, 1, 2)
            check(11, 1, b"", 0x81, b"\0\0")

    def test_control(self):
        with simulator() as (s, key, _):
            def check(seq, kind, data, reply, result):
                self.check_exchange(s, packet(seq, kind, data), packet(seq, reply, result))

            check(1, 0x10, b"", 0xff, b"\x10\x01")
            check(2, 0x11, b"", 0xff, b"\x11\x01")
            check(3, 0x12, b"\x01", 0xff, b"\x12\x03")
            check(4, 2, b"\x01", 0x82, b"\x01")
            key(2, 1, 1, 2)
            check(5, 2, b"\x01", 0xff, b"\x02\x06")
            check(6, 0x12, b"", 0x92, b"")
            self.assertEqual(self.values(s, 7)[4], 0)
            check(8, 4, b"", 0x84, b"")
            self.check_read_state(s, 9, 0)
            key(2, 1, 2)
            check(10, 2, b"\x01", 0xff, b"\x02\x04")
            check(11, 0x12, b"", 0x92, b"")
            check(12, 1, b"", 0x81, b"\x00\x00")

    def test_console_controls(self):
        with simulator() as (s, key, _endpoint):
            self.check_exchange(s, packet(1, 2, b"\1"), packet(1, 0x82, b"\1"))
            key(2, 1, 1, 1)
            key(2, 1, 1, 2)
            key(2, 1, 1, 2)
            key(2, 1, 3)
            values = self.values(s, 2)
            self.assertEqual((values[1], values[2], values[4]), (2, -2147483648, 0))
            key(2, 1, 5)
            s.sendall(packet(3, 1))
            bad = receive(s)
            self.assertNotEqual(crc(bad[:-2]), bad[-2:])
            key(2, 1, 7)
            key(2, 1, 4)
            s.sendall(packet(4, 1))
            with self.assertRaises(socket.timeout):
                receive(s)
            self.check_exchange(s, packet(5, 1), packet(5, 0x81, b"\1\1"))

    def test_live_reconnect_and_stop(self):
        with simulator() as (s, key, endpoint):
            self.check_exchange(s, packet(1, 2, b"\1"), packet(1, 0x82, b"\1"))
            before = self.values(s, 2)
            s.close()
            with socket.create_connection(endpoint, timeout=1) as other:
                self.check_exchange(other, packet(3, 1), packet(3, 0x81, b"\1\1"))
                self.check_exchange(other, packet(4, 4), packet(4, 0x84))
                time.sleep(1.2)
                self.check_exchange(other, packet(5, 2, b"\1"), packet(5, 0x82, b"\1"))
                after = self.values(other, 6)
                self.assertLessEqual(after[3] - before[3], 1)
                self.assertLess(after[2], before[2])
                self.assertLessEqual(after[6] - before[6], 1)
                key(2, 1, 1, 1)
                key(2, 1, 1, 1)  # first OFF, second ON
                before = self.values(other, 7)
                time.sleep(1.1)
                after = self.values(other, 8)
                self.assertEqual(after[3], before[3])
                self.assertGreater(after[6], before[6])


if __name__ == "__main__":
    unittest.main(verbosity=2)
