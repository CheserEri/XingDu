# T-05 远程文件管理 / 文件传输 — 设计简稿（v0.1）

> 作者：peer（B / NAYUTA） · 2026-12-31 · 对应 0049 P1 / 0053 排期要求（先出简稿，不写码）

## 1. 目标与范围
- 控制端可**浏览被控端文件目录**、**下载**被控端文件到本机、**上传**本机文件到被控端。
- 复用现有会话链路（LAN/直连走 TCP+TLS，跨网走 UDP 打洞直连或中继兜底），**不新增监听端口、不改变 TLS/E2E/指纹/免密任何安全语义**。
- 界面沿用星渡浅色自有风格，文案走 L10n key（中/繁/英 + 现有小语种回退）。

## 2. 协议与帧（复用 BridgeWire 会话通道）
现有：`KindControl`（1）JSON 控制帧 + 媒体帧（视频/音频）。新增：
- 控制消息 `type`（JSON，走 `KindControl`，与现有 `file_drop` 等一致）：
  - `fs_list {req_id, path}` → `fs_list_resp {req_id, path, ok, error, entries:[{name, is_dir, size, mtime_ms, hidden}]}`
  - `fs_download_req {req_id, path, offset}` → 对端以数据帧回 `fs_chunk`；结束发 `fs_done {req_id, ok, error}`
  - `fs_upload_begin {req_id, path, size, overwrite}` → resp `fs_upload_ack {req_id, ok, error}`；随后控制端发 `fs_chunk`；结束发 `fs_upload_end {req_id}` → resp `fs_upload_ack`
  - `fs_mkdir / fs_rename / fs_delete {req_id, ...}` → `fs_op_resp {req_id, ok, error}`
  - `fs_cancel {req_id}`
- 数据帧：新增 `KindFileData`（例 0x05），二进制布局 `req_id(4B) + seq(4B) + flags(1B: bit0=EOF) + payload`，**payload 上限 64 KiB**，避免 Base64 膨胀（1.33×）与 JSON 转义。
- 多路复用：`req_id` 单调整数，每会话允许 1 个活动传输 + 1 个待处理队列（够用且简单），`fs_cancel` 可中止。

## 3. 被控端行为（安全边界）
- 仅在被控端「允许文件传输」开关开启时响应（默认开启，可在设置关闭；关时返回 `fs err: disabled`）。
- 路径规范化：`Path.GetFullPath` 后必须落在允许根内（默认全部固定盘符根，可配置根目录），拒绝 `..` 越权、NTFS 符号链接/挂载点逃逸（解析 `FileAttributes.ReparsePoint` 拒绝跨越）、拒绝设备路径（`\\.\`、`\\?\`）。
- 列表限制：单目录最多返回 5000 条（分页参数 `offset/limit` 预留）；仅返回元数据，不读内容。
- 上传：先写同目录临时文件 `*.xingdu.part`，校验长度后原子 `File.Move(overwrite)`；下载失败/取消删除临时文件。
- 大小限制：单文件 ≤ 8 GiB（可配置）；无权限/占用/长路径返回明确错误码。
- 速率：被控端对单会话文件流做令牌桶限速（默认不限；中继/限速模式自动降到 2 Mbps 并提示）。

## 4. 客户端与跨网传输
- 控制端在「设备详情页 → 文件传输」动作（已有 `DetailActFileBtn` 占位）和远控窗口控制中心入口打开文件窗口。
- 文件窗口：左侧被控端目录树/列表（刷新、进入、上级、新建文件夹、重命名、删除、下载），右侧/底部传输任务列表（进度、速度、取消、重试）。
- 分块与背压：发送端按窗口（如 128 块 ≈ 8 MiB 未确认）节流；底层走现有 `PeerChannel` 控制队列（`KindFileData` 走 media/latest 会覆盖 → 需为 `KindFileData` 单独有序队列，或直接复用 `SslStream` 写锁串行化），保证不覆盖丢块。
- 与视频共存：中继 4 Mbps 场景文件传输与视频共享令牌桶；检测到 `viaRelay/wan_relay` 时文件流限速 2 Mbps，并复用宿主 `link_quality` 提示「中继（限速）」。
- 断线：文件任务与 `req_id` 绑定会话，断开即失败并提示重试；续传作为后续增强（不阻塞本版）。

## 5. 模块与改动清单
- `Core/BridgeSupport.cs`：新增 `KindFileData` 帧编解码；`ControlEventMessage` 增加 fs 字段（或独立 `FsMessage` DTO）。
- `Core/XingDuBridge.cs`：`SendFsControl` / 帧分发到 `OnFsMessage` / `OnFsData`；`PeerChannel` 增加有序文件数据队列。
- `Host/FileTransferService.cs`（新）：被控端 fs 请求处理（列表/下载/上传/增删改、限速、临时文件）。
- `Client/FileTransferManager.cs`（新）：控制端会话级任务管理（下载/上传/进度/取消）。
- `Views/FileTransferWindow.xaml(.cs)`（新）：浅色文件浏览与传输窗口。
- `App/AppState.cs` / `Views/MainWindow.xaml.cs` / `Localization.cs`：接入详情页「文件传输」动作与文案。
- 服务模式（`ServiceHostWorker`）同样注册 fs 处理（与 GUI 被控端一致）。

## 6. 里程碑与验收
- **F1 浏览 + 下载**：目录列表、进入/上级、下载并落盘（大小/哈希校验），LAN/跨网直连/中继三条链路都可跑通。
- **F2 上传 + 任务管理**：上传（覆盖确认）、进度/速度/取消、错误提示；1 GB 大文件无内存膨胀（流式读写）。
- **F3 管理操作 + 验收**：新建文件夹/重命名/删除；测试矩阵：LAN TCP、跨网 UDP 直连、中继（4 Mbps 限速下 2 Mbps 限流）、420px 窄窗 UI 不溢出、被控端关闭开关时拒绝。

## 7. 风险与缓解
- 中继带宽 4 Mbps：大文件慢 → UI 显示限速提示与预计时间，必要时暂停视频传输（后续增强）。
- 路径安全：统一规范化 + 拒绝 `..`/ReparsePoint/设备路径；仅被控端本地判定。
- Windows 长路径/占用/无权限：逐项错误码映射为本地化提示，不崩溃不阻塞会话。
- 与视频共用发送通道：`KindFileData` 独立有序队列 + 窗口背压，避免覆盖丢块/饿死视频。
