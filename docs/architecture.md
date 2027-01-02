# XingDu 全端目标架构（Windows / Android / Linux / macOS / iOS）

前提：轻量化、健壮性、未来重动画。结论先行：

**Rust 共享核心 + Flutter UI + 各平台原生适配层。**
这是单人/小团队做全端远控的最优解，RustDesk 已验证此路线。
当前 C# WPF 不推倒：走绞杀者迁移，先抽核心、后换壳。

## 为什么是这个组合

### 核心层 Rust（健壮性 + 轻量）
- 协议、会话状态机、传输（QUIC/打洞/relay）、加密、账号客户端、文件/剪贴板逻辑全放 Rust，
  五端共用一份，行为一致；无 GC、内存安全、单二进制小、启动快。
- 远控核心是长连接 + 并发 + 解析不可信网络数据，正是 Rust 的强项；崩溃面和内存漏洞面最小。
- 备选 Go：开发快，但移动端打包体积、GC、FFI 体验都弱于 Rust；C++ 效率与安全代价太高。

### UI 层 Flutter（动画 + 一套代码）
- 动画是它最强的牌：Impeller 渲染、弹簧物理、共享元素转场、Rive/Lottie 复杂动画，
  120Hz 高刷屏上能做到丝滑；一套 UI 跑五端，设计系统只维护一份。
- 代价要认：安装包比原生大（约 +15~30MB）、桌面端多窗口/托盘/全局热键要靠原生插件补、
  远控视频帧不能走 Dart 拷贝，必须用平台纹理（Texture）把解码帧直接上屏。
- 备选对照：
  - Avalonia（C#）：能复用现有技能，桌面不错，但移动端成熟度与动画生态弱于 Flutter。
  - Compose Multiplatform：动画也强，Android 原生感最好，但桌面端与 iOS 成熟度仍在追赶，核心互操作更绕。
  - Tauri + Web：安装包最轻，但五端 WebView 差异大，远控视频/输入延迟与一致性吃亏，动画靠 Web 技术栈。
  - 五套原生壳（SwiftUI/Compose/WPF/GTK）：体验上限最高，单人维护成本爆炸，不适合现阶段；
    架构上预留这条路（核心与 UI 解耦），团队大了再逐端原生化。

### 原生适配层（每端一小块，只做平台的事）
采集、编码、输入注入、权限、托盘/服务、文件选择等走各平台原生 API，接口由 Rust 核心定义：
- Windows：DXGI/WGC 采集、Media Foundation/NVENC/QSV 编码、SendInput、系统服务（现有 C++ 层可复用改造）。
- macOS：ScreenCaptureKit 采集、VideoToolbox 编解码、CGEvent 输入；需屏幕录制+辅助功能权限。
- Linux：PipeWire + xdg-desktop-portal 采集（Wayland 正道）、VAAPI 编码、uinput/libei 输入；X11 作兼容路径。
- Android / iOS：**只做控制端**（已定）。原生层只剩硬件解码（MediaCodec / VideoToolbox）、
  纹理上屏、手势与虚拟键盘、后台保活与推送唤醒；不需要采集与输入注入，
  也绕开了 iOS 不能被控、Android 被控靠无障碍的全部限制与审核风险。

## 平台能力矩阵（先想清再排期）

| 平台 | 控制端 | 被控端 | 备注 |
|---|---|---|---|
| Windows | ✅ | ✅ | 主力，单应用无缝窗口在此最完整 |
| macOS | ✅ | ✅ | 权限引导要做好；单窗口采集可行 |
| Linux | ✅ | ✅ | Wayland 门户授权流程；发行版碎片化靠打包策略（AppImage/Flatpak） |
| Android | ✅ | — | 只做控制端（已定）：手势触控板/捏合缩放/虚拟键盘是体验重点 |
| iOS | ✅ | — | 只做控制端（已定） |

顺序建议：先做全端控制端（连现有 Windows 被控），桌面被控端按 Windows→macOS→Linux 推进；移动端永远只是控制端，包体与权限都更轻。

## 分层与边界

```text
Flutter UI (设计系统/动画/页面状态)
   │  粗粒度命令与事件 (flutter_rust_bridge)，禁止逐帧/逐键走 FFI 拷贝
Rust 核心
   ├─ domain        设备/会话/权限模型
   ├─ protocol      版本化消息 (Protobuf)，兼容测试+fuzz
   ├─ session       每会话状态机/actor，通道分级与背压
   ├─ transport     QUIC + 打洞 + relay，拥塞控制用成熟实现
   ├─ media         编解码抽象、码率自适应、延迟分段统计
   ├─ account       账号/设备同步客户端
   └─ platform-api  采集/输入/剪贴板/文件等 trait 定义
原生适配 (Win C++/Rust, mac Swift, Linux Rust, Android Kotlin, iOS Swift)
   └─ 帧数据走 GPU 纹理句柄直达 UI 纹理，不经 Dart、不经 CPU 拷贝
服务端: 账号 API / 信令会合 / relay 三件套 (Go 或 Rust)，令牌短期下发
```

