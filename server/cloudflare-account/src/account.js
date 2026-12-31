/**
 * XingDu Account & Device Pairing API (Cloudflare Workers + D1)
 *
 * Same-account devices report their 9-digit device code + access PIN and
 * heartbeat online state; every device logged into the same account receives
 * the peer list, so two computers can connect without typing IDs or IPs.
 */

const PBKDF2_ITERATIONS = 100000;
const SESSION_TTL_MS = 30 * 24 * 3600 * 1000;
const DEVICE_ONLINE_TTL_MS = 45 * 1000;
const LOGIN_MAX_FAILURES = 10;
const LOGIN_FAIL_WINDOW_MS = 5 * 60 * 1000;
const LOGIN_LOCKOUT_MS = 5 * 60 * 1000;

let accountSchemaReady = false;

function accountJson(body, status = 200) {
  return new Response(JSON.stringify(body), {
    status,
    headers: {
      "content-type": "application/json; charset=utf-8",
      "cache-control": "no-store",
      "access-control-allow-origin": "*",
      "access-control-allow-methods": "GET, POST, OPTIONS",
      "access-control-allow-headers": "content-type, authorization",
    },
  });
}

function accountError(status, error, message) {
  return accountJson({ ok: false, error, message }, status);
}

async function ensureAccountSchema(env) {
  if (accountSchemaReady || !env?.DB) return;
  const db = env.DB;
  await db.batch([
    db.prepare(`
      CREATE TABLE IF NOT EXISTS accounts (
        id TEXT PRIMARY KEY,
        username TEXT NOT NULL,
        username_lower TEXT NOT NULL UNIQUE,
        password_salt TEXT NOT NULL,
        password_hash TEXT NOT NULL,
        created_at_ms INTEGER NOT NULL
      )
    `),
    db.prepare(`
      CREATE TABLE IF NOT EXISTS account_sessions (
        token_hash TEXT PRIMARY KEY,
        account_id TEXT NOT NULL,
        created_at_ms INTEGER NOT NULL,
        expires_at_ms INTEGER NOT NULL
      )
    `),
    db.prepare(`
      CREATE INDEX IF NOT EXISTS idx_account_sessions_account ON account_sessions(account_id)
    `),
    db.prepare(`
      CREATE TABLE IF NOT EXISTS rate_limits (
        ip_hash TEXT PRIMARY KEY,
        fail_count INTEGER NOT NULL,
        window_start_ms INTEGER NOT NULL,
        locked_until_ms INTEGER NOT NULL
      )
    `),
    db.prepare(`
      CREATE TABLE IF NOT EXISTS account_devices (
        account_id TEXT NOT NULL,
        device_id TEXT NOT NULL,
        device_name TEXT NOT NULL,
        device_code TEXT NOT NULL DEFAULT '',
        pin TEXT NOT NULL DEFAULT '',
        host_running INTEGER NOT NULL DEFAULT 0,
        platform TEXT NOT NULL DEFAULT '',
        updated_at_ms INTEGER NOT NULL,
        PRIMARY KEY (account_id, device_id)
      )
    `),
    db.prepare(`
      CREATE TABLE IF NOT EXISTS account_removed_devices (
        account_id TEXT NOT NULL,
        device_id TEXT NOT NULL,
        removed_at_ms INTEGER NOT NULL,
        PRIMARY KEY (account_id, device_id)
      )
    `),
  ]);
  accountSchemaReady = true;
}

async function readJsonBody(request) {
  try {
    const body = await request.json();
    return body && typeof body === "object" ? body : null;
  } catch {
    return null;
  }
}

function randomHex(byteLen) {
  const bytes = new Uint8Array(byteLen);
  crypto.getRandomValues(bytes);
  return Array.from(bytes, (b) => b.toString(16).padStart(2, "0")).join("");
}

async function sha256Hex(text) {
  const digest = await crypto.subtle.digest("SHA-256", new TextEncoder().encode(text));
  return Array.from(new Uint8Array(digest), (b) => b.toString(16).padStart(2, "0")).join("");
}

function hexToBytes(hex) {
  const out = new Uint8Array(hex.length / 2);
  for (let i = 0; i < out.length; i++) {
    out[i] = parseInt(hex.slice(i * 2, i * 2 + 2), 16);
  }
  return out;
}

