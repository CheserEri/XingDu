# 星渡 XingDu

<p align="center">
  <img src="src/XingDu.App/Resources/BrandLogo.png" width="132" alt="星渡 Logo" />
</p>

星渡（XingDu）是一款面向 Windows 的免费开源远程桌面与**单应用无缝窗口**工具：既可以远程控制整台电脑，也可以将远控端的单个应用窗口直接“搬”到本地使用，支持局域网直连与跨网打洞/中继兜底，端到端加密，并内置账号设备同步、免密信任、远控快捷键与原生音视频。

- 最新版本：[Releases](https://github.com/CheserEri/XingDu/releases)（当前 **v0.14.6**）
- 问题反馈：[Issues](https://github.com/CheserEri/XingDu/issues)
- 许可证：[MIT](LICENSE)
- 架构与规范：[docs/architecture.md](docs/architecture.md) · 协作规则：[AGENTS.md](AGENTS.md)

---

## 功能特性

### 远程控制
- **整桌面 / 单应用窗口**：Windows 控制端与被控端，支持把被控端的单个应用窗口以独立窗口方式打开，无缝操作。
- **原生音视频**：
  - 视频：DXGI 桌面采集 + Media Foundation 硬件编码/解码，支持 H.264 与 HEVC（解码器不可用时自动回退 H.264）。
  - 音频：WASAPI Loopback 采集 + AAC 编解码播放（T-04），支持控制端静音/取消静音、被控端静音。
- **远控窗口体验**：浅色顶栏常驻、连接信息面板、真全屏（F11/Esc，覆盖任务栏）、独立全屏按钮、外置悬浮工具栏、多窗口会话管理。
- **文件传输**：内置文件传输入口与对话框（远程文件管理能力持续完善中，详见 [docs/DESIGN-file-transfer.md](docs/DESIGN-file-transfer.md)）。

### 连接与网络
- **局域网直连**：同网段优先 TCP + TLS 直连。
- **跨网连通**：UDP 打洞直连优先；打洞失败自动切换服务器中继兜底（中继仅转发密文，默认限速 4 Mbps/会话，最大并发 64 房间，不改动端到端加密），详见 [docs/DESIGN-crossnet-transport.md](docs/DESIGN-crossnet-transport.md)。
- **后台服务**：以 Windows 系统服务（`XingDuService`）运行被控端，默认启动即自动开启被控，支持开机自启（跟随服务启动类型）。

### 账号与安全
- **账号设备同步**：登录账号后自动同步账号下的设备列表与在线状态；已登录时**仅显示当前账号的设备**（同账号各端一致），设备改名（自定义名称）会随云端同步到其它端；未登录无法使用，启动或掉线时自动弹出登录框。
- **设备免密（方案一）**：首次通过设备 PIN 配对后，被控端记录控制端设备证书的 SHA-256 指纹，后续连接以挑战-签名方式本地验签免密；服务器不参与授权，服务器被攻破也无法控制用户电脑。
- **固定设备密码**：侧栏独立「设备密码」入口，默认明文显示，支持自定义与随机生成；免密模式下保留固定 PIN，仅在「每次连接都需要访问密码」模式按会话轮换。
- **传输安全**：端到端 TLS；跨网信令走 TLS；客户端对服务端证书做 TOFU 指纹钉扎；账号服务不保存、不回传设备 PIN。

### 设置与快捷键
- **设置页**：常规 / 安全 / 键盘 / 网络 四个页签；支持 10 种界面语言（简中、繁中、英、日、韩、德、西、法、葡、俄）。
- **键盘页（对齐网易 UU 远程 4.49）**：
  - **仅控制端响应的快捷键**：自定义添加/编辑/删除，远控中按下只在本地响应、不发送到被控端；支持录制校验（冲突、系统保留键、Backspace 清除）。
  - **功能快捷键 18 项**：可录制、单项重置与「还原默认按键」，配置持久化。默认键示例：解锁鼠标 `Ctrl+Alt+Enter`、解除防窥 `Ctrl+Alt+P`、切换上/下屏 `Ctrl+Alt+←/→`、全屏/窗口化 `Ctrl+Alt+F`、悬浮球 `Ctrl+Alt+G`、小窗 `Ctrl+Alt+U` 等；其余项可自定义（老板键为全局热键，可隐藏/恢复全部星渡窗口）。
- 远控会话中快捷键不会漏发到被控端，触发时会释放已发送的修饰键防止粘键。

---

## 系统要求

| 项目 | 要求 |
|---|---|
| 运行环境 | Windows 10 / 11 x64 |
| 安装权限 | 管理员权限（安装系统服务与采集所需权限） |
| 构建环境 | .NET 8 SDK、MSVC（Visual Studio Build Tools / C++ 桌面开发）、Inno Setup 6 |

> 官方 Release 安装包为自包含（self-contained）发布，目标机器无需预装 .NET 运行时。

---

## 安装与使用

1. 前往 [Releases](https://github.com/CheserEri/XingDu/releases) 下载最新 `XingDu-Windows-x64-Setup.exe`（可在 Release 说明中核对 SHA-256）。
2. 以管理员身份运行安装包，安装完成后会自动注册 `XingDuService` 系统服务。
3. 首次启动需登录账号（账号服务默认地址见应用内相关设置）；登录后设备会自动出现在同账号其它端的设备列表中。
4. 在一端查看「设备密码」（侧栏独立条目），另一端连接时首次输入 PIN 完成配对，之后自动免密。
5. 进入远控后可在「设置 → 键盘」自定义仅控制端响应快捷键与功能快捷键；按 `F11` / `Esc` 切换或退出全屏。

静默覆盖安装示例：

```powershell
Start-Process -FilePath .\XingDu-Windows-x64-Setup.exe `
  -ArgumentList "/VERYSILENT","/SUPPRESSMSGBOXES","/NORESTART","/CLOSEAPPLICATIONS","/FORCECLOSEAPPLICATIONS" `
  -Verb RunAs
```

---

## 从源码构建

```powershell
# 自包含发布 + 生成安装包（Windows）
$env:RestoreSources = 'https://api.nuget.org/v3/index.json'
powershell -ExecutionPolicy Bypass -File scripts\build.ps1 -SelfContained -Installer

# 仅构建应用（非自包含）
powershell -ExecutionPolicy Bypass -File scripts\build.ps1

# 跳过原生媒体层（使用仓库内预编译 xingdu_media.dll）
powershell -ExecutionPolicy Bypass -File scripts\build.ps1 -SelfContained -SkipNative
```

构建脚本会：
- 使用 MSVC 重新编译 `src\XingDu.App\Native\xingdu_media.cpp` 为 `xingdu_media.dll`（DXGI + Media Foundation + WASAPI）；
- `dotnet publish` 输出到 `build\XingDu-Windows\`；
- 使用 Inno Setup 6 生成 `build\XingDu-Windows-x64-Setup.exe`。

### 协议 v2 兼容层开关（默认关闭）

Windows WPF 端已内置协议 v2（Protobuf）编解码与 v1 互转层（T1.3），通过环境变量 `XINGDU_PROTOCOL_V2` 控制：

- **未设置 / 默认值（或设为其他值）**：关闭。握手与控制帧完全沿用 v1 JSON 流程，线缆字节布局不变。
- **设为 `1` / `true` / `yes`（不区分大小写）**：开启。握手使用 v2 `SignalingMessage`（帧类型 `KindSignalingV2`），控制消息使用 `ControlEnvelope`（帧类型 `KindControlV2`）；视频/音频帧格式不变。
- 当前兼容层不做 v1↔v2 自动降级互通，**需通信双方同时开启该开关**才能建立 v2 会话；开关关闭（默认）时行为与旧版完全一致。

---

## 项目结构

```
XingDu/
├─ src/XingDu.App/              # WPF (.NET 8, net8.0-windows x64) 主程序
│  ├─ App/                      # 应用入口与全局状态 AppState
│  ├─ Client/                   # 控制端：账号同步、远控窗口 ProxyWindow、设备簿等
│  ├─ Core/                     # 会话/桥接/跨网 UDP 打洞与中继等核心逻辑
│  ├─ Host/                     # 被控端：采集、输入注入、窗口目录等
│  ├─ Media/                    # 原生媒体 P/Invoke 封装（音视频编解码）
│  ├─ Native/                   # xingdu_media.cpp / xingdu_media.dll（C++ 原生媒体引擎）
│  ├─ Resources/                # 图标与品牌资源（AppIcon、BrandLogo）
│  ├─ Service/                  # Windows 后台服务 XingDuService
│  ├─ Shared/                   # L10n、快捷键模型、账号服务客户端、更新器等
│  └─ Views/                    # 主窗口、设置页、编辑弹窗、对话框等
├─ installer/                   # Inno Setup 6 脚本与多语言 messages
├─ scripts/build.ps1            # 一键构建脚本（原生层 + 发布 + 安装包）
├─ server/
│  ├─ account-server/           # Python 账号服务 + TLS 信令 broker + UDP 中继（stdlib）
│  └─ cloudflare-account/       # Cloudflare Workers 版账号服务（备选实现）
├─ proto/                       # 跨端协议 v2 schema（xingdu/v2/*.proto）与示例消息（examples/）
├─ docs/                        # 架构文档（architecture.md）、协议盘点（protocol-v1-inventory.md）、协议 v2 规范（protocol-v2-evolution.md）、基线/冒烟清单与设计文档
├─ AGENTS.md                    # 全端规则（地图 / 工作方式 / 禁止清单 / 完成定义）
├─ VERSION                      # 版本号（与 csproj / iss / manifest / AppUpdater / 界面同步）
└─ LICENSE                      # MIT
```

---

## 服务端部署（账号 / 信令 / UDP 中继）

`server/account-server/server.py` 仅依赖 Python 3 标准库，提供：

- 账号注册/登录/设备列表/设备改名（`POST /v1/account/device/rename`，云端 `custom_name`）等 HTTP API（通常经 nginx HTTPS 反向代理到 `/v1/account/`）；
- TLS 信令 broker（TCP，默认 `39490`，默认使用 Let's Encrypt 证书）；
- UDP 打洞会合与密文中继（UDP，默认 `39491`，每会话双向令牌桶限速，仅转发密文）。

常用环境变量：

| 变量 | 默认值 | 说明 |
|---|---|---|
| `XINGDU_ACCOUNT_HOST` | `127.0.0.1` | HTTP 账号服务监听地址 |
| `XINGDU_ACCOUNT_PORT` | `8788`（线上常用 `8789`） | HTTP 账号服务端口 |
| `XINGDU_ACCOUNT_DB` | `/var/lib/xingdu-account/accounts.db` | SQLite 数据库路径 |
| `XINGDU_RV_HOST` / `XINGDU_RV_PORT` | `0.0.0.0` / `39490` | TLS 信令 broker |
| `XINGDU_RV_TLS_CERT` / `XINGDU_RV_TLS_KEY` | Let's Encrypt 路径 | 信令 TLS 证书 |
| `XINGDU_UDP_PORT` | `39491` | UDP 打洞/中继端口 |
| `XINGDU_RELAY_MAX_BPS` | `4000000` | 中继每会话限速（bps） |
| `XINGDU_RELAY_MAX_ROOMS` | `64` | 中继最大并发房间数 |

部署提示：`server/account-server/xingdu-account.init` 为 Alpine/OpenRC 服务脚本示例；数据库结构变更采用幂等 `ALTER TABLE ADD COLUMN` 迁移，升级时先备份 `server.py` 并执行 `python3 -m py_compile` 后再重启服务。健康检查：`GET /health`。

---

## 安全说明

- 远控媒体流量端到端加密，账号服务器不转发远程桌面媒体流。
- 跨网直连失败时中继仅转发已加密的数据报，不解析内容，并按会话限速。
- 首次配对需要 PIN；配对后基于设备证书指纹本地验签免密，服务器不保存 PIN、不裁决信任。
- 客户端对跨网信令服务端证书实施 TOFU 指纹钉扎，指纹变化会拒绝连接并提示风险。

---

## 参与贡献

欢迎提交 Issue 与 Pull Request。提交前请：
1. 从最新 `main` 开分支，保持改动聚焦；
2. 运行 `scripts\build.ps1 -SelfContained -Installer`，确保 0 警告 0 错误；
3. 说明改动内容、影响范围与自测结果（尤其是远控/快捷键/账号同步相关变更）。

---

## 许可证

本项目基于 [MIT License](LICENSE) 开源。
