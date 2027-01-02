# T0.4 硬编码中继令牌（DefaultRelayToken）轮换准备

> 状态：**已按本方案实施**（2027-01-02）：客户端静态令牌字段与字面量已删除并清理旧配置字段；服务端固化旧令牌拒绝与短期票据校验，补充自动化测试。未生成任何新密钥，生产部署/轮换仍由人工执行。
> 本文不包含任何真实密钥值；旧令牌统一以 `<OLD_RELAY_TOKEN>`（长度 28）指代。

## 1. 结论摘要

1. 源码中的静态中继令牌（`DefaultRelayToken`）已进入公开仓库历史（初始提交 `1c6e26c`，HEAD 仍存在），**按已泄露处理并作废**。
2. 当前服务端 `server/account-server/server.py` **不读取也不校验任何静态中继令牌**：跨网打洞/中继已改用「账号会话 Bearer 换取一次性短期 UDP 票据」模型，旧令牌在现行协议里是死配置。
3. 因此 T0.4 的落地方案是：
   - 客户端/模型/配置中**彻底删除** `DefaultRelayToken`、`RelayAuthToken` 字段与 `relay_auth_token` 落盘值，统一走现有短期票据（`/v1/account/udp/ticket`）；
   - 服务端显式验证「旧令牌一律拒绝」（补测试与拒绝路径），并按需加固票据绑定；
   - 如线上仍有仓库外的旧中继部署使用共享静态令牌，由人工轮换/下线，**新密钥只由人工生成和部署**。
4. 推荐不新增全局共享密钥：当前单实例、票据存内存的方案已够用；仅当未来需要无状态/多实例票据时，才由人工生成 `XINGDU_RELAY_TICKET_SECRET` 一类部署密钥注入环境变量（不进仓库）。

## 2. 旧令牌全部引用定位（当前工作区）

仓库内出现旧令牌字面量的文件（全文二进制比对确认，仅 2 处）：

| 文件 | 行 | 位置/含义 |
|---|---:|---|
| `src/XingDu.App/App/AppState.cs` | 84 | `public const string DefaultRelayToken = "<OLD_RELAY_TOKEN>";`（字面量 #1） |
| `src/XingDu.App/Shared/XingDuModels.cs` | 173 | `WanConfigModel.RelayAuthToken` 属性默认值（字面量 #2） |

旧令牌字段的完整流转链路（均无真实密钥）：

| 文件 | 行 | 作用 |
|---|---:|---|
| `src/XingDu.App/App/AppState.cs` | 84 | 常量定义（删除点） |
| 同上 | 901–906 | `_wanRelayAuthToken = DefaultRelayToken` 与 `WanRelayAuthToken` 属性 |
| 同上 | 1622–1632 | `CurrentWanConfigModel()` 中 `RelayAuthToken = WanRelayAuthToken.Trim()` |
| 同上 | 2212–2222 | `ApplyWanFields()` 从配置回填 `WanRelayAuthToken` |
| 同上 | 2246–2268 | `SaveWanSettings()` 下发到 HostBridge/Probe/Diag/会话/服务补丁 |
| `src/XingDu.App/Shared/XingDuModels.cs` | 172–173 | `WanConfigModel.RelayAuthToken`（`relay_auth_token`）默认值字面量 |
| 同上 | 190–198 | `HasSameServerSettings()` 比较令牌（195 行） |
| 同上 | 200–209 | `Equals`/`GetHashCode` 包含令牌（209 行） |
| `src/XingDu.App/Core/XingDuBridge.cs` | 24、64–68 | `_wan = new()` 默认带出令牌；构造器将其清空 |
| 同上 | 95、105–115 | `GetIdentitySnapshot()` → `CloneWan()` 复制令牌（109 行） |
| 同上 | 130–143 | `SetWanConfig()` 接收并保存令牌（137 行） |
| `src/XingDu.App/Client/RemotePeerSession.cs` | 454–465 | 接收 `WanConfigModel` 并 `SetWanConfig`（透传） |
| `src/XingDu.App/Service/ServicePathsAndConfig.cs` | 182、263、296 | `ServiceHostConfigModel` / 补丁 / 状态 DTO 持有 `WanConfig`→序列化 `relay_auth_token` |
| `src/XingDu.App/Service/ServiceHostWorker.cs` | 148–155、506–507、977–995、1042 | 服务模式加载/保存/推送 `WanConfig`，落盘 `%ProgramData%\XingDu\service_host_config.json` |

