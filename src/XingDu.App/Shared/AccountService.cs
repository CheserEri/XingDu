using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace XingDu.Shared;

public sealed class AccountDeviceInfo
{
    [JsonPropertyName("device_id")] public string DeviceId { get; set; } = "";
    [JsonPropertyName("device_name")] public string DeviceName { get; set; } = "";
    /// <summary>被控端自报的原始设备名（不含云端自定义别名 custom_name）。</summary>
    [JsonPropertyName("reported_name")] public string ReportedName { get; set; } = "";
    [JsonPropertyName("custom_name")] public string CustomName { get; set; } = "";
    [JsonPropertyName("device_code")] public string DeviceCode { get; set; } = "";
    [JsonPropertyName("pin")] public string Pin { get; set; } = "";
    [JsonPropertyName("host_running")] public bool HostRunning { get; set; }
    [JsonPropertyName("platform")] public string Platform { get; set; } = "";
    [JsonPropertyName("updated_at_ms")] public long UpdatedAtMs { get; set; }
    [JsonPropertyName("online")] public bool Online { get; set; }
    [JsonPropertyName("wallpaper_hash")] public string WallpaperHash { get; set; } = "";
    [JsonPropertyName("wallpaper_updated_at_ms")] public long WallpaperUpdatedAtMs { get; set; }
    [JsonPropertyName("machine_id")] public string MachineId { get; set; } = "";
    [JsonPropertyName("lan_port")] public int LanPort { get; set; }
    [JsonPropertyName("wan_ip")] public string WanIp { get; set; } = "";
}

internal sealed class AccountAuthResponse
{
    [JsonPropertyName("ok")] public bool Ok { get; set; }
    [JsonPropertyName("token")] public string Token { get; set; } = "";
    [JsonPropertyName("username")] public string Username { get; set; } = "";
    [JsonPropertyName("expires_at_ms")] public long ExpiresAtMs { get; set; }
}

internal sealed class AccountDeviceListResponse
{
    [JsonPropertyName("ok")] public bool Ok { get; set; }
    [JsonPropertyName("username")] public string Username { get; set; } = "";
    [JsonPropertyName("now_ms")] public long NowMs { get; set; }
    [JsonPropertyName("devices")] public List<AccountDeviceInfo> Devices { get; set; } = new();
}

internal sealed class AccountErrorResponse
{
    [JsonPropertyName("error")] public string Error { get; set; } = "";
    [JsonPropertyName("message")] public string Message { get; set; } = "";
}

public sealed record AccountAuthResult(bool Ok, string Token, string Username, string Error);

public sealed record AccountDevicesResult(bool Ok, List<AccountDeviceInfo> Devices, string Error, bool Unauthorized = false);

public sealed record AccountUdpTicketResult(bool Ok, string Ticket, int UdpPort, string Error);

