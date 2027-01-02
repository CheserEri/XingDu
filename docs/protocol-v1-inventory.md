# 现有协议盘点（v1 基线，T1.1）

> 范围：只读梳理当前 `XingDu v0.14.6`（`origin/main` `ce758d6`）信令 / 控制 / 媒体 / HTTP / 更新 / 本地 IPC 协议全集，不修改代码、不设计 v2。
> 目的：后续 v2 设计逐项对照，避免漏掉现网消息、字段、错误码与兼容行为。
> 行号以本次盘点时工作区为准；每条均标注代码出处。
> **不在本次盘点范围**：原生媒体 DLL ABI（`Media/XingDuNativeMethods.cs` 中 42 个 `DllImport`/P/Invoke 导出及其 `Native/xingdu_media.cpp` 实现）另行盘点；本文仅在涉及协议边界时引用其调用点（如媒体编解码、Tailscale 路由快照下发）。

## 覆盖索引（对照验收）

| 验收类别 | 本文位置 | 主要代码出处 |
|---|---|---|
| 连接（发现/传输/打洞/中继/Tailscale） | §1、§2 | `BridgeSupport.cs:16-129,385-506`、`XingDuBridge.cs:1047-1344`、`RendezvousPunch.cs:1-388`、`ReliableUdp.cs:1-899`、`TailscaleProvider.cs:10-297`、`TailscaleProtocol.cs:8-62` |
| 认证 | §2.2、§2.4、§2.5、§3 | `XingDuBridge.cs:512-795,851-1010`、`server.py:174-202,296-320,455-525,983-1001` |
| 窗口（拓扑/应用列表/单窗口/缩放） | §4.2、§4.3 | `XingDuModels.cs:314-430`、`XingDuBridge.cs:1472-1494,1651-1682`、`RemotePeerSession.cs:693-729`、`WindowCatalog.cs:400-540`、`MultiWindowCaptureManager.cs:663-730` |
| 输入（鼠标/滚轮/键盘/文本/窗口缩放） | §4.2、§4.4 | `XingDuModels.cs:432-717`、`XingDuBridge.cs:1602-1650`、`InputInjector.cs:174-470` |
| 剪贴板 | §6 | `XingDuBridge.cs:1510-1532`、`ClipboardSyncManager.cs:15-310,330-460,580-700` |
| 文件（含终端/拖拽占位） | §7 | `XingDuModels.cs:530-717`、`XingDuBridge.cs:1690-1715`、`RemotePeerSession.cs:775-860,1040-1120`、`docs/DESIGN-file-transfer.md:10-19` |
| 更新 | §8 | `AppUpdater.cs:13-94,98-155,200-280,468-600,628-660,670-870` |
| 媒体（视频/音频） | §5 | `BridgeSupport.cs:16-18,67-129`、`ScreenCaptureEngine.cs:750-990`、`HostAudioStreamer.cs:10-30,260-300`、`VideoDisplayRenderer.cs:318-480,601` |

---

## 1. 传输层与帧格式

### 1.1 传输路径（连接）

| 路径 | 发现/协商 | 承载 | 备注/出处 |
|---|---|---|---|
| 局域网发现 | UDP 广播/回环 `:39481`，每 1200 ms 广播一次 JSON 公告，接收端 TTL 6.5 s | JSON 文本 | `XingDuBridge.cs:398-470`、`BridgeSupport.cs:385-506`；广播只发不要求响应 |
| 局域网直连 | 发现表按 9 位设备码/`endpoint_id` 查 IP，TCP 拨 `:39481`，8 s 超时 | TCP + TLS | `XingDuBridge.cs:1254-1278`；源地址属私网判定为 `lan`，否则 `wan_direct`（`XingDuBridge.cs:480-520`） |
| 账号服务公网端点直连 | `GET /v1/account/devices` 取目标 `wan_ip`+`lan_port` 直连，2.5 s 探测 | TCP + TLS | `XingDuBridge.cs:1226-1245`；成功缓存 `wan_direct_tcp` |
| 跨网主路径：UDP 打洞/中继 | HTTPS 申请一次性票据，UDP `:39491` 执行 `XDC1` 会合；直连失败自动走同一 UDP 通道的服务器中继（4 Mbps/会话） | 可靠 UDP（`XDUP`）+ TLS | `ReliableUdp.cs:636-899`、`XingDuBridge.cs:1258-1300`；成功缓存 `udp` |
| 旧跨网路径：TCP 信令打洞 | TLS `:39490` `RV1` 换 NAT 端点，同端口同时外拨 | TCP + TLS | `RendezvousPunch.cs:190-388`；成功缓存 `punch` |
| Tailscale 覆盖网路径 | 独立模式/插件采集 Tailscale 状态，路由快照下发原生层；`only` 限制新建连接仅用 Tailscale | 由原生层执行（仓库内源码为桩，详见 §1.4） | `TailscaleProvider.cs:10-297`、`TailscaleProtocol.cs:8-62`、`XingDuBridge.cs:1047-1344`（无 Tailscale 分支） |
| 路线缓存 | 按 9 位设备码缓存上次成功 `lan`/`wan_direct_tcp`/`udp`/`punch`，命中后跳过发现等待；校验失败回退完整流程 | — | `XingDuBridge.cs:1050-1190` |
| 中继降级 | 可靠 UDP 未收到直连回应时约 2.4 s 后向 broker 发 Hello 转中继；宿主下发 `relay_budget` | UDP | `ReliableUdp.cs:200-310,390-440`、`XingDuBridge.cs:801-835` |

### 1.2 会话帧格式（`BridgeWire`）

所有经过 TLS 会话（TCP 或可靠 UDP 之上的 `SslStream`）的数据统一为：

```
[4 字节 大端长度 N][N 字节 frame]，其中 frame[0] = kind，frame[1..N-1] = payload
```

- **长度语义（注意差一字节）**：`WriteFrameAsync` 写入的长度是 `frame.Length`（即 `N = 1 + payload.Length`），不是单独的 payload 长度；`ReadFrameAsync` 按 N 读出整帧，分发时用 `frame[0]` 判 kind、`frame.AsSpan(1)` 取内容。若按 `[len][kind][payload]` 让 len 只计 payload 实现会整体错位（`BridgeSupport.cs:26-65`、`XingDuBridge.cs:1347-1380`）。
- 长度校验：握手首帧读取上限 `1<<20`（1 MiB），认证后会话帧上限 `32<<20`（32 MiB）；长度 ≤0 或超限视为断开（`BridgeSupport.cs:44-65` 长度前缀读写、`XingDuBridge.cs:535,731`）。
- `kind` 常量：`1 = KindControl`（UTF-8 JSON，`ControlEventMessage` 或 `{"t":...}` 认证消息）、`2 = KindVideo`、`3 = KindAudio`（`BridgeSupport.cs:17-19`）。
- 控制帧序列化使用 `DefaultIgnoreCondition = WhenWritingNull`（`BridgeSupport.cs:21-24`）；未知 `kind` 被静默忽略（`XingDuBridge.cs:1351-1380`）。
- 消息路由：
  - 宿主 → 单个连接/广播：`BroadcastFrame` 控制帧进每连接队列；媒体帧走 `SendLatest`，只保留最新一帧覆盖旧帧（`XingDuBridge.cs:1416-1430,1845-1871`）。
  - 控制端 → 宿主：`SendClientEvent` 仅向当前控制端连接发送（`XingDuBridge.cs:1446-1452`）。
  - 剪贴板双向：`SendToClientOrHost` 若当前为宿主则广播，否则发当前控制端（`XingDuBridge.cs:1432-1444,1510-1532`）。
- 心跳/保活：`ping` 被收发两端过滤忽略，未见实际发送点（`XingDuBridge.cs:784,1359`）；`PING/PONG` 仅用于 TCP 信令连接（见 §2.1）。

### 1.3 局域网发现公告 JSON（UDP 广播 `:39481`）

| JSON 字段 | 类型 | 默认 | 说明 | 出处 |
|---|---|---|---|---|
| `app` | string | `xingdu` | 非 `xingdu` 丢弃 | `BridgeSupport.cs:387,449` |
| `device_id` | string | — | 必填，为空丢弃 | `BridgeSupport.cs:388,451` |
| `device_name` | string | `""` | 显示名 | `BridgeSupport.cs:389` |
| `os` | string | `windows` | 平台 | `BridgeSupport.cs:390` |
| `port` | ushort | `39481` | TCP 会话端口（0 回退 39481） | `BridgeSupport.cs:391,470` |
| `device_code` | string? | null | 9 位设备码 | `BridgeSupport.cs:392` |
| `endpoint_id` | string? | null | 16 字节随机 hex | `BridgeSupport.cs:393` |
| `protocol_version` | uint | `1` | 仅解析保存，**无任何校验/过滤** | `BridgeSupport.cs:394,461`、`XingDuModels.cs:149-150` |
| `addresses` | string[] | `[]` | 为空时回退 UDP 源地址 | `BridgeSupport.cs:395,453-454` |

- 监听：绑定 `0.0.0.0:39481`（`BridgeSupport.cs:400,427`）；单包 >8192 丢弃（`BridgeSupport.cs:444`）；对端缓存 TTL 6500 ms（`BridgeSupport.cs:401,484-499`）。
- 设备探测（非协议消息，仅本地表/端口探测）：`ProbeDevicesOnline` 先查发现表（`via=lan`），再对 IP 目标 TCP 700 ms 探测（`via=direct`/`offline`），`XingDuBridge.cs:1718-1770`。

### 1.4 Tailscale 覆盖网连接路径

Tailscale 是独立于「LAN 发现 / 账号端点直连 / UDP 打洞 / TCP 信令打洞」之外的一条连接路径，由 C# 侧 `TailscaleProvider` 采集状态、维护设备绑定，并把路由快照下发给原生层执行。

**模式与持久化**

