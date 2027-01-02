using System.Globalization;
using XingDu.Protocol.V2;

namespace XingDu.ProtocolV2;

internal sealed class NegotiationResult
{
    public ServerHello? Hello { get; init; }
    public Error? Error { get; init; }
    public bool Success => Hello != null && Error == null;

    public static NegotiationResult Succeeded(ServerHello hello) => new() { Hello = hello };
    public static NegotiationResult Failed(Error error) => new() { Error = error };
}

/// <summary>
/// 按 docs/protocol-v2-evolution.md §2.2/§2.3 实现版本区间与能力交集协商。
/// </summary>
internal static class ProtocolNegotiator
{
    public static NegotiationResult Select(
        ClientHello? hello,
        ProtocolVersion serverMin,
        ProtocolVersion serverMax,
        IReadOnlyList<Capability> serverCapabilities,
        PeerInfo? serverInfo)
    {
        if (hello?.MinVersion == null || hello.MaxVersion == null)
            return NegotiationResult.Failed(MakeError(ErrorCode.ProtocolMalformed, "protocol.err.malformed", "client hello missing version range"));
        if (serverMin == null || serverMax == null || serverMin.Major != serverMax.Major || CompareVersion(serverMin, serverMax) > 0)
            return NegotiationResult.Failed(MakeError(ErrorCode.ProtocolMalformed, "protocol.err.malformed", "server version range invalid"));

        ProtocolVersion clientMin = hello.MinVersion;
        ProtocolVersion clientMax = hello.MaxVersion;
        if (clientMin.Major != clientMax.Major || CompareVersion(clientMin, clientMax) > 0 || clientMin.Major != serverMin.Major)
            return NegotiationResult.Failed(MakeVersionError(clientMin, clientMax, serverMin, serverMax));

        ProtocolVersion selected = CompareVersion(clientMax, serverMax) <= 0 ? CloneVersion(clientMax) : CloneVersion(serverMax);
        ProtocolVersion lowerBound = CompareVersion(clientMin, serverMin) >= 0 ? clientMin : serverMin;
        if (CompareVersion(selected, lowerBound) < 0)
            return NegotiationResult.Failed(MakeVersionError(clientMin, clientMax, serverMin, serverMax));

        Dictionary<string, uint> clientCaps = NormalizeCapabilities(hello.Capabilities);
        Dictionary<string, uint> serverCaps = NormalizeCapabilities(serverCapabilities);
        var negotiated = new Dictionary<string, uint>(StringComparer.Ordinal);
        foreach (var pair in clientCaps)
        {
            if (!serverCaps.TryGetValue(pair.Key, out uint serverVersion)) continue;
            uint version = Math.Min(pair.Value, serverVersion);
            if (version >= 1) negotiated[pair.Key] = version;
        }

        foreach (Capability required in hello.RequiredCapabilities)
        {
            Error? capabilityError = CheckRequiredCapability(required, negotiated, serverCaps);
            if (capabilityError != null) return NegotiationResult.Failed(capabilityError);
        }

        var reply = new ServerHello
        {
            SelectedVersion = selected,
            Info = serverInfo ?? new PeerInfo()
        };
        foreach (var pair in negotiated.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            reply.NegotiatedCapabilities.Add(new Capability { Id = pair.Key, Version = pair.Value });
        return NegotiationResult.Succeeded(reply);
    }

    /// <summary>客户端收到 ServerHello 后校验：选中版本落在自己声明区间内，且必需能力满足。</summary>
    public static Error? ValidateServerHello(ClientHello? clientHello, ServerHello? serverHello)
    {
        if (clientHello?.MinVersion == null || clientHello.MaxVersion == null)
            return MakeError(ErrorCode.ProtocolMalformed, "protocol.err.malformed", "client hello missing");
        if (serverHello?.SelectedVersion == null)
            return MakeError(ErrorCode.ProtocolMalformed, "protocol.err.malformed", "server hello missing selected_version");

        ProtocolVersion selected = serverHello.SelectedVersion;
        bool sameMajor = selected.Major == clientHello.MinVersion.Major && selected.Major == clientHello.MaxVersion.Major;
        bool inRange = CompareVersion(selected, clientHello.MinVersion) >= 0 && CompareVersion(selected, clientHello.MaxVersion) <= 0;
        if (!sameMajor || !inRange)
            return MakeError(ErrorCode.ProtocolVersionUnsupported, "protocol.err.version_unsupported", "server selected version outside client range");

        Dictionary<string, uint> negotiated = NormalizeCapabilities(serverHello.NegotiatedCapabilities);
        foreach (Capability required in clientHello.RequiredCapabilities)
        {
            Error? capabilityError = CheckRequiredCapability(required, negotiated, negotiated);
            if (capabilityError != null) return capabilityError;
        }
        return null;
    }

    private static Error? CheckRequiredCapability(
        Capability required,
        Dictionary<string, uint> negotiated,
        Dictionary<string, uint> serverCaps)
    {
        if (string.IsNullOrEmpty(required.Id)) return null;
        uint requiredVersion = required.Version == 0 ? 1u : required.Version;
        serverCaps.TryGetValue(required.Id, out uint available);
        negotiated.TryGetValue(required.Id, out uint negotiatedVersion);
        if (available >= requiredVersion && negotiatedVersion >= requiredVersion) return null;

        Error error = MakeError(
            ErrorCode.CapabilityRequiredUnsupported,
            "protocol.err.required_capability_missing",
            "required capability not offered by peer");
        error.Args.Add(new ErrorArg { Key = "missing_capability", Value = required.Id });
        error.Args.Add(new ErrorArg { Key = "required_version", Value = FormatUInt(requiredVersion) });
        error.Args.Add(new ErrorArg { Key = "available_version", Value = FormatUInt(Math.Max(available, negotiatedVersion)) });
        return error;
    }

    private static Dictionary<string, uint> NormalizeCapabilities(IEnumerable<Capability>? capabilities)
    {
        var map = new Dictionary<string, uint>(StringComparer.Ordinal);
        if (capabilities == null) return map;
        foreach (Capability capability in capabilities)
        {
            if (string.IsNullOrEmpty(capability.Id) || capability.Version == 0) continue;
            if (!map.TryGetValue(capability.Id, out uint existing) || capability.Version > existing)
                map[capability.Id] = capability.Version;
        }
        return map;
    }

    private static int CompareVersion(ProtocolVersion left, ProtocolVersion right)
    {
        int major = left.Major.CompareTo(right.Major);
        return major != 0 ? major : left.Minor.CompareTo(right.Minor);
    }

    private static ProtocolVersion CloneVersion(ProtocolVersion version)
        => new() { Major = version.Major, Minor = version.Minor };

    private static Error MakeVersionError(
        ProtocolVersion clientMin,
        ProtocolVersion clientMax,
        ProtocolVersion serverMin,
        ProtocolVersion serverMax)
    {
        Error error = MakeError(ErrorCode.ProtocolVersionUnsupported, "protocol.err.version_unsupported", "no common protocol version");
        error.Args.Add(new ErrorArg { Key = "client_min", Value = FormatVersion(clientMin) });
        error.Args.Add(new ErrorArg { Key = "client_max", Value = FormatVersion(clientMax) });
        error.Args.Add(new ErrorArg { Key = "server_min", Value = FormatVersion(serverMin) });
        error.Args.Add(new ErrorArg { Key = "server_max", Value = FormatVersion(serverMax) });
        return error;
    }

    private static Error MakeError(ErrorCode code, string messageKey, string detail)
        => new() { Code = code, MessageKey = messageKey, Detail = detail };

    private static string FormatVersion(ProtocolVersion version)
        => FormatUInt(version.Major) + "." + FormatUInt(version.Minor);

    private static string FormatUInt(uint value)
        => value.ToString(CultureInfo.InvariantCulture);
}
