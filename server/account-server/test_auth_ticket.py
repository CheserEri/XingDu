"""T0.4 跨网鉴权回归测试：旧静态中继令牌拒绝 + 短期 UDP 票据生命周期。

运行：python server/account-server/test_auth_ticket.py
仅使用随机合成测试值，不含任何真实密钥/令牌。
"""
import importlib.util
import json
import os
import secrets
import sys
import tempfile
import threading
import unittest
import urllib.error
import urllib.request
from http.server import ThreadingHTTPServer

SERVER_PATH = os.path.join(os.path.dirname(os.path.abspath(__file__)), "server.py")
TEST_DIR = tempfile.mkdtemp(prefix="xingdu_ticket_test_")
os.environ["XINGDU_ACCOUNT_DB"] = os.path.join(TEST_DIR, "accounts.db")
os.environ["XINGDU_ACCOUNT_HOST"] = "127.0.0.1"
os.environ["XINGDU_ACCOUNT_PORT"] = "0"
os.environ["XINGDU_UDP_PORT"] = "0"
os.environ["XINGDU_RV_TLS_CERT"] = os.path.join(TEST_DIR, "missing.crt")
os.environ["XINGDU_RV_TLS_KEY"] = os.path.join(TEST_DIR, "missing.key")

_spec = importlib.util.spec_from_file_location("xingdu_account_server", SERVER_PATH)
server = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(server)


class FakeUdpSocket:
    def __init__(self):
        self.sent = []

    def sendto(self, data, addr):
        self.sent.append((addr, data.decode("utf-8", "replace").strip()))


