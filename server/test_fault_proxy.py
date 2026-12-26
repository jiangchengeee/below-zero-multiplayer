import socket
import threading
import time
import unittest

from fault_proxy import LineFaultProxy


class EchoServer:
    def __init__(self):
        self.listener = socket.socket()
        self.listener.bind(("127.0.0.1", 0))
        self.listener.listen()
        self.listener.settimeout(0.2)
        self.port = self.listener.getsockname()[1]
        self.stop = threading.Event()
        self.thread = threading.Thread(target=self._run, daemon=True)
        self.thread.start()

    def _run(self):
        while not self.stop.is_set():
            try:
                client, _ = self.listener.accept()
            except socket.timeout:
                continue
            except OSError:
                return
            threading.Thread(
                target=self._echo, args=(client,), daemon=True).start()

    @staticmethod
    def _echo(client):
        with client:
            while True:
                data = client.recv(4096)
                if not data:
                    return
                client.sendall(data)

    def close(self):
        self.stop.set()
        self.listener.close()
        self.thread.join(timeout=1)


class FaultProxyTests(unittest.TestCase):
    def setUp(self):
        self.echo = EchoServer()
        self.proxy = LineFaultProxy(
            "127.0.0.1", self.echo.port, "unit").start()

    def tearDown(self):
        self.proxy.close()
        self.echo.close()

    def connect(self):
        client = socket.create_connection(("127.0.0.1", self.proxy.port), 2)
        client.settimeout(2)
        self.addCleanup(client.close)
        return client

    def test_duplicate_drop_and_delayed_reorder(self):
        client = self.connect()
        self.proxy.add_rule("c2s", b"dup", "duplicate")
        self.proxy.add_rule("c2s", b"drop", "drop")
        self.proxy.add_rule(
            "c2s", b"slow", "delay", delay_seconds=0.12)

        client.sendall(b"dup\n")
        data = b""
        while data.count(b"\n") < 2:
            data += client.recv(4096)
        self.assertEqual(data, b"dup\ndup\n")

        client.sendall(b"drop\n")
        time.sleep(0.08)
        with self.assertRaises((socket.timeout, TimeoutError)):
            client.recv(4096)

        client.sendall(b"slow\nfast\n")
        data = b""
        while data.count(b"\n") < 2:
            data += client.recv(4096)
        self.assertEqual(data, b"fast\nslow\n")

        stats = self.proxy.stats()
        self.assertEqual(stats["duplicate"], 1)
        self.assertEqual(stats["drop"], 1)
        self.assertEqual(stats["delay"], 1)

    def test_prepended_pass_overrides_later_random_rule(self):
        client = self.connect()
        self.proxy.add_rule(
            "c2s", b"final", "drop", triggers=10)
        self.proxy.add_rule(
            "c2s", b"final", "pass", prepend=True)
        client.sendall(b"final\n")
        self.assertEqual(client.recv(4096), b"final\n")


if __name__ == "__main__":
    unittest.main()
