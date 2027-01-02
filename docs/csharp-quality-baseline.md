# C# 存量代码质量基线（T0.2）

存量 WPF（`src/XingDu.App`，net8.0-windows）已接入机械规范：

- [`.editorconfig`](../.editorconfig)：缩进/行尾/花括号等格式约定、代码风格规则、分析器严重级别。
- `src/XingDu.App/XingDu.App.csproj`：`EnableNETAnalyzers=true`、`AnalysisLevel=latest-recommended`、`EnforceCodeStyleInBuild=true`。
- [`scripts/csharp-quality.ps1`](../scripts/csharp-quality.ps1)：质量门禁脚本（格式校验 + 分析器只卡新增）。
- [`scripts/csharp-analyzer-baseline.json`](../scripts/csharp-analyzer-baseline.json)：机器可比对的存量警告基线。

基线生成时间：2027-01-02，基于提交 `bd4b027`；不批量重排存量代码，只对后续改动生效。

## 基线数（存量警告，只卡新增）

- 唯一警告总数：**258** 条（按“文件 + 行 + 列 + 规则”去重）
- 涉及文件：**39** 个；规则：**23** 条

| 规则 | 数量 | 规则 | 数量 |
|---|---:|---|---:|
| CA1806 | 45 | CA1310 | 3 |
| CA1707 | 42 | CA1869 | 3 |
| CA1401 | 42 | CA1841 | 2 |
| CA1305 | 39 | CA2244 | 2 |
| CA1822 | 31 | CA1716 | 1 |
| CA1805 | 15 | CA1309 | 1 |
| CA1862 | 7 | CA1861 | 1 |
| CA1838 | 6 | CA1836 | 1 |
| CA1001 | 5 | CA2101 | 1 |
| CA1865 | 4 | CA5359 | 1 |
| CA1859 | 4 | CA2016 | 1 |
|  |  | CA1513 | 1 |

逐文件明细见 `scripts/csharp-analyzer-baseline.json` 的 `files` 节点。

## 使用方式

```powershell
# 默认：校验 git 改动的 .cs 文件格式，并全量重建比对分析器基线
powershell -ExecutionPolicy Bypass -File scripts\csharp-quality.ps1

# 指定格式校验文件
powershell -ExecutionPolicy Bypass -File scripts\csharp-quality.ps1 -Include src\XingDu.App\Views\MainWindow.xaml.cs

# 修复存量警告后同步下调基线
powershell -ExecutionPolicy Bypass -File scripts\csharp-quality.ps1 -UpdateBaseline
```

判定规则：

- `dotnet format whitespace/style --verify-no-changes`：改动文件必须无格式问题；新文件可直接用 `dotnet format --verify-no-changes --include <file>` 通过。
- 分析器：按“文件 + 规则”与基线比较，任何新增规则、同文件同规则数量增加、或总数超过 258，即失败。
- 修改存量文件时，文件内原有的 CA 警告计入基线不阻塞；新代码必须零新增警告。
- 修复存量警告后运行 `-UpdateBaseline` 下调基线，防止基线只增不减。
