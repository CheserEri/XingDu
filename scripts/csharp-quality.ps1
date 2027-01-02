<#
.SYNOPSIS
    C# 存量代码质量门禁：dotnet format 校验 + .NET 分析器“只卡新增”。

.DESCRIPTION
    1. 对本次改动的 .cs 文件运行 dotnet format（whitespace + style）校验。
    2. 以 Release 全量重建运行 .NET 分析器，按“文件 + 规则”去重统计警告，
       与 scripts/csharp-analyzer-baseline.json 基线比较；任何新增/增量警告都判失败。

.PARAMETER Include
    指定要格式校验的 .cs 文件（相对仓库根目录）。省略时自动取 git 改动（含未跟踪）的 .cs。

.PARAMETER BaseRef
    对比基准（分支/提交，如 origin/main、HEAD~1）。提供时额外纳入 `<BaseRef>...HEAD` 之间改动的 .cs；
    供 CI 在干净检出上校验本次 PR/push 的改动文件。

.PARAMETER AnalyzerLog
    复用已有的 `dotnet build` 输出日志做分析器统计，跳过脚本内部重建（供 CI 避免重复构建）。

.PARAMETER UpdateBaseline
    仅重建基线文件，不做失败判定（用于修复存量警告后同步下调基线，或首次建立基线）。

.PARAMETER SkipFormat
    跳过 dotnet format，只跑分析器基线检查。

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\csharp-quality.ps1
    powershell -ExecutionPolicy Bypass -File scripts\csharp-quality.ps1 -Include src\XingDu.App\Views\MainWindow.xaml.cs
    powershell -ExecutionPolicy Bypass -File scripts\csharp-quality.ps1 -BaseRef origin/main -AnalyzerLog build\ci-build.log
    powershell -ExecutionPolicy Bypass -File scripts\csharp-quality.ps1 -UpdateBaseline
