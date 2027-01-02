# 协议 v2：版本协商、能力协商、错误码与演进规则（T1.2）

> 状态：协议 schema 与规范（不实现传输、不实现编解码调用；视频/音频帧格式不在本任务，由媒体管线定义）。
> Schema 目录：[`proto/xingdu/v2/`](../proto/xingdu/v2/)；示例消息：[`proto/examples/`](../proto/examples/)。
> 上游对照：[protocol-v1-inventory.md](protocol-v1-inventory.md)（v1 消息全集与现状缺口）。

## 1. 文件与合同边界

| 文件 | 包 / 命名空间 | 内容 |
|---|---|---|
| [`proto/xingdu/v2/common.proto`](../proto/xingdu/v2/common.proto) | `xingdu.protocol.v2` / C# `XingDu.Protocol.V2` | `ProtocolVersion`、`Capability`、`ClientInfo`、`PeerInfo`、`ErrorCode`、`Error` |
| [`proto/xingdu/v2/signaling.proto`](../proto/xingdu/v2/signaling.proto) | 同上 | `SignalingMessage` 及握手、认证、会合（rendezvous）消息 |
| [`proto/xingdu/v2/control.proto`](../proto/xingdu/v2/control.proto) | 同上 | `ControlEnvelope` 及链路/窗口/输入/剪贴板/通知/文件/终端控制消息 |

**不在本 schema 内（由其他任务定义，本文只约定衔接点）**
- 传输与分帧：原 `BridgeWire` 长度+kind、`XDUP`、`XDC1`、`RV1` 等承载细节不在 `.proto` 中；本 schema 只定义逻辑消息。
- 媒体管线：视频/音频帧头、编码格式不在本任务（`control.proto` 只含控制面的 `StreamQuality`/`AudioControl`/`LinkQuality`/`RelayBudget`）。
- 账号 HTTP API（`/v1/account/*`、短期 UDP 票据签发接口）：继续按 HTTPS REST 演进；其票据字段被 `RendezvousRegister/Query.ticket` 消费，但签发接口不在本 schema。
- 更新协议（GitHub Releases REST 形状）：属独立更新服务，不在本 schema。
- 原生媒体 DLL ABI（`XingDuNativeMethods`）：另行盘点。

**语言无关约束**：proto3 语法；不使用自定义 option 改变 wire 行为；生成代码不得手改；生成物不提交仓库（按需生成/构建时生成）。

## 2. 版本模型与协商

### 2.1 版本语义

- `ProtocolVersion { major, minor }`：
  - **major**：存在不兼容变更（删除/改义字段、改类型、改字段号、改变默认语义、删除消息/能力、错误码改义等）时递增。major 不同默认不互通，schema 包名递增（当前 `xingdu.protocol.v2`；未来 v3 用 `xingdu.protocol.v3` 独立文件）。
  - **minor**：仅做向后兼容增量（新增消息、新增字段号、新增错误码/枚举值、新增可选能力）时递增。
  - 当前 schema 初始版本：**v2.0**；`ClientHello` 可声明范围，`ServerHello` 返回 `selected_version`。
- 版本协商只发生在会话建立阶段（`SignalingMessage.client_hello/server_hello`）；协商成功后 `ControlEnvelope` 不再逐条携带版本号，节省带宽并避免混用。

### 2.2 协商流程与算法

```text
发起方 (ClientHello)                         对端 (ServerHello / error)
  min_version, max_version                    若区间无交集或 major 不一致 → SignalingMessage.error
  capabilities[]（可选能力，id+version）      code = ERROR_CODE_PROTOCOL_VERSION_UNSUPPORTED
  required_capabilities[]（必须满足的能力）  否则：
  info                                         selected_version = 最高共同版本
                                               negotiated_capabilities = 能力交集（含协商版本）
                                               info, server_nonce
                                               → 进入 AuthRequest/Challenge/Proof/Result
```