function timingSafeEqualStr(a, b) {
  const enc = new TextEncoder();
  const ba = enc.encode(a);
  const bb = enc.encode(b);
  if (ba.byteLength !== bb.byteLength || ba.byteLength === 0) return false;
  return crypto.subtle.timingSafeEqual(ba, bb);
}

async function pbkdf2Hex(password, saltHex) {
  const key = await crypto.subtle.importKey(
    "raw",
    new TextEncoder().encode(password),
    "PBKDF2",
    false,
    ["deriveBits"]
  );
  const bits = await crypto.subtle.deriveBits(
    { name: "PBKDF2", salt: hexToBytes(saltHex), iterations: PBKDF2_ITERATIONS, hash: "SHA-256" },
    key,
    256
  );
  return Array.from(new Uint8Array(bits), (b) => b.toString(16).padStart(2, "0")).join("");
}

function normalizeUsername(raw) {
  return typeof raw === "string" ? raw.trim() : "";
}

function validateUsername(username) {
  // 3-32 chars, letters / digits / _ . @ - or CJK
  return /^[A-Za-z0-9_.@\-\u4e00-\u9fa5]{3,32}$/.test(username);
}

function validatePassword(password) {
  return typeof password === "string" && password.length >= 6 && password.length <= 128;
}

async function clientIpHash(request) {
  const ip =
    request.headers.get("CF-Connecting-IP") ||
    request.headers.get("X-Forwarded-For") ||
    "unknown";
  return sha256Hex(`xingdu-account-rl-v1:${ip}`);
}

async function isLoginLocked(db, rlKey, now) {
  const row = await db
    .prepare("SELECT locked_until_ms FROM rate_limits WHERE ip_hash = ?")
    .bind(rlKey)
    .first();
  return Boolean(row && Number(row.locked_until_ms) > now);
}

async function recordLoginFailure(db, rlKey, now) {
  const row = await db
    .prepare("SELECT fail_count, window_start_ms, locked_until_ms FROM rate_limits WHERE ip_hash = ?")
    .bind(rlKey)
    .first();
  let failCount = 1;
  let windowStart = now;
  if (row && now - Number(row.window_start_ms) < LOGIN_FAIL_WINDOW_MS) {
    failCount = Number(row.fail_count) + 1;
    windowStart = Number(row.window_start_ms);
  }
  const lockedUntil = failCount >= LOGIN_MAX_FAILURES ? now + LOGIN_LOCKOUT_MS : 0;
  await db
    .prepare(
      `INSERT INTO rate_limits (ip_hash, fail_count, window_start_ms, locked_until_ms)
       VALUES (?, ?, ?, ?)
       ON CONFLICT(ip_hash) DO UPDATE SET
         fail_count = excluded.fail_count,
         window_start_ms = excluded.window_start_ms,
         locked_until_ms = excluded.locked_until_ms`
    )
    .bind(rlKey, failCount, windowStart, lockedUntil)
    .run();
  return lockedUntil > 0;
}

async function clearLoginFailure(db, rlKey) {
  await db.prepare("DELETE FROM rate_limits WHERE ip_hash = ?").bind(rlKey).run();
}

async function createSession(env, accountId, now) {
  const token = randomHex(32);
  const tokenHash = await sha256Hex(token);
  await env.DB
    .prepare(
      "INSERT INTO account_sessions (token_hash, account_id, created_at_ms, expires_at_ms) VALUES (?, ?, ?, ?)"
    )
    .bind(tokenHash, accountId, now, now + SESSION_TTL_MS)
    .run();
  return { token, expiresAtMs: now + SESSION_TTL_MS };
}

async function authenticate(request, env) {
  const header = request.headers.get("authorization") || "";
  if (!header.toLowerCase().startsWith("bearer ")) return null;
  const token = header.slice(7).trim();
  if (token.length < 32) return null;
  const tokenHash = await sha256Hex(token);
  const row = await env.DB
    .prepare(
      `SELECT s.account_id AS account_id, s.expires_at_ms AS expires_at_ms, a.username AS username
       FROM account_sessions s JOIN accounts a ON a.id = s.account_id
       WHERE s.token_hash = ?`
    )
    .bind(tokenHash)
    .first();
  if (!row || Number(row.expires_at_ms) <= Date.now()) return null;
  return { accountId: row.account_id, username: row.username, tokenHash };
}

