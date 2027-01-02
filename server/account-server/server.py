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
import socket
import socketserver
import sqlite3
import ssl
import sys
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import parse_qs, urlparse

HOST = os.environ.get("XINGDU_ACCOUNT_HOST", "127.0.0.1")
PORT = int(os.environ.get("XINGDU_ACCOUNT_PORT", "8788"))
DB_PATH = os.environ.get("XINGDU_ACCOUNT_DB", "/var/lib/xingdu-account/accounts.db")
# Rendezvous broker: TCP signaling only (exchanges NAT-mapped endpoints for hole punching).
# Media / control traffic never goes through this service.
RV_HOST = os.environ.get("XINGDU_RV_HOST", "0.0.0.0")
RV_PORT = int(os.environ.get("XINGDU_RV_PORT", "39490"))
RV_TLS_CERT = os.environ.get("XINGDU_RV_TLS_CERT", "/etc/letsencrypt/live/sanzhisan.xyz/fullchain.pem")
RV_TLS_KEY = os.environ.get("XINGDU_RV_TLS_KEY", "/etc/letsencrypt/live/sanzhisan.xyz/privkey.pem")
RV_HOST_TTL_MS = 60 * 1000
# UDP side-channel broker: one-time UDP tickets (issued over HTTPS), light NAT endpoint
# rendezvous for UDP hole punching, and ciphertext-only relay fallback (rate limited).
UDP_HOST = os.environ.get("XINGDU_UDP_HOST", "0.0.0.0")
UDP_PORT = int(os.environ.get("XINGDU_UDP_PORT", "39491"))
UDP_TICKET_TTL_MS = 120 * 1000
UDP_HOST_TTL_MS = 90 * 1000
UDP_ROOM_TTL_MS = 120 * 1000
UDP_RELAY_MAX_BPS = int(os.environ.get("XINGDU_RELAY_MAX_BPS", "4000000"))
UDP_RELAY_MAX_ROOMS = int(os.environ.get("XINGDU_RELAY_MAX_ROOMS", "64"))
UDP_RELAY_BURST_SECS = 0.25
UDP_RELAY_MAX_PACKET = 1400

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
            if "lan_port" not in columns:
                conn.execute(
                    "ALTER TABLE account_devices ADD COLUMN lan_port INTEGER NOT NULL DEFAULT 0"
                )
            if "wan_ip" not in columns:
                conn.execute(
                    "ALTER TABLE account_devices ADD COLUMN wan_ip TEXT NOT NULL DEFAULT ''"
                )
            if "custom_name" not in columns:
                # 云端自定义别名（任一登录设备可改名，优先于被控端自报 device_name）
                conn.execute(
                    "ALTER TABLE account_devices ADD COLUMN custom_name TEXT NOT NULL DEFAULT ''"
                )
            # 安全：清空历史上保存过的设备 PIN（账号服务不再保存设备访问凭据）
            conn.execute("UPDATE account_devices SET pin = '' WHERE pin <> ''")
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
        """SELECT device_id, device_name, custom_name, device_code, pin, host_running, platform, machine_id,
                  lan_port, wan_ip,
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
        custom_name = (r["custom_name"] or "").strip()
        reported_name = r["device_name"]
        out.append(
            {
                "device_id": r["device_id"],
                "device_name": custom_name if custom_name else reported_name,
                "custom_name": custom_name,
                "reported_name": reported_name,
                "device_code": r["device_code"] or "",
                "pin": "",
                "host_running": host_running,
                "platform": r["platform"] or "",
                "machine_id": r["machine_id"] or "",
                "lan_port": int(r["lan_port"] or 0),
                "wan_ip": (r["wan_ip"] or "").strip(),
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
                    elif method == "POST" and action == "device/rename":
                        self.handle_device_rename(conn, auth)
                    elif method == "POST" and action == "udp/ticket":
                        self.handle_udp_ticket(auth)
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

    def handle_udp_ticket(self, auth):
        """签发一次性 UDP 打洞/中继票据（通过已认证 HTTPS 获取，令牌不进入 UDP）。"""
        try:
            body = self.read_json() or {}
        except Exception:
            body = {}
        # T0.4: 静态中继令牌已废弃，票据只能凭账号会话 Bearer 在线短期签发
        for legacy_key in ("relay_auth_token", "relay_token", "relay_secret"):
            if legacy_key in body:
                self.send_error_json(400, "legacy_token_disabled", "静态中继令牌已停用，请使用短期票据")
                return
        role = str(body.get("role") or "").strip().lower()
        if role not in ("host", "client"):
            role = ""
        now = now_ms()
        ticket = secrets.token_hex(24)
        with _udp_lock:
            for key in [k for k, v in _udp_tickets.items() if v["expires_ms"] <= now]:
                _udp_tickets.pop(key, None)
            if len(_udp_tickets) > 4096:
                oldest = sorted(_udp_tickets.items(), key=lambda kv: kv[1]["expires_ms"])[:1024]
                for key, _ in oldest:
                    _udp_tickets.pop(key, None)
            _udp_tickets[ticket] = {
                "account_id": auth["account_id"],
                "role": role,
                "expires_ms": now + UDP_TICKET_TTL_MS,
            }
        self.send_json(
            {
                "ok": True,
                "ticket": ticket,
                "udp_port": UDP_PORT,
                "expires_at_ms": now + UDP_TICKET_TTL_MS,
            }
        )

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
        # 安全：账号服务不保存也不回传设备访问 PIN（旧客户端仍可上报，但被忽略）
        pin = ""
        raw_platform = body.get("platform")
        platform = raw_platform.strip()[:32] if isinstance(raw_platform, str) else "windows"
        host_running = 1 if body.get("host_running") in (True, 1) else 0
        raw_lan_port = body.get("lan_port")
        lan_port = 0
        try:
            if isinstance(raw_lan_port, bool):
                lan_port = 0
            elif isinstance(raw_lan_port, (int, float)):
                lan_port = int(raw_lan_port)
            elif isinstance(raw_lan_port, str) and raw_lan_port.isdigit():
                lan_port = int(raw_lan_port)
        except Exception:
            lan_port = 0
        if lan_port < 0 or lan_port > 65535:
            lan_port = 0
        raw_wan_ip = body.get("wan_ip")
        wan_ip = ""
        if isinstance(raw_wan_ip, str) and raw_wan_ip.strip():
            try:
                wan_ip = str(ipaddress.ip_address(raw_wan_ip.strip()))
            except ValueError:
                wan_ip = ""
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
                 (account_id, device_id, device_name, device_code, pin, host_running, platform, machine_id, lan_port, wan_ip, updated_at_ms)
               VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
               ON CONFLICT(account_id, device_id) DO UPDATE SET
                 device_name = excluded.device_name,
                 device_code = excluded.device_code,
                 pin = excluded.pin,
                 host_running = excluded.host_running,
                 platform = excluded.platform,
                 machine_id = CASE WHEN excluded.machine_id <> '' THEN excluded.machine_id ELSE account_devices.machine_id END,
                 lan_port = excluded.lan_port,
                 wan_ip = CASE WHEN excluded.wan_ip <> '' THEN excluded.wan_ip ELSE account_devices.wan_ip END,
                 updated_at_ms = excluded.updated_at_ms""",
            (auth["account_id"], device_id, device_name, device_code, pin, host_running, platform, machine_id, lan_port, wan_ip, now),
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

    def handle_device_rename(self, conn, auth):
        """设置/清除账号下某台设备的云端自定义别名（空字符串=恢复默认名）。"""
        body = self.read_json()
        if not isinstance(body, dict):
            self.send_error_json(400, "bad_request", "请求格式错误")
            return
        raw_device_id = body.get("device_id")
        device_id = raw_device_id.strip()[:128] if isinstance(raw_device_id, str) else ""
        if len(device_id) < 6:
            self.send_error_json(400, "invalid_device", "设备标识无效")
            return
        raw_name = body.get("name", "")
        if raw_name is None:
            raw_name = ""
        if not isinstance(raw_name, str):
            self.send_error_json(400, "invalid_name", "名称格式错误")
            return
        name = raw_name.strip()
        if len(name) > 40:
            self.send_error_json(400, "invalid_name", "名称过长（最多 40 字）")
            return
        row = conn.execute(
            "SELECT device_id FROM account_devices WHERE account_id = ? AND device_id = ?",
            (auth["account_id"], device_id),
        ).fetchone()
        if not row:
            self.send_error_json(404, "device_not_found", "设备不存在或不属于当前账号")
            return
        now = now_ms()
        conn.execute(
            "UPDATE account_devices SET custom_name = ? WHERE account_id = ? AND device_id = ?",
            (name, auth["account_id"], device_id),
        )
        conn.commit()
        self.send_json(
            {
                "ok": True,
                "device_id": device_id,
                "name": name,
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


# ---------- rendezvous broker (TCP signaling for cross-network hole punching) ----------

class _RvHostEntry:
    __slots__ = ("addr", "account_id", "device_id", "device_code", "ts", "listen_port", "outbox")

    def __init__(self, addr, account_id, device_id, device_code, listen_port):
        self.addr = addr
        self.account_id = account_id
        self.device_id = device_id
        self.device_code = device_code
        self.ts = now_ms()
        self.listen_port = listen_port
        self.outbox = []


_rv_lock = threading.Lock()
_rv_hosts = {}  # (account_id, device_code) -> list[_RvHostEntry]

_udp_lock = threading.Lock()
_udp_tickets = {}  # ticket -> {"account_id", "role", "expires_ms"}
_udp_hosts = {}  # (account_id, device_code) -> {"addr": (ip, port), "ts": ms}
_udp_rooms = {}  # sid (int) -> relay/punch room state
_udp_sock = None

# UDP control protocol (ASCII, one datagram):
#   host -> broker    XDC1 REG <ticket> <device_code>
#   broker -> host    XDC1 OK <ttl_ms> | XDC1 ERR <reason>
#   client -> broker  XDC1 QUERY <ticket> <target_device_code>
#   broker -> client  XDC1 PEER <host_ip> <host_port> <sid> | XDC1 NOHOST | XDC1 BUSY | XDC1 ERR <reason>
#   broker -> host    XDC1 PUNCH <sid> <client_ip> <client_port>
# Relayed reliable-UDP datagrams use binary header starting with "XDUP"; the broker only reads
# the 64-bit session id at bytes [4:12] and forwards the datagram verbatim to the paired peer.


def _udp_reply(sock, addr, text: str) -> None:
    try:
        sock.sendto((text + "\n").encode("utf-8"), addr)
    except Exception:
        pass


_UDP_TICKET_RE = re.compile(r"^[0-9a-f]{48}$")


def _udp_consume_ticket(ticket: str, role: str):
    # T0.4: 只接受服务端签发格式（48 位小写 hex）的短期票据；旧静态令牌/任意字符串直接拒绝
    if not isinstance(ticket, str) or not _UDP_TICKET_RE.fullmatch(ticket):
        return None
    now = now_ms()
    with _udp_lock:
        rec = _udp_tickets.get(ticket)
        if not rec or int(rec["expires_ms"]) <= now:
            _udp_tickets.pop(ticket, None)
            return None
        if rec.get("role") and rec["role"] != role:
            return None
        _udp_tickets.pop(ticket, None)
        return rec


def _udp_prune_locked(now: int) -> None:
    for key in [k for k, v in _udp_hosts.items() if now - int(v["ts"]) > UDP_HOST_TTL_MS]:
        _udp_hosts.pop(key, None)
    for sid in [s for s, r in _udp_rooms.items() if now - int(r["last_ms"]) > UDP_ROOM_TTL_MS]:
        _udp_rooms.pop(sid, None)
    for key in [k for k, v in _udp_tickets.items() if int(v["expires_ms"]) <= now]:
        _udp_tickets.pop(key, None)


def _udp_handle_control(sock, data: bytes, addr) -> None:
    try:
        line = data.decode("utf-8", "replace").strip()
    except Exception:
        return
    parts = line.split()
    if len(parts) < 3 or parts[0] != "XDC1":
        return
    cmd = parts[1]
    if cmd == "REG":
        if len(parts) < 4:
            _udp_reply(sock, addr, "XDC1 ERR protocol")
            return
        ticket = parts[2]
        code = re.sub(r"\D", "", parts[3])[:16]
        rec = _udp_consume_ticket(ticket, "host")
        if not rec:
            _udp_reply(sock, addr, "XDC1 ERR auth")
            return
        account_id = rec["account_id"]
        device_id = _rv_device_by_code(account_id, code)
        if not device_id:
            _udp_reply(sock, addr, "XDC1 ERR nodevice")
            return
        now = now_ms()
        with _udp_lock:
            _udp_prune_locked(now)
            key = (account_id, code)
            _udp_hosts[key] = {"addr": (addr[0], addr[1]), "ts": now}
            for room in _udp_rooms.values():
                if room["host_key"] == key and now - int(room["last_ms"]) <= UDP_ROOM_TTL_MS:
                    room["host_addr"] = (addr[0], addr[1])
        _udp_reply(sock, addr, "XDC1 OK %d" % UDP_HOST_TTL_MS)
        return
    if cmd == "QUERY":
        if len(parts) < 4:
            _udp_reply(sock, addr, "XDC1 ERR protocol")
            return
        ticket = parts[2]
        code = re.sub(r"\D", "", parts[3])[:16]
        rec = _udp_consume_ticket(ticket, "client")
        if not rec:
            _udp_reply(sock, addr, "XDC1 ERR auth")
            return
        now = now_ms()
        host_addr = None
        sid = 0
        with _udp_lock:
            _udp_prune_locked(now)
            key = (rec["account_id"], code)
            host = _udp_hosts.get(key)
            if not host or now - int(host["ts"]) > UDP_HOST_TTL_MS:
                _udp_hosts.pop(key, None)
            elif len(_udp_rooms) >= UDP_RELAY_MAX_ROOMS:
                _udp_reply(sock, addr, "XDC1 BUSY")
                return
            else:
                host_addr = tuple(host["addr"])
                sid = secrets.randbits(63) | 1
                while sid in _udp_rooms:
                    sid = secrets.randbits(63) | 1
                rate_bytes = max(1.0, UDP_RELAY_MAX_BPS / 8.0)
                burst = max(4096.0, rate_bytes * UDP_RELAY_BURST_SECS)
                _udp_rooms[sid] = {
                    "account_id": rec["account_id"],
                    "host_key": key,
                    "host_addr": host_addr,
                    "client_addr": (addr[0], addr[1]),
                    "last_ms": now,
                    "tokens": burst,
                    "burst": burst,
                    "rate": rate_bytes,
                    "last_refill": time.monotonic(),
                    "bytes": 0,
                    "drops": 0,
                }
        if not host_addr:
            _udp_reply(sock, addr, "XDC1 NOHOST")
            return
        _udp_reply(
            sock,
            host_addr,
            "XDC1 PUNCH %d %s %d" % (sid, addr[0], addr[1]),
        )
        _udp_reply(sock, addr, "XDC1 PEER %s %d %d" % (host_addr[0], host_addr[1], sid))
        return
    _udp_reply(sock, addr, "XDC1 ERR protocol")


def _udp_handle_relay(sock, data: bytes, addr) -> None:
    if len(data) < 24 or len(data) > UDP_RELAY_MAX_PACKET or data[:4] != b"XDUP":
        return
    sid = int.from_bytes(data[4:12], "little")
    now = now_ms()
    mono = time.monotonic()
    with _udp_lock:
        room = _udp_rooms.get(sid)
        if not room:
            return
        if now - int(room["last_ms"]) > UDP_ROOM_TTL_MS:
            _udp_rooms.pop(sid, None)
            return
        src = (addr[0], addr[1])
        if src == room["host_addr"]:
            dst = room["client_addr"]
        elif src == room["client_addr"]:
            dst = room["host_addr"]
        else:
            return
        # Per-session shared (both directions combined) token bucket limit.
        elapsed = max(0.0, mono - room["last_refill"])
        room["last_refill"] = mono
        room["tokens"] = min(room["burst"], room["tokens"] + elapsed * room["rate"])
        if room["tokens"] < len(data):
            room["drops"] += 1
            return
        room["tokens"] -= len(data)
        room["last_ms"] = now
        room["bytes"] += len(data)
    try:
        sock.sendto(data, dst)
    except Exception:
        pass


def _udp_broker_loop(sock) -> None:
    sock.settimeout(1.0)
    last_prune = 0.0
    while True:
        try:
            data, addr = sock.recvfrom(2048)
        except socket.timeout:
            data = b""
            addr = None
        except OSError:
            break
        if addr is not None:
            if data[:4] == b"XDUP":
                _udp_handle_relay(sock, data, addr)
            elif data[:5] == b"XDC1 ":
                _udp_handle_control(sock, data, addr)
        now_mono = time.monotonic()
        if now_mono - last_prune >= 5.0:
            last_prune = now_mono
            with _udp_lock:
                _udp_prune_locked(now_ms())


def start_udp_broker():
    global _udp_sock
    try:
        sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        sock.bind((UDP_HOST, UDP_PORT))
    except Exception as exc:  # noqa: BLE001
        sys.stderr.write("xingdu-udp-broker bind failed %s:%s: %s\n" % (UDP_HOST, UDP_PORT, exc))
        return
    _udp_sock = sock
    threading.Thread(target=_udp_broker_loop, args=(sock,), name="xingdu-udp-broker", daemon=True).start()
    sys.stderr.write(
        "xingdu-udp-broker listening on %s:%s relay_max_bps=%d max_rooms=%d\n"
        % (UDP_HOST, UDP_PORT, UDP_RELAY_MAX_BPS, UDP_RELAY_MAX_ROOMS)
    )


def _rv_account_from_token(token: str):
    if len(token) < 32:
        return None
    token_hash = sha256_hex(token)
    conn = db_connect()
    try:
        row = conn.execute(
            "SELECT s.account_id AS account_id, s.expires_at_ms AS expires_at_ms "
            "FROM account_sessions s WHERE s.token_hash = ?",
            (token_hash,),
        ).fetchone()
        if not row or int(row["expires_at_ms"]) <= now_ms():
            return None
        return row["account_id"]
    finally:
        conn.close()


def _rv_device_by_code(account_id: str, device_code: str):
    conn = db_connect()
    try:
        row = conn.execute(
            "SELECT device_id FROM account_devices WHERE account_id = ? AND device_code = ? LIMIT 1",
            (account_id, device_code),
        ).fetchone()
        return row["device_id"] if row else None
    finally:
        conn.close()


def _rv_update_endpoint(account_id: str, device_id: str, wan_ip: str, lan_port: int):
    try:
        conn = db_connect()
        try:
            conn.execute(
                "UPDATE account_devices SET wan_ip = ?, lan_port = ? WHERE account_id = ? AND device_id = ?",
                (wan_ip, lan_port, account_id, device_id),
            )
            conn.commit()
        finally:
            conn.close()
    except Exception:
        pass


class _RvLineReader:
    """在（TLS）socket 上按行读取：超时返回 None，连接关闭/出错返回空字符串。"""

    def __init__(self, sock):
        self.sock = sock
        self.buf = b""

    def readline(self, timeout):
        deadline = time.time() + timeout
        while True:
            idx = self.buf.find(b"\n")
            if idx >= 0:
                line = self.buf[:idx]
                self.buf = self.buf[idx + 1:]
                return line.decode("utf-8", "replace").strip()
            remaining = deadline - time.time()
            if remaining <= 0:
                return None
            self.sock.settimeout(remaining)
            try:
                chunk = self.sock.recv(512)
            except socket.timeout:
                return None
            except ssl.SSLWantReadError:
                continue
            except Exception:
                return ""
            if not chunk:
                return ""
            self.buf += chunk
            if len(self.buf) > 2048:
                return ""


class _RvHandler(socketserver.BaseRequestHandler):
    def setup(self):
        ctx = _rv_ssl_context()
        if ctx is None:
            raise OSError("rendezvous TLS certificate unavailable")
        self.request.settimeout(12)
        self.request = ctx.wrap_socket(self.request, server_side=True)
        self.request.settimeout(None)

    def _say(self, text):
        try:
            self.request.sendall((text + "\n").encode("utf-8"))
        except Exception:
            pass

    def handle(self):
        peer_ip, peer_port = self.client_address[0], self.client_address[1]
        reader = _RvLineReader(self.request)
        line = reader.readline(10.0)
        if not line:
            return
        parts = line.split()
        if len(parts) < 4 or parts[0] != "RV1":
            self._say("ERR protocol")
            return
        role = parts[1]
        token = parts[2]
        code = re.sub(r"\D", "", parts[3])[:16]
        listen_port = 0
        if len(parts) >= 5 and parts[4].isdigit():
            listen_port = int(parts[4])
        if listen_port < 0 or listen_port > 65535:
            listen_port = 0
        account_id = _rv_account_from_token(token)
        if not account_id:
            self._say("ERR auth")
            return
        if role == "host":
            self._serve_host(reader, account_id, code, listen_port, peer_ip, peer_port)
        elif role == "client":
            self._serve_client(account_id, code, peer_ip, peer_port)
        else:
            self._say("ERR role")

    def _serve_host(self, reader, account_id, code, listen_port, peer_ip, peer_port):
        device_id = _rv_device_by_code(account_id, code)
        if not device_id:
            self._say("ERR nodevice")
            return
        entry = _RvHostEntry((peer_ip, peer_port), account_id, device_id, code, listen_port)
        key = (account_id, code)
        with _rv_lock:
            _rv_hosts.setdefault(key, []).append(entry)
        _rv_update_endpoint(account_id, device_id, peer_ip, listen_port)
        self._say("OK")
        try:
            while True:
                # 先发送其他处理线程排入的 PEER 指令（单线程读写，避免并发操作同一个 SSL 对象）
                with _rv_lock:
                    pending = entry.outbox
                    entry.outbox = []
                for msg in pending:
                    try:
                        self.request.sendall(msg.encode("utf-8"))
                    except Exception:
                        return
                line = reader.readline(1.0)
                if line is None:
                    continue
                if line == "":
                    return
                if line == "PING":
                    entry.ts = now_ms()
                    self._say("PONG")
                elif line == "BYE":
                    return
        finally:
            with _rv_lock:
                lst = _rv_hosts.get(key)
                if lst is not None:
                    if entry in lst:
                        lst.remove(entry)
                    if not lst:
                        _rv_hosts.pop(key, None)

    def _serve_client(self, account_id, code, peer_ip, peer_port):
        key = (account_id, code)
        host = None
        with _rv_lock:
            now = now_ms()
            lst = [h for h in _rv_hosts.get(key, []) if now - h.ts <= RV_HOST_TTL_MS]
            if lst:
                _rv_hosts[key] = lst
                host = lst[-1]
            else:
                _rv_hosts.pop(key, None)
        if host is None:
            self._say("NOHOST")
            return
        # 把控制端的 NAT 映射端点排入被控端发件箱（由被控端处理线程单线程发送）
        with _rv_lock:
            host.outbox.append("PEER %s %d\n" % (peer_ip, peer_port))
        self._say("PEER %s %d" % (host.addr[0], host.addr[1]))


_rv_ssl_ctx = None
_rv_ssl_stamp = None


def _rv_ssl_context():
    """加载并缓存信令用 TLS 证书（Let's Encrypt，与 https 站点同证书；文件变更自动重载）。"""
    global _rv_ssl_ctx, _rv_ssl_stamp
    try:
        stamp = (os.path.getmtime(RV_TLS_CERT), os.path.getmtime(RV_TLS_KEY))
    except OSError:
        return None
    if _rv_ssl_ctx is None or stamp != _rv_ssl_stamp:
        ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        ctx.minimum_version = ssl.TLSVersion.TLSv1_2
        ctx.load_cert_chain(RV_TLS_CERT, RV_TLS_KEY)
        _rv_ssl_ctx = ctx
        _rv_ssl_stamp = stamp
    return _rv_ssl_ctx


class _RvServer(socketserver.ThreadingTCPServer):
    allow_reuse_address = True
    daemon_threads = True


def start_rendezvous_broker():
    if _rv_ssl_context() is None:
        sys.stderr.write("xingdu-rendezvous disabled: TLS certificate unavailable (%s)\n" % RV_TLS_CERT)
        return
    try:
        srv = _RvServer((RV_HOST, RV_PORT), _RvHandler)
    except Exception as exc:  # noqa: BLE001
        sys.stderr.write("xingdu-rendezvous bind failed %s:%s: %s\n" % (RV_HOST, RV_PORT, exc))
        return
    threading.Thread(target=srv.serve_forever, name="xingdu-rendezvous", daemon=True).start()
    sys.stderr.write("xingdu-rendezvous (TLS) listening on %s:%s\n" % (RV_HOST, RV_PORT))


def main():
    ensure_schema()
    start_rendezvous_broker()
    start_udp_broker()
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