- `TailMode`：`Off=0`、`SystemClient=1`（使用系统安装的 Tailscale 客户端）、`Plugin=2`（使用独立 helper 插件）（`TailscaleProvider.cs:10`）。
- 用户偏好字段：`TailscaleMode`（TailMode）、`TailscaleOnly`（bool，仅用 Tailscale）、`TailscaleBindings`（`Dictionary<string,string>`，Tailscale 节点 ID→星渡设备 ID）（`AppState.cs:17-19`）。
- 初始化：插件根目录 `%LOCALAPPDATA%\XingDu\Plugins\Tailscale`（指定 `--config-dir` 时用该配置目录下的 `Plugins\Tailscale`）；构造 `TailscaleProvider` 时传入 endpointId 提供器 `HostBridge.GetIdentitySnapshot()?.EndpointId`、绑定字典与保存回调；启动时若偏好是 `SystemClient` 或 `Plugin` 则自动 `Select(..., persist:false)`（`AppState.cs:1154-1161`）。
- 当前仓库设置页的「网络」页已移除（提交 `25a7e71`），本仓库 UI 没有 Tailscale 配置入口；仅保留偏好读取与 Provider 初始化/绑定逻辑。

**状态机与两种采集模式**

- `TailscaleProvider` 对外状态 `State`：`off` / `starting` / `ready`（BackendState=Running 且有本地 IP）/ `login`（NeedsLogin）/ `approval`（NeedsMachineAuth）/ `unavailable` / `no_cli` / `missing` / `no_build` / `verify` / `browser`（`TailscaleProvider.cs:31-38,97-115,196-208`）。
- `SystemClient` 模式：每 4 s 执行 `%ProgramFiles%\Tailscale\tailscale.exe status --json`（5 s 超时），解析失败/超时归为不可用；CLI 不存在则 `no_cli`（`TailscaleProvider.cs:132-165`）。
- `Plugin` 模式：启动前校验可用性与插件哈希（见下），以状态目录 `<插件根>/nodes/<endpointId>`、随机 socket 令牌、`ou-<endpointId前32位>` 为参数启动 `XingDu-tailscale.exe`，逐行读取其 stdout JSON（每行 30 s 超时）作为 `TailStatus`（`TailscaleProvider.cs:166-194`）。
- `TailStatus` 来自官方 CLI/helper 的 `tailscale status --json` 子集：`BackendState`、`AuthURL`、`Self`、`Peer`（map）；`TailNode` 字段：`ID`、`HostName`、`DNSName`、`TailscaleIPs`、`CurAddr`、`PeerRelay`、`Active`、`Online`；仅接受 CGNAT 段 `100.64.0.0/10` 的 IPv4；登录 URL 仅允许 `https://login.tailscale.com` 默认端口且无 UserInfo（`TailscaleProtocol.cs:8-51`）。
- 派生 `TailPeer`：`Id, Name, Dns, Ip, Online, Active, Direct`；`Direct = Active && CurAddr非空 && PeerRelay为空`，按在线优先/名称/ID 排序（`TailscaleProtocol.cs:25-51`）。
- 登录/退出/安装：`Login()` 用系统浏览器打开受限登录 URL（仅 Plugin 模式暴露 `AuthURL`）；`LogoutAsync()` 向 helper stdin 写 `logout`，最多等 12 s 后退出并切回 Off；`InstallAsync(source)` 接受本地源文件或下载 `XingDu-<tag>-Tailscale-win-x64.exe`，限制 64 MiB（`TailscaleProvider.cs:196-238,240-280`）。

**插件哈希与信任校验**

- 程序集元数据 `TailscalePluginHash`（构建属性 `$(TailscalePluginHash)`，`XingDu.App.csproj:31`）作为期望 SHA-256；`Available = Digest?.Length == 64`（`TailscaleProvider.cs:16-17,38`）。
- `Plugin` 模式启动 helper 前：要求 `Available && Installed`；要求本机 endpointId 为 64 位 hex；以只读、禁止写/删共享的方式打开 `XingDu-tailscale.exe`，计算 SHA-256 并与 `TailscalePluginHash` 比对，不一致置 `verify` 并拒绝启动（`TailscaleProvider.cs:166-178`）。
- `InstallAsync` 安装前同样对整个安装文件做 SHA-256 与 `Digest` 比对（`TailStatus.Verified`），不一致抛 `InvalidDataException`，写入临时文件后原子 `File.Move` 覆盖（`TailscaleProvider.cs:255-280`、`TailscaleProtocol.cs:60-62`）。
- 当前源码状态：`DownloadAsync` 的前缀列表为 `Array.Empty<string>()`（`TailscaleProvider.cs:240-253`），即仓库内默认无下载源；默认构建未传 `TailscalePluginHash` 时 `Available=false` → Plugin 模式状态 `no_build`，需构建时提供哈希与本地/外部安装源后可用。

**路由快照下发（C# → 原生层）**

- 每次 `Update()`/`Remember()`/`Forget()`/`SetOnly()`/`Select()` 都会调用 `Publish()`，把 `TailStatus.Routes(...)` 生成的 JSON 传给 `XingDuNativeMethods.XingDu_set_tailscale_json(json)`；返回非 0 抛 `InvalidOperationException("Invalid Tailscale route snapshot")`（`TailscaleProvider.cs:51-95`、`Media/XingDuNativeMethods.cs:16`）。
- 快照 JSON 字段（`TailscaleProtocol.cs:53-59`）：

| JSON 字段 | 类型 | 语义/来源 |
|---|---|---|
| `only` | bool | `Mode != Off && Only`：是否限制新建连接仅走 Tailscale（对应偏好 `TailscaleOnly`） |
| `plugin` | bool | `Mode == Plugin`：是否使用独立插件 helper |
| `local` | string? | 本机 Tailscale IPv4（`TailStatus.Local`，仅 `BackendState=="Running"` 时非空） |
| `socket` | string? | 仅在 `plugin && local != null` 时为本次生成的 32 字节随机 hex socket 令牌 |
| `peers[]` | array | 每个可见对端：`ip`（Tailscale IPv4）、`name`（HostName）、`dns`（DNSName）、`active`（节点 Active）、`direct`（直连判定）、`device`（`TailscaleBindings[node.Id]`，未绑定为 `""`） |

**绑定关系（Tailscale 节点 ↔ 星渡设备）**

- `Remember(ip, device)`：仅在 `Tailscale.Mode != Off` 且会话建立时以 `active.ActiveTailIp` 与远端设备 ID 调用；要求该 IP 在当前 `Peers` 中恰好匹配 1 个节点且绑定值有变化，写入 `TailscaleBindings[nodeId]=deviceId`、保存偏好并立即重发快照（`AppState.cs:2050-2054`、`TailscaleProvider.cs:59-67`、`TailscaleProtocol.cs:53-58` 的 `device` 字段）。
- `Forget(device)`：删除所有值为该设备 ID 的绑定，保存并重发快照；在删除设备/移除受信任对端/账号清理时调用（`TailscaleProvider.cs:69-75`、`AppState.cs:1851,2768`）。
- `SetOnly(value)`：更新 `Only`、重发快照并保存（`TailscaleProvider.cs:77-82`）。
- 现状注意：`IdentitySnapshotModel.ActiveTailIp` 在模型中定义（`XingDuModels.cs:275-282`），但当前 C# 代码中只有 `AppState.cs:2054` 读取，未发现赋值点；因此绑定逻辑本身就绪，但触发数据（`ActiveTailIp`）尚未在本语言层产生。

**与直连/打洞的优先级及链路标识**

- 可见的优先级控制只有 `only` 标志（“新建远控连接仅用 Tailscale”，对应偏好 `TailscaleOnly`，构造时与模式一同下发）；快照中 `local`/`peers[].active|direct|device` 提供给原生层用于筛选可用的 Tailscale 对端及直连/中继状态（`TailscaleProtocol.cs:53-59`、`AppState.cs:17-19,1160-1161`）。
- C# 连接选路 `XingDuBridge.ConnectTargetAsync` 的顺序仍是：路线缓存 → LAN 发现直连 → 跨网直连/可靠 UDP/信令打洞，**没有**读取 `TailscaleProvider` 的分支（`XingDuBridge.cs:1047-1344`）；即选路执行交给原生层，不在 C# 连接器内。
- 原生层当前源码：`XingDu_set_tailscale_json` 直接 `return 0`（空实现），本仓库源码中未见路由表/分流实现；因此按当前仓库代码，Tailscale 实际选路与对直连/打洞的抢占优先级无法在 C#/源码中验证（需结合已编译 DLL 或后续原生实现确认）（`Native/xingdu_media.cpp:1791`、`Media/XingDuNativeMethods.cs:16`）。
- 链路标识/诊断对 Tailscale 的识别：`StreamNetworkTier` 标签支持 `tailscale_pending`、`tailscale`；`RemotePeerSession.IsDirect` 对 `tailscale_pending` 返回 true；`LinkDiagnosisReportModel.IsTailscale` 判断 `LinkTransport` 为 `tailscale`/`tailscale_pending`，诊断评估对 Tailscale 路径跳过局域网/中继引导文案；`MainWindow` 对 `IsTailscale || LinkTransport=="iroh"` 有特殊处理（`XingDuModels.cs:110-112,785`、`RemotePeerSession.cs:107`、`LinkDiagnosisEvaluator.cs:170,405,422,438`、`MainWindow.xaml.cs:3665`）。

---

## 2. 信令与认证

### 2.1 TCP 信令 broker（TLS `:39490`，行协议 `RV1`）

- 传输：TLS 1.2+（`server.py:1171-1195`）；客户端绑定本地端口 39482–39485（宿主）/39486–39492（控制端）用于打洞（`RendezvousPunch.cs:12-15,56-80`）。
- 握手/命令（一行 UTF-8，`\n` 结尾）：