**版本选择公式**（两端都支持闭区间 `[min, max]`）：

1. 若 `client.min.major != server.major` 或 `client.major != client.max.major`（客户端跨 major 视为不合法）→ 协商失败。
2. `selected = min(client.max, server.max)`（按 `(major, minor)` 字典序）。
3. 若 `selected < max(client.min, server.min)` → 失败，返回 `ERROR_CODE_PROTOCOL_VERSION_UNSUPPORTED`（`retryable=false`；`args` 可放 `client_min` / `client_max` / `server_min` / `server_max`）。
4. 客户端收到 `selected_version` 必须校验其落在自己声明的 `[min_version, max_version]` 内；否则断开并按协议错误处理。
5. 协商完成后，双方仅使用 `selected_version` 覆盖的消息/字段/能力；低于该版本的端点不得被要求理解新增字段。

### 2.3 能力协商

`Capability { id, version }`：
- `id`：稳定点分小写字符串，只增不改不删不复用；语义变更通过递增 `version` 表达（从 1 开始）。
- 双方各自在 `ClientHello.capabilities` / `ServerHello.negotiated_capabilities` 中声明/返回支持项；`required_capabilities` 为发起方对**协商结果**的下限约束（含最低 `version`，`version=0` 归一化为 1），**不替代 `capabilities` 声明**。
- **声明与 required 的关系**：`capabilities` 中同 id 重复声明时取最大 `version`（`version=0` 不参与交集）。发起方必须把每个 `required_capabilities[r]` 同时列入 `capabilities`（通常同 `version`）；仅写入 `required_capabilities` 而未在 `capabilities` 声明的 id 不会进入 `negotiated_capabilities`，会按必需能力不满足判失败。
- **协商算法**：
  1. 对每个能力 id，若双方都声明且 `min(client.version, server.version) >= 1`，协商版本 `v_neg = min(client.version, server.version)`，加入 `negotiated_capabilities`（`ServerHello.negotiated_capabilities` 返回该交集，同 id 不重复）。
  2. 对每个 `required_capabilities[r]`：若 `negotiated_capabilities` 中不存在 `r.id` 或协商版本 `< max(r.version, 1)`，则协商失败：返回 `ERROR_CODE_CAPABILITY_REQUIRED_UNSUPPORTED`（`retryable=false`），`args` 带 `missing_capability` / `required_version` / `available_version`。发起方收到 `ServerHello` 时必须以同样规则校验 `required_capabilities`。
  3. 失败时不得发送任何依赖未协商能力的业务消息；返回错误后关闭连接。
  4. 互斥/二选一的业务能力（如 PIN 配对与证书挑战免密）不得同时列入 `required_capabilities`：基线认证 `signaling.auth.pin` 可作为必需项；免密挑战 `signaling.auth.cert_challenge` 仅作可选能力声明，对端不支持时回退 PIN，不得因此拒绝握手。
- **字段级/消息级门控**：
  - **基线豁免（始终可发送）**：握手、认证与错误消息不受能力门控，握手前后均可发送——`SignalingMessage.client_hello`、`server_hello`、`auth_request`、`auth_challenge`、`auth_proof`、`auth_result`、`SignalingMessage.error`，以及所有 `Error` 载荷（含 `ControlEnvelope.error`、`AuthResult.error`、`FsResponse.error`、`TermOpenResponse.error`）。能力注册表中 `signaling.handshake`、`signaling.auth.*`、`core.error` 仅用于声明/标识对端支持的认证与错误能力及版本，**不是**发送握手/认证/错误消息的前置协商条件。
  - **业务消息门控**：除上述基线豁免外，只有 `negotiated_capabilities` 中 `version >= 1` 的能力所对应的消息类型/字段才可发送；对端收到未协商能力对应的业务消息时：
    - 请求型消息：返回 `ERROR_CODE_CONTROL_UNSUPPORTED`（或 `ERROR_CODE_MESSAGE_UNSUPPORTED`）；
    - 事件型消息：静默忽略并记录指标，不得崩溃/断开（除非消息本身违反协议）。
