using XingDu.Protocol.V2;

namespace XingDu.ProtocolV2;

/// <summary>v1 文本错误与 v2 结构化 ErrorCode 的双向映射；保留原文到 detail 以兼容现有 UI 判定。</summary>
internal static class LegacyErrorMapper
{
    public const string PinErrorMessage = "设备代码不存在或访问密码错误";
    public const string SignatureErrorMessage = "设备密钥校验失败";
    public const string DefaultAuthErrorMessage = PinErrorMessage;

    public static Error FromLegacyText(string? text, ErrorCode fallbackCode = ErrorCode.AuthFailed)
    {
        if (string.IsNullOrWhiteSpace(text))
            return new Error { Code = fallbackCode };

        ErrorCode code = text switch
        {
            PinErrorMessage => ErrorCode.AuthPinInvalid,
            SignatureErrorMessage => ErrorCode.AuthSignatureInvalid,
            _ => fallbackCode
        };
        return new Error { Code = code, Detail = text };
    }

    public static string ToLegacyText(Error? error, string fallback = DefaultAuthErrorMessage)
    {
        if (error == null) return fallback;
        if (!string.IsNullOrEmpty(error.Detail)) return error.Detail;
        return error.Code switch
        {
            ErrorCode.AuthPinInvalid => PinErrorMessage,
            ErrorCode.AuthSignatureInvalid => SignatureErrorMessage,
            ErrorCode.AuthFailed => DefaultAuthErrorMessage,
            ErrorCode.ProtocolVersionUnsupported => "协议版本不兼容",
            ErrorCode.CapabilityRequiredUnsupported => "对端缺少必需能力",
            ErrorCode.AuthTokenInvalid or ErrorCode.AuthRequired => "登录已失效，请重新登录",
            _ => string.IsNullOrEmpty(error.MessageKey) ? fallback : error.MessageKey
        };
    }
}
