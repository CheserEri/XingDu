using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace XingDu.Client;

using XingDu.Shared;

public static class DeviceCodeFormatter
{
    public static bool IsDeviceCodeLike(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string trimmed = raw.Trim();
        return trimmed.All(c => (c >= '0' && c <= '9') || char.IsWhiteSpace(c));
    }

    public static string FormatInput(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        string trimmed = raw.Trim();
        if (string.IsNullOrEmpty(trimmed)) return "";

        if (trimmed.All(c => (c >= '0' && c <= '9') || char.IsWhiteSpace(c)))
        {
            var digits = trimmed.Where(c => c >= '0' && c <= '9').ToArray();
            if (digits.Length == 0) return "";
            var sb = new StringBuilder(digits.Length + 4);
            for (int i = 0; i < digits.Length; i++)
            {
                if (i > 0 && i % 3 == 0) sb.Append(' ');
                sb.Append(digits[i]);
            }
            return sb.ToString();
        }

        if (raw.Any(char.IsWhiteSpace))
            return new string(raw.Where(c => !char.IsWhiteSpace(c)).ToArray());

        return raw;
    }

    public static (string Text, int CaretIndex) FormatInputWithCursor(
        string raw,
        int caretIndex,
        string? previousFormatted = null
    )
    {
        int clampedCaret = Math.Clamp(caretIndex, 0, raw.Length);
        string workingRaw = raw;
        int workingCaret = clampedCaret;

        if (!string.IsNullOrEmpty(previousFormatted) &&
            IsDeviceCodeLike(previousFormatted) &&
            IsDeviceCodeLike(raw) &&
            raw.Length == previousFormatted.Length - 1 &&
            clampedCaret > 0 &&
            clampedCaret < previousFormatted.Length &&
            previousFormatted[clampedCaret] == ' ')
        {
            string prevDigits = new string(previousFormatted.Where(c => c >= '0' && c <= '9').ToArray());
            string rawDigits = new string(raw.Where(c => c >= '0' && c <= '9').ToArray());
            if (prevDigits == rawDigits)
            {
                workingRaw = raw.Remove(clampedCaret - 1, 1);
                workingCaret = clampedCaret - 1;
            }
        }

        string formatted = FormatInput(workingRaw);
        if (string.IsNullOrEmpty(formatted))
            return ("", 0);

        string prefix = workingRaw[..Math.Min(workingCaret, workingRaw.Length)];
        if (IsDeviceCodeLike(formatted))
        {
            int digitsBefore = prefix.Count(c => c >= '0' && c <= '9');
            if (digitsBefore == 0) return (formatted, 0);
            int seen = 0;
            for (int i = 0; i < formatted.Length; i++)
            {
                if (formatted[i] >= '0' && formatted[i] <= '9')
                {
                    seen++;
                    if (seen == digitsBefore)
                        return (formatted, i + 1);
                }
            }
            return (formatted, formatted.Length);
        }
        else
        {
            int nonSpaceBefore = prefix.Count(c => !char.IsWhiteSpace(c));
            if (nonSpaceBefore == 0) return (formatted, 0);
            int seen = 0;
            for (int i = 0; i < formatted.Length; i++)
            {
                if (!char.IsWhiteSpace(formatted[i]))
                {
                    seen++;
                    if (seen == nonSpaceBefore)
                        return (formatted, i + 1);
                }
            }
            return (formatted, formatted.Length);
        }
    }

    public static string SanitizeForUse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string trimmed = raw.Trim();
        if (trimmed.All(c => (c >= '0' && c <= '9') || char.IsWhiteSpace(c) || c == '-'))
            return new string(trimmed.Where(c => c >= '0' && c <= '9').ToArray());
        return new string(trimmed.Where(c => !char.IsWhiteSpace(c)).ToArray());
    }

    public static string ExtractNineDigitCode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string trimmed = raw.Trim();
        if (!trimmed.All(c => char.IsDigit(c) || c == ' ' || c == '-'))
            return "";
        string digits = new string(trimmed.Where(char.IsDigit).ToArray());
        return digits.Length == 9 ? digits : "";
    }
}