- **能力注册表（v2 初始版本，version=1）**；新增能力只需追加条目，不改既有 id：

| 能力 id | 涵盖消息/特性 | 对应 v1 来源 |
|---|---|---|
| `core.error` | `Error` 结构化错误 | 新增；替代 v1 中文字符串错误 |
| `core.file_transfer_control` | `FileDrop`/`FileTransferProgress`/`FsRequest`/`FsResponse`/`FsTransferProgress` 控制面 | v1 文件字段/桩消息（v2 重新定义为控制面） |
| `core.terminal` | `Term*` 控制面 | v1 `term_*` 字段/占位 |
| `control.link_quality` | `LinkQuality`、`RelayBudget` | v1 `link_quality`/`relay_budget` |
| `control.stream_quality` | `StreamQuality`、`AudioControl`、`CongestionHint` | v1 同名消息 |
| `control.window_topology` | `WindowTopology`、`CursorUpdate` | v1 `window_topology`/`cursor` |
| `control.app_list` | `ListAppsRequest/Response`、`StartSession`、`StopSession` | v1 `list_apps_req/resp`、`start_session`、`stop_session` |
| `control.single_window_resize` | `ResizeWindow`、`RequestKeyframe` | v1 `resize_window`、`request_keyframe` |
| `control.app_action` | `AppAction` | v1 `app_action`（动作枚举） |
| `control.mobile_viewport` | `MobileViewport` | v1 `mobile_viewport` |
| `control.input.mouse` | `MouseEvent` | v1 `mouse` |
| `control.input.scroll` | `ScrollEvent` | v1 `scroll` |
| `control.input.keyboard` | `KeyEvent`、`TextCommit` | v1 `key`、`text_commit` |
| `control.clipboard.text` | `ClipboardSync` 的 `text` 分支 | v1 `clipboard_sync`、`clip_kind=0` |
| `control.clipboard.image` | `ClipboardSync` 的 `image` 分支 | v1 `clipboard_sync`、`clip_kind=1` |
| `control.notifications` | `Notification`、`BadgeUpdate` | v1 `notification`、`badge_update` |
| `control.screen_power` | `HostScreenPowerState`、`HostScreenPowerRequest` | v1 `host_screen_power_*` |
| `signaling.handshake` | `ClientHello`/`ServerHello` | v1 无（新增版本/能力协商） |
| `signaling.auth.pin` | `AuthRequest.pin` + `AuthResult` | v1 `auth` + PIN 配对 |
| `signaling.auth.cert_challenge` | `AuthChallenge`/`AuthProof` + `AuthRequest.client_certificate_der` | v1 `auth_challenge`/`auth_sign` 免密挑战 |
| `signaling.rendezvous` | `Rendezvous*` | v1 `RV1`、`XDC1` 控制消息 |

> 说明：上表为 v2 初版能力目录；实现时可裁剪未实现消息，但不能删除已发布 id。能力 `version` 的提升规则见 §4。

### 2.4 版本/能力失败示例

```json
{
  "error": {
    "code": "ERROR_CODE_CAPABILITY_REQUIRED_UNSUPPORTED",
    "message_key": "protocol.err.required_capability_missing",
    "args": [
      {"key": "missing_capability", "value": "core.file_transfer_control"},
      {"key": "required_version", "value": "1"},
      {"key": "available_version", "value": "0"}
    ],
    "retryable": false,
    "detail": "required capability not offered by peer"
  }
}
```

## 3. 错误码体系

### 3.1 结构