async function listAccountDevices(env, accountId, now) {
  const { results } = await env.DB
    .prepare(
      `SELECT device_id, device_name, device_code, pin, host_running, platform, updated_at_ms
       FROM account_devices WHERE account_id = ? ORDER BY updated_at_ms DESC`
    )
    .bind(accountId)
    .all();
  const rows = results || [];
  return rows.map((r) => ({
    device_id: r.device_id,
    device_name: r.device_name,
    device_code: r.device_code || "",
    pin: r.pin || "",
    host_running: Number(r.host_running) === 1,
    platform: r.platform || "",
    updated_at_ms: Number(r.updated_at_ms) || 0,
    online:
      Number(r.host_running) === 1 && now - Number(r.updated_at_ms) <= DEVICE_ONLINE_TTL_MS,
  }));
}

async function handleRegister(request, env) {
  const body = await readJsonBody(request);
  if (!body) return accountError(400, "bad_request", "请求格式错误");

  const username = normalizeUsername(body.username);
  const password = typeof body.password === "string" ? body.password : "";
  if (!validateUsername(username))
    return accountError(400, "invalid_username", "用户名需为 3-32 位字母、数字、下划线、点、@、横线或中文");
  if (!validatePassword(password))
    return accountError(400, "invalid_password", "密码长度需为 6-128 位");

  const usernameLower = username.toLowerCase();
  const existing = await env.DB
    .prepare("SELECT id FROM accounts WHERE username_lower = ?")
    .bind(usernameLower)
    .first();
  if (existing) return accountError(409, "username_taken", "该用户名已被注册，请直接登录或更换用户名");

  const now = Date.now();
  const accountId = crypto.randomUUID();
  const salt = randomHex(16);
  const passwordHash = await pbkdf2Hex(password, salt);
  await env.DB
    .prepare(
      `INSERT INTO accounts (id, username, username_lower, password_salt, password_hash, created_at_ms)
       VALUES (?, ?, ?, ?, ?, ?)`
    )
    .bind(accountId, username, usernameLower, salt, passwordHash, now)
    .run();

  const session = await createSession(env, accountId, now);
  return accountJson({
    ok: true,
    token: session.token,
    username,
    expires_at_ms: session.expiresAtMs,
  });
}

async function handleLogin(request, env) {
  const body = await readJsonBody(request);
  if (!body) return accountError(400, "bad_request", "请求格式错误");

  const username = normalizeUsername(body.username);
  const password = typeof body.password === "string" ? body.password : "";
  if (!username || !password)
    return accountError(400, "invalid_credentials", "请输入用户名和密码");

  const now = Date.now();
  const ipHash = await clientIpHash(request);
  const rlKey = `acct:${ipHash}:${username.toLowerCase()}`;
  if (await isLoginLocked(env.DB, rlKey, now))
    return accountError(429, "rate_limited", "尝试次数过多，请稍后再试");

  const row = await env.DB
    .prepare(
      "SELECT id, username, password_salt, password_hash FROM accounts WHERE username_lower = ?"
    )
    .bind(username.toLowerCase())
    .first();
  let valid = false;
  if (row) {
    const candidate = await pbkdf2Hex(password, row.password_salt);
    valid = timingSafeEqualStr(candidate, row.password_hash);
  }
  if (!valid) {
    const locked = await recordLoginFailure(env.DB, rlKey, now);
    return accountError(
      locked ? 429 : 401,
      locked ? "rate_limited" : "invalid_credentials",
      locked ? "尝试次数过多，请稍后再试" : "用户名或密码错误"
    );
  }

  await clearLoginFailure(env.DB, rlKey);
  const session = await createSession(env, row.id, now);
  return accountJson({
    ok: true,
    token: session.token,
    username: row.username,
    expires_at_ms: session.expiresAtMs,
  });
}

async function handleLogout(request, env, auth) {
  await env.DB.prepare("DELETE FROM account_sessions WHERE token_hash = ?").bind(auth.tokenHash).run();
  return accountJson({ ok: true });
}

