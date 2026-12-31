#!/usr/bin/env python3
"""
XingDu Account & Device Pairing Server (stdlib only: http.server + sqlite3)

Same-account devices report their 9-digit device code, access PIN and online
heartbeat. Every device signed in to the same account receives the peer list,
so computers can pair and connect directly (P2P) without typing IDs/IPs.
This service never relays remote-desktop media traffic.
"""

import base64
import hashlib
import hmac
import ipaddress
import json
import os
import re
import secrets
import signal
import sqlite3
import sys
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import parse_qs, urlparse

HOST = os.environ.get("XINGDU_ACCOUNT_HOST", "127.0.0.1")
PORT = int(os.environ.get("XINGDU_ACCOUNT_PORT", "8788"))
DB_PATH = os.environ.get("XINGDU_ACCOUNT_DB", "/var/lib/xingdu-account/accounts.db")

PBKDF2_ITERATIONS = 100000
SESSION_TTL_MS = 30 * 24 * 3600 * 1000
DEVICE_ONLINE_TTL_MS = 45 * 1000
LOGIN_MAX_FAILURES = 10
LOGIN_FAIL_WINDOW_MS = 5 * 60 * 1000
LOGIN_LOCKOUT_MS = 5 * 60 * 1000

USERNAME_RE = re.compile(r"^[A-Za-z0-9_.@\-\u4e00-\u9fa5]{3,32}$")

schema_ready = False
schema_lock = threading.Lock()


def now_ms() -> int:
    return int(time.time() * 1000)


def db_connect() -> sqlite3.Connection:
    conn = sqlite3.connect(DB_PATH, timeout=8)
    conn.row_factory = sqlite3.Row
    conn.execute("PRAGMA journal_mode=WAL")
    conn.execute("PRAGMA synchronous=NORMAL")
    return conn


def ensure_schema() -> None:
    global schema_ready
    if schema_ready:
        return
    with schema_lock:
        if schema_ready:
            return
        os.makedirs(os.path.dirname(DB_PATH) or ".", exist_ok=True)
        conn = db_connect()
        try:
            conn.executescript(
                """
                CREATE TABLE IF NOT EXISTS accounts (
                    id TEXT PRIMARY KEY,
                    username TEXT NOT NULL,
                    username_lower TEXT NOT NULL UNIQUE,
                    password_salt TEXT NOT NULL,
                    password_hash TEXT NOT NULL,
                    created_at_ms INTEGER NOT NULL
                );
                CREATE TABLE IF NOT EXISTS account_sessions (
                    token_hash TEXT PRIMARY KEY,
                    account_id TEXT NOT NULL,
                    created_at_ms INTEGER NOT NULL,
                    expires_at_ms INTEGER NOT NULL
                );
                CREATE INDEX IF NOT EXISTS idx_account_sessions_account
                    ON account_sessions(account_id);
                CREATE TABLE IF NOT EXISTS account_devices (
                    account_id TEXT NOT NULL,
                    device_id TEXT NOT NULL,
                    device_name TEXT NOT NULL,
                    device_code TEXT NOT NULL DEFAULT '',
                    pin TEXT NOT NULL DEFAULT '',
                    host_running INTEGER NOT NULL DEFAULT 0,
                    platform TEXT NOT NULL DEFAULT '',
                    machine_id TEXT NOT NULL DEFAULT '',
                    wallpaper_hash TEXT NOT NULL DEFAULT '',
                    wallpaper_data BLOB,
                    wallpaper_updated_at_ms INTEGER NOT NULL DEFAULT 0,
                    updated_at_ms INTEGER NOT NULL,
                    PRIMARY KEY (account_id, device_id)
                );
                CREATE TABLE IF NOT EXISTS rate_limits (
                    ip_hash TEXT PRIMARY KEY,
                    fail_count INTEGER NOT NULL,
                    window_start_ms INTEGER NOT NULL,
                    locked_until_ms INTEGER NOT NULL
                );
                CREATE TABLE IF NOT EXISTS account_removed_devices (
                    account_id TEXT NOT NULL,
                    device_id TEXT NOT NULL,
                    removed_at_ms INTEGER NOT NULL,
                    PRIMARY KEY (account_id, device_id)
                );
                """
            )
            columns = {
                row["name"]
                for row in conn.execute("PRAGMA table_info(account_devices)").fetchall()
            }
            if "machine_id" not in columns:
                conn.execute(
                    "ALTER TABLE account_devices ADD COLUMN machine_id TEXT NOT NULL DEFAULT ''"
                )
            if "wallpaper_hash" not in columns:
                conn.execute(
                    "ALTER TABLE account_devices ADD COLUMN wallpaper_hash TEXT NOT NULL DEFAULT ''"
                )
            if "wallpaper_data" not in columns:
                conn.execute("ALTER TABLE account_devices ADD COLUMN wallpaper_data BLOB")
            if "wallpaper_updated_at_ms" not in columns:
                conn.execute(
                    "ALTER TABLE account_devices ADD COLUMN wallpaper_updated_at_ms INTEGER NOT NULL DEFAULT 0"
                )
            conn.commit()
        finally:
            conn.close()
        schema_ready = True