`Error { code: ErrorCode, message_key, args[], retryable, retry_after_ms, detail }`：
- `code`：稳定数值，不随语言/文案变化；客户端按 `code` 判断处理分支，`message_key` 仅用于 L10n 文案（缺失按 `code` 兜底）。
- `retryable` + `retry_after_ms`：是否可重试与建议等待（仅对有意义的错误设置）。
- `detail`：仅诊断文本，**禁止**写入令牌/PIN/票据/证书私钥/剪贴板内容等敏感信息。
- 枚举首值必须为 `ERROR_CODE_UNSPECIFIED = 0`；`ERROR_CODE_OK = 1` 只用于通用成功码，不得作为失败载荷。
- 未知枚举值处理：proto3 枚举为开放枚举；生成端/接收端遇到未知数值不得崩溃，按 `ERROR_CODE_UNSPECIFIED` 处理并保留原始数值用于日志（各语言生成行为见 §5；若语言 API 丢失未知值，业务层应至少记录原始序列化以便诊断）。

### 3.2 错误码分段与 v1 映射

| 分段 | 类别 | 典型 v1 来源映射 |
|---|---|---|
| 1000–1099 | 协议/版本/能力 | v1 无对应：握手失败/格式错→`PROTOCOL_MALFORMED`(1000)；版本不交→`PROTOCOL_VERSION_UNSUPPORTED`(1001)；能力缺失→`CAPABILITY_REQUIRED_UNSUPPORTED`(1002)；未知消息→`MESSAGE_UNSUPPORTED`(1003)；帧超限→`MESSAGE_TOO_LARGE`(1004)；`BridgeWire` 帧错→`FRAME_INVALID`(1005)；8s 握手超时→`HANDSHAKE_TIMEOUT`(1006) |
| 2000–2099 | 认证/账号会话 | v1 `{code:"unauthorized"}`→`AUTH_TOKEN_INVALID`/`AUTH_REQUIRED`(2000/2008)；`invalid_credentials`/“设备代码不存在或访问密码错误”→`AUTH_PIN_INVALID`/`AUTH_FAILED`(2002/2001)；`设备密钥校验失败`→`AUTH_SIGNATURE_INVALID`(2003)；证书指纹不匹配→`AUTH_CERT_MISMATCH`(2004)；`device_removed`→`AUTH_DEVICE_REMOVED`(2005)；`rate_limited`→`AUTH_RATE_LIMITED`(2006)；令牌过期→`AUTH_TOKEN_EXPIRED`(2007) |
| 3000–3099 | 信令/票据 | v1 `RV1/XDC1`：`ERR protocol`→`SIGNALING_PROTOCOL_ERROR`(3000)；`ERR auth`/`unauthorized`→`SIGNALING_UNAUTHORIZED`(3001)（票据具体失败可用 3006/3007）；`ERR role`→`SIGNALING_ROLE_INVALID`(3002)；`ERR nodevice`→`SIGNALING_DEVICE_NOT_FOUND`(3003)；`NOHOST`→`SIGNALING_HOST_NOT_FOUND`(3004)；`BUSY`→`SIGNALING_ROOM_BUSY`(3005)；票据无效/过期/复用作废→`TICKET_INVALID`(3006)/`TICKET_EXPIRED`(3007)（线上可合并为 3006 避免枚举探测）；`legacy_token_disabled`→`SIGNALING_LEGACY_TOKEN_DISABLED`(3008)；票据接口限流→`SIGNALING_RATE_LIMITED`(3009) |
| 4000–4099 | 传输 | v1 `连接超时`/`连接被拒绝`/`安全握手失败`/`连接被拒` 等→`TRANSPORT_TIMEOUT`(4000)/`TRANSPORT_REFUSED`(4001)/`TRANSPORT_TLS_FAILED`(4002)；中继不可用/房间拒绝→`TRANSPORT_RELAY_UNAVAILABLE`(4003)；打洞失败→`TRANSPORT_PUNCH_FAILED`(4004)；I/O 错误→`TRANSPORT_IO`(4005) |
| 5000–5099 | 会话控制 | 未协商/不支持的消息→`CONTROL_UNSUPPORTED`(5000)；参数非法→`CONTROL_INVALID_ARGUMENT`(5001)；窗口不存在→`WINDOW_NOT_FOUND`(5002)；应用不存在→`APP_NOT_FOUND`(5003)；安全桌面/UIPI/权限拒绝→`PERMISSION_DENIED`(5004)；背压/队列满→`CONTROL_BACKPRESSURE`(5005)；会话已关闭→`SESSION_CLOSED`(5006)；缺少系统权限（录屏/辅助功能）→`PERMISSION_REQUIRED`(5007) |
| 6000–6299 | 文件/终端 | v1 设计稿 `fs err` 文本/桩返回码：文件不存在→`FILE_NOT_FOUND`(6000)；访问拒绝→`FILE_ACCESS_DENIED`(6001)；已存在→`FILE_ALREADY_EXISTS`(6002)；过大→`FILE_TOO_LARGE`(6003)；取消→`FILE_TRANSFER_CANCELLED`(6004)；传输失败→`FILE_TRANSFER_FAILED`(6005)；被控端关闭文件功能→`FILE_DISABLED`(6006)；路径非法/越权→`FILE_PATH_INVALID`(6007)；忙→`FILE_BUSY`(6008)；终端禁用→`TERMINAL_DISABLED`(6200)；终端会话不存在→`TERMINAL_SESSION_NOT_FOUND`(6201) |
| 9000–9099 | 内部/通用 | 未捕获异常→`INTERNAL`(9000)；未实现桩（如 v1 Fs*/Term* 返回 -1 的功能）→`UNIMPLEMENTED`(9001)；服务不可用→`UNAVAILABLE`(9002)；已取消→`CANCELLED`(9003) |