| 方向 | 消息 | 字段/语义 | 出处 |
|---|---|---|---|
| C→S | `RV1 client <account_token> <device_code> 0` | 控制端查询目标宿主；服务端校验账号会话令牌后直接回 `PEER` 并结束 | `RendezvousPunch.cs:231`、`server.py:1077-1104,1147-1164` |
| H→S | `RV1 host <account_token> <device_code> <listen_port>` | 宿主登记；成功回 `OK` 后长连接 | `RendezvousPunch.cs:335`、`server.py:1106-1116` |
| S→H | `OK` / `ERR protocol` / `ERR auth` / `ERR role` / `ERR nodevice` | 首行响应错误码 | `server.py:1084-1110` |
| S→C | `PEER <host_ip> <host_port>` / `NOHOST` / `ERR ...` | 控制端读 `PEER` 后关闭信令连接，同端口 TCP 同时外拨；`PEER` 首字段为 IP | `RendezvousPunch.cs:190-260`、`server.py:1147-1164` |
| S→H | `PEER <client_ip> <client_port>` | 客户端查询时排入宿主出站队列，宿主关闭信令后同端口外拨 | `server.py:1161-1164`、`RendezvousPunch.cs:360-388` |
| H→S | `PING` → `PONG`；`BYE` 断开 | 宿主每 12 s 无下行时发保活；`RV_HOST_TTL_MS=60s` | `RendezvousPunch.cs:360-370`、`server.py:1128-1137,39` |

- 打洞：`OpenPunchedConnection` 重试 4 次、每次 2.6 s 连接（`RendezvousPunch.cs:185-210`）；错误日志含 `broker TLS connect failed`、`broker rejected: <line>`、`punch: simultaneous open failed`（`RendezvousPunch.cs:216-260`、`340-385`）。

### 2.2 一次性 UDP 票据与 `XDC1` 控制协议（UDP `:39491`）

- 票据签发：`POST /v1/account/udp/ticket`，Bearer 账号会话令牌，请求体 `{"role":"host"|"client"}`（见 §3）；响应 `ticket` 为 48 位小写 hex，TTL 120 s，一次性、绑定账号与角色，内存表上限 4096，超限淘汰最旧 1024（`server.py:417-452`、`AccountService.cs:181-205`）。
- 校验：票据格式 `^[0-9a-f]{48}$`；无效/过期/角色不符/重复使用返回 `XDC1 ERR auth`（`server.py:792-813`、`819-907`）。
- 控制消息（ASCII 单数据报，`XingDuBridge` 收发，`server.py:774-779`）：

| 方向 | 消息 | 字段/语义 | 出处 |
|---|---|---|---|
| H→B | `XDC1 REG <ticket> <device_code>` | 宿主登记 UDP 源端点；设备码须属于票据账号；回 `XDC1 OK <ttl_ms>`，TTL 90 s；宿主每 25 s 重新取票并重登记 | `ReliableUdp.cs:804-842`、`server.py:819-841,44-46` |
| C→B | `XDC1 QUERY <ticket> <target_code>` | 控制端查宿主；成功房间 `sid` 为随机 63 位正奇数，绑定双方 IP:端口 | `ReliableUdp.cs:657-720`、`server.py:842-907` |
| B→C | `XDC1 PEER <host_ip> <host_port> <sid>` | 查询成功；客户端据此建 `ReliableUdpStream` | `ReliableUdp.cs:698-712`、`server.py:887-892` |
| B→H | `XDC1 PUNCH <sid> <client_ip> <client_port>` | 通知宿主 accepted peer；宿主忽略重复 `sid` | `ReliableUdp.cs:859-895`、`server.py:887-891` |
| B→C | `XDC1 NOHOST` | 目标未登记/过期 | `server.py:884-886` |
| B→C | `XDC1 BUSY` | 中继房间达上限（64 个，超限拒绝回 BUSY） | `server.py:861-863,48` |
| B→任意 | `XDC1 ERR protocol` / `XDC1 ERR auth` / `XDC1 ERR nodevice` | 报文结构错 / 票据非法或过期 / 设备码不属于账号 | `server.py:818-850` |

- 备注：`handle_udp_ticket` 中非法 `role`（非 `host`/`client`）被归一为空串（`server.py:423-425`），而 `_udp_consume_ticket` 仅在 `rec["role"]` 非空时校验角色（`server.py:805-806`），因此非法 role 签发的票据实际可用于任意角色——v2 需确认是否收紧。

### 2.3 可靠 UDP 数据包（`XDUP`）

- 二进制头部 24 字节（小端），`Magic = 0x50554458`（字节 `"XDUP"`），后跟负载，负载单包上限 1200 字节（`ReliableUdp.cs:145-146,160-166,465-476`）：

| 偏移 | 字段 | 类型 | 说明 |
|---:|---|---|---|
| 0 | Magic | u32 | `"XDUP"` 小端 |
| 4 | sid | u64 | 房间会话 ID（broker 仅读取此字段转发） |
| 12 | seq | u32 | 数据序号，从 1 递增 |
| 16 | ack | u32 | 累计确认号 |
| 20 | flags | u16 | `1=Hello`、`2=Fin`、`4=Ack`（`ReliableUdp.cs:161-164`） |
| 22 | window | u16 | 接收窗口/可用额度（接收侧 16..4096，发送窗口上限 512） |
| 24+ | payload | bytes | 流式加密后的 TLS 记录分片（≤1200） |

- 握手：每 200 ms 向直连对端发 Hello；启动 2.4 s 后仍未握手成功则同时向中继 broker 发 Hello，首个回包决定 `_viaRelay` 与 `_sendTo`（`ReliableUdp.cs:230-290,388-404`）。
- 重传/RTT：ACK 推进估算 RTT（`ReliableUdp.cs:318-352`）；`ReliableUdpStream` 直接作为 `SslStream` 的 `Stream`，TLS 与证书指纹语义不变（`ReliableUdp.cs:132-150`、`XingDuBridge.cs:560-570`）。
- 中继转发：broker 只认 `sid` 与源地址（必须等于该房间登记的 host 或 client 端点），源不匹配丢弃，按房间双向合计令牌桶 4 Mbps、突发 256 ms 限速、包长 ≤1400（`server.py:897-943,43-50`）。

### 2.4 会话认证握手（TLS 之上）

- TLS：宿主使用本机自签 RSA-2048 设备证书（`CN=XingDu-<device_id>`，10 年有效期，私钥保存在 `%APPDATA%\XingDu\engine-identity.json` 的 pfx base64），服务端不要求客户端证书；控制端接受任意服务端证书后做 SHA-256 指纹钉扎（TOFU），指纹变化拒绝连接（`BridgeSupport.cs:140-180`、`XingDuBridge.cs:640-655,955-975`）。
- 客户端首帧（`KindControl` 内 JSON，**不使用** `ControlEventMessage` 结构，字段见 `"t"`）：

| 字段 | 类型 | 说明 | 出处 |
|---|---|---|---|
| `t` | string | 固定 `"auth"` | `XingDuBridge.cs:879-893` |
| `device_id` | string | 控制端 GUID（32 hex） | 同上 |
| `device_name` | string | 控制端设备名 | 同上 |
| `device_code` | string | 控制端 9 位设备码 | 同上 |
| `endpoint_id` | string | 控制端 32 位 hex 随机 ID | 同上 |
| `os` | string | `"windows"` | 同上 |
| `app` | string | `"xingdu"` | 同上 |
| `pin` | string | 访问密码（6–8 位数字串） | 同上 |
| `cert` | string | 设备证书 DER 的 Base64（公钥） | 同上 |

- 宿主认证流程与响应（均为 `KindControl` 内 JSON，字段 `t`）：

| 消息 | 方向 | 字段 | 语义/错误 | 出处 |
|---|---|---|---|---|
| `auth_err` | H→C | `t`, `error` | 认证失败；`error` 取值：`设备代码不存在或访问密码错误`、`设备密钥校验失败` | `XingDuBridge.cs:574-581,594,633` |
| `auth_challenge` | H→C | `t`, `nonce`（32 随机字节 Base64） | 当 PIN 不匹配但 `device_id` 已有登记指纹且 `RequirePinAlways=false` 时发挑战 | `XingDuBridge.cs:600-610` |
| `auth_sign` | C→H | `t`, `signature`（RSA PKCS#1 SHA-256 签名 Base64） | 控制端用设备私钥签 `nonce` | `XingDuBridge.cs:915-940` |
| `auth_ok` | H→C | `t`, `device_id`, `device_name`, `device_code`, `endpoint_id`, `os` | 认证成功；随后回放缓存的 `window_topology`、`list_apps_resp`、`host_screen_power_state`，再发 `link_quality`（及中继时 `relay_budget`） | `XingDuBridge.cs:660-688` |

- 首次 PIN 配对/信任：认证或签名通过后宿主调用 `RecordTrusted` 记录控制端证书指纹及 `AllowInbound=true`（`XingDuBridge.cs:648-655`）；控制端在 TOFU 校验后记录宿主证书指纹（`XingDuBridge.cs:972-978`）。
- 认证超时 8 s（`XingDuBridge.cs:522-525,861-863`）；连接错误分类：`握手失败`、`设备密钥不可用`、`设备代码不存在或访问密码错误`、`对端证书指纹不匹配（可能存在中间人攻击）`、`连接被拒绝`、`连接超时`、`安全握手失败`、`无法连接到目标设备`、`无法解析目标地址`（`XingDuBridge.cs:903-955,1031-1045`）。

### 2.5 账号会话认证（HTTP Bearer）