已泄露面补充：

- 公开 git 历史初始提交 `1c6e26c` 起即含该字面量（`git log -S DefaultRelayToken` 已确认）；从工作区删除不会抹掉历史，**作废令牌靠服务端不再接受，而不是靠删历史**。
- 已安装旧版本的 `%ProgramData%\XingDu\service_host_config.json` 可能把该值写进了 `wan_config.relay_auth_token`；升级后需清理（见客户端改动清单）。
- 当前 `MainWindow.xaml.cs:4013–4038` 诊断仅使用 `WanCoordUrl`/`WanRelayUrl`，未使用/展示令牌；网络页 UI 已在 `25a7e71` 删除。

### 2.1 现行跨网鉴权事实（服务端）

- `server/account-server/server.py` 无 `DefaultRelayToken` / `relay_auth_token` / `XINGDU_RELAY_TOKEN` 等任何静态中继令牌逻辑；全仓全文比对旧令牌字面量只命中上述 2 个客户端文件。
- 账号 HTTP API：`authenticate()`（约 296–312 行）只接受 `Authorization: Bearer <账号会话令牌>`（`len>=32`、`sha256` 查库、校验有效期）；`/v1/account/udp/ticket` 路由在校验通过后才可访问（约 372–394 行）。
- UDP 控制面：`XDC1 REG/QUERY` 只接受 `_udp_tickets` 中未过期、角色匹配的票据，消费即删（`_udp_consume_ticket`，约 786–796 行）；无效一律回 `XDC1 ERR auth`。
- UDP 中继数据面：`XDUP` 只认 room 的 `sid`，并校验源 IP:端口必须是该房间的 host/client 端，再按会话令牌桶限速转发（约 897–930 行）。
- 信令 broker：`_rv_account_from_token()`（约 972–988 行）只接受服务端签发过的账号会话令牌；旧静态令牌不在会话表中。

## 3. 短期令牌下发方案（目标态）

### 3.1 推荐方案：统一使用现有一次性 UDP 票据（不新增长期密钥）

```text
客户端/被控端                     账号服务(HTTPS，复用现有 Bearer 会话令牌)         UDP broker(39491)
    │  POST /v1/account/udp/ticket {"role":"host"|"client"}  │                            │
    │ ─────────────────────────────────────────────────────▶ │ 生成随机一次性票据(120s)   │
    │ ◀───────────────── {ok,ticket,udp_port,expires_at_ms} ─ │ 绑定 account_id + role     │
    │                                                        │                            │
    │ host:   UDP XDC1 REG <ticket> <device_code> ──────────────────────────────────────▶ 消费 host 票据
    │ client: UDP XDC1 QUERY <ticket> <target_code> ────────────────────────────────────▶ 消费 client 票据
    │ ◀──────────────────────────────── XDC1 PEER <host_ip> <port> <sid> ──────────────── 建房（地址绑定）
    │ ◀──────────────── XDC1 PUNCH <sid>…→ host ──────────────────────────────────────── 通知被控端
    │ 双方 XDUP <sid> 密文数据报 ──────────────────────────────────────────────────────▶ 仅按 sid+地址转发/限速
```