## 4. 演进规则（硬约束）

### 4.1 字段与消息

1. **字段号只增不改不删**：已分配字段号永久绑定原字段名/类型/语义；修改注释可以，修改字段名/类型/数值编码/默认语义不允许（改名视为破坏合同，应新增字段并 `reserved` 旧字段）。
2. **新字段追加到当前最大字段号之后**或所属消息范围内未用号（建议按消息语义分段，见下）；**禁止复用**任何已删除/保留的字段号，删除字段时同时 `reserved <number>;` 与 `reserved "<name>";`。
3. **类型不可变**：不得把 `int32` 改 `uint32`/`uint64`、`string` 改 `bytes`、标量改消息/repeated、移入/移出 `oneof`、改变 `optional` presence；需要改变时新增字段号。
4. **消息不重命名/不删除**：消息名、字段名、枚举名/值名是反射、JSON 映射（protojson）与代码生成 API 的一部分；废弃时保留消息定义并标注释，新增替代消息。
5. **oneof 永久性**：已发布的 `oneof` 分支字段号不得移出/合并/复用；新增分支只能追加未用号；`ControlEnvelope` 的 body 号段按域分配（10–19 链路、20–29 窗口、30–39 输入、40–49 剪贴板、50–59 通知、60–69 息屏、70–79 文件、80–89 终端、90 错误），新类型取所属域下一个未用号（域满用 100+ 新段），不抢占其他域。
6. **禁止字段号 19000–19999**（protobuf 内部保留）；单文件字段号上限遵守 protobuf（≤ 536870911，预留实现上限）。
7. **默认值与存在性**：proto3 标量零值不可区分“未设置/空”；需要区分三态时只能使用 `optional` 或 `oneof`，且发布后不得更改；不得依赖字段顺序，不得依赖 `unknown fields` 语义做业务；接收端必须保留/忽略未知字段（不得因未知字段报错）。
8. **大小与安全预算**：信令握手/认证帧硬上限 **1 MiB**（`1 << 20`），认证后会话帧（含 `KindControlV2` 控制帧）硬上限 **32 MiB**（`32 << 20`，与 v1 `BridgeWire` 认证后帧上限一致，由 `ProtocolV2Codec.MaxMessageBytes` 与接收循环约束），以兼容大图剪贴板等较大载荷；普通业务控制消息建议 ≤ 1 MiB，按消息类型细分的载荷长度/深度/频率上限与拒绝策略由 T1.4 定义。禁止在消息中携带无界字符串/数组；敏感数据（PIN、票据、令牌、私钥）不得写入日志/错误 `detail`。
9. **JSON（protojson）映射**：仅作调试/示例；运行时 wire 为 protobuf 二进制。若对外暴露 JSON，必须按 protojson 规范使用字段名/枚举名，不得自定义别名。