- 账号令牌：`secrets.token_hex(32)`（64 hex），数据库只存 `sha256(token)`，会话有效期 30 天，写入 `sessions(token_hash, account_id, created_at_ms, expires_at_ms)`（`server.py:174-202,53`）。
- 每个非注册/登录的 `/v1/account/*` 请求都走 `authenticate()`：要求 `Authorization: Bearer <token>`、`len(token)>=32`、按 `token_hash` 查未过期会话；失败统一 `401 unauthorized`（`server.py:296-312,372-375`）。
- 登录防爆破：按 IP+用户名 5 分钟窗口最多 10 次失败，锁 5 分钟，触发 `429 rate_limited`（`server.py:55-57,489-520`）。
- 启用 `RequirePinAlways` 时，每次入站会话结束轮换 PIN；免密模式保持固定 PIN（`AppState.cs:2274-2280`、`ServiceHostWorker.cs:315-320`）。

---

## 3. 账号 / 设备 / 社区 HTTP API

- 基础前缀：`/v1/account/`（客户端 `AccountApiClient.Endpoint`，`AccountService.cs:74-75`）；默认服务地址规范化逻辑见 `AccountService.cs:60-72`。
- 请求/响应 JSON：`Content-Type: application/json; charset=utf-8`，CORS `*`，`Cache-Control: no-store`（`server.py:252-265`）。
- 统一错误结构：`{"ok":false,"error":"<code>","message":"<文本>"}`（`server.py:267-268`）；客户端解析 `message` 展示（`AccountService.cs:307-318`）。
- 鉴权：除 `register`/`login` 外均需 `Authorization: Bearer <account_token>`（`server.py:367-390`）。

### 3.0 路径前缀与默认基址（含现网实测）

- 服务端路由：`dispatch()` 先取 `path`，**仅当** `path.startswith("/xingdu/")`（小写、大小写敏感）时剥离 `/xingdu`，再要求以 `/v1/account/` 开头；`/health` 仅在剥离后的路径等于 `/health` 时响应；否则 404 JSON `not_found`（`server.py:352-365`）。
- 客户端默认基址：`NormalizeServerUrl("")` 返回 **`https://sanzhisan.xyz/XingDu`**（大写 `X`），仅 `TrimEnd('/')`；`Endpoint(serverUrl, action)` = 规范化基址 + `/v1/account/` + action。因此默认请求为 `https://sanzhisan.xyz/XingDu/v1/account/<action>`（`AccountService.cs:60-75`）。服务端剥离前缀是小写 `/xingdu/`，客户端默认基址末尾是大写 `/XingDu`，两者按代码直连不匹配。
- 2027-01-02 对现网做只读 `GET` 探测（不带任何凭据，经本机代理）：

| 请求 URL | HTTP | 响应特征 | 命中/结论 |
|---|---:|---|---|
| `https://sanzhisan.xyz/xingdu/health` | 200 | `{"ok":true,"service":"xingdu-account"}` | 命中账号服务（nginx 将 `/xingdu/` 转发到服务） |
| `https://sanzhisan.xyz/xingdu/v1/account/devices` | 401 | `{"ok":false,"error":"unauthorized","message":"登录已失效，请重新登录"}` | 命中服务端鉴权分支 |
| `https://sanzhisan.xyz/xingdu/v1/account/me` | 401 | `{"ok":false,"error":"unauthorized",...}` | 端点存在，需 Bearer |
| `https://sanzhisan.xyz/XingDu/health` | 404 | nginx HTML 404 页 | 大写前缀未被现网 nginx 转发 |
| `https://sanzhisan.xyz/XingDu/v1/account/devices` | 404 | nginx HTML 404 页 | 客户端默认基址按现网实测不可达 |
| `https://sanzhisan.xyz/XingDu/v1/account/me` | 404 | nginx HTML 404 页 | 同上 |
| `https://sanzhisan.xyz/health` | 404 | nginx HTML 404 页 | 根路径未转发 |
| `https://sanzhisan.xyz/v1/account/devices` | 404 | nginx HTML 404 页 | 根路径 `/v1/account/` 未转发 |

- 实测结论：现网 nginx 只转发**小写** `/xingdu/...` 到账号服务；当前客户端硬编码默认基址 `https://sanzhisan.xyz/XingDu` 以默认值直连会 404（除非运行配置覆盖为小写或其他可达地址）。v2 实现前需确认线上实际配置基址并统一大小写/前缀约定，谨防把默认常量当现网可用地址。

### 3.1 端点与字段

| 方法/路径 | 认证 | 请求字段 | 成功响应字段 | 代码出处 |
|---|---|---|---|---|
| `POST /v1/account/register` | 无 | `username`, `password`（6–128） | `ok`, `token`, `username`, `expires_at_ms` | `server.py:455-488`、`AccountService.cs:78-111` |
| `POST /v1/account/login` | 无 | `username`, `password` | `ok`, `token`, `username`, `expires_at_ms` | `server.py:490-525`、`AccountService.cs:83-111` |
| `POST /v1/account/logout` | Bearer | 无 body | `ok:true` | `server.py:376-381`、`AccountService.cs:116-127` |
| `POST /v1/account/device/report` | Bearer | `device_id`(≥6), `device_name`, `device_code`(9 位数字), `host_running`, `platform`, `machine_id`, `lan_port`, `wallpaper_hash`, `wallpaper_jpeg_base64` | `ok`, `now_ms`, `username`, `devices[]` | `server.py:527-645`、`AccountService.cs:129-176` |
| `GET /v1/account/devices` | Bearer | 无 | `ok`, `now_ms`, `username`, `devices[]` | `server.py:392-409`、`AccountService.cs:224-247` |
| `GET /v1/account/me` | Bearer | 无 | `ok`, `username`, `account_id` | `server.py:402-410`、`server/cloudflare-account/src/account.js:445` |
| `POST /v1/account/device/delete` | Bearer | `device_id` | `ok`, `now_ms`, `username`, `devices[]` | `server.py:647-676`、`AccountService.cs:249-274` |
| `POST /v1/account/device/rename` | Bearer | `device_id`, `name`（≤40 字符，空=恢复默认） | `ok`, `device_id`, `name`, `now_ms`, `username`, `devices[]` | `server.py:678-721`、`AccountService.cs:277-305` |
| `POST /v1/account/udp/ticket` | Bearer | `role`: `host`\|`client`；携带 `relay_auth_token`/`relay_token`/`relay_secret` 一律 400 | `ok`, `ticket`, `udp_port`, `expires_at_ms` | `server.py:417-452`、`AccountService.cs:179-205` |
| `GET /v1/account/device/wallpaper?device_id=` | Bearer | query `device_id` | 二进制 `image/jpeg`（200；客户端限制 256 B–2.5 MB） | `server.py:723-747`、`AccountService.cs:207-222` |
| `GET /health` | 无 | 无 | `ok`, `service:"xingdu-account"` | `server.py:358-360` |

- `devices[]` 元素（`list_devices`，`server.py:205-244`；客户端 DTO `AccountDeviceInfo`，`AccountService.cs:8-33`）：`device_id`, `device_name`(优先 `custom_name`), `custom_name`, `reported_name`, `device_code`, `pin`(恒为空字符串，服务端不保存/不回传), `host_running`, `platform`, `machine_id`, `lan_port`, `wan_ip`, `updated_at_ms`, `online`(`host_running && now-updated_at_ms<=45s`), `wallpaper_hash`, `wallpaper_updated_at_ms`。
- `device/report` 细节：`pin` 字段被服务端忽略；壁纸 base64 仅接受大小 256–1,300,000 字节且以 JPEG 魔数 `FFD8FF` 开头；`machine_id` 相同会清理同账号旧重复记录；设备被移除后再次上报返回 `401 device_removed` 并注销该设备登录态（`server.py:536,567-636,592-600`）。
- 社区配置接口（客户端调用，未见本仓库 `server.py` 实现）：`GET {coordBase}/v1/community?lang=<lang>[&refresh=1]`，响应 `schema_version`,`source`,`requested_lang`,`resolved_lang`,`refresh_interval_sec`,`updated_at`,`group_chat{enabled,entry_title,entry_subtitle,entry_image_url,modal_title,modal_subtitle,tabs[{id,label,title,description,image_url,copy_label,copy_value,action_label,action_url}]}`,`announcements{enabled,entry_title,entry_image_url,items[{id,title,summary,body,image_url,link_label,link_url,published_at,pinned}]}`（`CommunityFeedManager.cs:8-131,330-420`）。

### 3.2 HTTP 错误码全集（`server.py`）

| HTTP | `error` 码 | 触发场景 | 出处 |
|---:|---|---|---|
| 400 | `bad_request` | JSON body 缺失/非对象 | `server.py:458,493,530,650,682` |
| 400 | `invalid_username` | 用户名格式不合法 | `server.py:463` |
| 400 | `invalid_password` | 密码长度不在 6–128 | `server.py:468` |
| 400 | `invalid_credentials` | 登录缺少用户名/密码 | `server.py:498` |
| 400 | `invalid_device` | `device_id` 缺失或 <6（report/delete/rename/wallpaper） | `server.py:535,655,687,727` |
| 400 | `invalid_name` | 设备名非字符串、过长或非法 | `server.py:693,697` |
| 400 | `legacy_token_disabled` | `udp/ticket` 请求携带旧静态令牌字段 | `server.py:426` |
| 401 | `unauthorized` | 无/无效/过期 Bearer 会话 | `server.py:374` |
| 401 | `invalid_credentials` | 登录用户名或密码错误 | `server.py:520` |
| 401 | `device_removed` | 设备已被账号删除后再次上报 | `server.py:604` |
| 404 | `not_found` | 路径未知/设备无封面 | `server.py:362,411,735` |
| 404 | `device_not_found` | 改名目标设备不存在或不属于账号 | `server.py:704` |
| 409 | `username_taken` | 注册用户名已存在 | `server.py:475` |
| 429 | `rate_limited` | 登录失败次数超限锁定 | `server.py:504,518` |
| 500 | `server_error` | 未捕获异常 | `server.py:415` |