class TicketAuthTest(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        server.ensure_schema()
        cls.httpd = ThreadingHTTPServer(("127.0.0.1", 0), server.Handler)
        cls.httpd.daemon_threads = True
        cls.base = "http://127.0.0.1:%d" % cls.httpd.server_address[1]
        cls.thread = threading.Thread(target=cls.httpd.serve_forever, daemon=True)
        cls.thread.start()
        cls.opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
        cls.token_a = cls.register("ticket_user_a")
        cls.token_b = cls.register("ticket_user_b")
        code, body = cls.post("/v1/account/device/report", {
            "device_id": "test-device-a",
            "device_name": "Test Host A",
            "device_code": "123456789",
            "host_running": True,
            "platform": "windows",
        }, cls.token_a)
        assert code == 200 and body.get("ok"), (code, body)

    @classmethod
    def tearDownClass(cls):
        cls.httpd.shutdown()
        cls.httpd.server_close()

    @classmethod
    def request(cls, method, path, body=None, token=None):
        data = json.dumps(body or {}).encode("utf-8") if method == "POST" else None
        req = urllib.request.Request(cls.base + path, data=data, method=method)
        if data is not None:
            req.add_header("Content-Type", "application/json")
        if token:
            req.add_header("Authorization", "Bearer " + token)
        try:
            with cls.opener.open(req, timeout=5) as resp:
                return resp.status, json.loads(resp.read().decode("utf-8"))
        except urllib.error.HTTPError as exc:
            try:
                return exc.code, json.loads(exc.read().decode("utf-8"))
            finally:
                exc.close()

    @classmethod
    def post(cls, path, body=None, token=None):
        return cls.request("POST", path, body, token)

    @classmethod
    def register(cls, username):
        code, body = cls.post("/v1/account/register", {"username": username, "password": "TestPass123!"})
        assert code == 200 and body.get("ok"), (code, body)
        return body["token"]

    @staticmethod
    def udp_control(sock, line, addr):
        start = len(sock.sent)
        server._udp_handle_control(sock, line.encode("utf-8"), addr)
        return list(sock.sent[start:])

    def issue_ticket(self, token, role):
        code, body = self.post("/v1/account/udp/ticket", {"role": role}, token)
        self.assertEqual(code, 200, body)
        self.assertTrue(body.get("ok"), body)
        self.assertRegex(body.get("ticket", ""), r"^[0-9a-f]{48}$")
        return body["ticket"]

    def test_legacy_static_token_rejected(self):
        legacy_token = secrets.token_hex(14)  # 28 位合成旧格式令牌，非真实密钥
        code, _ = self.post("/v1/account/udp/ticket", {"role": "host"}, None)
        self.assertEqual(code, 401)
        code, _ = self.post("/v1/account/udp/ticket", {"role": "host"}, legacy_token)
        self.assertEqual(code, 401)
        code, _ = self.post("/v1/account/udp/ticket",
                            {"role": "host", "relay_auth_token": legacy_token}, self.token_a)
        self.assertEqual(code, 400)
        sock = FakeUdpSocket()
        host_addr = ("192.0.2.10", 41000)
        reply = self.udp_control(sock, "XDC1 REG %s 123456789" % legacy_token, host_addr)
        self.assertEqual(reply[0][1], "XDC1 ERR auth")
        client_addr = ("192.0.2.20", 42000)
        reply = self.udp_control(sock, "XDC1 QUERY %s 123456789" % legacy_token, client_addr)
        self.assertEqual(reply[0][1], "XDC1 ERR auth")

    def test_ticket_flow_role_reuse_and_cross_account(self):
        host_addr = ("192.0.2.11", 41001)
        client_addr = ("192.0.2.21", 42001)
        host_ticket = self.issue_ticket(self.token_a, "host")
        sock = FakeUdpSocket()
        # 角色不匹配被拒绝，且不消耗该票据
        reply = self.udp_control(sock, "XDC1 QUERY %s 123456789" % host_ticket, client_addr)
        self.assertEqual(reply[0][1], "XDC1 ERR auth")
        reply = self.udp_control(sock, "XDC1 REG %s 123456789" % host_ticket, host_addr)
        self.assertEqual(reply[0][1], "XDC1 OK %d" % server.UDP_HOST_TTL_MS)
        # 一次性：重复使用失败
        reply = self.udp_control(sock, "XDC1 REG %s 123456789" % host_ticket, host_addr)
        self.assertEqual(reply[0][1], "XDC1 ERR auth")

        client_ticket = self.issue_ticket(self.token_a, "client")
        sock = FakeUdpSocket()
        reply = self.udp_control(sock, "XDC1 QUERY %s 123456789" % client_ticket, client_addr)
        peer_lines = [t for a, t in reply if a == client_addr]
        self.assertTrue(peer_lines and peer_lines[0].startswith("XDC1 PEER "), reply)
        self.assertEqual(reply[0][0], host_addr)
        self.assertTrue(reply[0][1].startswith("XDC1 PUNCH "), reply)
        reply = self.udp_control(sock, "XDC1 QUERY %s 123456789" % client_ticket, client_addr)
        self.assertEqual(reply[0][1], "XDC1 ERR auth")

        # 跨账号：账号 B 的控制端票据查不到账号 A 的宿主
        ticket_b = self.issue_ticket(self.token_b, "client")
        reply = self.udp_control(FakeUdpSocket(), "XDC1 QUERY %s 123456789" % ticket_b, client_addr)
        self.assertEqual(reply[0][1], "XDC1 NOHOST")

    def test_expired_ticket_rejected(self):
        ticket = self.issue_ticket(self.token_a, "host")
        with server._udp_lock:
            server._udp_tickets[ticket]["expires_ms"] = server.now_ms() - 1
        sock = FakeUdpSocket()
        reply = self.udp_control(sock, "XDC1 REG %s 123456789" % ticket, ("192.0.2.12", 41002))
        self.assertEqual(reply[0][1], "XDC1 ERR auth")


if __name__ == "__main__":
    print("account server test module:", os.path.basename(SERVER_PATH), "db:", os.path.basename(os.environ["XINGDU_ACCOUNT_DB"]))
    unittest.main(verbosity=2)