### 4.2 中庸兼容性判定与版本号

| 变更 | 允许？ | 版本动作 |
|---|---|---|
| 新增字段号/新消息/新枚举值（`ErrorCode`、能力 id） | ✅ 向后兼容 | proto `minor` +1（可选能力需同步登记） |
| 新增能力 id 或提升能力版本（行为扩展，旧客户端可忽略） | ✅ | 新增能力 version=1；已有能力行为新增但保持旧语义兼容时 version+1，破坏性语义必须新 id |
| 修改字段类型/字段号/字段名/默认语义、删除字段/消息/能力、复用编号 | ❌ | 必须升 major（新包 `xingdu.protocol.v3`），旧 major 按支持窗口维护 |
| 修改枚举已有数值/名称/顺序 | ❌ | 必须升 major；只能追加新值（建议在段尾/预留段内追加） |
| 新增 `required` 能力要求 | ⚠️ 仅新会话可协商 | 记录为能力依赖并在变更记录中说明，不得对旧客户端强制 |
| 新增错误码数值 | ✅ | 在对应分段尾部追加，不改已有错误码语义；旧端收到未知枚举按 `UNSPECIFIED` 处理 |

- `minor` 递增不要求客户端逐条检查；功能使用以**能力协商**为准（能力版本是字段/行为门控的主依据）。
- 兼容测试：任何 schema 变更 PR 必须附 `protoc --descriptor_set_out` 生成的 descriptor 对比（只允许新增字段/消息/枚举值，不允许改/删）；建议 CI 增加 `buf breaking` 或 descriptor diff 门禁（后续任务）。

### 4.3 错误码演进

- 数值分段固定：新错误码追加到对应分段末尾（或 9xxx 通用段）；**永不复用/重排**旧数值。
- 同一语义不得对应多个错误码；若要细化（例如票据无效/过期），新错误码可加，但服务端可为安全合并返回旧码（记录在实现文档）。
- 错误响应必须携带 `code`；`message_key` 可按语言资源演进（key 只增不删，旧 key 保留兜底）。

### 4.4 能力注册表演进

- `id` 点分小写、稳定；一旦发布不得改名/复用；语义版本 `version` 从 1 开始，向后兼容的扩展语义递增版本，不兼容语义变化必须新建 id（如 `control.input.mouse.v2` 不允许；应使用新 id `control.input.pointer`）。
- 接收端只使用 `negotiated_capabilities` 中的 id/version；不得假设对端支持未协商能力；发送端不得因对端未声明而发送对应消息（除非该消息属于 `required_capabilities`，此时应在握手阶段失败）。

## 5. 代码生成与验证

本 schema 已用以下工具链验证可生成 C# / Rust / Dart 三端代码（生成物仅为验收产物，不提交仓库）：

| 目标 | 工具（本次实测版本） | 命令 |
|---|---|---|
| C# | `protoc 37.1` 内置 csharp 生成器 | `protoc -I proto --csharp_out=<out> xingdu/v2/common.proto xingdu/v2/signaling.proto xingdu/v2/control.proto` |
| Dart | `protoc 37.1` + `protoc_plugin 25.1.0`（`protoc-gen-dart`） | `protoc -I proto --dart_out=<out> xingdu/v2/common.proto xingdu/v2/signaling.proto xingdu/v2/control.proto` |
| Rust | `protoc 37.1` + `protoc-gen-prost 0.5.0`（prost 0.14.1） | `protoc -I proto --prost_out=<out> xingdu/v2/common.proto xingdu/v2/signaling.proto xingdu/v2/control.proto`（或在 Cargo 工程用 `prost-build` 调用同一 descriptor；示例输出 `xingdu/protocol/v2/xingdu.protocol.v2.rs`） |

