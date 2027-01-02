# AGENTS.md（XingDu 全端版；架构全文见 [docs/architecture.md](docs/architecture.md)）

星渡 XingDu：远程桌面 + 单应用无缝窗口。目标架构：Rust 共享核心 + Flutter UI + 原生适配层。
桌面三端（Windows/macOS/Linux）控制+被控；移动双端（Android/iOS）只做控制端。
现存 C# WPF 为迁移期存量，走绞杀者路线：先抽核心、后换壳，禁止推倒重写。

## 地图
- `core/` Rust 核心：domain/protocol/session/transport/media/account/platform-api，依赖只能向内，核心不依赖 UI 与平台实现。
- `app/` Flutter UI：设计系统与动效 token 统一引用，widget 只展示与转发命令，业务状态不在 UI。
- `platform/` 原生适配：Windows(C++/Rust) macOS(Swift) Linux(Rust) Android(Kotlin) iOS(Swift)，只做采集/编解码/输入/权限/纹理上屏。
- `src/XingDu.App/` 现存 WPF（迁移期维护，新功能优先落可抽离边界，不往 MainWindow/AppState/ProxyWindow 堆职责）。
- `server/` 账号/信令/relay（目标拆三件套）；`docs/architecture.md` 为架构与规范全文，冲突时先改文档再改代码。

## 工作方式
- 动手前读相关模块现有实现，复述计划、将改文件、验收方式，确认后再写；不确定的平台 API 先查现有用法，不猜。
- 一次一个任务、一个提交一件事，diff 尽量 ≤300 行；只改任务相关文件，顺手问题先汇报。
- 帧数据走 GPU 纹理句柄，禁止逐帧/逐键经 Dart/FFI 拷贝；FFI 只传粗粒度命令与事件。
- 协议/FFI 是合同：字段只增不改不删、版本递增、兼容测试与 fuzz 随改动一起交。

## 禁止清单（除非任务明确要求）
- 不新增依赖、不改构建/CI 配置、不改无关文件；不把密钥/令牌写进源码。
- Rust 禁无理由 unwrap/expect/panic 与吞错误；Dart 禁 build 内副作用；C# 禁新增空 catch、async void、.Result/.Wait()。
- 不写假测试（mock 掉被测逻辑）；不删测试让构建变绿；新文件约 ≤300 行、函数约 ≤50 行，超了先拆。

## 命令与完成定义（按改动范围跑，须实测）
- Rust：`cargo fmt --check`、`cargo clippy -- -D warnings`、`cargo test`
- Flutter：`dart format --set-exit-if-changed .`、`flutter analyze`、`flutter test`
- C# 存量：`powershell -ExecutionPolicy Bypass -File scripts\build.ps1`（0 警告 0 错误）
- 完成 = 上述相关项全绿 + 汇报改动文件/命令/结果，没跑的明说；延迟/帧率/包体改动附前后数据。
