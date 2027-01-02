# CI 构建流水线（T0.3）

工作流文件：[`.github/workflows/ci.yml`](../.github/workflows/ci.yml)
运行环境：`windows-latest`（GitHub Actions 托管 Windows Runner），.NET 8 SDK 固定为 **8.0.425**（根目录 `global.json` 以 `rollForward: disable` 锁定，工作流 `setup-dotnet` 安装同版本）。
分析器规则集随 SDK 版本变化，升级 SDK 时必须同步在本机重新生成基线：`powershell -ExecutionPolicy Bypass -File scripts\csharp-quality.ps1 -UpdateBaseline`，并同步更新 `global.json` 与工作流中的版本号。

## 触发与流程

- 触发：`push` 到 `main`、任意 `pull_request`、手工 `workflow_dispatch`；同一 ref 新提交会取消旧运行（`concurrency`）。
- 步骤：Checkout（完整历史，`fetch-depth: 0`）→ Setup .NET 8 SDK → 缓存 NuGet 依赖 → 解析改动基准 → Restore → Build（Release，全量重建并落盘警告日志）→ 格式检查 + 分析器基线 → 记录耗时。
- 依赖缓存：`actions/cache@v4` 缓存 `~/.nuget/packages`，key 按 `*.csproj`、`src/XingDu.sln`、`Directory.Packages.props`、`global.json`、`packages.lock.json` 哈希，随 `restore-keys` 回退。
- 范围：只做还原、构建、格式检查、分析器门禁与耗时记录；不打包、不签名、不发布、不部署。
- 工具链：`global.json` 固定 .NET SDK `8.0.425`（`rollForward: disable`），工作流 `setup-dotnet` 安装同版本，避免 Runner SDK 升级导致分析器规则集漂移。
- 格式检查范围：按 PR 的 `base.sha` 或 push 的 `github.event.before`（首推回退 `HEAD~1`）取改动过的 `src/XingDu.App/**/*.cs`，调用 `scripts/csharp-quality.ps1 -BaseRef <base> -AnalyzerLog build/ci-build.log`，只对新改/新增的 `.cs` 跑 `dotnet format whitespace/style --verify-no-changes`。
- 分析器门禁：解析构建日志中的 CA 警告，按“文件 + 规则”与 `scripts/csharp-analyzer-baseline.json` 比较；新增规则、同文件同规则数量增加或总数 > 258 即失败。
- 换行约定：[`.gitattributes`](../.gitattributes) 固定 `*.cs` / `*.xaml` 等工作区为 CRLF，与 `.editorconfig` 一致，避免 Runner 上 checkout 换行不同导致 `ENDOFLINE` 误报。

## 红了不许合（需仓库设置一次性开启）

工作流只负责把 CI 跑红；要禁止红灯合并，需在 GitHub 仓库开启分支保护，要求 `main` 的 PR 必须通过状态检查：

- 检查名称：`Windows / C# build + format + analyzers`
- 路径：**Settings → Branches → Add branch protection rule → `main` → Require status checks to pass before merging**，搜索并勾选上述检查。

也可用 `gh` 一次性设置（需仓库管理员权限）：

```powershell
gh api -X PUT repos/CheserEri/XingDu/branches/main/protection `
  -F "required_status_checks[strict]=true" `
  -F "required_status_checks[contexts][]=Windows / C# build + format + analyzers" `
  -F "enforce_admins=false" `
  -F "required_pull_request_reviews=" `
  -F "restrictions="
```

> 当前仓库状态：`main` 已于 2027-01-02 开启分支保护，要求必须通过 `Windows / C# build + format + analyzers`（`strict=true`）。

## 耗时记录

本机（Windows 10 x64，.NET SDK 8.0.425，Release，全量重建）按 CI 相同步骤实测：

| 步骤 | 耗时 |
|---|---:|
| `dotnet restore src/XingDu.sln` | 2 s |
| `dotnet build -c Release --no-restore --no-incremental`（含分析器） | 32 s |
| 门禁脚本（无改动 `.cs`，仅读构建日志比对基线） | 1 s |
| 门禁脚本（含 1 个改动 `.cs` 的 `dotnet format` 校验） | 22–24 s |
| 合计（改动不含 `.cs`，如文档/配置提交） | 35 s |
| 合计（改动含 `.cs`） | 57–59 s |

- GitHub 托管 Runner 的每次实际耗时由工作流末尾 `Record duration` 步骤自动写入该次运行的 Job Summary（格式：`CI 构建耗时（checkout → format/analyzer）：Ns`）。

### GitHub Actions 实际运行记录

| 运行 | 提交 | 结果 | 总耗时 | 说明 |
|---|---|---|---|---|
| [53283030049](https://github.com/CheserEri/XingDu/actions/runs/53283030049) | `94bf1f0` | ✅ success | **71 s**（10:12:30→10:13:41 UTC） | 锁定 SDK 8.0.425 后首次全绿；步骤耗时：Setup .NET SDK 25 s、Restore 4 s、Build 22 s、Format+Analyzer 4 s、其余 checkout/缓存约 6 s |
| 53282768122 | `5999244` | ❌ failure | 98 s | 旧工作流使用 `8.0.x`，Runner 预装 SDK 8.0.428 比基线生成环境 8.0.425 多出 3 条分析器警告（CA2027/CA1859×2）；格式检查与构建均通过。已通过 `global.json` + 工作流锁定 8.0.425 解决 |

- 注意：Runner 预装了更新的 8.0.x SDK，仅 `setup-dotnet` 安装旧版还不够，必须由 `global.json`（`rollForward: disable`）强制选择 8.0.425，才能保证分析器规则集与基线一致。

## 本地复现红/绿

```powershell
# 模拟正常提交（全绿）：脚本内部全量重建采集分析器警告，比对上一次提交的改动 .cs 格式
powershell -ExecutionPolicy Bypass -File scripts\csharp-quality.ps1 -BaseRef HEAD~1

# 模拟改坏格式（应红）：新增或修改一个 .cs，把 `){` 写在同一行/缩进修坏，
# 再执行同样的门禁命令（未跟踪的 .cs 也会被自动收集），$LASTEXITCODE 预期为 1
powershell -ExecutionPolicy Bypass -File scripts\csharp-quality.ps1 -BaseRef HEAD~1
```