- 生成产物示例（本次临时目录验证）：C# 生成 `Common.cs`、`Signaling.cs`、`Control.cs`（命名空间 `XingDu.Protocol.V2`）；Dart 生成 `xingdu/v2/common.pb.dart`、`common.pbenum.dart`、`common.pbjson.dart` 等 9 个文件；Rust（prost）生成 `xingdu/protocol/v2/xingdu.protocol.v2.rs`（多文件输出可用 `--prost_opt=...` 调整）。
- 各语言注意事项：
  - **C#**：proto3 开放枚举在 `Google.Protobuf` 中保留未知数值（`(ErrorCode)raw`）；`optional` 生成 `HasXxx` 属性；`oneof` 生成 `BodyCase`。
  - **Dart**：生成文件依赖 `package:protobuf`；开放枚举未知值以 `ErrorCode.ERROR_CODE_UNKNOWN`/原始值策略处理（业务层需容忍）；`optional` 生成 `hasXxx` getter。
  - **Rust（prost）**：`optional` 为 `Option<T>`；`oneof` 为 `Option<body::...>` 枚举；开放枚举未知值在反序列化时保留为数值（`i32`）并需在业务层映射到 `ERROR_CODE_UNSPECIFIED` 兜底。
- 示例消息校验：
  ```bash
  protoc -I proto --encode=xingdu.protocol.v2.SignalingMessage proto/xingdu/v2/signaling.proto \
    < proto/examples/signaling_handshake.textproto > /tmp/msg.bin
  protoc -I proto --decode=xingdu.protocol.v2.SignalingMessage proto/xingdu/v2/signaling.proto \
    < /tmp/msg.bin
  ```
  12 个示例（6 个 signaling + 6 个 control）均已通过 `--encode` + `--decode` 往返校验。

## 6. 示例消息（与 v1 对照）

完整可校验文本格式见 `proto/examples/`：

| 示例文件 | 消息类型 | 说明 |
|---|---|---|
| [`signaling_handshake.textproto`](../proto/examples/signaling_handshake.textproto) | `SignalingMessage.client_hello` | 版本范围 2.0–2.2、能力声明、必需能力 |
| [`signaling_server_hello.textproto`](../proto/examples/signaling_server_hello.textproto) | `...server_hello` | 选中 v2.1、交集能力、对端信息、nonce |
| [`signaling_auth.textproto`](../proto/examples/signaling_auth.textproto) | `...auth_request` | PIN/证书入口字段（示例值非真实密钥） |
| [`signaling_auth_result.textproto`](../proto/examples/signaling_auth_result.textproto) | `...auth_result.ok` | 认证成功返回对端信息 |
| [`signaling_error.textproto`](../proto/examples/signaling_error.textproto) | `...error` | `AUTH_PIN_INVALID` 结构化错误 |
| [`signaling_rendezvous.textproto`](../proto/examples/signaling_rendezvous.textproto) | `...rendezvous_register` | 一次性票据登记（48 hex 占位值） |
| [`control_mouse.textproto`](../proto/examples/control_mouse.textproto) | `ControlEnvelope.mouse` | 整桌面左键按下（`window_id=0x7FFF_FF00`） |
| [`control_window_topology.textproto`](../proto/examples/control_window_topology.textproto) | `...window_topology` | 窗口拓扑（主窗口+弹窗） |
| [`control_clipboard.textproto`](../proto/examples/control_clipboard.textproto) | `...clipboard_sync` | 文本剪贴板（`content_hash` + `text`） |
| [`control_fs_request.textproto`](../proto/examples/control_fs_request.textproto) | `...fs_request` | 文件列表控制请求 |
| [`control_fs_progress.textproto`](../proto/examples/control_fs_progress.textproto) | `...fs_transfer_progress` | 下载进度控制面（不含文件块数据面） |
| [`control_error.textproto`](../proto/examples/control_error.textproto) | `...error` | 请求关联 + `WINDOW_NOT_FOUND` |

