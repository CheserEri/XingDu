# 星渡跨网传输设计：UDP 打洞直连 + 中继兜底（T-14）

- 版本：v0.14.0 设计稿（M0）
- 作者：aux（DESKTOP-VUKP1P3）
- 日期：2026-12-31
- 目标：不依赖路由器/公网端口映射，在任意网络环境（含 CGNAT、锥形/对称 NAT）下建立可靠远控会话；默认直连不经过服务器，直连不可得时自动切换服务器中继兜底（E2E 加密不变，仅转发密文字节，按会话限速并自动降画质）。

## 1. 总体架构与连接决策

```
局域网/可直连:  Client ── TCP 39481 + TLS ──▶ Host listener        （保持原路径，零改动）
跨网主路径:    Client ── UDP 直连(打洞) + TLS ──▶ Host UDP socket   （ReliableUdpStream 承载 SslStream）
跨网兜底:      Client ── UDP ──▶ 日本服务器 UDP 39491 ──▶ Host UDP socket（服务器只按 sid 转发密文）
```

连接顺序（`XingDuBridge.ConnectCrossNetworkAsync`）：

1. 账号服务 `devices` 取目标 `wan_ip:lan_port`，先做一次 2.5s TCP 直连尝试（已有端口映射/公网主机最快）。
2. **UDP 主路径**（`UdpCrossNet.ClientConnectAsync`）：
   - HTTPS 向账号服务申请一次性 UDP 票据（`POST /v1/account/udp/ticket`）；
   - 向 UDP 39491 发 `XDC1 QUERY <ticket> <目标设备码>`，取得 `PEER <host_ip> <host_port> <sid>`；
   - 同一 UDP socket 建立 `ReliableUdpStream`（sid、直连对端、服务器中继地址），先向直连候选打洞；2.4s 内无对端响应则同时向中继地址发探测；**谁先到用谁**（直连成功即直连，否则自动落到中继）；
   - 握手完成后在其上直接运行现有 `SslStream`（TLS 1.2/1.3、证书指纹 TOFU、PIN/设备密钥免密挑战全部复用）。
3. UDP 不可用（服务器尚未升级/被网络拦截）时回退旧 TCP 信令打洞；仍失败则抛出明确错误。

宿主侧：TCP 监听保持不变；`EnsureHostRendezvous` 同时启动 UDP 宿主工作线程（`UdpCrossNet.HostWorker`），使用同一个本地 UDP socket 完成周期注册与所有 UDP 会话（同一 NAT 映射稳定）。收到 `XDC1 PUNCH` 后建立 `ReliableUdpStream` 并交给原 `HandleHostClientAsync` 统一 TLS 鉴权与会话处理。

## 2. 控制信令扩展（服务端 `server.py` 补丁清单）

文件：`server/account-server/server.py`（仅补丁，是否部署由主管/用户决定；aux 未部署到日本服务器）。

### 2.1 HTTPS 票据接口

`POST /xingdu/v1/account/udp/ticket`（Bearer 账号会话鉴权，请求体 `{"role":"host"|"client"}`）

- 返回：`{"ok":true,"ticket":"<48位hex>","udp_port":39491,"expires_at_ms":...}`
- 票据性质：强随机、**一次性使用**、绑定账号与角色、TTL 120s；UDP 报文不携带账号令牌（令牌仍只走 HTTPS）。
- 存储：内存 `_udp_tickets`，定期清理过期项，上限 4096 防内存滥用。

### 2.2 UDP 控制协议（端口 39491，单报文 ASCII）

| 方向 | 报文 | 说明 |
|---|---|---|
| host → broker | `XDC1 REG <ticket> <device_code>` | 登记宿主 UDP 端点（取报文源 IP:端口）；票据一次性；设备码须属于同一账号的已登记设备 |
| broker → host | `XDC1 OK <ttl_ms>` / `XDC1 ERR auth\|nodevice\|protocol` | TTL 90s；宿主每 25s 用新票据重登记 |
| client → broker | `XDC1 QUERY <ticket> <target_code>` | 查询目标宿主端点 |
| broker → client | `XDC1 PEER <host_ip> <host_port> <sid>` | 成功配对；`sid` 为 64 位随机正整数 |
| broker → host | `XDC1 PUNCH <sid> <client_ip> <client_port>` | 通知宿主打洞/建会话 |
| broker → client | `XDC1 NOHOST` / `XDC1 BUSY` / `XDC1 ERR auth` | 目标未登记/不在线、中继房间已满、票据无效 |

- 配对要求：票据有效且角色匹配；目标设备码必须存在于同一账号；宿主未登记或登记超过 TTL 返回 `NOHOST`；中继房间上限默认 64 返回 `BUSY`。
- 目标离线由客户端在号端 `devices` 阶段先报「目标设备不在线」；信令层错误均带明确字符串便于日志定位。

