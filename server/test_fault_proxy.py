import socket
import threading
import time
import unittest

import fault_proxy


class EchoServer:
    def __init__(self):
        self.listener = socket.socket()
        self.listener.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        self.listener.bind(("127.0.0.1", 0))
        self.listener.listen(16)
        self.listener.settimeout(0.1)
        self.port = self.listener.getsockname()[1]
        self.stop = threading.Event()
        self.thread = threading.Thread(target=self._run, daemon=True)

    def start(self):
        self.thread.start()

    def close(self):
        self.stop.set()
        self.listener.close()
        self.thread.join(timeout=2)

    def _run(self):
        while not self.stop.is_set():
            try:
                connection, _address = self.listener.accept()
            except socket.timeout:
                continue
            except OSError:
                return
            threading.Thread(
                target=self._echo, args=(connection,), daemon=True).start()

    @staticmethod
    def _echo(connection):
        with connection:
            buffer = b""
            while True:
                try:
                    chunk = connection.recv(65536)
                except OSError:
                    return
                if not chunk:
                    return
                buffer += chunk
                while b"\n" in buffer:
                    line, buffer = buffer.split(b"\n", 1)
                    connection.sendall(line + b"\n")


def read_line(connection, timeout=2.0):
    connection.settimeout(timeout)
    data = bytearray()
    while b"\n" not in data:
        chunk = connection.recv(1)
        if not chunk:
            return None
        data.extend(chunk)
    return bytes(data).rstrip(b"\r\n")


class FaultProxyTests(unittest.TestCase):
    def setUp(self):
        self.echo = EchoServer()
        self.echo.start()
        self.proxy = fault_proxy.TcpFaultProxy(
            "127.0.0.1", 0, "127.0.0.1", self.echo.port)
        self.proxy.start()

    def tearDown(self):
        self.proxy.close()
        self.echo.close()

    def connect(self):
        client = socket.create_connection(
            (self.proxy.address[0], self.proxy.address[1]), timeout=2)
        client.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        client_port = client.getsockname()[1]
        deadline = time.monotonic() + 2
        while time.monotonic() < deadline:
            try:
                self.proxy.arm(client_port)
                return client, client_port
            except KeyError:
                time.sleep(0.005)
        self.fail("proxy did not register connected client")

    def test_duplicate_is_directional_and_type_filtered(self):
        client, client_port = self.connect()
        with client:
            self.proxy.arm(
                client_port,
                fault_proxy.fault_plan(
                    {"MSG"}, duplicate_every=1),
                fault_proxy.fault_plan(
                    {"OTHER"}, duplicate_every=1),
            )
            client.sendall(b"IGNORE 1\nMSG one\n")
            self.assertEqual(b"IGNORE 1", read_line(client))
            self.assertEqual(b"MSG one", read_line(client))
            self.assertEqual(b"MSG one", read_line(client))
        self.assertEqual(1, self.proxy.stats.duplicated)

    def test_drop_every_removes_matching_line(self):
        client, client_port = self.connect()
        with client:
            self.proxy.arm(
                client_port,
                fault_proxy.fault_plan({"MSG"}, drop_every=1),
                None,
            )
            client.sendall(b"IGNORE 1\nMSG dropped\nIGNORE 2\n")
            self.assertEqual(b"IGNORE 1", read_line(client))
            self.assertEqual(b"IGNORE 2", read_line(client))
        self.assertEqual(1, self.proxy.stats.dropped)

    def test_adjacent_matching_lines_are_reordered(self):
        client, client_port = self.connect()
        with client:
            self.proxy.arm(
                client_port,
                fault_proxy.fault_plan({"MSG"}, reorder_every=1),
                None,
            )
            client.sendall(b"MSG first\nMSG second\n")
            self.assertEqual(b"MSG second", read_line(client))
            self.assertEqual(b"MSG first", read_line(client))
        self.assertEqual(1, self.proxy.stats.reordered_pairs)

    def test_nonmatching_control_line_flushes_held_matching_line(self):
        client, client_port = self.connect()
        with client:
            self.proxy.arm(
                client_port,
                fault_proxy.fault_plan({"MSG"}, reorder_every=1),
                None,
            )
            client.sendall(b"MSG held\nLEASE_RELEASE box\n")
            self.assertEqual(b"MSG held", read_line(client))
            self.assertEqual(b"LEASE_RELEASE box", read_line(client))

    def test_disconnect_after_matching_count_closes_both_sides(self):
        client, client_port = self.connect()
        with client:
            self.proxy.arm(
                client_port,
                fault_proxy.fault_plan(
                    {"MSG"}, disconnect_after=2),
                None,
            )
            client.sendall(b"MSG one\n")
            self.assertEqual(b"MSG one", read_line(client))
            client.sendall(b"MSG two\n")
            self.assertIsNone(read_line(client))
        self.assertEqual(1, self.proxy.stats.disconnected)


if __name__ == "__main__":
    unittest.main()