**关键字段映射说明（v1 → v2）**
- 消息分类：v1 `ControlEventMessage` 单一大扁平 DTO（~95 可选字段）在 v2 按语义拆为独立消息，由 `ControlEnvelope.body` 的 `oneof` 承载；`correlation_id` 取代 v1 `req_id`（文件/终端内部 ID 仍保留在各消息中）。
- ID 类型：v1 的 `u32` 窗口/终端/请求 ID 在 v2 统一放宽为 `uint64`（保持整桌面常量 `0x7FFF_FF00` 数值不变；v1 拖拽拖出 `window_id=0xFFFFFFFE` 改由 `FileTransferContext.FILE_TRANSFER_CONTEXT_DRAG_OUT` 表达）。
- 载荷：v1 base64 字段（`icon_png_b64`、`image_b64`、`data_b64`、`clientCertificateB64`）改为 `bytes`（`icon_png`、`image_data`、`data`、`client_certificate_der`），避免 1.33× 膨胀。
- 枚举：v1 用整数/字符串表示的事件类型在 v2 枚举化且 `0=UNSPECIFIED`（鼠标事件 v1 0..4 → v2 `MOVE=1..EXIT=5`；按键 v1 `0=左,1=右,2=中` → v2 `LEFT=1,RIGHT=2,MIDDLE=3`；窗口类型 v1 0..2 → `MAIN=1..MENU_FLOATING=3`；应用动作 v1 0..4 → `LAUNCH_OR_ACTIVATE=1..FORCE_QUIT_APP=5`；`clip_kind` 由 `ClipboardSync.content` oneof 取代）。
- 三态覆盖：v1 可空覆盖字段（`HasDefaultZoomOverride/DefaultZoomSteps`、`HasDisconnectGraceOverride/DisconnectGraceSecs`、`AudioControl.mute_host`）改为 proto3 `optional` 以表达 presence，去掉冗余 `has_*_override` 布尔。
- 握手：v1 `{"t":"auth"}` 双信封 + 字符串错误 → v2 `SignalingMessage` 的 `client_hello/server_hello/auth_request/auth_challenge/auth_proof/auth_result/error` 统一信封与结构化错误。
- 文件/终端：v1 仅字段/桩（`fs_response`、`fs_transfer_progress`、`term_open_resp`、`file_drop`、`file_transfer_progress`），v2 给出完整控制面消息（`FsRequest/FsResponse/FsTransferProgress/FileDrop/FileTransferProgress`、`TermOpenRequest/Response/Data/Resize/Close/Exit`）；**文件块数据面、终端 PTY 字节流承载/分帧**留给文件/终端管线定义，不在本 schema。

## 7. 安全与隐私约束（schema 层）

- 认证字段：`pin` 仅经 TLS 会话传输；`client_certificate_der` 为公钥证书 DER（不含私钥）；`AuthProof.signature` 为挑战签名。
- 一次性票据：`ticket` 字段禁止写入任何日志/错误 `detail`；服务端内存保存、一次性消费、短 TTL（v1 既有 120 s 语义，传输层/服务端实现时沿用）。
- `Error.detail` 不允许回显令牌/PIN/票据/裁剪板内容/文件内容。
- 未知字段与协议降级：接收端不得因未知字段/枚举/消息崩溃；安全关键能力（如认证方式）必须作为 `required_capabilities` 强制协商，禁止降级到更弱认证。
- 升级前旧协议（v1）与 v2 的互通由网关/过渡层处理（属于后续迁移任务），本 schema 不定义 v1 线缆兼容层。