### 2.3 服务器端口/环境变量/放行清单

- 需放行入站：**UDP 39491**（`XINGDU_UDP_PORT`，默认 39491）；现有 TCP 39490（TLS 信令）及 HTTPS 保持不变；无需为服务器中继开其它 TCP 端口。
- 环境变量：`XINGDU_UDP_HOST=0.0.0.0`、`XINGDU_UDP_PORT=39491`、`XINGDU_RELAY_MAX_BPS=4000000`、`XINGDU_RELAY_MAX_ROOMS=64`。
- 客户端/宿主不要求用户配置路由器；应用使用系统分配的本地 UDP 端口（仅需系统防火墙允许 XingDu 进程 UDP 出站与回包；宿主监听同 socket 收包）。部署步骤：更新 `server.py` → 重启 `xingdu-account` → 防火墙放行 UDP 39491，并核对 systemd 环境变量。
- 中继开启条件：仅在配对成功且直连未通时，客户端/宿主从同一会话 socket 向 39491 发 `XDUP`，服务器仅按 `sid` 转发；不存在公开中继入口，无法被未配对第三方滥用。

## 3. UDP 打洞时序、保活与切中继

- 时序：
  1. 宿主 socket 持续向 39491 注册（25s 一次，TTL 90s）。
  2. 控制端 `QUERY` → 服务器记录房间 `sid → {host_addr, client_addr, account, 限速桶}`，同时向宿主发 `PUNCH`、向控制端回 `PEER`。
  3. 两端各自创建会话：每 200ms 向直连对端发 HELLO；从 `t0+2400ms` 起同时向服务器 39491 发 HELLO。
  4. 收到任一合法 `XDUP sid` 报文即锁定路径：源地址为服务器则中继模式，否则直连模式；回 HELLO 后进入可靠字节流 + TLS。
  5. 握手总超时：控制端 7.5s、宿主 8s；失败则回退旧 TCP 信令，宿主释放该 sid。
- 日志：连接建立/切换在现有 `[RV]` 标签记录 `session transport mode=... transport=... remote=... rtt=...ms`；中继限速与预算档位在 `[RELAY]` 标签记录 `mode=relay limit=...kbps max_long_edge=... max_fps=... rtt=...ms`。
- 保活：已连接后由可靠层 ACK/重传驱动；空闲无数据时可保持 socket 映射，房间/登记由 TTL 自动回收；控制端断开或宿主释放时发 FIN。
- 失败判定：连续重传超时（单段重试 40 次或 20s 无 ACK 进展）放弃连接，界面报连接失败；不会在后台无限重试占用资源。
- 中继无感切换：切换发生在握手/建连阶段，不迁移已建立的 TLS 会话；因此不存在运行中码率抖动或重协商。

## 4. 可靠 UDP 字节流设计（方案选型：自研 KCP 式适配器）

选型 i（已实现）：`ReliableUdpStream : Stream` 直接垫在 `SslStream` 之下；不改动上层帧协议、会话逻辑或 TLS 证书逻辑，改动范围可控。未选 QUIC/MsQuic（需要引入新依赖并重写会话层，首版风险大）。

- 报文头（24 B，小端）：

| 偏移 | 字段 | 长度 | 说明 |
|---|---|---|---|
| 0 | magic | 4 | `XDUP`（0x50554458 LE） |
| 4 | sid | 8 | 会话 id |
| 12 | seq | 4 | 数据段序号（从 1 递增） |
| 16 | ack | 4 | 累计确认号（最后一个连续收到的 seq） |
| 20 | flags | 2 | 1=HELLO，2=FIN，4=ACK |
| 22 | window | 2 | 接收窗口剩余段数 |
| 24 | payload | ≤1200 | TLS 密文片段（避免 IP 分片） |

- 可靠性：累计 ACK、滑动窗口（发送 512 段 / 约 600KB 未确认；接收重排容量 4096 段）、超时重传（RTO=自适应 RTT*2+120ms，夹在 180~1600ms）、最大 40 次重试；接收乱序缓存后按序交付。
- 流控：遵循对端通告 window（32~512 段）；发送缓冲上限 2048 段，满时阻塞 `WriteAsync`（背压自然作用于采集端/控制端）。
- 性能目标：本地 1MB 载荷 TLS 加解密传输耗时约 45~51ms（约 20+MB/s），满足 15~30Mbps 视频流与中继 4Mbps 上限；真实公网吞吐由 RTT/丢包与窗口决定，后续可通过 ACK 掩码、快速重传优化。
- 连接生命周期：`HELLO` 双向确认后 `WaitConnectedAsync` 返回；`Dispose` 发送 `FIN` 并注销 mux 分发；超时/失败 `Abort` 唤醒读端返回 EOF。

