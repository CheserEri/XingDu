namespace XingDu.ProtocolV2;

/// <summary>
/// 协议 v2 功能开关：默认关闭，仅当环境变量 XINGDU_PROTOCOL_V2 为 1/true/yes 时启用。
/// 关闭时现有 v1 线缆格式与字节布局完全不变；测试可通过 SetOverrideForTests 注入。
/// </summary>
internal static class ProtocolV2Feature
{
    public const string EnvironmentVariable = "XINGDU_PROTOCOL_V2";

    private static int _override = -1;

    public static bool IsEnabled
    {
        get
        {
            int value = Volatile.Read(ref _override);
            if (value == 1) return true;
            if (value == 0) return false;
            return IsTruthy(Environment.GetEnvironmentVariable(EnvironmentVariable));
        }
    }

    public static bool IsTruthy(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string value = raw.Trim();
        return value == "1"
            || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "yes", StringComparison.OrdinalIgnoreCase);
    }

    public static void SetOverrideForTests(bool enabled)
    {
        Volatile.Write(ref _override, enabled ? 1 : 0);
    }

    public static void ResetOverrideForTests()
    {
        Volatile.Write(ref _override, -1);
    }
}