- 签发：`server.py:417–447 handle_udp_ticket`，`secrets.token_hex(24)`（48 位 hex）、`UDP_TICKET_TTL_MS=120s`、绑定 `account_id`+`role`、内存表上限 4096（超限淘汰最旧 1024）、不落盘。
- 使用：`ReliableUdp.cs` 控制端每次连接前申请 `role=client`（657 行），被控端每 25s 重新申请 `role=host` 并重登记（811–842 行）；两端传的账号令牌来自账号登录会话 `_accountToken`（`XingDuBridge.cs:336/344/1201/1208`），与旧静态令牌无关。
- 令牌/票据只走 HTTPS 获取，UDP 侧不携带账号令牌；票据不写入日志、不进 URL、不落盘。
- 客户端删除静态字段后即完全走此短期下发链路，无需新增传输协议字段。

### 3.2 实施时建议顺带加固（可列为独立小提交，需确认）

1. `udp/ticket` 请求体增加绑定信息：host 传自身 `device_code`、client 传目标 `device_code`；`handle_udp_ticket` 校验设备属于 `auth["account_id"]` 并把绑定写入票据记录，`REG/QUERY` 时比对，缩小票据被挪用的窗口。
2. 对 `udp/ticket` 做按账号/按 IP 速率限制（例如每分钟 N 次），并记录不含票据内容的审计计数，防票据接口被刷。
3. 中继房建立时保留现有 `sid` 随机性 + 源地址绑定；`sid` 仅 63 位随机且可被两端观察，保持 TLS 业务层加密（现协议已如此）。
4. 如后续需要**多实例/无状态**中继票据：由人工生成 32 字节以上随机签名密钥 `XINGDU_RELAY_TICKET_SECRET` 注入服务端环境变量/密钥管理，票据改为 `v1.<base64url(payload)>.<hmac>`，含 `account_id/role/device_code/exp/iat/nonce`，服务端验签+短期防重放；**当前单实例不需要引入该全局密钥**，如引入必须支持 `kid` 轮换且密钥不进仓库。

## 4. 服务端改动清单（实施阶段执行）

| 优先级 | 文件/位置 | 改动 | 说明 |
|---|---|---|---|
| P0 | `server/account-server/server.py` `handle_udp_ticket` (417–447) | 拒绝请求中出现任何 legacy 静态令牌字段（如 `relay_token`/`relay_auth_token`）；只按 Bearer 会话签发；可选绑定 `device_code`；补速率限制 | 保持 120s TTL、一次性、内存上限 |
| P0 | `_udp_consume_ticket` (786–796) / `_udp_handle_control` (808–894) | 校验票据格式并保持消费即删；非票据（包括 `<OLD_RELAY_TOKEN>`）统一 `XDC1 ERR auth`；错误日志不得回显提交值 | 已具备主体逻辑，补格式校验与测试 |
| P0 | `authenticate` (296–312) / 路由分发 (372–394) | 保证旧令牌作为 Bearer 时返回 401 `unauthorized`；登录/ticket 接口日志脱敏（不打印 Authorization/body 令牌） | 补审计测试 |
| P0 | `_rv_account_from_token` (972–988) 与信令 broker | 确认只认服务端签发会话令牌；旧令牌/伪造令牌返回 `ERR auth` | 防旧信令路径复活 |
| P1 | UDP 中继数据面 `_udp_handle_relay` (897–930) | 保持地址绑定 + 令牌桶限速；补「旧令牌无效/非房间包丢弃」测试 | 不改协议 |
| P1 | `server/cloudflare-account/src/account.js` | 该备选实现当前没有 `udp/ticket` 接口；确认生产是否启用：若启用需补齐同等票据接口，否则在文档中明确仅账号 HTTP 备选、不承担跨网中继 | 避免误以为有第二套鉴权 |
| P1 | 新增 `server/account-server/test_auth_ticket.py`（或等价测试脚本） | 覆盖：签发需有效 Bearer；旧静态令牌取票 401；旧令牌作 REG/QUERY 票据 `ERR auth`；票据过期/角色不符/重复使用失败；跨账号 QUERY 失败；正常 host REG + client QUERY 成功 | 仅用合成随机测试值，不写入真实密钥 |
| P2 | `docs/DESIGN-crossnet-transport.md`、`README.md` | 在环境变量/安全说明补「票据模型、轮换与拒绝旧静态令牌」说明；若引入新 env 再补表 | 文档先行 |