public enum DeviceOnlineState
{
    LanOnline,
    WanOnline,
    Offline
}

public static class DeviceOnlineStateExtensions
{
    public static DeviceOnlineState Parse(string? via, bool online) => via switch
    {
        "lan" => DeviceOnlineState.LanOnline,
        "wan" => DeviceOnlineState.WanOnline,
        _ => online ? DeviceOnlineState.WanOnline : DeviceOnlineState.Offline
    };

    public static string GetLabel(this DeviceOnlineState state) => state switch
    {
        DeviceOnlineState.LanOnline => L10n.T("online.lan"),
        DeviceOnlineState.WanOnline => L10n.T("online.wan"),
        _ => L10n.T("online.offline")
    };

    public static bool IsOnline(this DeviceOnlineState state) => state != DeviceOnlineState.Offline;
}

public sealed class ManagedRemoteDevice : ObservableBase
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = Guid.NewGuid().ToString();

    [JsonPropertyName("alias")]
    public string Alias { get; set; } = "";

    [JsonPropertyName("target")]
    public string Target { get; set; } = "";

    [JsonPropertyName("port")]
    public ushort Port { get; set; } = 39481;

    [JsonPropertyName("savedPassword")]
    public string SavedPassword { get; set; } = "";

    [JsonPropertyName("groupTag")]
    public string GroupTag { get; set; } = "常用";

    [JsonPropertyName("isFavorite")]
    public bool IsFavorite { get; set; }

    [JsonPropertyName("remoteDeviceID")]
    public string RemoteDeviceId { get; set; } = "";

    [JsonPropertyName("deviceCode")]
    public string DeviceCode { get; set; } = "";

    [JsonPropertyName("notes")]
    public string Notes { get; set; } = "";

    [JsonPropertyName("lastConnectedMs")]
    public ulong LastConnectedMs { get; set; }

    [JsonPropertyName("accountDeviceId")]
    public string AccountDeviceId { get; set; } = "";

    /// <summary>用户是否为本机设置了自定义别名；置位后账号同步不再用服务器设备名覆盖本地别名。</summary>
    [JsonPropertyName("aliasCustomized")]
    public bool AliasCustomized { get; set; }

    /// <summary>账号服务器返回的当前生效设备名（云端自定义别名优先，否则为被控端自报名）。</summary>
    [JsonPropertyName("serverDeviceName")]
    public string ServerDeviceName { get; set; } = "";

    /// <summary>被控端自报的原始设备名；「恢复默认名称」回到该名称，并清除云端自定义别名。</summary>
    [JsonPropertyName("reportedDeviceName")]
    public string ReportedDeviceName { get; set; } = "";

    [JsonPropertyName("wallpaperHash")]
    public string WallpaperHash { get; set; } = "";

    [JsonPropertyName("wallpaperPath")]
    public string WallpaperPath { get; set; } = "";

    [JsonIgnore]
    public string CoverVersion => $"{WallpaperHash}|{WallpaperPath}";

    [JsonIgnore]
    public string FormattedTarget
    {
        get
        {
            string clean = Target.Trim();
            if (!string.IsNullOrEmpty(clean) && clean.All(c => (c >= '0' && c <= '9') || c == ' ' || c == '-'))
            {
                string digits = new string(clean.Where(c => c >= '0' && c <= '9').ToArray());
                if (!string.IsNullOrEmpty(digits))
                    return DeviceCodeFormatter.FormatInput(digits);
            }
            if (clean.StartsWith("XingDu://", StringComparison.OrdinalIgnoreCase))
            {
                if (DeviceCode.Length == 9)
                    return L10n.F("book.ticket_with_code", DeviceCodeFormatter.FormatInput(DeviceCode));
                return L10n.T("book.ticket_only");
            }
            return Port == 39481 ? clean : $"{clean}:{Port}";
        }
    }

    /// <summary>是否为账号登录自动同步的设备（账号设备不向用户暴露 9 位设备码）。</summary>
    [JsonIgnore]
    public bool IsAccountDevice => !string.IsNullOrEmpty(AccountDeviceId) || Id.StartsWith("account:", StringComparison.Ordinal);

    /// <summary>界面展示用的设备码/目标文本：账号设备返回空串（隐藏），仅非账号/手动设备显示。</summary>
    [JsonIgnore]
    public string DisplayCode => IsAccountDevice ? "" : FormattedTarget;
}

