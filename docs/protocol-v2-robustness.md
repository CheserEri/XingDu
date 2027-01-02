# 解析健壮性与模糊测试（T1.4）

> 目标：不可信字节输入打不崩解析层。不修改任何 `.proto` 字段、不改变默认协议开关与合法消息业务语义。
> 适用范围：C# `XingDuBridge` / `BridgeWire` 分帧与 JSON 控制解析、`ProtocolV2Codec` protobuf 解析与 v1/v2 互转层。

## 1. 上限表

| 层级 | 限制项 | 阈值 | 代码位置 |
|---|---|---|---|
| 分帧长度 | 握手/认证帧（v1 首帧/v2 信令） | ≤ 1 MiB（`1 << 20`） | `XingDuBridge` 各握手读取点 `maxLength` |
| 分帧长度 | 会话控制帧（认证后） | ≤ 32 MiB（`32 << 20`，`ProtocolV2Codec.MaxMessageBytes`） | `BridgeWire.ReadFrameAsync` / `ProtocolV2Codec` |
| 分帧长度 | v2 信令载荷直接解码 | ≤ 1 MiB（`ProtocolV2Codec.MaxSignalingBytes`） | `ProtocolV2Codec.TryDecodeSignaling` |
| JSON 深度 | v1 控制 DTO、`result_json`、v1 认证 JSON | `MaxDepth = 32`（`BridgeWire.MaxJsonDepth`） | `BridgeWire.JsonOpts`、`LegacySignalingTranslator`、`TryParseJson` |
| Protobuf 递归 | 未知 group 等嵌套 | protobuf 内置 RecursionLimit = 100（超深抛 `InvalidProtocolBufferException` 被捕获拒绝） | `ProtocolV2Codec.TryParseProto` |
| 集合数量 | `WindowTopology.windows` / `ListAppsResponse.apps` / 单应用窗口 / `FsListResult.entries` | 512 / 4096 / 128 / 4096 | `ProtocolV2Validator` |
| 字段大小 | `icon_png` / 剪贴板图片 / `result_json` / `TermData.data` | 512 KiB / 16 MiB / 4 MiB / 4 MiB | `ProtocolV2Validator` |
| 字符串长度（UTF-8 字节） | 常规字符串 / 文本提交与剪贴板文本 / 文件路径 | 4 KiB / 64 KiB / 16 KiB | `ProtocolV2Validator` |
| 数值合法性 | 输入/窗口/视口坐标尺寸 `NaN`/`Infinity`；`window_id` > `uint.MaxValue` | 一律拒绝（`NonFiniteFloat` / `WindowIdOutOfRange`） | `ProtocolV2Validator` |
| 频率 | 每连接/每会话入站控制消息令牌桶 | 持续 4000 msg/s，突发容量 8000（`TokenBucketRateLimiter`） | `XingDuBridge` 各控制分发入口 |

## 2. 畸形拒绝与日志策略

- **纯解析层无副作用**：`ProtocolV2Codec` 解码返回 `ProtocolRejectReason`（`EmptyPayload`/`TooLarge`/`MalformedWire`/`TooManyItems`/`NonFiniteFloat` 等），不抛异常、不写磁盘日志，fuzz 高频调用不会被日志 I/O 拖垮。
- **会话边界统一记日志并节流**：
  - 拒绝原因通过 `XingDuLogger.Warn("PROTO", ...)` 或注入 `warnLog` 输出，日志只包含 `reason`、字节数、`len/max`、异常类型名等元信息，**绝不写消息体、PIN、票据或证书私钥内容**；
  - `ThrottledWarningLogger` 每 1 秒窗口最多立即输出 5 条，超出的计数并在下一窗口输出 `suppressed warnings: count=N` 汇总；
  - 频率超限使用独立的节流日志器，避免畸形消息洪泛挤掉 `rate_limited` 告警。
- **连接处置策略**：
  - `ReadFrameAsync` 遇到 `len <= 0` 或 `len > maxLength`：流的分帧边界已错位，记日志后返回 null 断开该连接（正常 EOF 无日志）；
  - 单条畸形/结构超限/频率超限控制消息：**只丢弃该条并记节流日志，不断开会话**（v2 互转层异常兜底返回 `TranslationFailed`）；v1 `OnControlEvent` 订阅者异常记日志而非静默吞掉。
- 未开启 `XINGDU_PROTOCOL_V2` 时收到 `KindControlV2` 帧仍按 T1.3 约定忽略，不改变开关关闭时的默认行为。

## 3. Fuzz 入口、种子语料与运行方法