- 备选 Cloudflare 实现（`server/cloudflare-account/src/account.js:429-452`）：与 `server.py` 同样实现 `register`、`login`、`logout`、`device/report`、`device/delete`、`devices`、`me`（`me` 并非 CF 独有，见 §3.1 端点表）；CF 另外缺少 `udp/ticket`、`device/rename`、`device/wallpaper`，并多出 `503 unavailable`，与 `server.py` 能力不一致，v2 需明确其定位。

---

## 4. 会话控制消息（`KindControl`，`ControlEventMessage`）

### 4.1 统一信封字段（`XingDuModels.cs:432-718`）

所有常规控制消息共用同一扁平 JSON DTO（字段可选，未出现=null；`Type` 为消息类型区分键；未知字段忽略）：

| JSON 字段 | C# 类型 | 用途分组 | 行 |
|---|---|---|---:|
| `type` | string | 消息类型（必填） | 434-435 |
| `window_id` | uint? | 窗口/输入/文件/终端 | 437-438 |
| `bundle_id` | string? | 应用标识 | 440-441 |
| `x`,`y` | float? | 输入坐标 | 443-447 |
| `width`,`height` | float? | 窗口尺寸/缩放 | 449-453 |
| `event_type` | int? | 鼠标事件类型 | 455-456 |
| `button` | uint? | 鼠标按键 | 458-459 |
| `click_count` | uint? | 点击次数 | 461-462 |
| `modifiers` | uint? | 修饰键位掩码 | 464-465 |
| `delta_x`,`delta_y` | float? | 滚轮增量 | 467-471 |
| `is_continuous` | bool? | 是否连续滚动 | 473-474 |
| `scroll_phase`,`momentum_phase` | uint? | 滚动阶段 | 476-480 |
| `key_code` | uint? | 键码（CGKeyCode 词表映射） | 482-483 |
| `is_down`,`is_repeat` | bool? | 按键按下/重复 | 485-489 |
| `text` | string? | 文本提交/剪贴板文本 | 491-492 |
| `app_bundle_id` | string? | 通知/角标应用 | 494-495 |
| `title`,`subtitle`,`body` | string? | 通知正文 | 497-504 |
| `badge_text` | string? | 角标文本 | 506-507 |
| `kind` | string? | 光标类型等 | 509-510 |
| `hotspot_x`,`hotspot_y` | float? | 光标热点（保留） | 512-516 |
| `content_hash` | string? | 剪贴板内容哈希 | 518-519 |
| `clip_kind` | int? | 剪贴板类型（0=文本，1=图片） | 521-522 |
| `mime_type` | string? | 图片 MIME | 524-525 |
| `image_b64` | string? | 图片 Base64 | 527-528 |
| `blob_id` | string? | 拖拽/Blob 传输标识 | 530-531 |
| `local_path` | string? | 本地文件路径（file_drop） | 533-534 |
| `filename` | string? | 传输显示文件名/终端名 | 536-537 |
| `received_bytes`,`total_bytes` | ulong? | 传输进度字节 | 539-543 |
| `transfer_state` | uint? | 文件传输状态（1=开始,2=进度,3=失败） | 545-546 |
| `link_mode`,`link_transport` | string? | 链路模式/传输类型 | 548-552 |
| `rtt_ms` | uint? | RTT 毫秒 | 554-555 |
| `remote_addr` | string? | 对端地址（保留） | 557-558 |
| `peer_os` | string? | 对端操作系统 | 560-561 |
| `physical_lan` | bool? | 是否同物理局域网 | 563-564 |
| `screen_off`,`supported`,`allowed_by_host`,`screen_off_active` | bool? | 息屏能力/状态 | 566-576 |
| `status_hint` | string? | 息屏状态提示 | 578-579 |
| `include_installed` | bool? | 应用列表是否含仅安装未运行 | 581-582 |
| `enabled` | bool? | 移动视口/音频开关 | 584-585 |
| `canvas_width_pt`,`canvas_height_pt` | float? | 移动视口画布逻辑尺寸 | 587-591 |
| `device_pixel_ratio` | float? | 设备像素比 | 593-594 |
| `preferred_base_width` | uint? | 视口期望基准宽 | 596-597 |
| `device_kind` | string? | `phone`/`tablet` | 599-600 |
| `target_window_id` | uint? | 视口目标窗口 | 602-603 |
| `font_zoom_delta` | int? | 字体缩放增量 | 605-606 |
| `has_default_zoom_override`,`default_zoom_steps` | bool?/int? | 默认缩放覆盖 | 608-612 |
| `height_overflow_policy` | uint? | 高度溢出策略 | 614-615 |
| `defer_restore_until_disconnect`,`has_disconnect_grace_override`,`disconnect_grace_secs`,`force_restore_all` | bool?/uint? | 断线恢复策略 | 617-627 |
| `action` | int? | 应用操作枚举 | 629-630 |
| `pid` | uint? | 目标进程 ID | 632-633 |
| `audio_enabled`,`mute_host` | bool? | 音频开关/宿主静音 | 635-639 |
| `quality_mode`,`max_long_edge`,`max_fps`,`max_bitrate_kbps`,`prefer_hevc`,`hevc_unsupported` | uint?/bool? | 流质量控制 | 641-657 |
| `windows` | WindowTopologyItem[]? | 窗口拓扑 | 659-660 |
| `apps` | RemoteAppSummary[]? | 主机应用列表 | 662-665 |
| `req_id` | ulong? | 文件/终端请求关联 ID | 666-667 |
| `ok`,`error` | bool?/string? | 通用响应状态/错误文本 | 668-672 |
| `result_kind`,`result_json` | string?/JsonElement? | fs 响应结果 | 674-678 |
| `transfer_id`,`direction`,`remote_path`,`transferred_bytes`,`offset`,`state` | string?/uint?/ulong? | 文件传输进度/控制 | 680-696 |
| `term_id`,`shell_name`,`cwd`,`data_b64`,`seq`,`exit_code`,`reason` | uint?/string?/ulong?/int? | 终端会话（设计/占位） | 698-717 |

### 4.2 消息类型清单（方向、字段、实现状态）

方向：`C→H` 控制端→被控端；`H→C` 被控端→控制端；`B` 双向。状态：**活跃**=代码有发送与处理；**仅一端**=模型/处理存在但本仓库无发送方或无处理；**桩**=发送函数为空实现。