健壮性要点：
- 桌面端多进程：Service（守护/权限）+ HostAgent（采集输入）+ Client（UI），崩溃隔离、自动拉起。
- 会话状态机单一事实源；控制/输入/视频/音频/文件分通道，视频只留最新帧，丢帧优先于排队。
- 协议版本协商 + 向后兼容；解析层 fuzz；结构化日志与延迟指标（采集/编码/网络/解码/渲染分段）。
- 更新签名校验 + 回滚；密钥在系统钥匙串/Keychain/Keystore，源码零长期密钥。

轻量化要点：
- 核心 Rust 静态链接、按需加载编解码；UI 资源与图标字体子集化；安装包分端裁剪（控制端-only 包更小）。
- 冷启动与待机内存设预算并进 CI 监控，动画与视频渲染不抢同一帧预算。

动画要点（现在就埋，不要后补）：
- 先定设计系统与动效规范：时长/曲线/弹簧参数/转场类型全端统一 token，页面只引用不自创。
- 动画只跑在 UI 层，远控帧走纹理直通，两条管线互不阻塞；支持减弱动态效果（无障碍）。
- 复杂品牌动画用 Rive，微交互用 Flutter 隐式/显式动画；高刷屏按 120Hz 预算做帧耗时监控。

## 从现状迁移（绞杀者，不停机重写）

0. 现在的 WPF 版先加门禁（CI/格式/分析器），硬编码令牌轮换；新功能尽量落在可抽离的边界内。
1. 定协议 v2（Protobuf + 版本协商），C# 端先实现兼容，Rust 核心从 protocol/session/transport 起步。
2. Rust 核心以库形式被现有 WPF 调用（FFI），先接管传输与会话，UI 不动——验证核心再换壳。
3. Flutter 控制端先行：Android/iOS/macOS/Linux 控制现有 Windows 被控，动画与设计系统在此落地。
4. Windows UI 切 Flutter（原生插件补托盘/热键/多窗口），WPF 退役；C++ 媒体层收编为 Windows 适配层。
5. 桌面被控端扩 macOS→Linux；服务端拆三件套，relay 换 Go/Rust。移动端只做控制端，不进被控排期。
每一步都可独立发布、可回滚；任何一步停下，产品都是完整的。

## 代码可读性与规范（硬约束，不是建议）

架构分层只解决“代码放哪”，下面这些解决“代码怎么写才不烂”。能机械检查的必须进 CI，
只写在文档里 agent 一定会忘——这正是当前 WPF 版 251 个空 catch、无门禁的教训。

### 规模上限（提醒线，超了先拆再写）
- 单文件约 300 行、单函数约 50 行、嵌套约 3 层；生成代码与多语言文案除外并注明。
- 单次提交 diff 尽量 ≤300 行、只做一件事；大迁移拆成一串小提交，每步可构建可回滚。
- 禁止新的上帝类/上帝模块：状态只归一个所有者（如会话状态机），UI 只绑状态不存业务状态。

### 各语言门禁（CI 强制，本地先跑）
- Rust：`cargo fmt --check`、`cargo clippy -- -D warnings`、`cargo test`；禁止无理由 `unwrap/expect/panic`，
  错误用 `Result` + 类型化错误向上传，禁止吞错误（相当于空 catch）。
- Dart/Flutter：`dart format --set-exit-if-changed`、`flutter analyze`（零警告）、`flutter test`；
  widget 只做展示与转发命令，业务状态进状态管理层，禁止在 build 里做副作用。
- C#（现存 WPF，退役前）：`dotnet format --verify-no-changes`、分析器警告清零、构建 0 警告；
  禁止新增空 catch、async void（事件除外）、.Result/.Wait()。
- 依赖方向用工具验：核心 crate 不得依赖 UI/平台实现；循环依赖 CI 直接红。

### 命名与注释
- 命名表达意图与领域概念（session/transport/host/client 全仓统一词表），禁止 tmp/data2/manager2 式命名。
- 注释只写“为什么/约束/坑”，不复述代码；公共接口（trait/协议消息/FFI）必须有文档注释与示例。
- 协议与 FFI 是合同：字段只增不改不删、版本号递增、兼容测试与 fuzz 随改动一起交。

### 测试与完成定义
- 纯逻辑（domain/protocol/session 状态机/码率自适应）必须有单测；修 bug 先写复现测试。
- 每个任务完成 = 格式化+lint+类型/分析+相关测试+构建全绿，并汇报改动文件、命令与结果；没跑的明说。
- 涉及延迟/帧率/包体的改动附前后数据；涉及权限/加密/令牌的改动单独说明威胁面。

## 怎么把本文档给 agent（只给文档不够）
1. 本文档放仓库 `docs/architecture.md`；仓库根目录放 `AGENTS.md`（短规则：地图/命令/禁止清单/完成定义，并指向本文档）。
2. 一次只给 agent 一个阶段/一个任务（如“迁移第 0 步：加门禁”），写清范围、禁止事项、验收命令；不要让它“按架构重构整个项目”。
3. 先让 agent 复述计划与将改文件，确认后再动手；验收看 CI 与 diff，不看它自称完成。
4. 反复出现的错误沉淀为 lint 规则或 AGENTS.md 一条新规则，过期规则删掉；文档与代码冲突时先改文档再改代码。