public sealed class DeviceBookStore : ObservableBase
{
    public static readonly string[] DefaultGroups = { "常用", "办公", "家里", "服务器" };

    public ObservableCollection<ManagedRemoteDevice> Devices { get; } = new();
    private readonly Dictionary<string, DeviceOnlineState> _presenceById = new();

    private readonly string _filePath;
    private readonly string _coverCacheDir;

    public string CoverCacheDir => _coverCacheDir;

    public event Action? DevicesChanged;

    public DeviceBookStore(string? customDir = null)
    {
        string dir = !string.IsNullOrWhiteSpace(customDir)
            ? customDir.Trim()
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "XingDu");
        Directory.CreateDirectory(dir);
        _filePath = Path.Combine(dir, "device_book.json");
        _coverCacheDir = Path.Combine(dir, "device_covers");
        Load();
    }

    public string GetCoverPath(string accountDeviceId, string wallpaperHash)
    {
        string safeId = new((accountDeviceId ?? "").Where(char.IsLetterOrDigit).ToArray());
        if (safeId.Length == 0) safeId = "device";
        string safeHash = new((wallpaperHash ?? "").Where(char.IsLetterOrDigit).ToArray());
        if (safeHash.Length > 24) safeHash = safeHash[..24];
        return Path.Combine(_coverCacheDir, $"{safeId}_{safeHash}.jpg");
    }

    public DeviceOnlineState GetPresence(string deviceId)
        => _presenceById.TryGetValue(deviceId, out var st) ? st : DeviceOnlineState.Offline;

    public void Load()
    {
        if (!File.Exists(_filePath)) return;
        try
        {
            string raw = File.ReadAllText(_filePath);
            var list = JsonSerializer.Deserialize<List<ManagedRemoteDevice>>(raw);
            if (list != null)
            {
                // 旧版 device_book.json 无 serverDeviceName：账号设备当前别名即上次同步的服务器名，迁移为基准名。
                foreach (var d in list)
                {
                    if (d.IsAccountDevice && string.IsNullOrWhiteSpace(d.ServerDeviceName))
                        d.ServerDeviceName = d.Alias ?? "";
                    if (d.IsAccountDevice && string.IsNullOrWhiteSpace(d.ReportedDeviceName))
                        d.ReportedDeviceName = d.ServerDeviceName;
                }
                ReplaceSorted(list);
            }
        }
        catch
        {
        }
    }

    private void Persist()
    {
        var sorted = SortDevices(Devices.ToList());
        ReplaceSorted(sorted);
        try
        {
            string json = JsonSerializer.Serialize(sorted, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(_filePath, json);
        }
        catch
        {
        }
        DevicesChanged?.Invoke();
    }

    private void ReplaceSorted(List<ManagedRemoteDevice> sorted)
    {
        Devices.Clear();
        foreach (var d in sorted)
            Devices.Add(d);
    }

    private static List<ManagedRemoteDevice> SortDevices(List<ManagedRemoteDevice> list)
    {
        return list
            .OrderByDescending(d => d.IsFavorite)
            .ThenByDescending(d => d.LastConnectedMs)
            .ThenBy(d => d.Alias, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public void SyncFromTrustedPeers(IReadOnlyList<TrustedPeerModel> trusted)
    {
        bool changed = false;
        var list = Devices.ToList();

        foreach (var tp in trusted)
        {
            string normCode = new string(tp.DeviceCode.Where(char.IsDigit).ToArray());
            var existing = list.FirstOrDefault(d =>
                (!string.IsNullOrEmpty(tp.DeviceId) && d.RemoteDeviceId == tp.DeviceId) ||
                (normCode.Length == 9 && d.DeviceCode == normCode) ||
                (!string.IsNullOrEmpty(tp.LastTicket) && d.Target == tp.LastTicket));

            if (existing != null)
            {
                if (string.IsNullOrEmpty(existing.RemoteDeviceId) && !string.IsNullOrEmpty(tp.DeviceId))
                {
                    existing.RemoteDeviceId = tp.DeviceId;
                    changed = true;
                }
                if (string.IsNullOrEmpty(existing.DeviceCode) && normCode.Length == 9)
                {
                    existing.DeviceCode = normCode;
                    changed = true;
                }
            }
            else
            {
                string target = normCode.Length == 9 ? normCode : tp.LastTicket;
                if (string.IsNullOrEmpty(target)) continue;

                list.Add(new ManagedRemoteDevice
                {
                    Id = Guid.NewGuid().ToString(),
                    Alias = string.IsNullOrWhiteSpace(tp.DeviceName) ? L10n.T("book.default_pc") : tp.DeviceName,
                    Target = target,
                    Port = 39481,
                    SavedPassword = "",
                    GroupTag = "常用",
                    IsFavorite = false,
                    RemoteDeviceId = tp.DeviceId,
                    DeviceCode = normCode,
                    Notes = "",
                    LastConnectedMs = tp.LastConnectedMs
                });
                changed = true;
            }
        }

        if (changed)
        {
            ReplaceSorted(list);
            Persist();
        }
    }

    /// <summary>
    /// 合并同一账户下服务器返回的设备列表：自动新增/更新设备码、访问密码与在线状态，
    /// 并移除已从该账户解绑的旧设备。selfDeviceId 为本机设备标识，不加入本机设备簿。
    /// </summary>
    public void SyncAccountDevices(IReadOnlyList<AccountDeviceInfo> devices, string selfDeviceId, string? selfMachineId = null)
    {
        var list = Devices.ToList();
        bool changed = false;
        bool presenceChanged = false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string selfMachine = (selfMachineId ?? "").Trim();

        foreach (var info in devices)
        {
            if (string.IsNullOrWhiteSpace(info.DeviceId)) continue;
            if (!string.IsNullOrEmpty(selfDeviceId) && info.DeviceId == selfDeviceId) continue;
            if (!string.IsNullOrEmpty(selfMachine) && !string.IsNullOrWhiteSpace(info.MachineId) &&
                string.Equals(info.MachineId.Trim(), selfMachine, StringComparison.OrdinalIgnoreCase))
                continue;
            string code = new string((info.DeviceCode ?? "").Where(char.IsDigit).ToArray());
            if (code.Length == 0) continue;
            seen.Add(info.DeviceId);

            var existing = list.FirstOrDefault(d =>
                d.AccountDeviceId == info.DeviceId ||
                (!string.IsNullOrEmpty(d.RemoteDeviceId) && d.RemoteDeviceId == info.DeviceId) ||
                (!string.IsNullOrEmpty(d.DeviceCode) && d.DeviceCode == code));

            if (existing != null)
            {
                if (existing.AccountDeviceId != info.DeviceId) { existing.AccountDeviceId = info.DeviceId; changed = true; }
                string serverName = (info.DeviceName ?? "").Trim();
                if (existing.ServerDeviceName != serverName) { existing.ServerDeviceName = serverName; changed = true; }
                string reportedName = (info.ReportedName ?? "").Trim();
                if (reportedName.Length > 0 && existing.ReportedDeviceName != reportedName)
                {
                    existing.ReportedDeviceName = reportedName;
                    changed = true;
                }
                if (existing.AliasCustomized)
                {
                    // 保留用户自定义别名；仅当别名为空时回退到服务器名并清除自定义标记
                    if (string.IsNullOrWhiteSpace(existing.Alias))
                    {
                        existing.Alias = serverName.Length > 0 ? serverName : L10n.T("account.device_default");
                        existing.AliasCustomized = false;
                        changed = true;
                    }
                }
                else
                {
                    string alias = serverName.Length > 0 ? serverName : existing.Alias;
                    if (existing.Alias != alias) { existing.Alias = alias; changed = true; }
                }
                if (existing.Target != code) { existing.Target = code; changed = true; }
                if (existing.DeviceCode != code) { existing.DeviceCode = code; changed = true; }
                if (existing.Port != 39481) { existing.Port = 39481; changed = true; }
                if (existing.RemoteDeviceId != info.DeviceId) { existing.RemoteDeviceId = info.DeviceId; changed = true; }
                if (!string.IsNullOrEmpty(info.Pin) && existing.SavedPassword != info.Pin)
                {
                    existing.SavedPassword = info.Pin;
                    changed = true;
                }
                if (!string.IsNullOrWhiteSpace(info.WallpaperHash))
                {
                    if (existing.WallpaperHash != info.WallpaperHash)
                    {
                        existing.WallpaperHash = info.WallpaperHash;
                        changed = true;
                    }
                    string cachedCover = GetCoverPath(info.DeviceId, info.WallpaperHash);
                    if (File.Exists(cachedCover) && existing.WallpaperPath != cachedCover)
                    {
                        existing.WallpaperPath = cachedCover;
                        changed = true;
                    }
                }
                var desired = info.Online ? DeviceOnlineState.WanOnline : DeviceOnlineState.Offline;
                if (GetPresence(existing.Id) != desired)
                {
                    _presenceById[existing.Id] = desired;
                    presenceChanged = true;
                }
            }
            else
            {
                string createdServerName = (info.DeviceName ?? "").Trim();
                var created = new ManagedRemoteDevice
                {
                    Id = $"account:{info.DeviceId}",
                    Alias = createdServerName.Length > 0 ? createdServerName : L10n.T("account.device_default"),
                    Target = code,
                    Port = 39481,
                    SavedPassword = info.Pin ?? "",
                    GroupTag = L10n.T("account.device_group"),
                    IsFavorite = false,
                    RemoteDeviceId = info.DeviceId,
                    DeviceCode = code,
                    AccountDeviceId = info.DeviceId,
                    ServerDeviceName = createdServerName,
                    ReportedDeviceName = (info.ReportedName ?? "").Trim(),
                    AliasCustomized = false,
                    WallpaperHash = info.WallpaperHash ?? ""
                };
                if (!string.IsNullOrWhiteSpace(info.WallpaperHash))
                {
                    string cachedCover = GetCoverPath(info.DeviceId, info.WallpaperHash);
                    if (File.Exists(cachedCover))
                        created.WallpaperPath = cachedCover;
                }
                list.Add(created);
                _presenceById[created.Id] = info.Online ? DeviceOnlineState.WanOnline : DeviceOnlineState.Offline;
                changed = true;
                presenceChanged = true;
            }
        }

        // 移除已不在账户中的账号设备
        int removed = list.RemoveAll(d =>
            !string.IsNullOrEmpty(d.AccountDeviceId) && !seen.Contains(d.AccountDeviceId));
        if (removed > 0) changed = true;

        if (changed)
        {
            ReplaceSorted(SortDevices(list));
            Persist();
        }
        else if (presenceChanged)
            DevicesChanged?.Invoke();
    }

    public void UpdateAccountDeviceWallpaper(string accountDeviceId, string wallpaperHash, string? localCoverPath)
    {
        if (string.IsNullOrWhiteSpace(accountDeviceId)) return;
        var list = Devices.ToList();
        var dev = list.FirstOrDefault(d => d.AccountDeviceId == accountDeviceId);
        if (dev == null) return;
        bool changed = false;
        if (!string.IsNullOrWhiteSpace(wallpaperHash) && dev.WallpaperHash != wallpaperHash)
        {
            dev.WallpaperHash = wallpaperHash;
            changed = true;
        }
        string path = localCoverPath ?? "";
        if (dev.WallpaperPath != path && (string.IsNullOrEmpty(path) || File.Exists(path)))
        {
            dev.WallpaperPath = path;
            changed = true;
        }
        if (changed)
            Persist();
    }

    public void ClearAccountDevices()
    {
        var list = Devices.ToList();
        int removed = list.RemoveAll(d => !string.IsNullOrEmpty(d.AccountDeviceId));
        if (removed > 0)
            Persist();
    }

    /// <summary>
    /// 应用编辑框输入的别名：非账号设备沿用原逻辑（空别名保留原名）；
    /// 账号设备留空或填回服务器原名视为恢复默认，否则记录为本地自定义别名。
    /// </summary>
    private static void ApplyAliasInput(ManagedRemoteDevice device, string? alias)
    {
        string trimmed = (alias ?? "").Trim();
        if (!device.IsAccountDevice)
        {
            if (trimmed.Length > 0)
                device.Alias = trimmed;
            return;
        }
        string serverName = (device.ReportedDeviceName ?? "").Trim();
        if (serverName.Length == 0) serverName = (device.ServerDeviceName ?? "").Trim();
        string defaultName = serverName.Length > 0 ? serverName : L10n.T("account.device_default");
        if (trimmed.Length == 0 || string.Equals(trimmed, defaultName, StringComparison.Ordinal))
        {
            device.Alias = defaultName;
            device.AliasCustomized = false;
        }
        else
        {
            device.Alias = trimmed;
            device.AliasCustomized = true;
        }
    }

    public ManagedRemoteDevice AddOrUpdateDevice(
        string? id = null,
        string alias = "",
        string target = "",
        ushort port = 39481,
        string savedPassword = "",
        string groupTag = "常用",
        bool isFavorite = false,
        string notes = ""
    )
    {
        string cleanTarget = DeviceCodeFormatter.SanitizeForUse(target);
        string normDigits = DeviceCodeFormatter.ExtractNineDigitCode(cleanTarget);
        var list = Devices.ToList();

        if (!string.IsNullOrEmpty(id))
        {
            var byId = list.FirstOrDefault(d => d.Id == id);
            if (byId != null)
            {
                ApplyAliasInput(byId, alias);
                byId.Target = cleanTarget;
                byId.Port = port;
                byId.SavedPassword = savedPassword;
                byId.GroupTag = L10n.CanonicalGroupTag(groupTag);
                byId.IsFavorite = isFavorite;
                byId.Notes = notes;
                if (!string.IsNullOrEmpty(normDigits))
                    byId.DeviceCode = normDigits;
                ReplaceSorted(list);
                Persist();
                return byId;
            }
        }

        var byTarget = list.FirstOrDefault(d =>
            DeviceCodeFormatter.SanitizeForUse(d.Target) == cleanTarget ||
            (!string.IsNullOrEmpty(normDigits) && d.DeviceCode == normDigits));

        if (byTarget != null)
        {
            ApplyAliasInput(byTarget, alias);
            byTarget.Target = cleanTarget;
            byTarget.Port = port;
            if (!string.IsNullOrEmpty(savedPassword))
                byTarget.SavedPassword = savedPassword;
            if (!string.IsNullOrWhiteSpace(groupTag))
                byTarget.GroupTag = L10n.CanonicalGroupTag(groupTag);
            byTarget.IsFavorite = isFavorite;
            byTarget.Notes = notes;
            ReplaceSorted(list);
            Persist();
            return byTarget;
        }

        string finalAlias = string.IsNullOrWhiteSpace(alias)
            ? (string.IsNullOrEmpty(normDigits) ? cleanTarget : L10n.F("book.default_device", normDigits[^4..]))
            : alias.Trim();

        var created = new ManagedRemoteDevice
        {
            Id = Guid.NewGuid().ToString(),
            Alias = finalAlias,
            Target = cleanTarget,
            Port = port,
            SavedPassword = savedPassword,
            GroupTag = L10n.CanonicalGroupTag(groupTag),
            IsFavorite = isFavorite,
            RemoteDeviceId = "",
            DeviceCode = normDigits,
            Notes = notes,
            LastConnectedMs = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        };
        list.Add(created);
        ReplaceSorted(list);
        Persist();
        return created;
    }

    public ManagedRemoteDevice RecordConnectedHost(
        string? existingId,
        string remoteName,
        string remoteDeviceId,
        string target,
        ushort port,
        string passwordUsed
    )
    {
        ulong nowMs = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        string cleanTarget = DeviceCodeFormatter.SanitizeForUse(target);
        string normCode = DeviceCodeFormatter.ExtractNineDigitCode(cleanTarget);
        var list = Devices.ToList();

        var match = list.FirstOrDefault(d =>
            (!string.IsNullOrEmpty(existingId) && d.Id == existingId) ||
            (!string.IsNullOrEmpty(remoteDeviceId) && d.RemoteDeviceId == remoteDeviceId) ||
            (!string.IsNullOrEmpty(normCode) && d.DeviceCode == normCode) ||
            DeviceCodeFormatter.SanitizeForUse(d.Target) == cleanTarget);

        if (match != null)
        {
            match.Target = cleanTarget;
            if (!string.IsNullOrEmpty(remoteDeviceId))
                match.RemoteDeviceId = remoteDeviceId;
            if (!string.IsNullOrEmpty(normCode))
                match.DeviceCode = normCode;
            if (!string.IsNullOrEmpty(passwordUsed))
                match.SavedPassword = passwordUsed;
            if (!match.AliasCustomized &&
                (match.Alias == match.Target ||
                 match.Alias.StartsWith("远程设备 (", StringComparison.Ordinal) ||
                 match.Alias.StartsWith("遠端裝置 (", StringComparison.Ordinal) ||
                 match.Alias.StartsWith("Remote Device (", StringComparison.Ordinal) ||
                 match.Alias.StartsWith("Mac (", StringComparison.Ordinal) ||
                 match.Alias.StartsWith("XingDu://", StringComparison.OrdinalIgnoreCase)) &&
                !string.IsNullOrWhiteSpace(remoteName))
            {
                match.Alias = remoteName;
            }
            match.LastConnectedMs = nowMs;
            ReplaceSorted(list);
            Persist();
            return match;
        }

        var created = new ManagedRemoteDevice
        {
            Id = existingId ?? Guid.NewGuid().ToString(),
            Alias = string.IsNullOrWhiteSpace(remoteName) ? cleanTarget : remoteName,
            Target = cleanTarget,
            Port = port,
            SavedPassword = passwordUsed,
            GroupTag = "常用",
            IsFavorite = false,
            RemoteDeviceId = remoteDeviceId,
            DeviceCode = normCode,
            Notes = "",
            LastConnectedMs = nowMs
        };
        list.Add(created);
        ReplaceSorted(list);
        Persist();
        return created;
    }

    public void ToggleFavorite(string id)
    {
        var list = Devices.ToList();
        var item = list.FirstOrDefault(d => d.Id == id);
        if (item == null) return;
        item.IsFavorite = !item.IsFavorite;
        ReplaceSorted(list);
        Persist();
    }

    public void RemoveDevice(string id)
    {
        var list = Devices.Where(d => d.Id != id).ToList();
        _presenceById.Remove(id);
        ReplaceSorted(list);
        Persist();
    }

    public ManagedRemoteDevice? FindMatchingDevice(string? rawTarget)
    {
        string clean = DeviceCodeFormatter.SanitizeForUse(rawTarget);
        if (string.IsNullOrEmpty(clean)) return null;
        string norm = DeviceCodeFormatter.ExtractNineDigitCode(clean);
        return Devices.FirstOrDefault(d =>
            DeviceCodeFormatter.SanitizeForUse(d.Target) == clean ||
            (!string.IsNullOrEmpty(norm) && d.DeviceCode == norm));
    }

    public void ApplyProbeResults(IReadOnlyList<DeviceProbeResultModel> results)
    {
        bool anyApplied = false;
        foreach (var r in results)
        {
            // 账号设备在线状态以账号 sync（online/hostRunning）为准，LAN/探测结果不得将其置灰
            if (Devices.Any(d => d.Id == r.Id && d.IsAccountDevice)) continue;
            _presenceById[r.Id] = DeviceOnlineStateExtensions.Parse(r.Via, r.Online);
            anyApplied = true;
        }
        if (anyApplied)
            DevicesChanged?.Invoke();
    }
}