public sealed class AccountApiClient
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(12) };
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    public static string NormalizeServerUrl(string? raw)
    {
        string url = (raw ?? "").Trim();
        if (string.IsNullOrEmpty(url)) return "https://sanzhisan.xyz/XingDu";
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            url = "https://" + url;
        }
        return url.TrimEnd('/');
    }

    private static string Endpoint(string serverUrl, string action)
        => NormalizeServerUrl(serverUrl) + "/v1/account/" + action;

    public async Task<AccountAuthResult> RegisterAsync(string serverUrl, string username, string password)
    {
        var payload = JsonSerializer.Serialize(new { username, password });
        return await SendAuthAsync(Endpoint(serverUrl, "register"), payload);
    }

    public async Task<AccountAuthResult> LoginAsync(string serverUrl, string username, string password)
    {
        var payload = JsonSerializer.Serialize(new { username, password });
        return await SendAuthAsync(Endpoint(serverUrl, "login"), payload);
    }

    private static async Task<AccountAuthResult> SendAuthAsync(string url, string jsonBody)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(jsonBody, Encoding.UTF8, "application/json")
            };
            using var resp = await Http.SendAsync(req);
            string text = await resp.Content.ReadAsStringAsync();
            if (resp.IsSuccessStatusCode)
            {
                var data = JsonSerializer.Deserialize<AccountAuthResponse>(text, JsonOpts);
                if (data is { Ok: true } && !string.IsNullOrWhiteSpace(data.Token))
                    return new AccountAuthResult(true, data.Token, data.Username, "");
                return new AccountAuthResult(false, "", "", "账户服务返回异常");
            }
            return new AccountAuthResult(false, "", "", ParseError(text, (int)resp.StatusCode));
        }
        catch (Exception ex)
        {
            return new AccountAuthResult(false, "", "", NetworkError(ex));
        }
    }

    public async Task LogoutAsync(string serverUrl, string token)
    {
        if (string.IsNullOrWhiteSpace(token)) return;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, Endpoint(serverUrl, "logout"));
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var _ = await Http.SendAsync(req);
        }
        catch
        {
            // Best-effort only
        }
    }

    public async Task<AccountDevicesResult> ReportDeviceAsync(
        string serverUrl,
        string token,
        string deviceId,
        string deviceName,
        string deviceCode,
        bool hostRunning,
        string wallpaperHash = "",
        string? wallpaperJpegBase64 = null,
        string machineId = "",
        int lanPort = 0)
    {
        try
        {
            var payloadFields = new Dictionary<string, object?>
            {
                ["device_id"] = deviceId,
                ["device_name"] = deviceName,
                ["device_code"] = deviceCode,
                ["host_running"] = hostRunning,
                ["platform"] = "windows"
            };
            if (!string.IsNullOrWhiteSpace(machineId))
                payloadFields["machine_id"] = machineId.Trim();
            if (lanPort > 0 && lanPort <= 65535)
                payloadFields["lan_port"] = lanPort;
            if (!string.IsNullOrWhiteSpace(wallpaperHash))
                payloadFields["wallpaper_hash"] = wallpaperHash.Trim();
            if (!string.IsNullOrWhiteSpace(wallpaperJpegBase64))
                payloadFields["wallpaper_jpeg_base64"] = wallpaperJpegBase64;
            var payload = JsonSerializer.Serialize(payloadFields);
            using var req = new HttpRequestMessage(HttpMethod.Post, Endpoint(serverUrl, "device/report"))
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var resp = await Http.SendAsync(req);
            string text = await resp.Content.ReadAsStringAsync();
            if (resp.IsSuccessStatusCode)
            {
                var data = JsonSerializer.Deserialize<AccountDeviceListResponse>(text, JsonOpts);
                return new AccountDevicesResult(true, data?.Devices ?? new(), "");
            }
            return new AccountDevicesResult(false, new(), ParseError(text, (int)resp.StatusCode), resp.StatusCode == System.Net.HttpStatusCode.Unauthorized);
        }
        catch (Exception ex)
        {
            return new AccountDevicesResult(false, new(), NetworkError(ex));
        }
    }

    /// <summary>通过已认证 HTTPS 申请一次性 UDP 打洞/中继票据（账号令牌不进入 UDP）。</summary>
    public async Task<AccountUdpTicketResult> RequestUdpTicketAsync(string serverUrl, string token, string role)
    {
        try
        {
            var payload = JsonSerializer.Serialize(new Dictionary<string, object?> { ["role"] = role });
            using var req = new HttpRequestMessage(HttpMethod.Post, Endpoint(serverUrl, "udp/ticket"))
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var resp = await Http.SendAsync(req);
            string text = await resp.Content.ReadAsStringAsync();
            if (!resp.IsSuccessStatusCode)
                return new AccountUdpTicketResult(false, "", 0, ParseError(text, (int)resp.StatusCode));
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            string ticket = root.TryGetProperty("ticket", out var tv) && tv.ValueKind == JsonValueKind.String ? tv.GetString() ?? "" : "";
            int port = root.TryGetProperty("udp_port", out var pv) && pv.ValueKind == JsonValueKind.Number ? pv.GetInt32() : 39491;
            if (string.IsNullOrWhiteSpace(ticket) || port <= 0 || port > 65535)
                return new AccountUdpTicketResult(false, "", 0, "账户服务返回异常");
            return new AccountUdpTicketResult(true, ticket, port, "");
        }
        catch (Exception ex)
        {
            return new AccountUdpTicketResult(false, "", 0, NetworkError(ex));
        }
    }

    public async Task<byte[]?> GetDeviceWallpaperAsync(string serverUrl, string token, string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return null;
        try
        {
            string url = Endpoint(serverUrl, "device/wallpaper") + "?device_id=" + Uri.EscapeDataString(deviceId);
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var resp = await Http.SendAsync(req);
            if (!resp.IsSuccessStatusCode) return null;
            byte[] bytes = await resp.Content.ReadAsByteArrayAsync();
            if (bytes.Length < 256 || bytes.Length > 2_500_000) return null;
            return bytes;
        }
        catch
        {
            return null;
        }
    }

    public async Task<AccountDevicesResult> GetDevicesAsync(string serverUrl, string token)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, Endpoint(serverUrl, "devices"));
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var resp = await Http.SendAsync(req);
            string text = await resp.Content.ReadAsStringAsync();
            if (resp.IsSuccessStatusCode)
            {
                var data = JsonSerializer.Deserialize<AccountDeviceListResponse>(text, JsonOpts);
                return new AccountDevicesResult(true, data?.Devices ?? new(), "");
            }
            return new AccountDevicesResult(false, new(), ParseError(text, (int)resp.StatusCode), resp.StatusCode == System.Net.HttpStatusCode.Unauthorized);
        }
        catch (Exception ex)
        {
            return new AccountDevicesResult(false, new(), NetworkError(ex));
        }
    }

    public async Task<AccountDevicesResult> DeleteDeviceAsync(string serverUrl, string token, string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return new AccountDevicesResult(false, new(), "设备标识无效");
        try
        {
            var payload = JsonSerializer.Serialize(new Dictionary<string, object?> { ["device_id"] = deviceId });
            using var req = new HttpRequestMessage(HttpMethod.Post, Endpoint(serverUrl, "device/delete"))
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var resp = await Http.SendAsync(req);
            string text = await resp.Content.ReadAsStringAsync();
            if (resp.IsSuccessStatusCode)
            {
                var data = JsonSerializer.Deserialize<AccountDeviceListResponse>(text, JsonOpts);
                return new AccountDevicesResult(true, data?.Devices ?? new(), "");
            }
            return new AccountDevicesResult(false, new(), ParseError(text, (int)resp.StatusCode), resp.StatusCode == System.Net.HttpStatusCode.Unauthorized);
        }
        catch (Exception ex)
        {
            return new AccountDevicesResult(false, new(), NetworkError(ex));
        }
    }

    /// <summary>设置/清除账号下某台设备的云端自定义别名（空字符串=恢复默认名）。</summary>
    public async Task<AccountDevicesResult> RenameDeviceAsync(string serverUrl, string token, string deviceId, string name)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return new AccountDevicesResult(false, new(), "设备标识无效");
        try
        {
            var payload = JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["device_id"] = deviceId,
                ["name"] = (name ?? "").Trim()
            });
            using var req = new HttpRequestMessage(HttpMethod.Post, Endpoint(serverUrl, "device/rename"))
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var resp = await Http.SendAsync(req);
            string text = await resp.Content.ReadAsStringAsync();
            if (resp.IsSuccessStatusCode)
            {
                var data = JsonSerializer.Deserialize<AccountDeviceListResponse>(text, JsonOpts);
                return new AccountDevicesResult(true, data?.Devices ?? new(), "");
            }
            return new AccountDevicesResult(false, new(), ParseError(text, (int)resp.StatusCode), resp.StatusCode == System.Net.HttpStatusCode.Unauthorized);
        }
        catch (Exception ex)
        {
            return new AccountDevicesResult(false, new(), NetworkError(ex));
        }
    }

    private static string ParseError(string responseText, int statusCode)
    {
        try
        {
            var err = JsonSerializer.Deserialize<AccountErrorResponse>(responseText, JsonOpts);
            if (!string.IsNullOrWhiteSpace(err?.Message)) return err!.Message;
        }
        catch
        {
        }
        return statusCode == 404 ? "账户服务地址不可用（404）" : $"请求失败（HTTP {statusCode}）";
    }

    private static string NetworkError(Exception ex)
    {
        if (ex is TaskCanceledException)
            return "连接账户服务器超时，请检查网络或服务器地址";
        return "无法连接账户服务器：" + ex.Message;
    }
}