| 类型 `type` | 方向 | 使用的字段（除 `type`） | 发送方 | 处理方 | 状态 | 出处 |
|---|---|---|---|---|---|---|
| `auth` / `auth_challenge` / `auth_sign` / `auth_ok` / `auth_err` | C↔H | 见 §2.4（`t` 信封而非 `type`） | `XingDuBridge.cs:560-633,648-660` | `XingDuBridge.cs:537-660,880-900` | 活跃（握手帧） | `XingDuBridge.cs:537-795` |
| `ping` | B | 无 | 未见发送 | 双向过滤忽略 | 保留 | `XingDuBridge.cs:784,1359` |
| `link_quality` | H→C | `link_mode`,`link_transport`,`rtt_ms`,`peer_os` | `XingDuBridge.cs:800-817` | `RemotePeerSession.cs:634-665` | 活跃 | 同左 |
| `relay_budget` | H→C（及宿主本地） | `max_long_edge`,`max_fps`,`max_bitrate_kbps` | `XingDuBridge.cs:819-830` | 宿主 `AppState.cs:1367-1371`/`ServiceHostWorker.cs:350-355`（客户端无独立 case） | 活跃/客户端未消费 | 同左 |
| `stream_quality` | C→H | `quality_mode`,`max_long_edge`,`max_fps`,`max_bitrate_kbps`,`prefer_hevc`,`hevc_unsupported` | `XingDuBridge.cs:1587-1600`、`RemotePeerSession.cs:273` | `AppState.cs:1374-1390`、`ServiceHostWorker.cs:356-369` | 活跃 | 同左 |
| `congestion_hint` | C→H | `window_id` | 未见发送 | `AppState.cs:1387-1394`、`ServiceHostWorker.cs:370-375` | 仅处理端 | 同左 |
| `list_apps_req` | C→H | `include_installed` | `XingDuBridge.cs:1666-1670` | `AppState.cs:1396-1400`、`ServiceHostWorker.cs:376-381` | 活跃 | 同左 |
| `list_apps_resp` | H→C | `apps[]`（见 §4.3） | `XingDuBridge.cs:1485-1494` | `RemotePeerSession.cs:702-728` | 活跃 | 同左 |
| `window_topology` | H→C | `windows[]`（见 §4.3） | `XingDuBridge.cs:1472-1483` | `RemotePeerSession.cs:693-700` | 活跃 | 同左 |
| `cursor` | H→C（宿主为被控时） / 本地广播 | `kind` | `XingDuBridge.cs:1498-1508` | `ProxyWindow.xaml.cs:1269-1290` | 活跃 | 同左 |
| `clipboard_sync` | B | `content_hash`,`clip_kind`,`text`,`mime_type`,`image_b64` | `XingDuBridge.cs:1510-1532` | `AppState.cs:1480-1496`、`ServiceHostWorker.cs:451-472`、`RemotePeerSession.cs:730-739` | 活跃 | 同左、§6 |
| `notification` | H→C | `app_bundle_id`,`title`,`subtitle`,`body` | `XingDuBridge.cs:1534-1545` | `RemotePeerSession.cs:741-755` | 活跃 | 同左 |
| `badge_update` | H→C | `app_bundle_id`,`badge_text` | `XingDuBridge.cs:1547-1557` | `RemotePeerSession.cs:757-773` | 活跃 | 同左 |
| `host_screen_power_state` | H→C | `supported`,`allowed_by_host`,`physical_lan`,`screen_off_active`,`status_hint` | 发送函数存在但无调用方（`XingDuBridge.cs:1560-1574`） | `RemotePeerSession.cs:666-683` | 仅处理/缓存 | 同左 |
| `host_screen_power_req` | C→H | `screen_off` | `XingDuBridge.cs:1684-1688`、`ProxyWindow.xaml.cs:2996-3019` | 未见宿主处理 case | 仅发送端 | 同左 |
| `audio_control` | C→H | `audio_enabled`,`mute_host` | `XingDuBridge.cs:1582-1585` | `AppState.cs:1494-1503`、`ServiceHostWorker.cs:439-449` | 活跃 | 同左 |
| `mouse` | C→H | `window_id`,`x`,`y`,`event_type`,`button`,`click_count`,`modifiers` | `XingDuBridge.cs:1603-1619` | `InputInjector.cs:188-236,372-405`（经 `AppState.cs:1517-1521` / `ServiceHostWorker.cs:487` default 转发） | 活跃 | 同左 |
| `scroll` | C→H | `window_id`,`x`,`y`,`delta_x`,`delta_y`,`is_continuous`,`modifiers`,`scroll_phase`,`momentum_phase` | `XingDuBridge.cs:1621-1635` | `InputInjector.cs:238-287,405-423` | 活跃 | 同左 |
| `key` | C→H | `window_id`,`key_code`,`is_down`,`is_repeat`,`modifiers` | `XingDuBridge.cs:1637-1649` | `InputInjector.cs:289-320,424-445` | 活跃 | 同左 |
| `text_commit` | C→H | `window_id`,`text` | `XingDuBridge.cs:1651-1652` | `InputInjector.cs:335-343,446-451` | 活跃 | 同左 |
| `resize_window` | C→H | `window_id`,`width`,`height` | `XingDuBridge.cs:1660-1664` | `InputInjector.cs:345-353`（单窗口） | 活跃 | 同左 |
| `request_keyframe` | C→H | `window_id` | `XingDuBridge.cs:1654-1658` | `ServiceHostWorker.cs:433-437`、`AppState.cs:1448-1452` | 活跃 | 同左 |
| `start_session` | C→H | `bundle_id`,`window_id` | `XingDuBridge.cs:1672-1678` | `AppState.cs:1424-1432`、`ServiceHostWorker.cs:414-423` | 活跃 | 同左 |
| `stop_session` | C→H | `window_id` | `XingDuBridge.cs:1680-1682` | `AppState.cs:1433-1442`、`ServiceHostWorker.cs:425-432` | 活跃 | 同左 |
| `mobile_viewport` | C→H | `enabled`,`canvas_width_pt`,`canvas_height_pt`,`device_pixel_ratio`,`preferred_base_width`,`device_kind`,`target_window_id`,`font_zoom_delta`,`has_default_zoom_override`,`default_zoom_steps`,`height_overflow_policy`,`defer_restore_until_disconnect`,`has_disconnect_grace_override`,`disconnect_grace_secs`,`force_restore_all` | 本仓库 WPF 无发送方 | `AppState.cs:1402-1423`、`ServiceHostWorker.cs:382-400`、`MobileViewportCoordinator.cs:394-470` | 仅处理端（移动端协议） | 同左 |
| `app_action` | C→H | `action`(0=启动/激活,1=新窗口,2=关闭窗口,3=退出应用,4=强杀), `bundle_id`,`pid`,`window_id` | 本仓库无发送方 | `AppState.cs:1421-1433`、`ServiceHostWorker.cs:401-413`、`WindowCatalog.cs:663-720` | 仅处理端（移动端/预留） | 同左 |
| `file_drop` | B | `window_id`,`local_path`,`blob_id`,`total_bytes` | 本仓库无发送方（`SendFileBlob` 为空实现） | `AppState.cs:1504-1516`、`ServiceHostWorker.cs:473-486`、`RemotePeerSession.cs:848-880` | 仅处理端/桩 | `XingDuBridge.cs:1690-1697` |
| `file_transfer_progress` | H→C | `window_id`(0xFFFFFFFE=拖出),`blob_id`,`filename`,`received_bytes`,`total_bytes`,`transfer_state`(1 开始/2 进度/3 失败) | 本仓库无发送方 | `RemotePeerSession.cs:818-846` | 仅处理端/桩 | 同左 |
| `fs_response` | H→C | `req_id`,`ok`,`error`,`result_kind`,`result_json` | 无发送方（`FsRequestJson` 返回 -1） | `RemotePeerSession.cs:775-790` | 桩 | `XingDuBridge.cs:1699` |
| `fs_transfer_progress` | H→C | `transfer_id`,`direction`,`remote_path`,`filename`,`total_bytes`,`transferred_bytes`,`offset`,`state`,`error`,`link_mode` | 无发送方（`FsUploadFile/FsDownloadFile/FsCancelTransfer` 返回 -1） | `RemotePeerSession.cs:791-805` | 桩 | `XingDuBridge.cs:1701-1705` |
| `term_open_resp` | H→C | `term_id`,`ok`,`error` | 无发送方（`Term*` 返回 -1） | `RemotePeerSession.cs:806-817` | 桩 | `XingDuBridge.cs:1707-1715` |

### 4.3 窗口与应用列表子模型

**`WindowTopologyItem`**（`XingDuModels.cs:385-430`；宿主生成 `MultiWindowCaptureManager.cs:663-730`；随 `window_topology` 发送，连接认证后回放缓存）：

| JSON 字段 | 类型 | 说明 |
|---|---|---|
| `window_id` | uint | Win32 HWND 数值；整桌面固定 `0x7FFF_FF00`（`MultiWindowCaptureManager.cs:17`） |
| `parent_window_id` | uint | 父窗口 HWND（0=顶层） |
| `kind` | int | `0=MAIN`、`1=POPUP/SECONDARY`、`2=MENU/FLOATING_POPOVER` |
| `rel_x`,`rel_y`,`width`,`height` | float | 相对主窗口的位置与尺寸 |
| `title` | string | 窗口标题 |
| `icon_png_b64` | string? | PNG Base64 图标（弹窗/整桌面可为 null） |

**`RemoteAppSummary` / `RemoteAppWindowBrief`**（`XingDuModels.cs:322-383`；宿主生成 `WindowCatalog.cs:400-540`；随 `list_apps_resp` 发送）：

| JSON 字段（Summary） | 类型 | 说明 |
|---|---|---|
| `bundle_id` | string | Windows 为 `win.app.<...>`，客户端据此识别宿主 OS（`RemotePeerSession.cs:705-709`） |
| `name`,`english_name` | string | 应用名/英文名 |
| `pid` | uint | 进程 ID |
| `window_count` | uint | 窗口数量 |
| `icon_png_b64` | string? | 图标 PNG Base64 |
| `is_installed_only` | bool | 仅安装未运行（用于启动） |
| `mru_rank` | uint | 最近使用排序 |
| `windows` | RemoteAppWindowBrief[] | 窗口摘要：`window_id`,`title`,`is_minimized`,`is_fullscreen`,`location_hint` |
| `cannot_quit` | bool | 禁止退出标记 |
| `zoom_steps`,`is_zoomable` | int/bool | 移动端字体缩放信息 |

### 4.4 输入语义细节（`InputInjector`）

- `mouse.event_type`：`0=悬停移动`、`1=按下`、`2=抬起`、`3=拖动`、`4=光标移出代理窗口`（`InputInjector.cs:194-235,372-405`）。
- `mouse.button`：`0=左键`、`1=右键`、`2=中键`（`InputInjector.cs:206-227,387-403`）。
- `window_id`：`0x7FFF_FF00` 走整桌面路径（全屏事件），其他值按 HWND 定位单窗口；单窗口坐标会按宿主 DPI 缩放并裁剪到可见窗口范围（`InputInjector.cs:174-192,197-203,356-370`）。
- `key.key_code`：平台无关 CGKeyCode 词表，宿主 `KeyCodeMapper` 映射到虚拟键；`Ctrl+Alt+Delete`/`Ctrl+Alt+End` 在整桌面被识别并触发 Software SAS（通过 `ServiceHostWorker.TriggerSoftwareSas` / 命名事件 `Global\XingDu.Service.TriggerSAS.v1`）（`InputInjector.cs:424-445`、`ServiceHostWorker.cs:697-710`、`ServicePathsAndConfig.cs:22`）。
- `resize_window`：仅单窗口且宽高 ≥80、非弹窗、非最大化时调整被控窗口尺寸（`InputInjector.cs:345-353`）。
- 权限/安全桌面限制：Winlogon/UAC 桌面时忽略单窗口输入并可能提示；UIPI 提权进程输入拦截（`InputInjector.cs:180-205`）。

---

## 5. 媒体帧（Video / Audio）

### 5.1 视频帧（`KindVideo = 2`）

`BridgeWire.VideoFrame`（`BridgeSupport.cs:67-100`）：

| 偏移（payload，kind 字节之后） | 字段 | 类型 | 说明 |
|---:|---|---|---|
| 0 | codec | u8 | `1=H.264`，`2=HEVC`（`ScreenCaptureEngine.cs:539,750,975`、`VideoDisplayRenderer.cs:384,601`） |
| 1 | flags | u8 | `bit0=关键帧`（`0x01`），其余位 0（`ScreenCaptureEngine.cs:975`） |
| 2–5 | window_id | u32 LE | 所属窗口/整桌面 `0x7FFF_FF00` |
| 6–13 | timestamp_us | u64 LE | 采集/编码时间戳（微秒） |
| 14–15 | width | u16 LE | 编码宽 |
| 16–17 | height | u16 LE | 编码高 |
| 18… | data | bytes | Annex-B 编码码流（单帧缓冲上限 8 MiB，`ScreenCaptureEngine.cs:555`） |