def pbkdf2_hex(password: str, salt_hex: str) -> str:
    return hashlib.pbkdf2_hmac(
        "sha256", password.encode("utf-8"), bytes.fromhex(salt_hex), PBKDF2_ITERATIONS, dklen=32
    ).hex()


def sha256_hex(text: str) -> str:
    return hashlib.sha256(text.encode("utf-8")).hexdigest()


def normalize_username(raw) -> str:
    return raw.strip() if isinstance(raw, str) else ""


def validate_password(password) -> bool:
    return isinstance(password, str) and 6 <= len(password) <= 128


def timing_safe_equal(a: str, b: str) -> bool:
    return hmac.compare_digest(a.encode("utf-8"), b.encode("utf-8"))


def create_session(conn: sqlite3.Connection, account_id: str, now: int):
    token = secrets.token_hex(32)
    token_hash = sha256_hex(token)
    conn.execute(
        "INSERT INTO account_sessions (token_hash, account_id, created_at_ms, expires_at_ms) VALUES (?, ?, ?, ?)",
        (token_hash, account_id, now, now + SESSION_TTL_MS),
    )
    return token, now + SESSION_TTL_MS


def list_devices(conn: sqlite3.Connection, account_id: str, now: int):
    rows = conn.execute(
        """SELECT device_id, device_name, device_code, pin, host_running, platform, machine_id,
                  wallpaper_hash, wallpaper_updated_at_ms,
                  (wallpaper_data IS NOT NULL AND length(wallpaper_data) > 0) AS has_wallpaper,
                  updated_at_ms
           FROM account_devices WHERE account_id = ? ORDER BY updated_at_ms DESC""",
        (account_id,),
    ).fetchall()
    out = []
    for r in rows:
        host_running = int(r["host_running"]) == 1
        updated = int(r["updated_at_ms"]) or 0
        has_wallpaper = bool(r["wallpaper_hash"]) and int(r["has_wallpaper"] or 0) == 1
        out.append(
            {
                "device_id": r["device_id"],
                "device_name": r["device_name"],
                "device_code": r["device_code"] or "",
                "pin": r["pin"] or "",
                "host_running": host_running,
                "platform": r["platform"] or "",
                "machine_id": r["machine_id"] or "",
                "updated_at_ms": updated,
                "online": host_running and (now - updated) <= DEVICE_ONLINE_TTL_MS,
                "wallpaper_hash": (r["wallpaper_hash"] or "") if has_wallpaper else "",
                "wallpaper_updated_at_ms": int(r["wallpaper_updated_at_ms"] or 0) if has_wallpaper else 0,
            }
        )
    return out


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"
    server_version = "xingdu-account/1.0"

    def log_message(self, fmt, *args):
        sys.stderr.write("%s - %s\n" % (self.address_string(), fmt % args))

    # ---------- helpers ----------
    def send_json(self, body, status=200):
        data = json.dumps(body, ensure_ascii=False, separators=(",", ":")).encode("utf-8")
        self.send_response(status)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(data)))
        self.send_header("Cache-Control", "no-store")
        self.send_header("Access-Control-Allow-Origin", "*")
        self.send_header("Access-Control-Allow-Methods", "GET, POST, OPTIONS")
        self.send_header("Access-Control-Allow-Headers", "content-type, authorization")
        self.end_headers()
        try:
            self.wfile.write(data)
        except Exception:
            pass

    def send_error_json(self, status, error, message):
        self.send_json({"ok": False, "error": error, "message": message}, status)

    def read_json(self):
        try:
            length = int(self.headers.get("Content-Length", "0") or "0")
        except ValueError:
            length = 0
        if length <= 0 or length > 2_800_000:
            return None
        try:
            raw = self.rfile.read(length)
            body = json.loads(raw.decode("utf-8"))
            return body if isinstance(body, dict) else None
        except Exception:
            return None

    def client_ip(self) -> str:
        for header in ("CF-Connecting-IP", "X-Real-IP", "X-Forwarded-For"):
            value = self.headers.get(header)
            if value:
                ip = value.split(",")[0].strip()
                try:
                    ipaddress.ip_address(ip)
                    return ip
                except ValueError:
                    continue
        return self.client_address[0] if self.client_address else "unknown"

    def authenticate(self, conn):
        header = self.headers.get("Authorization", "")
        if not header.lower().startswith("bearer "):
            return None
        token = header[7:].strip()
        if len(token) < 32:
            return None
        token_hash = sha256_hex(token)
        row = conn.execute(
            """SELECT s.account_id AS account_id, s.expires_at_ms AS expires_at_ms, a.username AS username
               FROM account_sessions s JOIN accounts a ON a.id = s.account_id
               WHERE s.token_hash = ?""",
            (token_hash,),
        ).fetchone()
        if not row or int(row["expires_at_ms"]) <= now_ms():
            return None
        return {"account_id": row["account_id"], "username": row["username"], "token_hash": token_hash}

    def is_locked(self, conn, rl_key: str, now: int) -> bool:
        row = conn.execute(
            "SELECT locked_until_ms FROM rate_limits WHERE ip_hash = ?", (rl_key,)
        ).fetchone()
        return bool(row and int(row["locked_until_ms"]) > now)

    def record_failure(self, conn, rl_key: str, now: int) -> bool:
        row = conn.execute(
            "SELECT fail_count, window_start_ms, locked_until_ms FROM rate_limits WHERE ip_hash = ?",
            (rl_key,),
        ).fetchone()
        fail_count = 1
        window_start = now
        if row and (now - int(row["window_start_ms"])) < LOGIN_FAIL_WINDOW_MS:
            fail_count = int(row["fail_count"]) + 1
            window_start = int(row["window_start_ms"])
        locked_until = now + LOGIN_LOCKOUT_MS if fail_count >= LOGIN_MAX_FAILURES else 0
        conn.execute(
            """INSERT INTO rate_limits (ip_hash, fail_count, window_start_ms, locked_until_ms)
               VALUES (?, ?, ?, ?)
               ON CONFLICT(ip_hash) DO UPDATE SET
                 fail_count = excluded.fail_count,
                 window_start_ms = excluded.window_start_ms,
                 locked_until_ms = excluded.locked_until_ms""",
            (rl_key, fail_count, window_start, locked_until),
        )
        return locked_until > 0

    # ---------- HTTP verbs ----------
    def do_OPTIONS(self):
        self.send_json({}, 204)

    def do_GET(self):
        self.dispatch("GET")

    def do_POST(self):
        self.dispatch("POST")

    def dispatch(self, method: str):
        try:
            ensure_schema()
            path = self.path.split("?", 1)[0].rstrip("/") or "/"
            if path.startswith("/xingdu/"):
                path = path[len("/xingdu") :]
            if method == "GET" and path == "/health":
                self.send_json({"ok": True, "service": "xingdu-account"})
                return
            if not path.startswith("/v1/account/"):
                self.send_error_json(404, "not_found", "not found")
                return
            action = path[len("/v1/account/") :]
            conn = db_connect()
            try:
                if method == "POST" and action == "register":
                    self.handle_register(conn)
                elif method == "POST" and action == "login":
                    self.handle_login(conn)
                else:
                    auth = self.authenticate(conn)
                    if not auth:
                        self.send_error_json(401, "unauthorized", "登录已失效，请重新登录")
                        return
                    if method == "POST" and action == "logout":
                        conn.execute(
                            "DELETE FROM account_sessions WHERE token_hash = ?", (auth["token_hash"],)
                        )
                        conn.commit()
                        self.send_json({"ok": True})
                    elif method == "POST" and action == "device/report":
                        self.handle_report(conn, auth)
                    elif method == "POST" and action == "device/delete":
                        self.handle_device_delete(conn, auth)
                    elif method == "GET" and action == "device/wallpaper":
                        self.handle_device_wallpaper(conn, auth)
                    elif method == "GET" and action == "devices":
                        now = now_ms()
                        self.send_json(
                            {
                                "ok": True,
                                "now_ms": now,
                                "username": auth["username"],
                                "devices": list_devices(conn, auth["account_id"], now),
                            }
                        )
                    elif method == "GET" and action == "me":
                        self.send_json(
                            {
                                "ok": True,
                                "username": auth["username"],
                                "account_id": auth["account_id"],
                            }
                        )
                    else:
                        self.send_error_json(404, "not_found", "not found")
            finally:
                conn.close()
        except Exception as exc:  # noqa: BLE001
            self.send_error_json(500, "server_error", str(exc))

    # ---------- handlers ----------
    def handle_register(self, conn):
        body = self.read_json()
        if not body:
            self.send_error_json(400, "bad_request", "请求格式错误")
            return
        username = normalize_username(body.get("username"))
        password = body.get("password")
        if not USERNAME_RE.fullmatch(username):
            self.send_error_json(
                400, "invalid_username", "用户名需为 3-32 位字母、数字、下划线、点、@、横线或中文"
            )
            return
        if not validate_password(password):
            self.send_error_json(400, "invalid_password", "密码长度需为 6-128 位")
            return
        username_lower = username.lower()
        existing = conn.execute(
            "SELECT id FROM accounts WHERE username_lower = ?", (username_lower,)
        ).fetchone()
        if existing:
            self.send_error_json(409, "username_taken", "该用户名已被注册，请直接登录或更换用户名")
            return
        now = now_ms()
        account_id = secrets.token_hex(16)
        salt = secrets.token_hex(16)
        password_hash = pbkdf2_hex(password, salt)
        conn.execute(
            """INSERT INTO accounts (id, username, username_lower, password_salt, password_hash, created_at_ms)
               VALUES (?, ?, ?, ?, ?, ?)""",
            (account_id, username, username_lower, salt, password_hash, now),
        )
        token, expires_at = create_session(conn, account_id, now)
        conn.commit()
        self.send_json({"ok": True, "token": token, "username": username, "expires_at_ms": expires_at})

    def handle_login(self, conn):
        body = self.read_json()
        if not body:
            self.send_error_json(400, "bad_request", "请求格式错误")
            return
        username = normalize_username(body.get("username"))
        password = body.get("password") if isinstance(body.get("password"), str) else ""
        if not username or not password:
            self.send_error_json(400, "invalid_credentials", "请输入用户名和密码")
            return
        now = now_ms()
        ip_hash = sha256_hex("xingdu-account-rl-v1:" + self.client_ip())
        rl_key = "acct:%s:%s" % (ip_hash, username.lower())
        if self.is_locked(conn, rl_key, now):
            self.send_error_json(429, "rate_limited", "尝试次数过多，请稍后再试")
            return
        row = conn.execute(
            "SELECT id, username, password_salt, password_hash FROM accounts WHERE username_lower = ?",
            (username.lower(),),
        ).fetchone()
        valid = False
        if row:
            candidate = pbkdf2_hex(password, row["password_salt"])
            valid = timing_safe_equal(candidate, row["password_hash"])
        if not valid:
            locked = self.record_failure(conn, rl_key, now)
            conn.commit()
            if locked:
                self.send_error_json(429, "rate_limited", "尝试次数过多，请稍后再试")
            else:
                self.send_error_json(401, "invalid_credentials", "用户名或密码错误")
            return
        conn.execute("DELETE FROM rate_limits WHERE ip_hash = ?", (rl_key,))
        token, expires_at = create_session(conn, row["id"], now)
        conn.commit()
        self.send_json({"ok": True, "token": token, "username": row["username"], "expires_at_ms": expires_at})

    def handle_report(self, conn, auth):
        body = self.read_json()
        if not body:
            self.send_error_json(400, "bad_request", "请求格式错误")
            return
        raw_device_id = body.get("device_id")
        device_id = raw_device_id.strip()[:128] if isinstance(raw_device_id, str) else ""
        if len(device_id) < 6:
            self.send_error_json(400, "invalid_device", "设备标识无效")
            return
        raw_name = body.get("device_name")
        device_name = raw_name.strip()[:64] if isinstance(raw_name, str) and raw_name.strip() else "Windows 电脑"
        raw_code = body.get("device_code")
        device_code = re.sub(r"[^0-9]", "", raw_code or "")[:16] if isinstance(raw_code, str) else ""
        raw_pin = body.get("pin")
        pin = raw_pin.strip()[:64] if isinstance(raw_pin, str) else ""
        raw_platform = body.get("platform")
        platform = raw_platform.strip()[:32] if isinstance(raw_platform, str) else "windows"
        host_running = 1 if body.get("host_running") in (True, 1) else 0
        raw_machine_id = body.get("machine_id")
        machine_id = (
            re.sub(r"[^0-9a-zA-Z\-]", "", raw_machine_id)[:128].lower()
            if isinstance(raw_machine_id, str)
            else ""
        )
        raw_wp_hash = body.get("wallpaper_hash")
        wallpaper_hash = (
            re.sub(r"[^0-9a-fA-F]", "", raw_wp_hash)[:64].lower()
            if isinstance(raw_wp_hash, str)
            else ""
        )
        raw_wp_data = body.get("wallpaper_jpeg_base64")
        wallpaper_bytes = None
        if isinstance(raw_wp_data, str) and raw_wp_data.strip():
            encoded = raw_wp_data.strip()
            if encoded.startswith("data:"):
                comma = encoded.find(",")
                encoded = encoded[comma + 1 :] if comma >= 0 else ""
            if 0 < len(encoded) <= 1_800_000:
                try:
                    decoded = base64.b64decode(encoded, validate=True)
                    if 256 <= len(decoded) <= 1_300_000 and decoded[:3] == b"\xff\xd8\xff":
                        wallpaper_bytes = decoded
                except Exception:
                    wallpaper_bytes = None
        now = now_ms()
        removed = conn.execute(
            "SELECT 1 FROM account_removed_devices WHERE account_id = ? AND device_id = ?",
            (auth["account_id"], device_id),
        ).fetchone()
        if removed:
            # 设备已被账户移除：注销其登录态，并清除标记，允许之后重新登录注册
            conn.execute(
                "DELETE FROM account_removed_devices WHERE account_id = ? AND device_id = ?",
                (auth["account_id"], device_id),
            )
            conn.commit()
            self.send_error_json(401, "device_removed", "该设备已从账户中移除，已退出登录")
            return
        conn.execute(
            """INSERT INTO account_devices
                 (account_id, device_id, device_name, device_code, pin, host_running, platform, machine_id, updated_at_ms)
               VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?)
               ON CONFLICT(account_id, device_id) DO UPDATE SET
                 device_name = excluded.device_name,
                 device_code = excluded.device_code,
                 pin = excluded.pin,
                 host_running = excluded.host_running,
                 platform = excluded.platform,
                 machine_id = CASE WHEN excluded.machine_id <> '' THEN excluded.machine_id ELSE account_devices.machine_id END,
                 updated_at_ms = excluded.updated_at_ms""",
            (auth["account_id"], device_id, device_name, device_code, pin, host_running, platform, machine_id, now),
        )
        if machine_id:
            # 同一台物理机在重装或不同数据目录下可能生成新的 device_id，自动清理同账号旧的重复本机记录
            conn.execute(
                """DELETE FROM account_devices
                   WHERE account_id = ? AND machine_id = ? AND device_id <> ?""",
                (auth["account_id"], machine_id, device_id),
            )
        if wallpaper_bytes is not None:
            effective_hash = wallpaper_hash or hashlib.sha256(wallpaper_bytes).hexdigest()[:24]
            conn.execute(
                """UPDATE account_devices
                   SET wallpaper_hash = ?, wallpaper_data = ?, wallpaper_updated_at_ms = ?
                   WHERE account_id = ? AND device_id = ?""",
                (effective_hash, sqlite3.Binary(wallpaper_bytes), now, auth["account_id"], device_id),
            )
        conn.commit()
        self.send_json(
            {
                "ok": True,
                "now_ms": now,
                "username": auth["username"],
                "devices": list_devices(conn, auth["account_id"], now),
            }
        )

    def handle_device_delete(self, conn, auth):
        body = self.read_json()
        if not body:
            self.send_error_json(400, "bad_request", "请求格式错误")
            return
        raw_device_id = body.get("device_id")
        device_id = raw_device_id.strip()[:128] if isinstance(raw_device_id, str) else ""
        if len(device_id) < 6:
            self.send_error_json(400, "invalid_device", "设备标识无效")
            return
        now = now_ms()
        conn.execute(
            "DELETE FROM account_devices WHERE account_id = ? AND device_id = ?",
            (auth["account_id"], device_id),
        )
        conn.execute(
            """INSERT INTO account_removed_devices (account_id, device_id, removed_at_ms)
               VALUES (?, ?, ?)
               ON CONFLICT(account_id, device_id) DO UPDATE SET removed_at_ms = excluded.removed_at_ms""",
            (auth["account_id"], device_id, now),
        )
        conn.commit()
        self.send_json(
            {
                "ok": True,
                "now_ms": now,
                "username": auth["username"],
                "devices": list_devices(conn, auth["account_id"], now),
            }
        )

    def handle_device_wallpaper(self, conn, auth):
        qs = parse_qs(urlparse(self.path).query)
        device_id = (qs.get("device_id") or [""])[0].strip()[:128]
        if len(device_id) < 6:
            self.send_error_json(400, "invalid_device", "设备标识无效")
            return
        row = conn.execute(
            """SELECT wallpaper_data, wallpaper_hash
               FROM account_devices WHERE account_id = ? AND device_id = ?""",
            (auth["account_id"], device_id),
        ).fetchone()
        if not row or not row["wallpaper_data"]:
            self.send_error_json(404, "not_found", "该设备暂无封面")
            return
        data = bytes(row["wallpaper_data"])
        self.send_response(200)
        self.send_header("Content-Type", "image/jpeg")
        self.send_header("Content-Length", str(len(data)))
        self.send_header("Cache-Control", "private, max-age=300")
        self.send_header("Access-Control-Allow-Origin", "*")
        self.end_headers()
        try:
            self.wfile.write(data)
        except Exception:
            pass


def main():
    ensure_schema()
    server = ThreadingHTTPServer((HOST, PORT), Handler)
    server.daemon_threads = True

    def stop(signum, frame):
        threading.Thread(target=server.shutdown, daemon=True).start()

    signal.signal(signal.SIGTERM, stop)
    signal.signal(signal.SIGINT, stop)
    sys.stderr.write("xingdu-account listening on %s:%s db=%s\n" % (HOST, PORT, DB_PATH))
    sys.stderr.flush()
    try:
        server.serve_forever()
    finally:
        server.server_close()


if __name__ == "__main__":
    main()