async function handleReportDevice(request, env, auth) {
  const body = await readJsonBody(request);
  if (!body) return accountError(400, "bad_request", "请求格式错误");

  const deviceId = typeof body.device_id === "string" ? body.device_id.trim().slice(0, 128) : "";
  if (deviceId.length < 6) return accountError(400, "invalid_device", "设备标识无效");

  const deviceName =
    typeof body.device_name === "string" && body.device_name.trim()
      ? body.device_name.trim().slice(0, 64)
      : "Windows 电脑";
  const deviceCode =
    typeof body.device_code === "string" ? body.device_code.replace(/[^0-9]/g, "").slice(0, 16) : "";
  const pin = typeof body.pin === "string" ? body.pin.trim().slice(0, 64) : "";
  const platform = typeof body.platform === "string" ? body.platform.trim().slice(0, 32) : "windows";
  const hostRunning = body.host_running === true || body.host_running === 1 ? 1 : 0;
  const now = Date.now();

  const removed = await env.DB
    .prepare("SELECT 1 FROM account_removed_devices WHERE account_id = ? AND device_id = ?")
    .bind(auth.accountId, deviceId)
    .first();
  if (removed) {
    // 设备已被账户移除：注销其登录态，并清除标记，允许之后重新登录注册
    await env.DB
      .prepare("DELETE FROM account_removed_devices WHERE account_id = ? AND device_id = ?")
      .bind(auth.accountId, deviceId)
      .run();
    return accountError(401, "device_removed", "该设备已从账户中移除，已退出登录");
  }

  await env.DB
    .prepare(
      `INSERT INTO account_devices
         (account_id, device_id, device_name, device_code, pin, host_running, platform, updated_at_ms)
       VALUES (?, ?, ?, ?, ?, ?, ?, ?)
       ON CONFLICT(account_id, device_id) DO UPDATE SET
         device_name = excluded.device_name,
         device_code = excluded.device_code,
         pin = excluded.pin,
         host_running = excluded.host_running,
         platform = excluded.platform,
         updated_at_ms = excluded.updated_at_ms`
    )
    .bind(auth.accountId, deviceId, deviceName, deviceCode, pin, hostRunning, platform, now)
    .run();

  const devices = await listAccountDevices(env, auth.accountId, now);
  return accountJson({ ok: true, now_ms: now, username: auth.username, devices });
}

async function handleDeleteDevice(request, env, auth) {
  const body = await readJsonBody(request);
  if (!body) return accountError(400, "bad_request", "请求格式错误");
  const deviceId = typeof body.device_id === "string" ? body.device_id.trim().slice(0, 128) : "";
  if (deviceId.length < 6) return accountError(400, "invalid_device", "设备标识无效");
  const now = Date.now();
  await env.DB
    .prepare("DELETE FROM account_devices WHERE account_id = ? AND device_id = ?")
    .bind(auth.accountId, deviceId)
    .run();
  await env.DB
    .prepare(
      `INSERT INTO account_removed_devices (account_id, device_id, removed_at_ms)
       VALUES (?, ?, ?)
       ON CONFLICT(account_id, device_id) DO UPDATE SET removed_at_ms = excluded.removed_at_ms`
    )
    .bind(auth.accountId, deviceId, now)
    .run();
  const devices = await listAccountDevices(env, auth.accountId, now);
  return accountJson({ ok: true, now_ms: now, username: auth.username, devices });
}

async function handleListDevices(env, auth) {
  const now = Date.now();
  const devices = await listAccountDevices(env, auth.accountId, now);
  return accountJson({ ok: true, now_ms: now, username: auth.username, devices });
}

export async function handleAccountRoute(request, url, path, env) {
  if (!env?.DB) return accountError(503, "unavailable", "账户服务暂不可用");
  await ensureAccountSchema(env);

  const method = request.method;
  if (!path.startsWith("/v1/account/")) return accountError(404, "not_found", "not found");
  const action = path.slice("/v1/account/".length);

  try {
    if (method === "POST" && action === "register") return await handleRegister(request, env);
    if (method === "POST" && action === "login") return await handleLogin(request, env);

    const auth = await authenticate(request, env);
    if (!auth) return accountError(401, "unauthorized", "登录已失效，请重新登录");

    if (method === "POST" && action === "logout") return await handleLogout(request, env, auth);
    if (method === "POST" && action === "device/report")
      return await handleReportDevice(request, env, auth);
    if (method === "POST" && action === "device/delete")
      return await handleDeleteDevice(request, env, auth);
    if (method === "GET" && action === "devices") return await handleListDevices(env, auth);
    if (method === "GET" && action === "me")
      return accountJson({ ok: true, username: auth.username, account_id: auth.accountId });

    return accountError(404, "not_found", "not found");
  } catch (e) {
    return accountError(500, "server_error", String(e?.message || e));
  }
}