- 首帧/关键帧：流启动或 `request_keyframe` 触发连发 14 帧预热（`ScreenCaptureEngine.cs:885-920`）；解码端 `EncodedVideoPacket` 加 `ArrivalUnixUs` 本地接收时间（`BridgeSupport.cs:102-115`、`XingDuModels.cs:720-731`）。
- 视频遥测模型（非线上协议字段，仅客户端本地/诊断使用）：`VideoStreamTelemetry` 记录字段为 `CodecName`、`Fps`、`HostFps`、`MaxGapMs`、`BitrateMbps`、`EncodedWidth`、`EncodedHeight`、`LogicalWidth`、`LogicalHeight`、`ScaleRatio`、`AvgDecodeMs`、`LastFrameBytes`、`IsLastKeyframe`、`SkippedBurstFrames`、`UpdatedAtTicks`、`IsHardwareDecode`（`XingDuModels.cs:742-760`）；客户端日志 `[VIDEO] stage_avg/decoded_frames` 是另一套日志文本指标，二者不等同。
- 自适应码率/分辨率/帧率由宿主本地根据客户端 `stream_quality`、`link_quality` RTT、`relay_budget`、拥塞等级计算，不在消息中回传（`ScreenCaptureEngine.cs:720-820`）。

### 5.2 音频帧（`KindAudio = 3`）

`BridgeWire.AudioFrame`（`BridgeSupport.cs:110-129`）：

| 偏移（payload） | 字段 | 类型 | 说明 |
|---:|---|---|---|
| 0 | codec | u8 | `1=PCM S16LE`，`3=AAC-LC`（`HostAudioStreamer.cs:10-17`；当前路径优先 AAC，AAC 编码器不可用回退 PCM，`HostAudioStreamer.cs:145-300`） |
| 1 | flags | u8 | 当前恒 `0`（`HostAudioStreamer.cs:282-300`） |
| 2 | channels | u8 | 声道数（当前 2） |
| 3–6 | sample_rate | u32 LE | 采样率（当前 48000） |
| 7–14 | timestamp_us | u64 LE | 微秒时间戳 |
| 15… | data | bytes | 编码音频数据（AAC-LC 每帧 1024 采样/声道；静音门限不发送） |

### 5.3 媒体与控制复用

- 媒体与控制共用同一条 TLS 字节流与 `BridgeWire` 帧；可靠 UDP 层把 TLS 记录切分为 ≤1200 字节 `XDUP` 段并按序重组（`ReliableUdp.cs:160-180,390-440`）。
- 视频/音频在 `PeerChannel.SendLatest` 中共享覆盖语义（只保留最新媒体帧，旧媒体帧被覆盖丢弃）；控制帧走普通队列（`XingDuBridge.cs:1416-1430,1845-1871`）。

---

## 6. 剪贴板协议

- 消息：`clipboard_sync`（双向，`SendToClientOrHost` 路由），字段：`content_hash`（必填，为空丢弃）、`clip_kind`（`0=文本`、`1=图片`）、`text`、`mime_type`、`image_b64`（`XingDuBridge.cs:1510-1532`；宿主/客户端处理 `AppState.cs:1480-1496`、`ServiceHostWorker.cs:451-472`、`RemotePeerSession.cs:730-739`、`ClipboardSyncManager.cs:223-310`）。
- 哈希与去重：
  - 文本：`SHA256("text:" + UTF-8 bytes)`（`ClipboardSyncManager.cs:672-680,441`）。
  - 图片：`SHA256("image:" + raw bytes)`，另算规范像素哈希 `SHA256("img-px:WxH:" + rgba)` 防 PNG/JPEG 重编码回环（`ClipboardSyncManager.cs:275-279,581-590,672-680`）。
  - 文件列表：`SHA256("files-content:" + 摘要)`（仅本机用于判断剪贴板变化；文件本身走 `SendFileBlob` 桩，见 §7）（`ClipboardSyncManager.cs:681-700,359-395`）。
  - 历史环 64 条哈希防回环（`ClipboardSyncManager.cs:33-36,55,232-236,253-280`）；远端应用时记录“对端持有”状态及直推粘贴前预同步（`ClipboardSyncManager.cs:41-53,120-156,420-455`）。
- 大小/类型限制：文本 `MaxTextBytes = 2 MiB`；图片 `MaxImageBytes = 12 MiB`；PNG 超过 `5 MiB` 转 JPEG（`PngToJpegThreshold`）；文件列表上限 `512 MiB`（仅本地判定/触发 `OnSendFiles` → `SendFileBlob` 桩）（`ClipboardSyncManager.cs:61-64,404-420,350-385`）。
- 密码管理器屏蔽：本机存在 `ExcludeClipboardContentFromMonitorProcessing` 或 `Clipboard Viewer Ignore` 时不广播（`ClipboardSyncManager.cs:330-340`）。
- 安全边界：仅当本机剪贴板被启用且哈希未见过时应用；文本用 `Clipboard.SetText`，图片按 MIME（`image/png` 优先原字节，否则位图）写入（`ClipboardSyncManager.cs:223-310`）。

---

## 7. 文件 / 拖拽 / 终端消息（含当前实现状态）

### 7.1 现状：**新传输桥接层尚未实现文件/终端收发**

- `XingDuBridge.SendFileBlob` 为空实现；`CancelIncomingBlob` 为空；`FsRequestJson`、`FsUploadFile`、`FsDownloadFile`、`FsCancelTransfer`、`TermOpen`、`TermWrite`、`TermResize`、`TermClose`、`TermSendCredit` 全部固定返回 `-1`（`XingDuBridge.cs:1690-1715`）。
- 调用方仍存在：`FileTransferDialog` 调 `Session.FsUploadFile/FsDownloadFile`（`Views/FileTransferDialog.xaml.cs:227,267,298`）；`RemotePeerSession.RunRemoteCommandAsync` 走 `TermOpen/TermWrite/TermClose`（`RemotePeerSession.cs:1094-1116`）；`ClipboardSyncManager.OnSendFiles → SendFileBlob`（`AppState.cs:1588-1598`、`ServiceHostWorker.cs:273-279`）。
- 模型与接收端保留了预留消息（见 §4.2）：`fs_response`、`fs_transfer_progress`、`term_open_resp`、`file_transfer_progress`、`file_drop`；对应字段 `req_id/ok/error/result_kind/result_json`、`transfer_id/direction/remote_path/transferred_bytes/offset/state`、`term_id/shell_name/cwd/data_b64/seq/exit_code/reason`、`blob_id/received_bytes/total_bytes/transfer_state`（`XingDuModels.cs:530-717`、`RemotePeerSession.cs:775-860`）。
- 拖出（drag-out）约定：`window_id = 0xFFFFFFFE` 表示拖拽出站项；`file_transfer_progress.transfer_state`：`1=开始`、`2=进度`、`3=失败`；`file_drop` 携带完成文件路径；客户端 `DragOutTransferCoordinator` 消费（`RemotePeerSession.cs:818-880`）。
- 设计稿（**尚未写码**）：`docs/DESIGN-file-transfer.md:10-19` 规划 `fs_list/fs_download_req/fs_chunk/fs_done/fs_upload_begin/fs_upload_ack/fs_upload_end/fs_op_resp/fs_mkdir/fs_rename/fs_delete/fs_cancel` 及 `KindFileData`（规划值 `0x05`，布局 `req_id(4B)+seq(4B)+flags(1B,bit0=EOF)+payload≤64KiB`），但 `BridgeSupport.cs:17-19` 目前仅定义 kind 1/2/3，无 `KindFileData` 实现。

> 结论（供 v2 对照，不给设计）：文件传输与远程终端属于「协议字段/设计稿存在、发送与执行链路未实现」的缺口，v2 盘点时不能当作已有能力；`file_drop` 的文件同步当前实际不可用。

---

## 8. 更新协议（AppUpdater）

### 8.1 更新源与请求

- 当前源码常量：`GithubLatestApi = ""`、`GithubReleasesListApi = ""`、`GithubReleasesPage = ""`（`AppUpdater.cs:275-277`）——本仓库快照未配置实际 URL，`CheckForUpdatesAsync` 对空地址直接判 `upd.err.unreachable`（`AppUpdater.cs:480-492`）。协议按 GitHub Releases REST 形状实现。
- 渠道：`UpdateChannel`：`stable`（默认）/`beta`（`UpdateChannelExtensions.ToCode/FromCode`，`AppUpdater.cs:98-123`）；检查策略：`launch_and_daily`/`daily`/`manual`（`AppUpdater.cs:125-155`）。
- 请求（`AppUpdater.cs:495-502`）：`GET <url>`，方法 GET；头 `Accept: application/vnd.github+json`、`User-Agent: XingDu-Windows/<version>`；超时 7 s。Stable 用单对象接口（latest），Beta 用列表接口（releases 列表），客户端过滤 `draft`、stable 过滤 `prerelease`，按 SemVer 选最高（`AppUpdater.cs:480-490,600-612`）。
- 响应 DTO（GitHub Release / Asset，`AppUpdater.cs:228-270`）：
  - Release：`tag_name`, `name`, `body`, `html_url`, `published_at`, `draft`, `prerelease`, `assets[]`。
  - Asset：`name`, `size`, `browser_download_url`, `download_urls[]`（每项 `{id,label,url}`）、`digest`（客户端剥离 `sha256:` 前缀转小写作为 `AssetSha256`）。
- 资产选择 `PickWindowsAsset`：名称含 `windows` 且 `.exe/.msi/.zip`；Inno 安装版优先 setup.exe→zip，便携版优先 zip→setup.exe（`AppUpdater.cs:628-649`）。
- 版本比较与语义：`AppVersion` 取程序集版本（Major.Minor.Build，回退常量 `0.14.6`，`PrereleaseTag` 为空表示正式版）；`ParseSemVer/CompareSemVer/IsNewer` 支持 `v` 前缀与 `-prerelease` 后缀（`AppUpdater.cs:13-94`）。
- 派生展示模型 `ReleaseUpdateInfo`：`HasUpdate, IsPrerelease, CurrentVersion, LatestVersion, TagName, Title, ReleaseNotes, PublishedAt, HtmlUrl, AssetName, DownloadUrl, DownloadMirrors, AssetSizeBytes, AssetSha256`（`AppUpdater.cs:202-226`）。