### 入口分层
1. **纯函数 fuzz 靶**：`src/XingDu.App/ProtocolV2/ProtocolFuzzTarget.cs`（`ProtocolFuzzTarget.Execute(ReadOnlySpan<byte>)`）——同一字节输入依次喂入 v2 控制、v1↔v2 互转、v2 信令、v1 控制 JSON、v1 认证 JSON、视频/音频头解析。预期的解析错误内部消化；**任何未预期异常故意向上抛出**以便捕获。
2. **CI 快速回归**（随 `dotnet test` 自动执行，`tests/XingDu.App.Tests/ProtocolFuzzTests.cs`）：
   - 全量回放 `tests/XingDu.App.Tests/FuzzSeeds/` 种子语料（入仓并拷贝到测试输出目录），断言合法与非法覆盖；
   - 固定 PRNG 种子 10,000 次确定性变异，崩溃时输出迭代号与前 128 字节 hex 作为复现线索。
3. **命令行长跑 fuzz 运行器**：`tests/XingDu.FuzzRunner/`（独立控制台程序，不入 `src/XingDu.sln`，零新增依赖；不调用 `Random`，使用可复现的 xorshift64）。
   - 变异策略：位翻转、字节替换、插入、删除、两个种子拼接、截断、长度/标签边界常量注入；
   - 同时驱动分帧读取 `BridgeWire.ReadFrameAsync`（限制单次最多分配 64 KiB，防随机长度前缀造成无谓大内存分配）；
   - 支持 `--seed`、`--iterations`、`--max-seconds`、`--corpus`、`--out-dir`；
   - **发现任何未捕获异常**：把触发输入与异常堆栈写到 `build/fuzz-crashes/crash-iter-*.bin[.txt]` 并以退出码 `1` 结束（语料缺失返回 `2`，全绿返回 `0`）。

### 本地命令
```powershell
# 长跑一轮（例如 30 万次或 60 秒先到为准；可用相同 --seed 精确复现）
dotnet run --project tests/XingDu.FuzzRunner/XingDu.FuzzRunner.csproj -c Release -- --seed 20270102 --iterations 300000 --max-seconds 60

# 指定崩溃语料复现（任何包含该输入文件的目录均可作为 --corpus 回放）
dotnet run --project tests/XingDu.FuzzRunner/XingDu.FuzzRunner.csproj -c Release -- --corpus build/fuzz-crashes --iterations 1 --max-seconds 5
```

### CI
`.github/workflows/ci.yml` 在黄金测试之后包含两步：
1. `Golden protocol + fuzz corpus regression tests`：跑全部 `dotnet test`（黄金测试 + 健壮性单测 + 种子回放与 1 万次快速变异）；
2. `Protocol fuzz (bounded quick run)`：`--seed 20270102 --iterations 100000 --max-seconds 30` 的有界快速 fuzz，非 0 退出码直接判红。

## 4. 范围说明与已知边界
- 本任务不修改协议字段；视频/音频**码流解码**（原生 `xingdu_media.dll`）不在 C# 解析层内，仅覆盖 C# 侧帧头解析。
- 进程内托管 fuzz 不依赖外部 libFuzzer/SharpFuzz 原生插桩；覆盖的是 C# 解析与互转入口的真实异常路径。

## 5. Fuzz 实测发现并已固化的缺陷（非摆设性 fuzz）
实施过程中 fuzz 真实触发过 2 次非预期异常（均非零退出并把输入写入 `build/fuzz-crashes/`），修复后已固化为种子与独立单测：
1. **非法 UTF-8 字符串的惰性转码异常**：`JsonDocument.Parse` 只解析词法结构，含非法 UTF-8 字节的 JSON 字符串在后续 `JsonElement.GetString()` 转码时才抛 `InvalidOperationException`（内嵌 `DecoderFallbackException`），原 `TryParseLegacyAuthJson` 只捕 `JsonException` 导致异常逃逸。修复：补捕 `InvalidOperationException` 返回 false；回归用例 `畸形认证JSON_字符串内非法UTF8在惰性转码阶段被安全拒绝`，种子 `v1_auth_invalid_utf8.bin`。
2. **Google.Protobuf 慢路径 varint 越界异常**：protobuf 3.29.3 `ParseRawVarint32SlowPath` 在特定畸形截断 varint（如 `0A FF FF FF FF 07 ...` 字段头被变异截断）下会抛 `IndexOutOfRangeException` 而非 `InvalidProtocolBufferException`。修复：`TryParseProto` 补捕 `IndexOutOfRangeException` 归为 `MalformedWire`；回归用例 `畸形Protobuf_慢路径截断varint越界异常被捕获拒绝`，种子 `proto_varint_slowpath_oob.bin`。

修复后本机长跑记录（`XingDu.FuzzRunner`，Release）：
| 种子 `--seed` | 迭代次数 | 耗时 | 崩溃数 |
|---|---:|---:|---:|
| `20270102` | 211,764（触发 60s 上限停止） | 60,000 ms | **0** |
| `987654321` | 300,000（跑满目标次数） | 59,958 ms | **0** |