## 5. TLS 复用与安全

- E2E 加密：`SslStream` 完全复用，服务器中继只看到 `XDUP` 头部与 TLS 密文，无法解密画面/控制/剪贴板。
- 身份校验不变：PIN/设备密钥挑战-签名、证书指纹 TOFU 钉扎（不匹配即断开并报中间人风险）均在 TLS 层完成，UDP/TCP 仅作载体。
- 信令安全：账号令牌只通过 HTTPS 报送以换取一次性票据；UDP 控制与中继不使用令牌。
- 滥用防护：
  - GUDP 票据：一次性、按角色、120s TTL、账号绑定、上限 4096 条；
  - 房间：仅服务器登记过的 host/client 端点可配对，源地址不匹配丢弃，房间 120s 空闲回收，上限 64；
  - 中继限速：每会话双向共享令牌桶 4 Mbps（突发 0.25s×速率），超限丢弃；单包 ≤1400 B；`relay_max_bps` 可环境变量调整；
  - 未授权数据无法建立 TLS，且无法通过 `sid` 猜测（64 位随机）获得转发。

## 6. 中继协议、限速与画质自适应

- 转发：服务器读取 `XDUP` 头部 `[4:12]` 的 sid，查房间后**原样转发**到对端；不解析/不修改 payload；支持同一房间内双向流量。
- 配额：默认 4 Mbps/会话（双向合计），可用 `XINGDU_RELAY_MAX_BPS` 调整；服务器同机 64 会话上限可配。
- 客户端/宿主自适应（宿主 `SendHostLinkState`，每 3s 按 UDP RTT 检查档位变化）：

| RTT | 上限码率 | 最大长边 | 最大 fps | 说明 |
|---|---|---|---|---|
| <120ms 或未知 | 4000 kbps | 1280（720p） | 30 | 首版默认上限 |
| 120~219ms | 3000 kbps | 1280 | 25 | 自动降档 |
| ≥220ms | 2000 kbps | 1280 | 20 | 自动降档 |

  宿主通过既有 `relay_budget` 控制 `CaptureManager.RelayBudget`（`ScreenCaptureEngine` 的 WanRelay 预算机制：限制编码长边/帧率/码率并禁用 LAN 无限画质），并通过 `link_quality` 下发 `link_mode=wan_relay, link_transport=relay, rtt_ms`。
- UI 提示：`StreamNetworkTierExtensions.RouteLabel` 对 `transport=relay & tier=WanRelay` 返回 `L10n.T("tier.relay_limited")` → 中文「中继（限速）」，沿用现有浅色徽标（并带 RTT）；P2P UDP 直连仍显示「P2P 直连」。控制端与宿主端徽标一致。

## 7. 模块改动清单

| 文件 | 改动 |
|---|---|
| `src/XingDu.App/Core/ReliableUdp.cs`（新增） | `TransportConnection`（统一 TCP/UDP 连接封装）、`UdpDatagramMux`（单 socket 复用分发）、`ReliableUdpStream`（可靠有序 UDP 字节流）、`UdpCrossNet.ClientConnectAsync`（控制端 QUERY/打洞/中继切换）、`UdpCrossNet.HostWorker`（宿主注册/接收 PUNCH/建流） |
| `src/XingDu.App/Core/XingDuBridge.cs` | 宿主 `HandleHostClientAsync` 改为接收 `TransportConnection`；Accept 回环按私网/公网判定 `lan`/`wan_direct`；启动/停止 UDP HostWorker；客户端跨网顺序改为 TCP 直连→UDP 打洞/中继→旧 TCP 信令；`PeerChannel` 记录链路模式/类型；`SendHostLinkState` 下发 `link_quality`/`relay_budget` 并本地同步；UDP RTT 监测自适应降档；`HandleMax` 等保持不变 |
| `src/XingDu.App/Shared/AccountService.cs` | 新增 `RequestUdpTicketAsync` 及 `AccountUdpTicketResult` |
| `src/XingDu.App/Shared/XingDuModels.cs` | `RouteLabel` 增加 `relay` →「中继（限速）」 |
| `src/XingDu.App/Shared/Localization.cs` | 新增 `tier.relay_limited` 三语键 |
| `server/account-server/server.py` | 新增 `udp/ticket` HTTP 接口、UDP 39491 控制/中继 broker、票据/房间/限速/清理逻辑；`main()` 启动 `start_udp_broker()` |
| `docs/DESIGN-crossnet-transport.md`（本文件） | M0 设计文档 |

未改动：现有 TLS/认证/指纹/免密逻辑、LAN 发现与 TCP 监听、抓屏/编码/输入协议、UI 布局（仅路由徽标增加限速文案）、Token 存储与登录流程。

## 8. 里程碑（M0~M3）