> 说明：仓库内 `server.py` 当前没有静态令牌校验可删；P0 的「拒绝」以补齐测试 + 脱敏 + 格式校验固化。若线上实际运行的是仓库外的旧中继版本，人工需同步下线该静态令牌校验（见第 6 节）。

## 5. 客户端改动清单（实施阶段执行）

1. **删除明文来源**
   - `src/XingDu.App/App/AppState.cs:84`：删除 `DefaultRelayToken` 常量。
   - `src/XingDu.App/Shared/XingDuModels.cs:172–173`：删除 `RelayAuthToken` 属性（默认值字面量 #2）。
2. **删除字段流转**
   - `AppState.cs:901–906`（`_wanRelayAuthToken`/`WanRelayAuthToken`）、`1622–1632`（`CurrentWanConfigModel` 中赋值）、`2212–2222`（`ApplyWanFields` 回填）。
   - `XingDuBridge.cs:64–68`（构造器清零）、`105–115`（`CloneWan` 复制）、`130–143`（`SetWanConfig` 赋值）。
   - `XingDuModels.cs:195`（`HasSameServerSettings` 比较）、`209`（`Equals`/`GetHashCode`）。
3. **配置兼容与清理**
   - `ServicePathsAndConfig.cs` 中 `WanConfigModel` 不再含 `relay_auth_token`；默认 `System.Text.Json` 反序列化忽略未知字段（已核对 `ServiceHostConfigStore.JsonOpts` 未启用 Disallow），旧 `service_host_config.json` 可安全加载。
   - 服务端/客户端加载配置时，若检测到旧 JSON 文本含 `relay_auth_token`，立即重写去掉该字段（`ServiceHostConfigStore.Load` 已有 `needsSave` 迁移机制，可复用），并确保重写日志不输出原值。
   - 旧版本写出的 `%ProgramData%\XingDu\service_host_config.json`、本地备份/导出配置在升级后首次启动即被清理；如不依赖自动清理，人工删除/重写该字段（不要打印值）。
4. **确认短期下发链路不回退**
   - `ReliableUdp.cs:657`（client 取票）与 `811–842`（host 取票+25s 重登记）保持现状；`ClientConnectAsync` 已接收 `tokenRefresher`，可在取票 401 时用刷新后的账号令牌重试一次（建议顺带补），失败直接返回 null 走既有传输回退，**禁止任何静态令牌兜底**。
   - 检查 `ReliableUdp.cs`/`XingDuBridge.cs` 日志不含票据全文/账号令牌。
   - 更新 `docs/DESIGN-crossnet-transport.md` 明确「唯一凭据=短期票据」。
5. **验证**
   - 既有 C# 门禁：`powershell -ExecutionPolicy Bypass -File scripts\csharp-quality.ps1`（改动 `.cs` 时附 `-Include` 或自动收集），0 新增分析器警告。

## 6. 人工执行与确认（agent 不代做）

需你确认/执行的事项：

1. **确认方案**：是否按 §3.1 直接复用现有 `udp/ticket`（推荐），是否采纳 §3.2 的绑定与速率限制加固；是否需要引入无状态签名密钥（当前单实例建议不需要）。
2. **生成与部署任何新密钥**（仅在需要替换仓库外旧中继凭据或采用签名密钥时）：
   - 由你在本机/密钥管理系统生成高强度随机值（例如 32 字节以上），直接注入部署环境变量或密钥管理，不经过聊天、日志、仓库；
   - agent 不会生成、不会读取、不会打印、不会提交任何真实密钥；本文与后续代码中只保留占位符与规范。