### 8.2 下载、镜像探测与校验

- 镜像预选（多镜像时）：对每个 mirror 发 `GET` + `Range: bytes=0-262143`（取前 256 KiB），并发 5 s 竞速，首成功者选中并记录 Mbps；全失败则按默认顺序（`AppUpdater.cs:670-750`）。
- 下载：逐镜像 `GET` 完整安装包（`ResponseHeadersRead` 流式写盘），失败切换下一镜像；每个镜像失败记录 `[Updater] Mirror ... failed`，全部失败抛 `All download mirrors failed.`（`AppUpdater.cs:755-870`）。
- 完整性校验（fail-closed）：**必须**存在 `AssetSha256`，缺失直接拒绝安装（`Update integrity digest (SHA-256) is missing; refusing to install unverified binary.`）；下载完成后计算 SHA-256，不一致抛 `upd.dl.sha_mismatch` 并中止（`AppUpdater.cs:840-855`）。
- 安装：下载后走本地安装脚本/复制流程（`AppUpdater.cs:885-970`）；无签名校验逻辑在本文件内，仅依赖 HTTPS GitHub 与 digest。
- 错误表示：无统一数值错误码；`LastCheckError`/`InstallErrorText`/`StatusSummary` 为本地化键或字符串（`upd.err.unreachable`、`HTTP <code>`、`upd.status.failed`、`upd.dl.sha_mismatch` 等，见 `Localization.cs` 对应 key 与 `AppUpdater.cs:570-590,850,864-870`）。

---

## 9. 本地服务 IPC（同一应用的会话外控制协议）

非网络协议，但属于当前进程间消息集，供 v2 换壳时一并考虑。

- 通道：命名管道 `\\.\pipe\XingDu.HostService.v1`（`ServicePathsAndConfig.cs:20`），Server 端 ACL 仅 SYSTEM/Administrators 读写（`ServiceHostWorker.cs:712-770`）；换行分隔 UTF-8 JSON，一问一答，超时默认 1500 ms（`ServicePathsAndConfig.cs:331-361`、`ServiceHostWorker.cs:772-792`）。
- 请求 `ServiceIpcRequest`：`cmd`,`port`,`pin`,`strong`,`device_id`,`since_log_id`,`config`（`ServicePathsAndConfig.cs:306-315`）。
- 命令 `cmd`：`get_status`、`start_host`、`stop_host`、`update_config`、`regenerate_pin`、`revoke_trusted_peer`、`revoke_all_inbound_trust`、`trigger_sas`、`shutdown`（`ServiceHostWorker.cs:798-881`）。
- 响应 `ServiceIpcResponse`：`ok`,`error`,`status`（`ServiceHostStatusDto` 含 `is_host_running`、`session_id`、`active_desktop`、`active_stream_count`、`host_port`、`host_pin`、`device_*`、`host_link_badge`、`wan_config`、`trusted_peers`、`recent_logs` 等，`ServicePathsAndConfig.cs:278-303`）。
- 错误：空/非法请求 `Invalid IPC request.`；未知命令 `Unknown command: <cmd>`；异常返回 `ex.Message`（`ServiceHostWorker.cs:785-789,880-885`）；客户端连接/超时吞异常返回 `null`（`ServicePathsAndConfig.cs:358-361`）。

---

## 10. 版本处理现状（v1 全局视图）

| 层面 | 是否有版本字段 | 当前行为 | 出处 |
|---|---|---|---|
| LAN 发现公告 | 有 `protocol_version=1` | 只解析保存，**不校验、不拒绝高/低版本** | `BridgeSupport.cs:394,449-472` |
| 直接会话认证/控制帧 | 无协议版本字段 | 仅依赖 `KindControl` 帧 + JSON 字段；缺失字段=null，未知 JSON 字段忽略，未知消息 `type` 静默忽略 | `BridgeSupport.cs:34-42`、`XingDuBridge.cs:772-791,1348-1382` |
| 帧 `kind` | 隐式版本（无版本字节） | 仅识别 1/2/3，未知 kind 丢弃 | `BridgeSupport.cs:17-19`、`XingDuBridge.cs:1351-1380` |
| 本地服务 IPC | 管道名含 `.v1` | 无消息版本/协商，字段可选；命令未知报错 | `ServicePathsAndConfig.cs:20,306-321` |
| TCP 信令 | 行前缀 `RV1` | 隐含版本 1，非 `RV1` 回 `ERR protocol` | `server.py:1084-1086` |
| UDP 控制 | 行前缀 `XDC1` | 隐含版本 1，非 `XDC1` 忽略/协议错 | `server.py:814-816`、`ReliableUdp.cs:667,859` |
| UDP 数据 | 魔数 `XDUP`（`0x50554458`） | 隐含数据格式 v1，头部无版本字段 | `ReliableUdp.cs:52,145,465-476` |
| 账号 HTTP | URL 主版本 `/v1/account/` | 路径无 `/v2`，无客户端协议版本头；服务端 `server_version=xingdu-account/1.0`（仅 HTTP 头） | `server.py:246,352-365`、`AccountService.cs:74-75` |
| 社区接口 | 响应 `schema_version` | 客户端只解析存储，未见版本门禁 | `CommunityFeedManager.cs:8-12` |
| 更新 | SemVer（tag/asset） | 客户端 SemVer 比较 + stable/beta 过滤；无协议版本字段 | `AppUpdater.cs:33-94,600-612` |
| 应用版本 | `VERSION`/程序集版本 | `AppVersion.Current`、`Fallback=0.14.6`、`PrereleaseTag` | `AppUpdater.cs:13-31` |

结论：v1 没有统一的协议版本协商/兼容矩阵；版本主要靠 `RV1`/`XDC1`/`XDUP` 前缀与 `/v1/account/` 路径隐式区分，会话控制靠可选字段演进。

---

## 11. v2 对照用「易漏项 / 现状缺口」清单（仅盘点，不设计）

1. **窗口/应用列表**：`window_topology` 中 `window_id` 为 Win32 HWND（含整桌面特殊值 `0x7FFF_FF00`）；`list_apps_resp` 带 PNG Base64 图标与 `windows` 子数组，且 `bundle_id` 前缀被用作 OS 探测（`RemotePeerSession.cs:705-709`）——v2 若改成跨平台 ID 需注意。
2. **移动端协议字段已提前定义**：`mobile_viewport`（完整 15 个字段 + 宿主持久化缩放书）、`app_action`（5 个动作枚举）、`host_screen_power_state`/`host_screen_power_req`、`congestion_hint` 在当前 WPF 仓库只有处理端或发送端，容易在盘点时漏掉（`XingDuModels.cs:566-658`、`MobileViewportCoordinator.cs:394-470`、`WindowCatalog.cs:663-720`）。
3. **`relay_budget` 客户端消费缺失**：宿主发送但客户端 `RemotePeerSession` 无 `relay_budget` case（仅宿主侧本地应用），v2 需确认是否保留/改由统一链路事件处理。
4. **文件/终端为未实现状态**：`Fs*`/`Term*` 桩返回 -1，`SendFileBlob` 空实现，`file_drop`/`file_transfer_progress`/`fs_*`/`term_open_resp` 仅接收端/模型，设计稿 `KindFileData=0x05` 未编码实现；不要误记为现网可用能力。
5. **认证双信封**：握手消息用 `{"t":"auth*"}` 而不是 `ControlEventMessage.type`，且被常规分发过滤（`XingDuBridge.cs:778-785,1355-1361`）；v2 若统一信封需处理兼容/过滤。
6. **票据 `role` 空值语义**：非法 role 被规范成 `""`，`_udp_consume_ticket` 对空 role 不做角色限制（`server.py:423-425,805-806`），属于现网行为。
7. **`udp/ticket` 已拒绝旧静态令牌字段**（T0.4），但无速率限制；票据固定 120 s、内存 4096 条、一次性。
8. **`clip_kind` 仅 0/1**，文件剪贴板未走 wire（依赖 `SendFileBlob` 桩）；哈希前缀/规范化像素哈希是防回环关键，v2 需保留等价幂等键。
9. **更新协议依赖外部 GitHub Releases 形状**且当前 URL 常量为空；SRI 校验依赖 `asset.digest` 的 `sha256:`，缺失时 fail-closed 拒绝安装；无自定义版本清单/签名。
10. **Cloudflare 备选账号服务与 `server.py` 能力不一致**（无 `udp/ticket`/`rename`/`wallpaper`），社区接口 `/v1/community` 不在本仓库账号服务中。
11. **信令/UDP 错误码均为文本字面量**（`ERR protocol/auth/role/nodevice`、`XDC1 ERR ...`、`NOHOST`、`BUSY`），没有数值错误码或本地化映射；连接层错误为中文提示串（`XingDuBridge.cs:903-955`），v2 若需结构化错误需全量映射。
12. **`server.py` 不保存/不回传 PIN**（`pin` 恒空），设备免密依赖控制端证书指纹与设备本地状态，不经过服务端。
13. **Tailscale 路径的执行层不在本仓库 C#/源码内闭环**：C# 仅做模式/绑定/快照下发与诊断标签，`ActiveTailIp` 未见赋值点，原生 `XingDu_set_tailscale_json` 当前为 `return 0` 桩，插件下载前缀为空且默认构建 `TailscalePluginHash` 为空；v2 若要保留该路径，需把插件获取、哈希来源、`ActiveTailIp` 来源及原生选路/优先级纳入设计；账号默认基址大小写与现网 `/xingdu/` 不一致（实测默认 `/XingDu/` 404，见 §3.0）也需一并修正。