#>
param(
    [string[]]$Include = @(),
    [string]$BaseRef = "",
    [string]$AnalyzerLog = "",
    [switch]$UpdateBaseline,
    [switch]$SkipFormat
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$sln = Join-Path $root "src\XingDu.sln"
$proj = Join-Path $root "src\XingDu.App\XingDu.App.csproj"
$baselinePath = Join-Path $PSScriptRoot "csharp-analyzer-baseline.json"

function Resolve-Dotnet {
    $candidates = @()
    $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($cmd) { $candidates += $cmd.Source }
    if ($env:DOTNET_ROOT) { $candidates += (Join-Path $env:DOTNET_ROOT "dotnet.exe") }
    $candidates += (Join-Path $env:USERPROFILE ".dotnet\dotnet.exe")
    foreach ($candidate in ($candidates | Where-Object { $_ } | Select-Object -Unique)) {
        if (-not (Test-Path -LiteralPath $candidate)) { continue }
        $sdks = & $candidate --list-sdks 2>$null
        if ($LASTEXITCODE -eq 0 -and $sdks) { return $candidate }
    }
    throw "未找到可用的 .NET SDK（需要 dotnet 8 SDK）。可设置 DOTNET_ROOT 后重试。"
}

function Get-ChangedCsFiles {
    param([string]$Base)
    $files = @()
    if ($Base) {
        $againstBase = & git -C $root diff --name-only --diff-filter=ACMR "$Base...HEAD" -- "src/XingDu.App" 2>$null
        if ($LASTEXITCODE -eq 0 -and $againstBase) { $files += $againstBase }
    }
    $tracked = & git -C $root diff --name-only --diff-filter=ACMR HEAD -- "src/XingDu.App" 2>$null
    if ($LASTEXITCODE -eq 0 -and $tracked) { $files += $tracked }
    $untracked = & git -C $root ls-files --others --exclude-standard -- "src/XingDu.App" 2>$null
    if ($LASTEXITCODE -eq 0 -and $untracked) { $files += $untracked }
    return @($files | Where-Object { $_ -match '\.cs$' } | ForEach-Object { ($_ -replace '\\', '/') } | Where-Object {
        Test-Path -LiteralPath (Join-Path $root $_)
    } | Select-Object -Unique)
}

function Invoke-DotnetFormatCheck {
    param([string]$Dotnet, [string[]]$Files)
    if ($Files.Count -eq 0) {
        Write-Host "==> 没有改动的 .cs 文件，跳过 dotnet format 校验。"
        return $true
    }
    Write-Host "==> dotnet format 校验（whitespace + style）：$($Files -join ', ')"
    $ok = $true
    foreach ($sub in @("whitespace", "style")) {
        $formatArgs = @("format", $sln, $sub, "--verify-no-changes", "--include") + $Files
        $prev = $ErrorActionPreference
        $ErrorActionPreference = "Continue"
        try { & $Dotnet @formatArgs 2>&1 | ForEach-Object { Write-Host $_ } }
        finally { $ErrorActionPreference = $prev }
        if ($LASTEXITCODE -ne 0) {
            Write-Host "!! dotnet format $sub 未通过。可运行以下命令仅修复这些文件：" -ForegroundColor Red
            Write-Host "   dotnet format $sln $sub --include $($Files -join ' ')"
            $ok = $false
        }
    }
    return $ok
}

function Get-AnalyzerReport {
    param([string]$Dotnet, [string]$LogPath)
    if ($LogPath) {
        if (-not (Test-Path -LiteralPath $LogPath)) { throw "找不到分析器构建日志：$LogPath" }
        Write-Host "==> 从既有构建日志采集 .NET 分析器警告：$LogPath"
        $output = Get-Content -LiteralPath $LogPath -Encoding UTF8
    }
    else {
        Write-Host "==> 全量重建并采集 .NET 分析器警告..."
        $output = & $Dotnet build $proj -c Release --no-incremental --nologo -v q 2>&1 | ForEach-Object { "$_" }
        if ($LASTEXITCODE -ne 0) {
            $output | Select-Object -Last 40 | ForEach-Object { Write-Host $_ }
            throw "dotnet build 失败（退出码 $LASTEXITCODE）。"
        }
    }

    $rootPrefix = ([IO.Path]::GetFullPath($root)).TrimEnd('\') + '\'
    $pattern = '^(?<file>.+?)\((?<line>\d+),(?<col>\d+)\): warning (?<code>[A-Z]+\d+): (?<msg>.*?)( \[[^\]]+\])?$'
    $seen = @{}
    $diagnostics = @()
    foreach ($raw in $output) {
        $line = $raw.Trim()
        $m = [regex]::Match($line, $pattern)
        if (-not $m.Success) { continue }
        $full = [IO.Path]::GetFullPath($m.Groups['file'].Value.Trim())
        if (-not $full.StartsWith($rootPrefix, [StringComparison]::OrdinalIgnoreCase)) { continue }
        $rel = $full.Substring($rootPrefix.Length).Replace('\', '/')
        $code = $m.Groups['code'].Value
        $lineNo = $m.Groups['line'].Value
        $colNo = $m.Groups['col'].Value
        $key = "$($rel.ToLowerInvariant())|$lineNo|$colNo|$code"
        if ($seen.ContainsKey($key)) { continue }
        $seen[$key] = $true
        $diagnostics += [pscustomobject]@{
            File = $rel; Line = [int]$lineNo; Col = [int]$colNo; Code = $code; Message = $m.Groups['msg'].Value
        }
    }

    $byFile = @{}
    $byRule = @{}
    foreach ($d in $diagnostics) {
        $fileKey = $d.File.ToLowerInvariant()
        if (-not $byFile.ContainsKey($fileKey)) {
            $byFile[$fileKey] = [pscustomobject]@{ Display = $d.File; Rules = @{} }
        }
        $rules = $byFile[$fileKey].Rules
        if (-not $rules.ContainsKey($d.Code)) { $rules[$d.Code] = 0 }
        $rules[$d.Code]++
        if (-not $byRule.ContainsKey($d.Code)) { $byRule[$d.Code] = 0 }
        $byRule[$d.Code]++
    }
    return [pscustomobject]@{
        Diagnostics = $diagnostics
        ByFile = $byFile
        ByRule = $byRule
        Total = $diagnostics.Count
    }
}

function Convert-BaselineToMap {
    param($Baseline)
    $map = @{}
    if (-not $Baseline -or -not $Baseline.files) { return $map }
    foreach ($fp in $Baseline.files.PSObject.Properties) {
        $rules = @{}
        foreach ($rp in $fp.Value.PSObject.Properties) { $rules[$rp.Name] = [int]$rp.Value }
        $map[$fp.Name.ToLowerInvariant()] = $rules
    }
    return $map
}

function Write-Baseline {
    param($Report)
    $files = [ordered]@{}
    foreach ($fileKey in ($Report.ByFile.Keys | Sort-Object)) {
        $entry = $Report.ByFile[$fileKey]
        $rules = [ordered]@{}
        foreach ($rule in ($entry.Rules.Keys | Sort-Object)) { $rules[$rule] = [int]$entry.Rules[$rule] }
        $files[$entry.Display] = $rules
    }
    $ruleCounts = [ordered]@{}
    foreach ($rule in ($Report.ByRule.Keys | Sort-Object)) { $ruleCounts[$rule] = [int]$Report.ByRule[$rule] }
    $baseline = [ordered]@{
        description = "C# 存量分析器警告基线（只卡新增）；由 scripts/csharp-quality.ps1 -UpdateBaseline 生成，修复存量后请同步下调。"
        totalWarnings = [int]$Report.Total
        ruleCounts = $ruleCounts
        files = $files
    }
    $json = $baseline | ConvertTo-Json -Depth 6
    [IO.File]::WriteAllText($baselinePath, $json + "`r`n", (New-Object Text.UTF8Encoding($false)))
    Write-Host "==> 基线已写入：$baselinePath（共 $($Report.Total) 条，$($files.Count) 个文件，$($ruleCounts.Count) 条规则）"
}

$dotnet = Resolve-Dotnet
if ($null -eq $Include -or @($Include).Count -eq 0) { $Include = Get-ChangedCsFiles -Base $BaseRef }
$Include = @($Include | Where-Object { $_ } | ForEach-Object { ($_ -replace '\\', '/') })

$formatOk = $true
if (-not $SkipFormat -and $Include.Count -gt 0) {
    Push-Location $root
    try { $formatOk = [bool](Invoke-DotnetFormatCheck -Dotnet $dotnet -Files $Include) }
    finally { Pop-Location }
}

$report = Get-AnalyzerReport -Dotnet $dotnet -LogPath $AnalyzerLog

if ($UpdateBaseline) {
    Write-Baseline -Report $report
    exit 0
}

if (-not (Test-Path -LiteralPath $baselinePath)) {
    Write-Host "!! 缺少基线文件：$baselinePath，请先运行 scripts\csharp-quality.ps1 -UpdateBaseline。" -ForegroundColor Red
    exit 1
}
$baseline = Get-Content -LiteralPath $baselinePath -Raw -Encoding UTF8 | ConvertFrom-Json
$baseMap = Convert-BaselineToMap -Baseline $baseline

$regressions = @()
foreach ($fileKey in $report.ByFile.Keys) {
    $entry = $report.ByFile[$fileKey]
    $baseRules = if ($baseMap.ContainsKey($fileKey)) { $baseMap[$fileKey] } else { @{} }
    foreach ($rule in $entry.Rules.Keys) {
        $current = [int]$entry.Rules[$rule]
        $allowed = if ($baseRules.ContainsKey($rule)) { [int]$baseRules[$rule] } else { 0 }
        if ($current -gt $allowed) {
            $regressions += [pscustomobject]@{
                File = $entry.Display; Rule = $rule; Current = $current; Allowed = $allowed
            }
        }
    }
}

$baseTotal = [int]$baseline.totalWarnings
$ok = $true
if ($regressions.Count -gt 0) {
    $ok = $false
    Write-Host "!! 检测到新增/增量分析器警告（基线只允许存量）：" -ForegroundColor Red
    foreach ($r in $regressions) {
        Write-Host ("   {0}  {1}: 当前 {2} / 基线 {3}（新增 {4}）" -f $r.File, $r.Rule, $r.Current, $r.Allowed, ($r.Current - $r.Allowed))
        $diags = $report.Diagnostics | Where-Object { $_.File.ToLowerInvariant() -eq $r.File.ToLowerInvariant() -and $_.Code -eq $r.Rule } | Select-Object -First 3
        foreach ($d in $diags) { Write-Host ("      L{0}: {1}" -f $d.Line, $d.Message) }
    }
}
if ($report.Total -gt $baseTotal) {
    $ok = $false
    Write-Host "!! 警告总数超过基线：当前 $($report.Total) > 基线 $baseTotal（新增 $($report.Total - $baseTotal)）。" -ForegroundColor Red
}
if (-not $formatOk) { $ok = $false }

if ($ok) {
    Write-Host "==> 通过：格式校验无问题（或已跳过），分析器警告 $($report.Total) 条，未超过基线 $baseTotal 条。"
    exit 0
}
Write-Host "==> 失败：请修复新增警告与格式问题；如为存量基线变化，修复后运行 -UpdateBaseline 下调基线。"
exit 1