- M0 设计文档：完成（本文件）。
- M1 可靠 UDP 流 + UDP 打洞直连：完成代码并通过本机环回/TLS/大数据量测试（直连模式）。
- M2 中继兜底 + 限速降码率 + UI 提示 + server.py 补丁：完成代码并通过本机 UDP broker/中继/限速/伪造源测试。
- M3 测试矩阵与验收：本机台架项已通过（见 `tests/results/2026-12-31-aux-crossnet.md` 与回信 0041）；生产部署（win 放行 UDP 39491、重启服务）与 win↔C 真实跨网 E2E 验收待主管安排，不包含在本次本机提交中。

## 9. 工作量估计（粗略）

| 项 | 说明 | 粗估 |
|---|---|---|
| M0 设计 | 文档与协议敲定 | 0.25 人日 |
| M1 可靠 UDP + 打洞 | 自适应重传/窗口/握手/开关 | 1.5~2 人日（已完成主体） |
| M2 中继 + 限速 + UI + server.py | 票据/房间/令牌桶/档位 | 1 人日（已完成主体） |
| M3 联调验收 | win 部署 + 跨网 E2E + 回归 | 0.5~1 人日（待排期） |

## 10. 风险与缓解

| 风险 | 影响 | 缓解 |
|---|---|---|
| 真实网络 UDP 被防火墙/运营商完全阻断 | 打洞与 UDP 中继均失败 | 保持旧 TCP 信令回退；如仍需保底可后续追加 TCP 中继（需用户同意流量过服务器） |
| 服务器 UDP 39491 未放行/未部署 | UDP 路径直接超时 | 客户端自动回退旧 TCP 路径；部署清单已列明目录/端口/环境变量，由 win 执行 |
| 中继共享 4 Mbps 配额紧 | 高码率/4K 画面卡顿 | 宿主 RTT 自适应 2~4 Mbps 并降 720p/20~30fps；首版固定上限可按 `XINGDU_RELAY_MAX_BPS` 调高 |
| UDP 丢包导致 TLS 重传放大 | 吞吐下降/延迟抖动 | 1200B 分片避免 IP 分片；RTT 自适应 RTO；后续可加 ACK 掩码/SACK 与拥塞控制 |
| 两端同时被 NAT 映射回收 | 长连接中断 | 注册 25s 心跳、房间 120s TTL、可靠层 20s 无进展判定显式断开并由客户端重连 |
| 中继被滥用/扫端口 | 带宽消耗 | 一次性票据+账号绑定+端点匹配+房间上限+4Mbps 桶+1400B 包长限制 |

## 11. 测试矩阵与验收标准

| 编号 | 场景 | 期望 | 本机台架结果 |
|---|---|---|---|
| LAN-1 | 局域网 TCP 直连（原路径） | 连接成功，link_mode=lan/transport=lan，行为不变 | 未受影响（原代码路径保留） |
| WAN-TCP-1 | 公网端口映射 TCP 直连 | 成功显示 P2P 直连 | 逻辑保留（依赖端口映射） |
| UDP-1 | 本机环回可靠 UDP 直连 + TLS + 1MB 双向 | TLS 握手通过、数据一致、RTT 低 | 通过（T1） |
| UDP-2 | 直连不可达延迟 2.4s 自动切中继 | ViaRelay=true、20 万字节一致 | 通过（T3） |
| UDP-3 | 真实服务器票据 REG/QUERY/PUNCH/PEER | 报文与 sid 一致、票据一次性 | 通过（本机 server.py） |
| RELAY-1 | 服务器中继双向转发/源地址伪造 | 正常原样转发；伪造源丢弃 | 通过 |
| RELAY-2 | 4 Mbps 共享令牌桶超限 | 超突发包被丢弃 | 通过（300 包仅转发 108） |
| RELAY-3 | 中继 RTT 升档降码率 | relay_budget 下发 4000→3000→2000/720p | 代码已接入既有 CaptureManager 预算机制；真实网络待 E2E 验证 |
| SEC-1 | TLS 指纹不匹配/错误 PIN | 仍由现有 TLS/TOFU 拒绝 | 逻辑未改 |
| UI-1 | 中继模式徽标 | 显示「中继（限速）」 | 已增 L10n/RouteLabel；待安装 v0.14.0 后目视确认 |
| E2E-1 | win↔C 跨网真机（基本→困难网络） | 直连成功或自动落中继，双向可操作 | 待 win 部署服务端/放行 UDP 39491 后联调 |

**验收标准**：功能上 console 日志出现 `session transport mode=wan_direct transport=udp` 或 `mode=wan_relay transport=relay`，TLS 证书指纹校验通过，PING/PONG/C→win 连接及截图/输入正常；中继模式 ui 显示「中继（限速）」且服务器转发字节速率 ≤4Mbps/会话（双向共享）；直连模式服务器无媒体转发流量。