3. **服务端先行上线**并撤销旧凭据：若线上有使用 `<OLD_RELAY_TOKEN>` 的旧中继/旧部署，立即更换其校验逻辑或下线该凭据，确认旧令牌探测返回 401 / `XDC1 ERR auth`。
4. **客户端升级**：发布不含 `DefaultRelayToken` / `relay_auth_token` 的版本；存量机器升级后确认 `%ProgramData%\XingDu\service_host_config.json` 不再包含该字段。
5. **git 历史**：不要为删字面量重写公开历史（会破坏已有提交哈希且无法撤回已泄露事实）；以服务端作废 + 轮换为准。如需防回归，后续可在 CI 增加秘密扫描（例如 gitleaks）作为独立任务。

## 7. 验收清单（实施完成后逐项核对）

- [ ] 仓库全文搜索无长期密钥：`DefaultRelayToken`、`DefaultRelayToken` 字面量、`relay_auth_token` 默认值均不存在（文档/设计说明中的字段名除外；代码与配置零命中）。可用不打印值的方式核对：
  ```powershell
  git grep -n "DefaultRelayToken" -- src server scripts installer
  git grep -n "relay_auth_token" -- src server scripts installer
  ```
- [ ] 旧令牌在服务端被拒绝（人工用环境变量承载 `<OLD_RELAY_TOKEN>`，不要把值写进命令历史/日志）：
  - `POST /v1/account/udp/ticket` 且 `Authorization: Bearer $OLD_RELAY_TOKEN` → `401 unauthorized`；
  - UDP `XDC1 REG $OLD_RELAY_TOKEN <device_code>` / `XDC1 QUERY $OLD_RELAY_TOKEN <code>` → `XDC1 ERR auth`；
  - TLS 信令 broker 用旧令牌握手 → `ERR auth`。
- [ ] 客户端改走短期下发：抓包/日志确认跨网连接只经 HTTPS 取票（TTL 120s、一次性）+ UDP 票据 REG/QUERY；host 每 25s 新票据重登记；无任何静态令牌请求头/字段；服务端重启后未登记 host 返回 `XDC1 NOHOST` 并正常重试。
- [ ] 票据负向用例通过：过期、角色错配、重复使用、跨账号目标均失败；旧 `service_host_config.json` 升级后不含 `relay_auth_token`。
- [ ] 正常本地/跨网连接回归通过，CI 门禁全绿。

## 8. 实施记录（2027-01-02）

- 客户端：删除 `DefaultRelayToken` 常量、`WanRelayAuthToken` 属性、`WanConfigModel.RelayAuthToken`（含两处字面量默认值）以及 AppState/XingDuBridge 中全部赋值、拷贝、比较、哈希引用；`ServiceHostConfigStore.Load` 检测到旧 JSON 含 `relay_auth_token` 时触发重写，自动清除落盘遗留值。
- 服务端 `server.py`：`handle_udp_ticket` 拒绝携带 `relay_auth_token`/`relay_token`/`relay_secret` 的请求（400 `legacy_token_disabled`）；`_udp_consume_ticket` 只接受 48 位小写十六进制短期票据，旧静态令牌/任意字符串直接 `ERR auth`；其他票据生命周期（120s TTL、一次性、角色绑定、账号隔离）保持原实现。
- 新增 `server/account-server/test_auth_ticket.py`：覆盖旧令牌取票 401 / 旧令牌 REG/QUERY `ERR auth` / legacy 字段 400、短期票据 REG/QUERY 正常流、角色不匹配不消耗、复用拒绝、过期拒绝、跨账号 `NOHOST`；本地运行 `python server/account-server/test_auth_ticket.py` 3 项全部通过。
- 仓库工作区已无旧令牌字面量与长期密钥默认值（公开 git 历史仍含初始提交旧值，按方案不重写历史，以作废/拒绝为准）。
- 待人工：如生产环境存在仓库外旧中继实现，按其部署方式下线旧静态令牌校验；客户端/服务端新版本按正常发布流程部署。
