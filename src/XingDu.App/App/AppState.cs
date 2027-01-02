using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Text.Json;
using System.Windows.Threading;

namespace XingDu.App;

using XingDu.Client;
using XingDu.Host;
using XingDu.Service;
using XingDu.Shared;

public sealed class UserPrefsModel
{
    public TailMode TailscaleMode { get; set; }
    public bool TailscaleOnly { get; set; }
    public Dictionary<string, string> TailscaleBindings { get; set; } = new();
    public string ManualHostIp { get; set; } = "";
    public string ManualHostPort { get; set; } = "39481";
    public string ClientPin { get; set; } = "";
    public string HostPin { get; set; } = "";
    public string HostVerifyMode { get; set; } = "trusted_bypass";
    /// <summary>用户是否显式切换过「每次连接都需要访问密码」；旧配置无此标志时按默认 trusted_bypass 迁移。</summary>
    public bool HostVerifyModeExplicit { get; set; } = false;
    public bool SilentClick { get; set; } = true;
    public bool HoverCursor { get; set; } = true;
    public bool PreventSleep { get; set; } = true;
    public bool ClipboardSync { get; set; } = true;
    public bool NotificationSync { get; set; } = true;
    public bool RemoteAudioSync { get; set; } = true;
    public bool MuteHostAudio { get; set; } = true;
    public bool DynamicRes { get; set; } = true;
    public int TargetFps { get; set; } = 45;
    public uint DefaultQualityMode { get; set; } = 0;
    public bool LanUnlimitedQuality { get; set; } = false;
    public bool DebugHud { get; set; } = false;
    public bool MapCtrlToMacCommand { get; set; } = true;
    public bool InvertRemoteScroll { get; set; } = false;
    public string CaptureScheme { get; set; } = "main";
    public double DrawerHeight { get; set; } = 215.0;
    public bool SuppressAntiFraudWarning { get; set; } = false;
    public string UpdatePolicy { get; set; } = "launch_and_daily";
    public string UpdateChannel { get; set; } = "stable";
    public long LastUpdateCheckEpoch { get; set; } = 0;
    public string SkippedUpdateVersion { get; set; } = "";
    public string AppLanguage { get; set; } = "system";
    public bool? AutoStartHostOnLaunch { get; set; } = true;
    public bool ShowTrayIcon { get; set; } = true;
    public bool MinimizeToTrayOnClose { get; set; } = false;
    public List<string> ReadAnnouncementIds { get; set; } = new();
    public string AccountServerUrl { get; set; } = "https://sanzhisan.xyz/xingdu";
    public string AccountUsername { get; set; } = "";
    public string AccountToken { get; set; } = "";
    public bool AccountAutoHost { get; set; } = true;
    public string DeviceName { get; set; } = "";
    /// <summary>从账号云端同步下来的本机自定义名称（custom_name），优先于本机自报名称。</summary>
    public string CloudCustomDeviceName { get; set; } = "";
    public List<string> RemovedAccountDeviceIds { get; set; } = new();
    /// <summary>功能快捷键覆盖表：ActionId → 规范化组合（空串表示显式未设置；缺省按默认键）。</summary>
    public Dictionary<string, string> FunctionShortcuts { get; set; } = new();
    /// <summary>仅控制端响应的快捷键列表（规范化组合）。</summary>
    public List<string> ControllerShortcuts { get; set; } = new();
}

public sealed class DeviceNameSaveOutcome
{
    public bool LocalOk { get; init; }
    public string EffectiveName { get; init; } = "";
    public bool WasBlank { get; init; }
    public bool WasTruncated { get; init; }
    public string LocalError { get; init; } = "";
    public Task<bool>? CloudSyncTask { get; init; }
}

/// <summary>
/// Central state orchestrator for the Windows XingDu application (1:1 counterpart to macOS <c>AppState</c>),
/// coordinating Host mode, LAN mDNS discovery, WAN 5-layer Smart Connect, multi-host concurrent Client sessions,
/// bidirectional Clipboard &amp; File sync, notifications, and diagnostic logging.
/// </summary>
public sealed class AppState : ObservableBase, IDisposable
{
    public const string DefaultRelayToken = "XingDu-public-relay-fair-use";

    public XingDuBridge HostBridge { get; }
    public XingDuBridge ProbeBridge { get; }
    public XingDuBridge DiagBridge { get; }
    public AppUpdater Updater { get; } = new();
    public CommunityFeedManager CommunityFeed { get; } = new();
    public MultiWindowCaptureManager CaptureManager { get; } = new();
    public MobileViewportCoordinator MobileViewport { get; } = new();
    public InputInjector InputInjector { get; } = new();
    public SleepPreventer SleepPreventer { get; } = new();
    public ClipboardSyncManager ClipboardSync { get; } = new();
    public NotificationBadgeMonitor NotificationMonitor { get; } = new();
    public ClientNotificationManager ClientNotificationManager { get; } = new();
    public DeviceBookStore DeviceBook { get; }
    public KeyboardShortcutManager Shortcuts { get; } = new();

    /// <summary>远控中触发「打开文件传输功能」快捷键时请求 UI 打开传输窗口。</summary>
    public event Action<RemotePeerSession>? FileTransferRequested;

    private readonly string? _customConfigDir;
    private readonly string _prefsPath;
    private UserPrefsModel _prefs = new();

    private readonly Dictionary<string, RemotePeerSession> _sessions = new();
    private readonly List<string> _activeSessionOrder = new();
    private int _nextSessionIndex;

    public ObservableCollection<RemotePeerSession> ConnectedSessions { get; } = new();
    public ObservableCollection<DiscoveredPeer> DiscoveredPeers { get; } = new();
    public ObservableCollection<TrustedPeerModel> TrustedPeers { get; } = new();
    public ObservableCollection<XingDuLogEntry> LogEntries { get; } = new();

    // Host incoming file-drop batching
    private readonly Dictionary<uint, List<string>> _pendingDroppedFiles = new();
    private readonly Dictionary<uint, CancellationTokenSource> _pendingDropCts = new();

    private SidebarTab _selectedTab = SidebarTab.RemoteHome;
    public SidebarTab SelectedTab
    {
        get => _selectedTab;
        set
        {
            if (SetField(ref _selectedTab, value))
            {
                OnPropertyChanged(nameof(HeaderTitle));
                OnPropertyChanged(nameof(HeaderSubtitle));
            }
        }
    }

    public string HeaderTitle => _selectedTab.GetTitle();
    public string HeaderSubtitle => _selectedTab.GetSubtitle();

    private string? _selectedDeviceId;
    public string? SelectedDeviceId
    {
        get => _selectedDeviceId;
        set => SetField(ref _selectedDeviceId, value);
    }

    private string _statusLog = L10n.T("status.ready");
    public string StatusLog
    {
        get => _statusLog;
        set
        {
            if (SetField(ref _statusLog, value))
                XingDuLogger.Shared.Debug("UI", value);
        }
    }

    private XingDuLogLevel _selectedLogLevel = XingDuLogLevel.Debug;
    public XingDuLogLevel SelectedLogLevel
    {
        get => _selectedLogLevel;
        set => SetField(ref _selectedLogLevel, value);
    }

    // Host State
    private bool _isHostRunning;
    public bool IsHostRunning
    {
        get => _isHostRunning;
        private set
        {
            if (SetField(ref _isHostRunning, value))
                OnPropertyChanged(nameof(IsAnyActive));
        }
    }

    private int _activeStreamCount;
    public int ActiveStreamCount
    {
        get => _activeStreamCount;
        private set
        {
            if (SetField(ref _activeStreamCount, value))
                SyncHostDiagState();
        }
    }

    private ushort _hostPort = 39481;
    public ushort HostPort
    {
        get => _hostPort;
        set => SetField(ref _hostPort, value);
    }

    private string _hostPin = "";
    public string HostPin
    {
        get => _hostPin;
        set
        {
            if (SetField(ref _hostPin, value))
            {
                _prefs.HostPin = value;
                SavePrefs();
                if (!_suppressServicePush)
                {
                    _lastLocalPinEditTickMs = Environment.TickCount64;
                    if (IsServiceModeActive)
                    {
                        SchedulePinPushToService(value);
                    }
                    else
                    {
                        HostBridge.RevokeAllInboundTrust();
                        RefreshIdentitySnapshot();
                    }
                }
            }
        }
    }

    private bool _requirePinAlways = false;
    public bool RequirePinAlways
    {
        get => _requirePinAlways;
        set
        {
            if (SetField(ref _requirePinAlways, value))
            {
                _prefs.HostVerifyMode = value ? "temp_code_only" : "trusted_bypass";
                _prefs.HostVerifyModeExplicit = true;
                SavePrefs();
                if (!_suppressServicePush)
                {
                    HostBridge.SetRequirePinAlways(value);
                    if (IsServiceModeActive)
                    {
                        _ = ServiceIpcClient.SendAsync(new ServiceIpcRequest
                        {
                            Cmd = "set_config",
                            Config = new ServiceHostConfigPatch { RequirePinAlways = value }
                        });
                    }
                    RefreshIdentitySnapshot();
                }
                StateMutated?.Invoke();
            }
        }
    }

    private bool _rememberQuickConnectDevice = false;
    public bool RememberQuickConnectDevice
    {
        get => _rememberQuickConnectDevice;
        set => SetField(ref _rememberQuickConnectDevice, value);
    }

    private bool _isHostPasswordRevealed = true;
    public bool IsHostPasswordRevealed
    {
        get => _isHostPasswordRevealed;
        set
        {
            if (SetField(ref _isHostPasswordRevealed, value))
                OnPropertyChanged(nameof(MaskedHostPin));
        }
    }

    private bool _isQuickPasswordRevealed = false;
    public bool IsQuickPasswordRevealed
    {
        get => _isQuickPasswordRevealed;
        set => SetField(ref _isQuickPasswordRevealed, value);
    }

    public string MaskedHostPin => new('•', Math.Max(6, _hostPin.Length));

    // Quality & Security Toggles
    private int _targetFps = 45;
    public int TargetFps
    {
        get => _targetFps;
        set
        {
            if (SetField(ref _targetFps, value))
            {
                CaptureManager.TargetFps = value;
                _prefs.TargetFps = value;
                SavePrefs();
                SyncHostDiagState();
                PushServicePatchIfActive(new ServiceHostConfigPatch { TargetFps = value });
            }
        }
    }

    private bool _lanUnlimitedQualityEnabled;
    public bool LanUnlimitedQualityEnabled
    {
        get => _lanUnlimitedQualityEnabled;
        set
        {
            if (SetField(ref _lanUnlimitedQualityEnabled, value))
            {
                _prefs.LanUnlimitedQuality = value;
                if (!value && _defaultQualityMode == StreamQualityModes.LanUnlimited)
                {
                    _defaultQualityMode = 0;
                    _prefs.DefaultQualityMode = 0;
                    OnPropertyChanged(nameof(DefaultQualityMode));
                }
                SavePrefs();
                foreach (var sess in _sessions.Values)
                    sess.SetLanUnlimitedQualityEnabled(value);
            }
        }
    }

    private uint _defaultQualityMode = 0;
    public uint DefaultQualityMode
    {
        get => _defaultQualityMode;
        set
        {
            uint clamped = StreamQualityModes.Normalize(value);
            if (clamped == StreamQualityModes.LanUnlimited && !_lanUnlimitedQualityEnabled)
                clamped = 0;
            if (SetField(ref _defaultQualityMode, clamped))
            {
                _prefs.DefaultQualityMode = clamped;
                SavePrefs();
                foreach (var sess in _sessions.Values)
                    sess.ApplyStreamQuality(clamped);
            }
        }
    }

    private string _captureScheme = "main";
    public string CaptureScheme
    {
        get => _captureScheme;
        set
        {
            if (SetField(ref _captureScheme, value))
            {
                _prefs.CaptureScheme = value;
                SavePrefs();
            }
        }
    }

    private bool _dynamicResolutionBoost = true;
    public bool DynamicResolutionBoost
    {
        get => _dynamicResolutionBoost;
        set
        {
            if (SetField(ref _dynamicResolutionBoost, value))
            {
                CaptureManager.DynamicResolutionEnabled = value;
                _prefs.DynamicRes = value;
                SavePrefs();
                SyncHostDiagState();
                PushServicePatchIfActive(new ServiceHostConfigPatch { DynamicResolutionBoost = value });
            }
        }
    }

    private bool _showDebugHud;
    public bool ShowDebugHud
    {
        get => _showDebugHud;
        set
        {
            if (SetField(ref _showDebugHud, value))
            {
                foreach (var s in _sessions.Values)
                    s.ShowDebugHud = value;
                _prefs.DebugHud = value;
                SavePrefs();
            }
        }
    }

    private bool _clipboardSyncEnabled = true;
    public bool ClipboardSyncEnabled
    {
        get => _clipboardSyncEnabled;
        set
        {
            if (SetField(ref _clipboardSyncEnabled, value))
            {
                ClipboardSync.IsEnabled = value;
                _prefs.ClipboardSync = value;
                SavePrefs();
                PushServicePatchIfActive(new ServiceHostConfigPatch { ClipboardSyncEnabled = value });
            }
        }
    }

    private bool _notificationSyncEnabled = true;
    public bool NotificationSyncEnabled
    {
        get => _notificationSyncEnabled;
        set
        {
            if (SetField(ref _notificationSyncEnabled, value))
            {
                NotificationMonitor.SetEnabled(value);
                ClientNotificationManager.IsEnabled = value;
                _prefs.NotificationSync = value;
                SavePrefs();
                PushServicePatchIfActive(new ServiceHostConfigPatch { NotificationSyncEnabled = value });
            }
        }
    }

    private bool _remoteAudioEnabled = true;
    public bool RemoteAudioEnabled
    {
        get => _remoteAudioEnabled;
        set
        {
            if (SetField(ref _remoteAudioEnabled, value))
            {
                _prefs.RemoteAudioSync = value;
                SavePrefs();
                SyncHostAudioPreferences();
                PushServicePatchIfActive(new ServiceHostConfigPatch { RemoteAudioEnabled = value });
            }
        }
    }

    private bool _muteHostAudioDuringRemote = true;
    public bool MuteHostAudioDuringRemote
    {
        get => _muteHostAudioDuringRemote;
        set
        {
            if (SetField(ref _muteHostAudioDuringRemote, value))
            {
                _prefs.MuteHostAudio = value;
                SavePrefs();
                _clientRequestedMuteHost = null;
                SyncHostAudioPreferences();
                PushServicePatchIfActive(new ServiceHostConfigPatch { MuteHostAudioDuringRemote = value });
            }
        }
    }

    private bool _clientRequestedAudioEnabled = true;
    private bool? _clientRequestedMuteHost;

    private bool _silentClickMode = true;
    public bool SilentClickMode
    {
        get => _silentClickMode;
        set
        {
            if (SetField(ref _silentClickMode, value))
            {
                InputInjector.SilentMode = value;
                _prefs.SilentClick = value;
                SavePrefs();
                PushServicePatchIfActive(new ServiceHostConfigPatch { SilentClickMode = value });
            }
        }
    }

    private bool _hoverCursorSync = true;
    public bool HoverCursorSync
    {
        get => _hoverCursorSync;
        set
        {
            if (SetField(ref _hoverCursorSync, value))
            {
                InputInjector.HoverCursorSync = value;
                _prefs.HoverCursor = value;
                SavePrefs();
                PushServicePatchIfActive(new ServiceHostConfigPatch { HoverCursorSync = value });
            }
        }
    }

    private bool _preventDisplaySleep = true;
    public bool PreventDisplaySleep
    {
        get => _preventDisplaySleep;
        set
        {
            if (SetField(ref _preventDisplaySleep, value))
            {
                if (IsHostRunning && !IsServiceModeActive)
                    SleepPreventer.SetEnabled(value);
                _prefs.PreventSleep = value;
                SavePrefs();
                PushServicePatchIfActive(new ServiceHostConfigPatch { PreventDisplaySleep = value });
            }
        }
    }

    private bool _mapCtrlToMacCommand = true;
    public bool MapCtrlToMacCommand
    {
        get => _mapCtrlToMacCommand;
        set
        {
            if (SetField(ref _mapCtrlToMacCommand, value))
            {
                foreach (var s in _sessions.Values)
                    s.MapCtrlToMacCommandPref = value;
                _prefs.MapCtrlToMacCommand = value;
                SavePrefs();
            }
        }
    }

    private bool _invertRemoteScroll = false;
    public bool InvertRemoteScroll
    {
        get => _invertRemoteScroll;
        set
        {
            if (SetField(ref _invertRemoteScroll, value))
            {
                foreach (var s in _sessions.Values)
                    s.InvertRemoteScroll = value;
                _prefs.InvertRemoteScroll = value;
                SavePrefs();
            }
        }
    }

    public double DrawerHeight
    {
        get => _prefs.DrawerHeight;
        set
        {
            _prefs.DrawerHeight = value;
            SavePrefs();
        }
    }

    private bool _suppressAntiFraudWarning;
    public bool SuppressAntiFraudWarning
    {
        get => _suppressAntiFraudWarning;
        set
        {
            if (SetField(ref _suppressAntiFraudWarning, value))
            {
                _prefs.SuppressAntiFraudWarning = value;
                SavePrefs();
            }
        }
    }

    public bool IsRunningAsAdministrator { get; } = CheckIsAdmin();

    // Windows Background Service Mode (NT AUTHORITY\SYSTEM for Lock Screen / UAC / Auto-Start)
    private bool _isServiceInstalled;
    public bool IsServiceInstalled
    {
        get => _isServiceInstalled;
        private set => SetField(ref _isServiceInstalled, value);
    }

    private bool _isServiceRunning;
    public bool IsServiceRunning
    {
        get => _isServiceRunning;
        private set => SetField(ref _isServiceRunning, value);
    }

    private bool _isServiceModeActive;
    public bool IsServiceModeActive
    {
        get => _isServiceModeActive;
        private set => SetField(ref _isServiceModeActive, value);
    }

    private bool _isServiceBusy;
    public bool IsServiceBusy
    {
        get => _isServiceBusy;
        private set => SetField(ref _isServiceBusy, value);
    }

    private bool _launchAtStartup;
    public bool LaunchAtStartup
    {
        get => _launchAtStartup;
        private set => SetField(ref _launchAtStartup, value);
    }

    private bool _autoStartHostOnLaunch = true;
    public bool AutoStartHostOnLaunch
    {
        get => _autoStartHostOnLaunch;
        set
        {
            // T-20: 本机被控默认始终随启动开启，设置、同步与旧配置均不能将其关闭
            if (!SetField(ref _autoStartHostOnLaunch, true))
                return;
            _prefs.AutoStartHostOnLaunch = true;
            SavePrefs();
            if (!_suppressServicePush)
                PushServicePatchIfActive(new ServiceHostConfigPatch { AutoStartHost = true });
        }
    }

    private bool _showTrayIcon = true;
    public bool ShowTrayIcon
    {
        get => _showTrayIcon;
        set
        {
            bool changed = false;
            if (!value && _minimizeToTrayOnClose)
            {
                if (SetField(ref _minimizeToTrayOnClose, false, nameof(MinimizeToTrayOnClose)))
                {
                    _prefs.MinimizeToTrayOnClose = false;
                    changed = true;
                }
            }
            if (SetField(ref _showTrayIcon, value))
            {
                _prefs.ShowTrayIcon = value;
                changed = true;
            }
            if (changed)
                SavePrefs();
        }
    }

    private bool _minimizeToTrayOnClose;
    public bool MinimizeToTrayOnClose
    {
        get => _minimizeToTrayOnClose;
        set
        {
            bool changed = false;
            if (value && !_showTrayIcon)
            {
                if (SetField(ref _showTrayIcon, true, nameof(ShowTrayIcon)))
                {
                    _prefs.ShowTrayIcon = true;
                    changed = true;
                }
            }
            if (SetField(ref _minimizeToTrayOnClose, value))
            {
                _prefs.MinimizeToTrayOnClose = value;
                changed = true;
            }
            if (changed)
                SavePrefs();
        }
    }

    private bool _suppressServicePush;
    private int _inboundClientCount;
    private bool _isApplyingHostPin;
    private bool _servicePollInFlight;
    private bool _serviceInitialSyncDone;
    private bool _serviceProbeCompleted;
    private bool _userStartupChecked;
    private bool _cachedUserStartupEnabled;
    private ulong _lastServiceLogId;
    private long _lastLocalPinEditTickMs;
    private CancellationTokenSource? _pinSyncDebounceCts;

    // Quick Connect Fields
    private string _quickConnectTarget = "";
    public string QuickConnectTarget
    {
        get => _quickConnectTarget;
        set
        {
            if (SetField(ref _quickConnectTarget, value))
            {
                _prefs.ManualHostIp = DeviceCodeFormatter.SanitizeForUse(value);
                SavePrefs();

                var matched = DeviceBook.FindMatchingDevice(value);
                QuickConnectPassword = matched?.SavedPassword ?? "";
            }
        }
    }

    private string _quickConnectPort = "39481";
    public string QuickConnectPort
    {
        get => _quickConnectPort;
        set
        {
            if (SetField(ref _quickConnectPort, value))
            {
                _prefs.ManualHostPort = value;
                SavePrefs();
            }
        }
    }

    private string _quickConnectPassword = "";
    public string QuickConnectPassword
    {
        get => _quickConnectPassword;
        set => SetField(ref _quickConnectPassword, value);
    }

    // Identity & WAN Config State
    private string _myFormattedDeviceCode = "--- --- ---";
    public string MyFormattedDeviceCode
    {
        get => _myFormattedDeviceCode;
        private set => SetField(ref _myFormattedDeviceCode, value);
    }

    private string _myRawDeviceCode = "";
    public string MyRawDeviceCode
    {
        get => _myRawDeviceCode;
        private set => SetField(ref _myRawDeviceCode, value);
    }

    private string _myHostTicket = "";
    public string MyHostTicket
    {
        get => _myHostTicket;
        private set => SetField(ref _myHostTicket, value);
    }

    public string LocalDeviceName
    {
        get
        {
            string cloud = (_prefs.CloudCustomDeviceName ?? "").Trim();
            if (!string.IsNullOrEmpty(cloud)) return cloud;
            string configured = (_prefs.DeviceName ?? "").Trim();
            if (!string.IsNullOrEmpty(configured)) return configured;
            string runtime = (_myDeviceName ?? "").Trim();
            return string.IsNullOrEmpty(runtime) ? Environment.MachineName : runtime;
        }
    }

    public bool SetLocalDeviceName(string? name) => SaveLocalDeviceName(name).LocalOk;

    /// <summary>保存本机设备名称并返回详细结果（供设置页做可见反馈），同时异步同步到账号云端。</summary>
    public DeviceNameSaveOutcome SaveLocalDeviceName(string? name)
    {
        string trimmed = (name ?? "").Trim();
        bool wasBlank = trimmed.Length == 0;
        bool wasTruncated = trimmed.Length > 64;
        if (wasTruncated) trimmed = trimmed[..64];
        string effective = wasBlank ? Environment.MachineName : trimmed;
        _prefs.DeviceName = wasBlank ? "" : trimmed;
        _prefs.CloudCustomDeviceName = "";
        SavePrefs();

        bool ok = ApplyLocalDeviceNameToBridges(effective);
        string localError = ok ? "" : L10n.T("settings.device_name_save_failed_reason");
        _myDeviceName = effective;
        CaptureManager.HostDisplayName = effective;
        if (IsServiceModeActive)
            PushServicePatchIfActive(new ServiceHostConfigPatch { DeviceName = effective });
        else
            RefreshIdentitySnapshot();

        OnPropertyChanged(nameof(LocalDeviceName));
        StatusLog = L10n.F("state.device_name_saved", effective);
        StateMutated?.Invoke();
        Task<bool>? cloudTask = IsAccountLoggedIn ? SyncAccountAfterDeviceNameSaveAsync(effective, wasBlank) : null;
        return new DeviceNameSaveOutcome
        {
            LocalOk = ok,
            EffectiveName = effective,
            WasBlank = wasBlank,
            WasTruncated = wasTruncated,
            LocalError = localError,
            CloudSyncTask = cloudTask
        };
    }

    private async Task<bool> SyncAccountAfterDeviceNameSaveAsync(string effectiveName, bool wasBlank)
    {
        // 等既有周期同步结束后再上报一次，确保云端收到的是刚保存的新名称。
        for (int i = 0; i < 40 && _accountSyncInFlight; i++)
            await Task.Delay(50);
        if (_accountSyncInFlight) return false;
        if (!string.IsNullOrWhiteSpace(_myDeviceId))
        {
            // 账号云端 custom_name 是设备列表展示的权威名称：本机设置页改名后同步更新云端，
            // 否则其它端仍显示旧名，本机下轮同步也会被旧 custom_name 覆盖。
            string uploadName = wasBlank ? "" : effectiveName;
            try
            {
                var renameRes = await _accountApi.RenameDeviceAsync(_accountServerUrl, _accountToken, _myDeviceId, uploadName);
                if (renameRes.Unauthorized)
                {
                    ClearAccountSessionState(renameRes.Error);
                    return false;
                }
                if (!renameRes.Ok)
                {
                    AccountErrorText = renameRes.Error;
                    return false;
                }
                _prefs.CloudCustomDeviceName = uploadName;
                SavePrefs();
            }
            catch (Exception ex)
            {
                XingDuLogger.Shared.Info("ACCOUNT", $"sync self device name failed: {ex.Message}");
                return false;
            }
        }
        return await AccountSyncNowAsync();
    }

    /// <summary>本机向账号上报的自报名（不含云端 custom_name 覆盖），用于保持“恢复默认名称”可回到本机名/计算机名。</summary>
    private string GetBaseLocalDeviceName()
    {
        string configured = (_prefs.DeviceName ?? "").Trim();
        if (!string.IsNullOrEmpty(configured)) return configured;
        string cloud = (_prefs.CloudCustomDeviceName ?? "").Trim();
        string runtime = (_myDeviceName ?? "").Trim();
        if (!string.IsNullOrEmpty(runtime) &&
            (string.IsNullOrEmpty(cloud) || !string.Equals(runtime, cloud, StringComparison.Ordinal)))
            return runtime;
        return Environment.MachineName;
    }

    private bool ApplyLocalDeviceNameToBridges(string effectiveName)
    {
        bool ok = HostBridge.SetDeviceName(effectiveName);
        ProbeBridge.SetDeviceName(effectiveName);
        DiagBridge.SetDeviceName(effectiveName);
        foreach (var s in _sessions.Values)
            s.Bridge.SetDeviceName(effectiveName);
        return ok;
    }

    /// <summary>
    /// 账号同步返回本机 custom_name 时，把它作为本机权威设备名同步到设置页、局域网/远控身份与服务宿主；
    /// 云端清除 custom_name 时回退到本机自报名称或计算机名。
    /// </summary>
    private void ApplySyncedCloudDeviceName(string? cloudCustomName)
    {
        string normalized = (cloudCustomName ?? "").Trim();
        string previous = (_prefs.CloudCustomDeviceName ?? "").Trim();
        bool cloudChanged = !string.Equals(previous, normalized, StringComparison.Ordinal);
        if (cloudChanged)
        {
            _prefs.CloudCustomDeviceName = normalized;
            SavePrefs();
        }
        string localBase = !string.IsNullOrWhiteSpace(_prefs.DeviceName) ? _prefs.DeviceName.Trim() : Environment.MachineName;
        string effective = normalized.Length > 0 ? normalized : localBase;
        bool runtimeChanged = !string.Equals((_myDeviceName ?? "").Trim(), effective, StringComparison.Ordinal);
        if (!cloudChanged && !runtimeChanged) return;

        _myDeviceName = effective;
        ApplyLocalDeviceNameToBridges(effective);
        CaptureManager.HostDisplayName = effective;
        if (IsServiceModeActive)
            PushServicePatchIfActive(new ServiceHostConfigPatch { DeviceName = effective });
        OnPropertyChanged(nameof(LocalDeviceName));
        XingDuLogger.Shared.Info("ACCOUNT", $"self device name synced from cloud: {effective}");
        StateMutated?.Invoke();
    }

    private string _coordStatusText = L10n.T("host.coord_off");
    private string _rawCoordStatus = "";
    public string CoordStatusText
    {
        get => _coordStatusText;
        private set => SetField(ref _coordStatusText, value);
    }

    private string _hostLinkBadge = "";
    public string HostLinkBadge
    {
        get => _hostLinkBadge;
        private set => SetField(ref _hostLinkBadge, value);
    }

    private string _wanCoordUrl = "";
    public string WanCoordUrl
    {
        get => _wanCoordUrl;
        set => SetField(ref _wanCoordUrl, value);
    }

    private string _wanRelayUrl = "";
    public string WanRelayUrl
    {
        get => _wanRelayUrl;
        set => SetField(ref _wanRelayUrl, value);
    }

    private string _wanRelayAuthToken = DefaultRelayToken;
    public string WanRelayAuthToken
    {
        get => _wanRelayAuthToken;
        set => SetField(ref _wanRelayAuthToken, value);
    }

    private bool _wanEnablePublicFallback = true;
    public bool WanEnablePublicFallback
    {
        get => _wanEnablePublicFallback;
        set => SetField(ref _wanEnablePublicFallback, value);
    }

    private bool _wanAllowInsecureTls;
    public bool WanAllowInsecureTls
    {
        get => _wanAllowInsecureTls;
        set => SetField(ref _wanAllowInsecureTls, value);
    }

    private bool _wanAllowDirectInterface;
    public bool WanAllowDirectInterface
    {
        get => _wanAllowDirectInterface;
        private set => SetField(ref _wanAllowDirectInterface, value);
    }

    private bool _wanAllowCrossSubnetLan;
    public bool WanAllowCrossSubnetLan
    {
        get => _wanAllowCrossSubnetLan;
        private set => SetField(ref _wanAllowCrossSubnetLan, value);
    }

    private bool _wanLanOnly;
    public bool WanLanOnly
    {
        get => _wanLanOnly;
        private set => SetField(ref _wanLanOnly, value);
    }

    // ========================================================================
    // Account Login & Same-Account Device Pairing
    // ========================================================================

    private readonly AccountApiClient _accountApi = new();
    private DispatcherTimer? _accountTimer;
    private bool _accountSyncInFlight;
    private bool _coverSyncInFlight;
    private string _serverWallpaperHash = "";
    private string _myDeviceId = "";
    private string _myDeviceName = "";
    private string _accountServerUrl = "https://sanzhisan.xyz/xingdu";
    public string AccountServerUrl
    {
        get => _accountServerUrl;
        set
        {
            string normalized = AccountApiClient.NormalizeServerUrl(value);
            if (SetField(ref _accountServerUrl, normalized))
            {
                _prefs.AccountServerUrl = normalized;
                SavePrefs();
            }
        }
    }

    private string _accountUsername = "";
    public string AccountUsername
    {
        get => _accountUsername;
        private set
        {
            if (SetField(ref _accountUsername, value))
            {
                OnPropertyChanged(nameof(IsAccountLoggedIn));
                OnPropertyChanged(nameof(AccountDisplayLabel));
            }
        }
    }

    private string _accountToken = "";
    public string AccountToken
    {
        get => _accountToken;
        private set
        {
            if (SetField(ref _accountToken, value))
                OnPropertyChanged(nameof(IsAccountLoggedIn));
        }
    }

    public bool IsAccountLoggedIn => !string.IsNullOrWhiteSpace(_accountToken);
    public string AccountDisplayLabel => IsAccountLoggedIn
        ? L10n.F("account.logged_in_as", _accountUsername)
        : L10n.T("account.login_entry");

    private bool _accountAutoHost = true;
    public bool AccountAutoHost
    {
        get => _accountAutoHost;
        // T-20: 登录后自动允许同账户设备控制本机始终开启，不再提供关闭入口
        set
        {
            if (SetField(ref _accountAutoHost, true))
            {
                _prefs.AccountAutoHost = true;
                SavePrefs();
            }
        }
    }

    private string _accountStatusText = "";
    public string AccountStatusText
    {
        get => _accountStatusText;
        private set => SetField(ref _accountStatusText, value);
    }

    private string _accountErrorText = "";
    public string AccountErrorText
    {
        get => _accountErrorText;
        private set => SetField(ref _accountErrorText, value);
    }

    private int _accountPeerOnlineCount;
    public int AccountPeerOnlineCount
    {
        get => _accountPeerOnlineCount;
        private set => SetField(ref _accountPeerOnlineCount, value);
    }

    private string? _selectedSessionId;
    public string? SelectedSessionId
    {
        get => _selectedSessionId;
        set
        {
            if (SetField(ref _selectedSessionId, value))
                OnSessionStatsChanged();
        }
    }

    /// <summary>界面展示设备范围：已登录账号时只允许显示当前账号的设备，未登录时显示本地设备簿。</summary>
    public IReadOnlyList<ManagedRemoteDevice> VisibleDevices => IsAccountLoggedIn
        ? DeviceBook.Devices.Where(d => d.IsAccountDevice).ToList()
        : DeviceBook.Devices.ToList();

    public int ConnectedHostCount => _sessions.Values.Count(s => s.IsConnected);
    public int OnlineDeviceCount => VisibleDevices.Count(d =>
        DeviceBook.GetPresence(d.Id).IsOnline() ||
        (_sessions.TryGetValue(d.Id, out var s) && s.IsConnected));
    public int TotalOpenRemoteWindows => _sessions.Values.Sum(s => s.OpenWindowCount);
    public bool IsAnyActive => IsHostRunning || ConnectedHostCount > 0;
    public string SidebarSummaryText => L10n.F("sidebar.summary", ConnectedHostCount, TotalOpenRemoteWindows);

    public AppLanguage SelectedLanguage
    {
        get => L10n.Selection;
        set
        {
            L10n.SetSelection(value);
            _prefs.AppLanguage = value.ToCode();
            SavePrefs();
            PushServicePatchIfActive(new ServiceHostConfigPatch { AppLanguage = value.ToCode() });
        }
    }

    private DispatcherTimer? _discoveryTimer;
    private int _presenceTickCounter;

    public event Action? StateMutated;

    internal TailscaleProvider Tailscale { get; }
    private string? _hostTransport;

    private void SaveTailSettings()
    {
        _prefs.TailscaleMode = Tailscale.Mode;
        _prefs.TailscaleOnly = Tailscale.Only;
        SavePrefs();
    }

    public AppState(string? customConfigDir = null)
    {
        _customConfigDir = customConfigDir;
        string appDataDir = !string.IsNullOrWhiteSpace(customConfigDir)
            ? customConfigDir.Trim()
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "XingDu");
        Directory.CreateDirectory(appDataDir);
        _prefsPath = Path.Combine(appDataDir, "windows_prefs.json");

        LoadPrefs();
        Shortcuts.Load(_prefs.FunctionShortcuts, _prefs.ControllerShortcuts);
        Shortcuts.Changed += () =>
        {
            _prefs.FunctionShortcuts = Shortcuts.ExportFunctionOverrides();
            _prefs.ControllerShortcuts = Shortcuts.ExportControllerShortcuts();
            SavePrefs();
        };
        _statusLog = L10n.T("status.ready");
        _coordStatusText = L10n.T("host.coord_off");
        L10n.LanguageChanged += OnLanguageChanged;

        HostBridge = new XingDuBridge(configDir: customConfigDir);
        ProbeBridge = new XingDuBridge(configDir: customConfigDir);
        DiagBridge = new XingDuBridge(configDir: customConfigDir);
        string startupCloudName = (_prefs.CloudCustomDeviceName ?? "").Trim();
        string startupConfiguredName = (_prefs.DeviceName ?? "").Trim();
        string startupName = startupCloudName.Length > 0 ? startupCloudName : startupConfiguredName;
        if (startupName.Length > 0)
        {
            _myDeviceName = startupName;
            ApplyLocalDeviceNameToBridges(startupName);
            CaptureManager.HostDisplayName = startupName;
        }
        HostBridge.SetRequirePinAlways(_prefs.HostVerifyMode != "trusted_bypass");
        DeviceBook = new DeviceBookStore(appDataDir);
        SyncHostDiagState();

        XingDuLogger.Shared.OnEntryAppended = entry =>
        {
            LogEntries.Add(entry);
            while (LogEntries.Count > 400)
                LogEntries.RemoveAt(0);
        };
        foreach (var existing in XingDuLogger.Shared.RecentEntries(XingDuLogLevel.Debug, 200))
            LogEntries.Add(existing);

        XingDuLogger.Shared.Info("APP", $"launched platform=windows version={AppVersion.Display} admin={IsRunningAsAdministrator} fps={_targetFps}");

        Updater.CoordUrlProvider = () => WanCoordUrl;
        Updater.OnLog = msg => System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => StatusLog = msg);
        Updater.OnPrefsChanged = () =>
        {
            _prefs.UpdatePolicy = Updater.Policy.ToCode();
            _prefs.UpdateChannel = Updater.Channel.ToCode();
            _prefs.LastUpdateCheckEpoch = Updater.LastCheckEpochSeconds;
            _prefs.SkippedUpdateVersion = Updater.SkippedVersion;
            SavePrefs();
        };
        Updater.PropertyChanged += (_, _) => System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => StateMutated?.Invoke());
        Updater.RefreshStatusFromPrefs();

        CommunityFeed.CoordUrlProvider = () => WanCoordUrl;
        CommunityFeed.OnReadIdsChanged = ids =>
        {
            _prefs.ReadAnnouncementIds = ids;
            SavePrefs();
        };
        CommunityFeed.FeedUpdated += () => System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => StateMutated?.Invoke());

        ProbeBridge.OnProbeResults = results =>
        {
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                DeviceBook.ApplyProbeResults(results);
                StateMutated?.Invoke();
            });
        };

        var pluginRoot = Path.Combine(string.IsNullOrWhiteSpace(customConfigDir)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XingDu")
            : appDataDir, "Plugins", "Tailscale");
        Tailscale = new TailscaleProvider(pluginRoot, () => HostBridge.GetIdentitySnapshot()?.EndpointId,
            _prefs.TailscaleBindings ??= new(), SaveTailSettings);
        if (_prefs.TailscaleMode is TailMode.SystemClient or TailMode.Plugin)
            Tailscale.Select(_prefs.TailscaleMode, _prefs.TailscaleOnly, persist: false);

        SetupHostCallbacks();
        SetupSharedManagers();
    }

    private void LoadPrefs()
    {
        try
        {
            if (File.Exists(_prefsPath))
            {
                var loaded = JsonSerializer.Deserialize<UserPrefsModel>(File.ReadAllText(_prefsPath));
                if (loaded != null) _prefs = loaded;
            }
        }
        catch
        {
        }

        if (string.IsNullOrWhiteSpace(_prefs.HostPin))
            _prefs.HostPin = GenerateTemporaryCode();
        // 默认启用「已信任设备可免验证码」：旧版把默认值 temp_code_only 写进了配置且无显式标志，
        // 无法与用户主动选择区分，按新默认迁移为 trusted_bypass；用户显式切换后会置位标志，之后保持其选择。
        if (string.IsNullOrEmpty(_prefs.HostVerifyMode) || (!_prefs.HostVerifyModeExplicit && _prefs.HostVerifyMode != "trusted_bypass"))
        {
            _prefs.HostVerifyMode = "trusted_bypass";
            SavePrefs();
        }

        _hostPin = _prefs.HostPin;
        _quickConnectTarget = DeviceCodeFormatter.FormatInput(_prefs.ManualHostIp);
        _quickConnectPort = string.IsNullOrWhiteSpace(_prefs.ManualHostPort) ? "39481" : _prefs.ManualHostPort;
        _quickConnectPassword = "";
        if (!string.IsNullOrEmpty(_prefs.ClientPin))
        {
            _prefs.ClientPin = "";
            SavePrefs();
        }
        _silentClickMode = _prefs.SilentClick;
        _hoverCursorSync = _prefs.HoverCursor;
        _preventDisplaySleep = _prefs.PreventSleep;
        _clipboardSyncEnabled = _prefs.ClipboardSync;
        _notificationSyncEnabled = _prefs.NotificationSync;
        _remoteAudioEnabled = _prefs.RemoteAudioSync;
        _muteHostAudioDuringRemote = _prefs.MuteHostAudio;
        _dynamicResolutionBoost = _prefs.DynamicRes;
        _targetFps = _prefs.TargetFps is 30 or 45 or 60 ? _prefs.TargetFps : 45;
        _lanUnlimitedQualityEnabled = _prefs.LanUnlimitedQuality;
        _defaultQualityMode = StreamQualityModes.Normalize(_prefs.DefaultQualityMode);
        if (_defaultQualityMode == StreamQualityModes.LanUnlimited && !_lanUnlimitedQualityEnabled)
            _defaultQualityMode = 0;
        _showDebugHud = _prefs.DebugHud;
        _mapCtrlToMacCommand = _prefs.MapCtrlToMacCommand;
        _invertRemoteScroll = _prefs.InvertRemoteScroll;
        _captureScheme = string.IsNullOrWhiteSpace(_prefs.CaptureScheme) ? "main" : _prefs.CaptureScheme;
        _suppressAntiFraudWarning = _prefs.SuppressAntiFraudWarning;
        // T-20: 旧配置 AutoStartHostOnLaunch=null/false 统一迁移为默认开启
        _autoStartHostOnLaunch = true;
        _prefs.AutoStartHostOnLaunch = true;
        _minimizeToTrayOnClose = _prefs.MinimizeToTrayOnClose;
        _showTrayIcon = _prefs.ShowTrayIcon || _minimizeToTrayOnClose;
        _prefs.ShowTrayIcon = _showTrayIcon;
        _accountServerUrl = AccountApiClient.NormalizeServerUrl(_prefs.AccountServerUrl);
        _prefs.AccountServerUrl = _accountServerUrl;
        _accountUsername = _prefs.AccountUsername ?? "";
        _accountToken = _prefs.AccountToken ?? "";
        _accountAutoHost = true;
        _prefs.AccountAutoHost = true;
        Updater.Policy = UpdateCheckPolicyExtensions.FromCode(_prefs.UpdatePolicy);
        Updater.Channel = UpdateChannelExtensions.FromCode(_prefs.UpdateChannel);
        Updater.LastCheckEpochSeconds = _prefs.LastUpdateCheckEpoch;
        Updater.SkippedVersion = _prefs.SkippedUpdateVersion ?? "";
        CommunityFeed.LoadReadIds(_prefs.ReadAnnouncementIds);
        L10n.Initialize(_prefs.AppLanguage);
        SavePrefs();
    }

    private void OnLanguageChanged()
    {
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            Updater.RefreshStatusFromPrefs();
            CoordStatusText = IsHostRunning && !string.IsNullOrEmpty(_rawCoordStatus)
                ? L10n.TranslateCoreMessage(_rawCoordStatus)
                : L10n.T("host.coord_off");
            if (IsHostRunning && !string.IsNullOrEmpty(HostLinkBadge))
            {
                uint rtt = CaptureManager.LinkRttMs;
                if (!IsServiceModeActive)
                    HostLinkBadge = CaptureManager.NetworkTier.RouteLabel(_hostTransport, rtt);
            }
            if (L10n.IsIdleReadyText(StatusLog))
                StatusLog = L10n.T("status.ready");

            foreach (var s in _sessions.Values)
                s.RefreshLocalizedState();

            OnPropertyChanged(nameof(HeaderTitle));
            OnPropertyChanged(nameof(HeaderSubtitle));
            OnPropertyChanged(nameof(SidebarSummaryText));
            OnPropertyChanged(nameof(SelectedLanguage));
            StateMutated?.Invoke();
        });
    }

    private void SavePrefs()
    {
        try
        {
            File.WriteAllText(_prefsPath, JsonSerializer.Serialize(_prefs, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
        }
    }

    internal static bool CheckIsAdmin()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    private void SyncHostAudioPreferences()
    {
        bool effectiveEnabled = _remoteAudioEnabled && _clientRequestedAudioEnabled;
        bool effectiveMuteHost = _clientRequestedMuteHost ?? _muteHostAudioDuringRemote;
        CaptureManager.SetAudioPreferences(effectiveEnabled, effectiveMuteHost);
    }

    private void SetupHostCallbacks()
    {
        HostBridge.OnStatus = msg =>
        {
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                StatusLog = L10n.F("host.log_prefix", L10n.TranslateCoreMessage(msg));
                XingDuLogger.Shared.Info("HOST", msg);

                if (msg.StartsWith("client connected:", StringComparison.OrdinalIgnoreCase))
                {
                    _inboundClientCount++;
                    MobileViewport.CancelDisconnectGrace();
                    _clientRequestedAudioEnabled = true;
                    _clientRequestedMuteHost = null;
                    CaptureManager.RelayBudget = null;
                    CaptureManager.ClientQuality = new();
                    SyncHostAudioPreferences();
                    RefreshIdentitySnapshot();
                    ClipboardSync.Start();
                    PushHostAppListToClient();
                    NotificationMonitor.Start();
                    CaptureManager.RequestAllKeyframes();
                }
                else if (msg.Contains("disconnected", StringComparison.OrdinalIgnoreCase))
                {
                    bool hadInboundClient = _inboundClientCount > 0;
                    if (hadInboundClient) _inboundClientCount--;
                    bool allInboundEnded = hadInboundClient && _inboundClientCount == 0;
                    _clientRequestedAudioEnabled = true;
                    _clientRequestedMuteHost = null;
                    HostLinkBadge = "";
                    CaptureManager.NetworkTier = StreamNetworkTier.Lan;
                    CaptureManager.LinkRttMs = 0;
                    CaptureManager.ClientQuality = new();
                    NotificationMonitor.Stop();
                    if (ConnectedHostCount == 0)
                        ClipboardSync.Stop();
                    StopAllHostStreams();
                    // 仅“每次连接都需要访问密码”模式才轮换临时验证码；已信任设备免密模式保留用户固定的设备密码
                    if (allInboundEnded && IsHostRunning && !_isApplyingHostPin && RequirePinAlways)
                        RefreshHostPinAfterInboundSession();
                }
                StateMutated?.Invoke();
            });
        };

        HostBridge.OnControlEvent = evt =>
        {
            switch (evt.Type)
            {
                case "link_quality":
                {
                    var tier = StreamNetworkTierExtensions.Parse(evt.LinkMode);
                    uint rtt = evt.RttMs ?? 0;
                    System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
                    {
                        CaptureManager.NetworkTier = tier;
                        CaptureManager.LinkRttMs = rtt;
                        _hostTransport = evt.LinkTransport;
                        HostLinkBadge = tier.RouteLabel(_hostTransport, rtt);
                        StateMutated?.Invoke();
                    });
                    break;
                }
                case "relay_budget":
                {
                    var budget = RelayStreamBudget.FromEvent(evt);
                    System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => CaptureManager.RelayBudget = budget);
                    break;
                }
                case "stream_quality":
                {
                    bool hevcUnsupported = evt.HevcUnsupported ?? false;
                    var cfg = new XingDu.Host.ClientStreamQualityConfig(
                        Mode: evt.QualityMode ?? 0,
                        MaxLongEdge: (int)(evt.MaxLongEdge ?? 0),
                        MaxFps: (int)(evt.MaxFps ?? 0),
                        MaxBitrateKbps: (int)(evt.MaxBitrateKbps ?? 0),
                        PreferHevc: (evt.PreferHevc ?? false) && !hevcUnsupported,
                        HevcUnsupported: hevcUnsupported
                    );
                    System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
                    {
                        CaptureManager.ClientQuality = cfg;
                    });
                    break;
                }
                case "congestion_hint":
                {
                    uint wid = evt.WindowId ?? 0;
                    System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
                    {
                        CaptureManager.HandleCongestion(wid);
                    });
                    break;
                }
                case "list_apps_req":
                {
                    bool includeInstalled = evt.IncludeInstalled ?? false;
                    System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => PushHostAppListToClient(includeInstalled));
                    break;
                }
                case "mobile_viewport":
                {
                    long seqBefore = CaptureManager.MobileSessionOrderSeq;
                    bool vpEnabled = evt.Enabled ?? false;
                    uint vpTargetWid = evt.TargetWindowId ?? 0;
                    _ = Task.Run(() =>
                    {
                        MobileViewport.HandleViewportRequest(evt);
                        System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
                        {
                            if (CaptureManager.MobileSessionOrderSeq == seqBefore)
                                CaptureManager.OnMobileViewportTargetReceived(vpEnabled, vpTargetWid);
                            CaptureManager.SyncNow();
                            if ((evt.FontZoomDelta ?? 0) != 0)
                                PushHostAppListToClient(includeInstalled: false);
                        });
                    });
                    break;
                }
                case "app_action":
                {
                    int action = evt.Action ?? 0;
                    string bid = evt.BundleId ?? "";
                    uint pid = evt.Pid ?? 0;
                    uint wid = evt.WindowId ?? 0;
                    _ = Task.Run(() =>
                    {
                        WindowCatalog.ExecuteAppAction(action, bid, pid, wid, CaptureManager, MobileViewport);
                        System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => PushHostAppListToClient(includeInstalled: false));
                    });
                    break;
                }
                case "start_session":
                {
                    string bid = evt.BundleId ?? "";
                    uint wid = evt.WindowId ?? 0;
                    System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
                    {
                        if (wid != 0) CaptureManager.FocusAndShareSpecificWindow(bid, wid);
                        else CaptureManager.AddSharedApp(bid);
                    });
                    break;
                }
                case "stop_session":
                {
                    if (evt.WindowId is { } wid)
                    {
                        System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
                        {
                            CaptureManager.StopWindow(wid);
                        });
                    }
                    break;
                }
                case "request_keyframe":
                {
                    uint targetWid = evt.WindowId ?? 0;
                    System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
                    {
                        CaptureManager.RequestKeyframe(targetWid);
                    });
                    break;
                }
                case "audio_control":
                {
                    bool enabled = evt.AudioEnabled ?? true;
                    bool? muteHost = evt.MuteHost;
                    System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
                    {
                        _clientRequestedAudioEnabled = enabled;
                        _clientRequestedMuteHost = muteHost;
                        SyncHostAudioPreferences();
                    });
                    break;
                }
                case "clipboard_sync":
                {
                    var disp = System.Windows.Application.Current?.Dispatcher;
                    if (disp != null)
                    {
                        var commitToken = InputInjector.BeginPendingClipboardCommit();
                        disp.BeginInvoke(() =>
                        {
                            try
                            {
                                ClipboardSync.ApplyRemoteClipboard(
                                    evt.ContentHash ?? "",
                                    evt.ClipKind ?? 0,
                                    evt.Text,
                                    evt.MimeType,
                                    evt.ImageB64,
                                    sourceBridge: HostBridge
                                );
                            }
                            finally
                            {
                                commitToken.Complete();
                            }
                        });
                    }
                    break;
                }
                case "file_drop":
                {
                    if (evt.WindowId is { } wid && !string.IsNullOrEmpty(evt.LocalPath) && File.Exists(evt.LocalPath))
                    {
                        string path = evt.LocalPath;
                        System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
                        {
                            if (wid == 0)
                                EnqueueClipboardFile(path);
                            else
                                EnqueueDroppedFileForPaste(wid, path);
                        });
                    }
                    break;
                }
                default:
                    InputInjector.HandleControlEvent(evt);
                    break;
            }
        };
    }

    private void SetupSharedManagers()
    {
        CaptureManager.DynamicResolutionEnabled = _dynamicResolutionBoost;
        CaptureManager.TargetFps = _targetFps;
        CaptureManager.OnEncodedFrame = (codec, flags, wid, pts, rw, rh, data) =>
        {
            HostBridge.SendVideoFrame(codec, flags, wid, pts, rw, rh, data);
        };
        CaptureManager.OnEncodedAudio = (codec, flags, channels, sampleRate, pts, data) =>
        {
            HostBridge.SendAudioFrame(codec, flags, channels, sampleRate, pts, data);
        };
        SyncHostAudioPreferences();
        CaptureManager.OnTopologyChanged = items =>
        {
            ActiveStreamCount = items.Count;
            HostBridge.SendWindowTopology(items);
            var firstNormal = items.FirstOrDefault(i => i.Kind == 0);
            if (firstNormal != null && MobileViewport.CurrentSpec is { Enabled: true, TargetWindowId: 0 })
            {
                uint adopted = firstNormal.WindowId;
                _ = Task.Run(() =>
                {
                    MobileViewport.FitNewlyAdoptedWindowIfNeeded(adopted);
                    System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => CaptureManager.SyncNow());
                });
            }
        };
        MobileViewport.OnWindowFitted = wid =>
        {
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => CaptureManager.RequestKeyframe(wid));
        };
        InputInjector.OnBeforeCloseWindow = wid => MobileViewport.RestoreBeforeClosing(wid);
        CaptureManager.OnStatus = msg =>
        {
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => StatusLog = L10n.F("host.log_prefix", msg));
        };

        InputInjector.IsCurrentProcessAdmin = IsRunningAsAdministrator;
        InputInjector.SilentMode = _silentClickMode;
        InputInjector.HoverCursorSync = _hoverCursorSync;
        InputInjector.OnDebugLog = msg =>
        {
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => StatusLog = L10n.F("input.log_prefix", msg));
        };
        InputInjector.OnCursorKindChanged = kind => HostBridge.SendCursorUpdate(kind);
        InputInjector.OnNormalWindowInteracted = wid => CaptureManager.NotifyWindowInteracted(wid);
        InputInjector.OnUserInputActivity = wid => CaptureManager.NotifyUserInput(wid);

        ClipboardSync.IsEnabled = _clipboardSyncEnabled;
        ClipboardSync.OnSendText = (hash, text) =>
        {
            if (IsHostRunning && !IsServiceModeActive) HostBridge.SendClipboardText(hash, text);
            foreach (var s in _sessions.Values.Where(s => s.IsConnected))
                s.Bridge.SendClipboardText(hash, text);
        };
        ClipboardSync.OnSendImage = (hash, mime, data) =>
        {
            if (IsHostRunning && !IsServiceModeActive) HostBridge.SendClipboardImage(hash, mime, data);
            foreach (var s in _sessions.Values.Where(s => s.IsConnected))
                s.Bridge.SendClipboardImage(hash, mime, data);
        };
        ClipboardSync.OnSendFiles = paths =>
        {
            foreach (var p in paths)
            {
                if (IsHostRunning && !IsServiceModeActive) HostBridge.SendFileBlob(0, 0, 0, p);
                foreach (var s in _sessions.Values.Where(s => s.IsConnected))
                    s.Bridge.SendFileBlob(0, 0, 0, p);
            }
            StatusLog = L10n.F("clip.log_sync_files", paths.Count);
        };
        ClipboardSync.OnStatusLog = msg => StatusLog = L10n.F("clip.log_prefix", msg);

        NotificationMonitor.SetEnabled(_notificationSyncEnabled);
        ClientNotificationManager.IsEnabled = _notificationSyncEnabled;
        NotificationMonitor.OnNotification = (bid, title, sub, body) =>
            HostBridge.SendNotification(bid, title, sub, body);
        NotificationMonitor.OnBadgeChanged = (bid, badge) =>
            HostBridge.SendBadgeUpdate(bid, badge);
        ClientNotificationManager.OnNotificationClicked = HandleNotificationFocus;
    }

    // ========================================================================
    // Multi-Host Session Orchestration
    // ========================================================================

    public WanConfigModel CurrentWanConfigModel() => new()
    {
        CoordUrl = WanCoordUrl.Trim(),
        RelayUrl = WanRelayUrl.Trim(),
        RelayAuthToken = WanRelayAuthToken.Trim(),
        EnablePublicFallback = WanEnablePublicFallback,
        AllowInsecureTls = WanAllowInsecureTls,
        AllowDirectInterface = WanAllowDirectInterface,
        AllowCrossSubnetLan = WanAllowCrossSubnetLan,
        LanOnly = WanLanOnly
    };

    public RemotePeerSession? GetSession(string deviceId)
        => _sessions.TryGetValue(deviceId, out var s) ? s : null;

    public RemotePeerSession? QuickStatusSession
    {
        get
        {
            if (!string.IsNullOrEmpty(SelectedSessionId)
                && _sessions.TryGetValue(SelectedSessionId, out var sel)
                && (sel.IsConnecting || sel.IsError))
            {
                return sel;
            }
            foreach (var id in _activeSessionOrder)
            {
                if (_sessions.TryGetValue(id, out var s) && (s.IsConnecting || s.IsError))
                    return s;
            }
            return null;
        }
    }

    public event Action<ManagedRemoteDevice, bool>? PasswordPromptRequested;
    public event Action<string, string?>? ReauthCodePromptRequested;

    /// <summary>本机是否已与该设备配对（固定过对端设备证书）：可用于设备密钥免密连接尝试。</summary>
    private bool IsDeviceKeyPaired(ManagedRemoteDevice device)
    {
        try
        {
            string digits = new string((device.DeviceCode ?? "").Where(char.IsDigit).ToArray());
            if (digits.Length != 9)
                digits = DeviceCodeFormatter.ExtractNineDigitCode(device.Target ?? "");
            return HostBridge.HasPinnedHostCert(device.RemoteDeviceId, digits);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>主动请求弹出访问密码输入框（如详情页错误态点「进入桌面」重输 PIN）；无订阅者时回退为常规连接。</summary>
    public void RequestPasswordPrompt(ManagedRemoteDevice device, bool autoOpenDesktop = false)
    {
        if (PasswordPromptRequested != null)
            PasswordPromptRequested.Invoke(device, autoOpenDesktop);
        else
            ConnectDevice(device, autoOpenDesktop);
    }

    public RemotePeerSession? ConnectDevice(ManagedRemoteDevice device, bool autoOpenDesktop = false)
    {
        string savedPw = (device.SavedPassword ?? "").Trim();
        if (string.IsNullOrEmpty(savedPw))
        {
            // 已配对设备（本机已固定其设备证书指纹）：先按设备密钥方式免密尝试；
            // 被控端不接受（如开启了“每次连接都需要访问密码”或未信任本机）时会回认证失败并弹 PIN 输入
            if (!IsDeviceKeyPaired(device) && PasswordPromptRequested != null)
            {
                PasswordPromptRequested.Invoke(device, autoOpenDesktop);
                return null;
            }
            return ConnectDeviceWithPassword(device, "", autoOpenDesktop, savePassword: false);
        }
        return ConnectDeviceWithPassword(device, savedPw, autoOpenDesktop, savePassword: true);
    }

    public RemotePeerSession ConnectDeviceWithPassword(
        ManagedRemoteDevice device,
        string password,
        bool autoOpenDesktop = false,
        bool savePassword = false)
    {
        string cleanTarget = DeviceCodeFormatter.SanitizeForUse(device.Target);
        string cleanPw = (password ?? "").Trim();
        bool isTempDevice = device.Id.StartsWith("ephemeral:", StringComparison.Ordinal);
        bool shouldPersistPassword = savePassword && !string.IsNullOrEmpty(cleanPw);

        ManagedRemoteDevice targetDevice = shouldPersistPassword
            ? DeviceBook.AddOrUpdateDevice(
                id: isTempDevice ? null : device.Id,
                alias: device.Alias,
                target: cleanTarget,
                port: device.Port,
                savedPassword: cleanPw,
                groupTag: device.GroupTag,
                isFavorite: device.IsFavorite,
                notes: device.Notes
            )
            : device;

        var sess = EnsureSession(targetDevice);
        sess.Alias = targetDevice.Alias;
        sess.Target = cleanTarget;
        sess.Port = targetDevice.Port;
        sess.Bridge.SetWanConfig(CurrentWanConfigModel());
        SelectedSessionId = sess.Id;

        sess.Connect(
            cleanPw,
            autoOpenDesktop,
            noTrust: !shouldPersistPassword,
            ephemeral: isTempDevice && !shouldPersistPassword,
            persistPassword: shouldPersistPassword);
        RefreshConnectedSessionsList();
        return sess;
    }

    public RemotePeerSession? ConnectFromQuickInput(bool autoOpenDesktop = false)
    {
        string rawTarget = DeviceCodeFormatter.SanitizeForUse(QuickConnectTarget);
        if (string.IsNullOrEmpty(rawTarget))
        {
            StatusLog = L10n.T("state.err_empty_target");
            return null;
        }
        var matched = DeviceBook.FindMatchingDevice(rawTarget);
        ushort port = matched is { Port: > 0 } ? matched.Port : (ushort)39481;
        string typedPw = QuickConnectPassword.Trim();
        string password = !string.IsNullOrEmpty(typedPw) ? typedPw : (matched?.SavedPassword ?? "");

        ManagedRemoteDevice device;
        bool noTrust;
        if (RememberQuickConnectDevice)
        {
            device = DeviceBook.AddOrUpdateDevice(
                id: matched?.Id,
                alias: matched?.Alias ?? "",
                target: rawTarget,
                port: port,
                savedPassword: password,
                groupTag: matched?.GroupTag ?? "常用",
                isFavorite: matched?.IsFavorite ?? false,
                notes: matched?.Notes ?? ""
            );
            noTrust = string.IsNullOrEmpty(password);
        }
        else
        {
            string digits = DeviceCodeFormatter.ExtractNineDigitCode(rawTarget);
            device = matched ?? new ManagedRemoteDevice
            {
                Id = $"ephemeral:{rawTarget}",
                Alias = string.IsNullOrEmpty(digits) ? rawTarget : L10n.F("book.default_device", digits[^4..]),
                Target = rawTarget,
                Port = port,
                DeviceCode = digits
            };
            noTrust = true;
        }

        var sess = EnsureSession(device);
        sess.Target = rawTarget;
        sess.Port = port;
        sess.Bridge.SetWanConfig(CurrentWanConfigModel());
        SelectedSessionId = sess.Id;
        sess.Connect(
            password,
            autoOpenDesktop,
            noTrust,
            ephemeral: !RememberQuickConnectDevice && matched == null,
            persistPassword: RememberQuickConnectDevice && !string.IsNullOrEmpty(password));
        RefreshConnectedSessionsList();
        return sess;
    }

    public void ConnectDiscoveredPeer(DiscoveredPeer peer, bool autoOpenDesktop = false)
    {
        string digitsCode = new string((peer.DeviceCode ?? "").Where(char.IsDigit).ToArray());
        string target = digitsCode.Length == 9
            ? digitsCode
            : !string.IsNullOrWhiteSpace(peer.EndpointId)
                ? peer.EndpointId.Trim()
                : peer.PreferredIp;
        QuickConnectTarget = target;
        var matched = VisibleDevices.FirstOrDefault(d =>
            d.RemoteDeviceId == peer.DeviceId || d.Target == target || d.Target == peer.PreferredIp);
        if (matched != null)
        {
            ConnectDevice(matched, autoOpenDesktop);
            return;
        }

        var ephemeralDev = new ManagedRemoteDevice
        {
            Id = $"ephemeral:{target}",
            Alias = peer.DeviceName,
            Target = target,
            Port = peer.Port,
            SavedPassword = "",
            RemoteDeviceId = peer.DeviceId,
            DeviceCode = digitsCode.Length == 9 ? digitsCode : ""
        };
        ConnectDevice(ephemeralDev, autoOpenDesktop);
    }

    public void DisconnectSession(string id)
    {
        if (!_sessions.TryGetValue(id, out var sess)) return;
        sess.Disconnect();
        RefreshConnectedSessionsList();
        if (SelectedSessionId == id)
            SelectedSessionId = ConnectedSessions.FirstOrDefault()?.Id;
        if (ConnectedHostCount == 0 && !IsHostRunning)
            ClipboardSync.Stop();
        OnSessionStatsChanged();
    }

    public void DisconnectAllClientSessions()
    {
        foreach (var s in _sessions.Values.Where(s => s.IsConnected || s.IsConnecting))
            s.Disconnect();
        SelectedSessionId = null;
        RefreshConnectedSessionsList();
        if (!IsHostRunning)
            ClipboardSync.Stop();
        StatusLog = L10n.T("state.disconnected_all");
        OnSessionStatsChanged();
    }

    public void DeleteManagedDevice(ManagedRemoteDevice device)
    {
        if (_sessions.Remove(device.Id, out var sess))
            sess.Dispose();
        _activeSessionOrder.Remove(device.Id);
        if (!string.IsNullOrEmpty(device.RemoteDeviceId))
        {
            Tailscale.Forget(device.RemoteDeviceId);
            HostBridge.RemoveTrustedPeer(device.RemoteDeviceId);
            ProbeBridge.RemoveTrustedPeer(device.RemoteDeviceId);
        }
        DeviceBook.RemoveDevice(device.Id);
        RefreshConnectedSessionsList();
        if (SelectedSessionId == device.Id)
            SelectedSessionId = ConnectedSessions.FirstOrDefault()?.Id;
        PurgeDiagnosticsCache(device.Id);
        StatusLog = L10n.F("state.deleted_device", device.Alias);
        OnSessionStatsChanged();
        if (!string.IsNullOrWhiteSpace(device.AccountDeviceId) && IsAccountLoggedIn)
        {
            _prefs.RemovedAccountDeviceIds ??= new List<string>();
            if (!_prefs.RemovedAccountDeviceIds.Contains(device.AccountDeviceId))
            {
                _prefs.RemovedAccountDeviceIds.Add(device.AccountDeviceId);
                SavePrefs();
            }
            _ = DeleteAccountDeviceOnServerAsync(device.AccountDeviceId);
        }
    }

    private List<AccountDeviceInfo> FilterRemovedAccountDevices(List<AccountDeviceInfo> devices)
    {
        _prefs.RemovedAccountDeviceIds ??= new List<string>();
        if (_prefs.RemovedAccountDeviceIds.Count == 0) return devices;
        var presentIds = new HashSet<string>(devices.Select(d => d.DeviceId), StringComparer.Ordinal);
        if (_prefs.RemovedAccountDeviceIds.RemoveAll(id => !presentIds.Contains(id)) > 0)
            SavePrefs();
        return devices.Where(d => !_prefs.RemovedAccountDeviceIds.Contains(d.DeviceId)).ToList();
    }

    private async Task DeleteAccountDeviceOnServerAsync(string accountDeviceId)
    {
        if (!IsAccountLoggedIn) return;
        try
        {
            var res = await _accountApi.DeleteDeviceAsync(_accountServerUrl, _accountToken, accountDeviceId);
            if (res.Unauthorized)
            {
                ClearAccountSessionState(res.Error);
                return;
            }
            if (!res.Ok)
            {
                AccountErrorText = res.Error;
                StateMutated?.Invoke();
                return;
            }
            _prefs.RemovedAccountDeviceIds?.Remove(accountDeviceId);
            SavePrefs();
            string selfMachineId = MachineIdentity.MachineId;
            var visibleDevices = FilterRemovedAccountDevices(res.Devices);
            DeviceBook.SyncAccountDevices(visibleDevices, _myDeviceId, selfMachineId);
            AccountErrorText = "";
            StateMutated?.Invoke();
            _ = SyncAccountDeviceCoversAsync(visibleDevices, selfMachineId);
        }
        catch (Exception ex)
        {
            XingDuLogger.Shared.Info("ACCOUNT", $"delete device failed: {ex.Message}");
        }
    }

    /// <summary>
    /// 把账号设备的本地别名（自定义或恢复默认）同步到云端账号服务（custom_name），
    /// 使同账号其它设备在下一轮同步后看到新名字。失败时保留本地别名并提示。
    /// </summary>
    public async Task RenameAccountDeviceOnServerAsync(ManagedRemoteDevice device)
    {
        if (device == null || !device.IsAccountDevice) return;
        string accountDeviceId = device.AccountDeviceId;
        if (string.IsNullOrWhiteSpace(accountDeviceId)) return;
        if (!IsAccountLoggedIn)
        {
            StatusLog = "已保存本机名称（未登录账号，无法云端同步）";
            StateMutated?.Invoke();
            return;
        }
        // 自定义别名 → 上传新名；恢复默认（未自定义）→ 上传空名让服务器清除 custom_name
        string uploadName = device.AliasCustomized ? (device.Alias ?? "").Trim() : "";
        try
        {
            var res = await _accountApi.RenameDeviceAsync(_accountServerUrl, _accountToken, accountDeviceId, uploadName);
            if (res.Unauthorized)
            {
                ClearAccountSessionState(res.Error);
                return;
            }
            if (!res.Ok)
            {
                AccountErrorText = res.Error;
                StatusLog = $"云端同步设备名称失败（仅本机生效）：{res.Error}";
                StateMutated?.Invoke();
                return;
            }
            AccountErrorText = "";
            // 云端名字已是权威：清除本地自定义标记，由账号同步统一套用服务器返回的新名
            device.AliasCustomized = false;
            string selfMachineId = MachineIdentity.MachineId;
            var visibleDevices = FilterRemovedAccountDevices(res.Devices);
            DeviceBook.SyncAccountDevices(visibleDevices, _myDeviceId, selfMachineId);
            StatusLog = uploadName.Length > 0
                ? $"设备名称已同步到云端：{uploadName}"
                : "设备名称已恢复默认并同步到云端";
            StateMutated?.Invoke();
            _ = SyncAccountDeviceCoversAsync(visibleDevices, selfMachineId);
        }
        catch (Exception ex)
        {
            XingDuLogger.Shared.Info("ACCOUNT", $"rename device failed: {ex.Message}");
            StatusLog = $"云端同步设备名称失败（仅本机生效）：{ex.Message}";
            StateMutated?.Invoke();
        }
    }

    private void ClearAccountSessionState(string error)
    {
        _accountToken = "";
        _accountUsername = "";
        _prefs.AccountToken = "";
        _prefs.AccountUsername = "";
        _prefs.RemovedAccountDeviceIds = new List<string>();
        SavePrefs();
        DeviceBook.ClearAccountDevices();
        AccountErrorText = error;
        AccountStatusText = "";
        _accountPeerOnlineCount = 0;
        OnPropertyChanged(nameof(AccountToken));
        OnPropertyChanged(nameof(AccountUsername));
        OnPropertyChanged(nameof(IsAccountLoggedIn));
        OnPropertyChanged(nameof(AccountDisplayLabel));
        StateMutated?.Invoke();
    }

    private RemotePeerSession EnsureSession(ManagedRemoteDevice device)
    {
        if (_sessions.TryGetValue(device.Id, out var existing))
        {
            if (!_activeSessionOrder.Contains(device.Id))
                _activeSessionOrder.Insert(0, device.Id);
            return existing;
        }

        _nextSessionIndex++;
        var sess = new RemotePeerSession(
            device.Id,
            _nextSessionIndex,
            device.Alias,
            device.Target,
            device.Port,
            CurrentWanConfigModel(),
            _customConfigDir
        )
        {
            ShowDebugHud = _showDebugHud,
            MapCtrlToMacCommandPref = _mapCtrlToMacCommand,
            InvertRemoteScroll = _invertRemoteScroll
        };
        sess.SetLanUnlimitedQualityEnabled(_lanUnlimitedQualityEnabled);
        sess.ApplyStreamQuality(_defaultQualityMode);
        sess.Shortcuts = Shortcuts;
        sess.OnFileTransferRequested = s => FileTransferRequested?.Invoke(s);
        sess.Bridge.SetAccountLink(_accountServerUrl, _accountToken, MyRawDeviceCode);

        sess.OnStateMutated = () =>
        {
            RefreshConnectedSessionsList();
            OnSessionStatsChanged();
        };
        sess.OnStatusLog = msg => StatusLog = msg;
        sess.OnReauthPinNeeded = failedSess =>
        {
            string failedTarget = failedSess.Target;
            var stale = DeviceBook.FindMatchingDevice(failedTarget);
            if (stale != null && !string.IsNullOrEmpty(stale.SavedPassword))
            {
                DeviceBook.AddOrUpdateDevice(
                    id: stale.Id,
                    alias: stale.Alias,
                    target: stale.Target,
                    port: stale.Port,
                    savedPassword: "",
                    groupTag: stale.GroupTag,
                    isFavorite: stale.IsFavorite,
                    notes: stale.Notes
                );
            }
            QuickConnectTarget = DeviceCodeFormatter.FormatInput(failedTarget);
            QuickConnectPassword = "";
            SelectedSessionId = failedSess.Id;
            OnPropertyChanged(nameof(QuickStatusSession));
            ReauthCodePromptRequested?.Invoke(failedTarget, failedSess.Alias);
        };
        sess.OnConnected = (connectedSess, remoteName, remoteDevId) =>
        {
            ClipboardSync.Start();
            ClipboardSync.ResetPeerState(connectedSess.Bridge);
            if (Tailscale.Mode != TailMode.Off)
            {
                var active = connectedSess.Bridge.GetIdentitySnapshot();
                if (active?.ActivePeerId == remoteDevId)
                    Tailscale.Remember(active.ActiveTailIp, remoteDevId);
            }
            if (!connectedSess.IsEphemeral)
            {
                var saved = DeviceBook.RecordConnectedHost(
                    connectedSess.Id,
                    remoteName,
                    remoteDevId,
                    connectedSess.Target,
                    connectedSess.Port,
                    connectedSess.PersistPasswordOnConnect ? connectedSess.LastConnectPassword : ""
                );
                connectedSess.Alias = saved.Alias;
            }
            else if (!string.IsNullOrWhiteSpace(remoteName))
            {
                connectedSess.Alias = remoteName;
            }
            SelectedSessionId = connectedSess.Id;
            RefreshIdentitySnapshot();
            RefreshConnectedSessionsList();
            OnSessionStatsChanged();
        };
        sess.OnRemoteClipboard = (hash, kind, text, mime, imgB64) =>
        {
            ClipboardSync.ApplyRemoteClipboard(hash, kind, text, mime, imgB64, sourceBridge: sess.Bridge);
        };
        sess.OnRemoteClipboardFile = EnqueueClipboardFile;
        sess.OnBeforePasteShortcut = () =>
        {
            if (sess.IsConnected)
                ClipboardSync.SyncNowIfChanged(sess.Bridge);
        };
        sess.OnPresentNotification = (srcSess, bid, appTitle, title, sub, body, icon) =>
        {
            ClientNotificationManager.PresentRemoteNotification(
                srcSess.CompositeKey(bid),
                appTitle,
                title,
                sub,
                body,
                icon
            );
        };

        _sessions[device.Id] = sess;
        _activeSessionOrder.Insert(0, device.Id);
        return sess;
    }

    private void RefreshConnectedSessionsList()
    {
        var desired = _activeSessionOrder
            .Where(id => _sessions.TryGetValue(id, out var s) && (s.IsConnected || s.IsConnecting))
            .Select(id => _sessions[id])
            .ToList();

        if (!desired.SequenceEqual(ConnectedSessions))
        {
            ConnectedSessions.Clear();
            foreach (var s in desired)
                ConnectedSessions.Add(s);
        }
    }

    private void OnSessionStatsChanged()
    {
        OnPropertyChanged(nameof(ConnectedHostCount));
        OnPropertyChanged(nameof(TotalOpenRemoteWindows));
        OnPropertyChanged(nameof(IsAnyActive));
        OnPropertyChanged(nameof(SidebarSummaryText));
        StateMutated?.Invoke();
    }

    private void HandleNotificationFocus(string compositeKey)
    {
        var parts = compositeKey.Split("::", 2, StringSplitOptions.None);
        if (parts.Length == 2 && _sessions.TryGetValue(parts[0], out var sess))
        {
            string subKey = parts[1];
            var app = sess.RemoteApps.FirstOrDefault(a => string.Equals(a.BundleId, subKey, StringComparison.OrdinalIgnoreCase));
            sess.FocusWindows(subKey);
            if (sess.OpenWindowCount == 0 && app != null)
                sess.OpenApp(app);
        }
    }

    // ========================================================================
    // Host Service, Discovery & Identity Management
    // ========================================================================

    public void RefreshIdentitySnapshot(bool syncWanFields = false)
    {
        if (IsServiceModeActive)
        {
            _ = RefreshServiceStateAsync(initialSync: syncWanFields);
            return;
        }

        var snap = HostBridge.GetIdentitySnapshot();
        if (snap == null) return;

        MyFormattedDeviceCode = snap.FormattedCode;
        MyRawDeviceCode = snap.DeviceCode;
        MyHostTicket = snap.HostTicket;
        _myDeviceId = snap.DeviceId;
        _myDeviceName = snap.DeviceName;
        if (IsHostRunning && !string.IsNullOrEmpty(snap.CoordStatus))
        {
            _rawCoordStatus = snap.CoordStatus;
            CoordStatusText = L10n.TranslateCoreMessage(snap.CoordStatus);
        }

        var merged = new Dictionary<string, TrustedPeerModel>();
        foreach (var p in snap.TrustedPeers)
            merged[p.DeviceId] = p;
        foreach (var s in _sessions.Values)
        {
            var sSnap = s.Bridge.GetIdentitySnapshot();
            if (sSnap == null) continue;
            foreach (var p in sSnap.TrustedPeers)
            {
                if (!merged.TryGetValue(p.DeviceId, out var ex) || p.LastConnectedMs >= ex.LastConnectedMs)
                    merged[p.DeviceId] = p;
            }
        }

        var sortedTrusted = merged.Values.OrderByDescending(p => p.LastConnectedMs).ToList();
        TrustedPeers.Clear();
        foreach (var tp in sortedTrusted)
            TrustedPeers.Add(tp);
        DeviceBook.SyncFromTrustedPeers(sortedTrusted);

        if (syncWanFields)
            ApplyWanFields(snap.WanConfig);

        bool prevSuppress = _suppressServicePush;
        _suppressServicePush = true;
        try
        {
            RequirePinAlways = snap.RequirePinAlways;
        }
        finally
        {
            _suppressServicePush = prevSuppress;
        }
    }

    private void ApplyWanFields(WanConfigModel cfg)
    {
        WanCoordUrl = cfg.CoordUrl;
        WanRelayUrl = cfg.RelayUrl;
        WanRelayAuthToken = cfg.RelayAuthToken ?? "";
        WanEnablePublicFallback = cfg.EnablePublicFallback;
        WanAllowInsecureTls = cfg.AllowInsecureTls;
        WanAllowDirectInterface = cfg.AllowDirectInterface;
        WanAllowCrossSubnetLan = cfg.AllowCrossSubnetLan;
        WanLanOnly = cfg.LanOnly;
    }

    public void ProbeAllSavedDevicesNow()
    {
        // 账号设备不参与 LAN/直连探活：其在线状态由账号 sync 的 online/hostRunning 统一维护，
        // 否则跨网或局域网探测无响应会把在线设备误置灰（保存/重命名后尤为明显）。
        var queries = VisibleDevices.Where(d => !d.IsAccountDevice).Select(d =>
        {
            var matchedTrusted = TrustedPeers.FirstOrDefault(tp =>
                (!string.IsNullOrEmpty(d.RemoteDeviceId) && tp.DeviceId == d.RemoteDeviceId) ||
                (!string.IsNullOrEmpty(d.DeviceCode) && tp.DeviceCode == d.DeviceCode));
            return new DeviceProbeQueryModel
            {
                Id = d.Id,
                Target = DeviceCodeFormatter.SanitizeForUse(d.Target),
                Pin = d.SavedPassword,
                EndpointId = matchedTrusted?.EndpointId ?? ""
            };
        }).ToList();

        if (queries.Count == 0) return;
        ProbeBridge.ProbeDevicesOnline(queries);
    }

    public bool SaveWanSettings(WanConfigModel cfg)
    {
        bool directChanged = cfg.AllowDirectInterface != WanAllowDirectInterface;
        bool serverChanged = !cfg.HasSameServerSettings(CurrentWanConfigModel());
        if (!HostBridge.SetWanConfig(cfg))
        {
            StatusLog = L10n.T("state.wan_save_failed");
            return false;
        }
        ApplyWanFields(cfg);
        ProbeBridge.SetWanConfig(cfg);
        DiagBridge.SetWanConfig(cfg);
        foreach (var s in _sessions.Values)
            s.Bridge.SetWanConfig(cfg);
        if (IsServiceModeActive)
        {
            PushServicePatchIfActive(new ServiceHostConfigPatch { WanConfig = cfg });
        }
        RefreshIdentitySnapshot(syncWanFields: !IsServiceModeActive);
        ProbeAllSavedDevicesNow();
        StatusLog = L10n.T(directChanged ? "state.direct_interface_saved"
            : (IsHostRunning && serverChanged) ? "state.wan_saved_restart" : "state.wan_saved");
        return true;
    }

    private static string GenerateTemporaryCode()
        => Random.Shared.Next(0, 100_000_000).ToString("D8");

    private void RefreshHostPinAfterInboundSession()
    {
        if (!IsHostRunning || _isApplyingHostPin || !RequirePinAlways)
            return;
        ApplyHostPinChange(GenerateTemporaryCode());
        if (IsHostRunning)
            StatusLog = L10n.T("assist.pin_refreshed_after_session");
        StateMutated?.Invoke();
    }

    public bool SetCustomHostPin(string pin)
    {
        string trimmed = (pin ?? "").Trim();
        if (trimmed.Length < 6 || trimmed.Length > 40)
            return false;
        ApplyHostPinChange(trimmed);
        StatusLog = L10n.T("assist.host_pin_updated");
        return true;
    }

    private void ApplyHostPinChange(string newPin)
    {
        newPin = (newPin ?? "").Trim();
        if (newPin.Length < 4 || _isApplyingHostPin)
            return;

        if (IsServiceModeActive)
        {
            var resp = ServiceIpcClient.SendSync(new ServiceIpcRequest
            {
                Cmd = "update_config",
                Config = new ServiceHostConfigPatch { HostPin = newPin },
                SinceLogId = _lastServiceLogId
            }, 2500);
            _suppressServicePush = true;
            try
            {
                HostPin = newPin;
                OnPropertyChanged(nameof(MaskedHostPin));
            }
            finally
            {
                _suppressServicePush = false;
            }
            if (resp is { Ok: true, Status: { } st })
                ApplyServiceStatus(st, syncWanFields: false);
            if (IsAccountLoggedIn) _ = AccountSyncNowAsync();
            StateMutated?.Invoke();
            return;
        }

        bool wasRunning = IsHostRunning;
        _isApplyingHostPin = true;
        try
        {
            if (wasRunning)
                StopHostService();
            HostPin = newPin;
            OnPropertyChanged(nameof(MaskedHostPin));
            if (wasRunning)
                StartHost();
            if (IsAccountLoggedIn) _ = AccountSyncNowAsync();
            StateMutated?.Invoke();
        }
        finally
        {
            _isApplyingHostPin = false;
        }
    }

    public void RegenerateHostPin(bool strong = false)
    {
        if (IsServiceModeActive)
        {
            var resp = ServiceIpcClient.SendSync(new ServiceIpcRequest
            {
                Cmd = "regenerate_pin",
                Strong = strong,
                SinceLogId = _lastServiceLogId
            }, 2500);
            if (resp is { Ok: true, Status: { } st })
            {
                ApplyServiceStatus(st, syncWanFields: false);
                return;
            }
        }
        string newPin = strong ? HostBridge.GenerateAccessCode(true) : GenerateTemporaryCode();
        ApplyHostPinChange(newPin);
    }

    public void ToggleHostService()
    {
        if (IsHostRunning)
            StopHostService();
        else
            StartHost();
    }

    public bool StartHost()
    {
        if (IsServiceModeActive)
        {
            var resp = ServiceIpcClient.SendSync(new ServiceIpcRequest
            {
                Cmd = "start_host",
                Port = HostPort,
                Pin = HostPin.Trim(),
                SinceLogId = _lastServiceLogId,
                Config = BuildCurrentServiceConfigPatch()
            }, 3000);
            if (resp is { Ok: true, Status: { } st })
            {
                ApplyServiceStatus(st, syncWanFields: false);
                if (IsAccountLoggedIn) _ = AccountSyncNowAsync();
                return true;
            }
            StatusLog = resp?.Error ?? L10n.T("state.host_start_fail");
            return false;
        }

        string preferred = HostPin.Trim();
        HostBridge.SetWanConfig(CurrentWanConfigModel());
        var res = HostBridge.StartHost(HostPort, string.IsNullOrEmpty(preferred) ? null : preferred);
        if (res == null)
        {
            StatusLog = L10n.T("state.host_start_fail");
            return false;
        }
        HostPort = res.Value.BoundPort;
        HostPin = res.Value.Pin;
        OnPropertyChanged(nameof(MaskedHostPin));
        IsHostRunning = true;
        if (_preventDisplaySleep)
            SleepPreventer.SetEnabled(true);
        RefreshIdentitySnapshot();
        ApplyAccountLink();
        StateMutated?.Invoke();
        if (IsAccountLoggedIn) _ = AccountSyncNowAsync();
        return true;
    }

    public void StopHostService()
    {
        _inboundClientCount = 0;
        if (IsServiceModeActive)
        {
            var resp = ServiceIpcClient.SendSync(new ServiceIpcRequest
            {
                Cmd = "stop_host",
                SinceLogId = _lastServiceLogId
            }, 2500);
            if (resp is { Status: { } st })
            {
                ApplyServiceStatus(st, syncWanFields: false);
            }
            else
            {
                IsHostRunning = false;
                ActiveStreamCount = 0;
                HostLinkBadge = "";
                _rawCoordStatus = "";
                CoordStatusText = L10n.T("host.coord_off");
                StatusLog = L10n.T("state.host_stopped");
                StateMutated?.Invoke();
            }
            if (IsAccountLoggedIn) _ = AccountSyncNowAsync();
            return;
        }

        MobileViewport.RestoreAll();
        CaptureManager.StopAll();
        ActiveStreamCount = 0;
        HostLinkBadge = "";
        CaptureManager.NetworkTier = StreamNetworkTier.Lan;
        HostBridge.StopHost();
        SleepPreventer.SetEnabled(false);
        IsHostRunning = false;
        _rawCoordStatus = "";
        CoordStatusText = L10n.T("host.coord_off");
        StatusLog = L10n.T("state.host_stopped");
        StateMutated?.Invoke();
        if (IsAccountLoggedIn) _ = AccountSyncNowAsync();
    }

    public void StopAllHostStreams()
    {
        CaptureManager.StopAll();
        ActiveStreamCount = 0;
        HostBridge.SendWindowTopology(Array.Empty<WindowTopologyItem>());
        MobileViewport.ScheduleDisconnectGraceRestore();
        StatusLog = L10n.T("state.host_streams_stopped");
    }

    private void EnsureAccountTimer()
    {
        if (_accountTimer != null) return;
        _accountTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _accountTimer.Tick += (_, _) =>
        {
            if (IsAccountLoggedIn) _ = AccountSyncNowAsync();
        };
        _accountTimer.Start();
    }

    private void ApplyAccountAuth(string serverUrl, string username, string token)
    {
        _accountServerUrl = AccountApiClient.NormalizeServerUrl(serverUrl);
        _accountUsername = username;
        _accountToken = token;
        _accountErrorText = "";
        _prefs.AccountServerUrl = _accountServerUrl;
        _prefs.AccountUsername = username;
        _prefs.AccountToken = token;
        _prefs.RemovedAccountDeviceIds = new List<string>();
        SavePrefs();
        OnPropertyChanged(nameof(AccountServerUrl));
        OnPropertyChanged(nameof(AccountUsername));
        OnPropertyChanged(nameof(AccountToken));
        OnPropertyChanged(nameof(IsAccountLoggedIn));
        OnPropertyChanged(nameof(AccountDisplayLabel));
        ApplyAccountLink();
    }

    /// <summary>
    /// 把账户服务上下文注入各桥（宿主 + 各会话），供跨网握手（T-06）使用：
    /// 被控端向信令服务器登记端点，控制端按设备码向账户服务/信令服务器解析并直连。
    /// </summary>
    private void ApplyAccountLink()
    {
        string url = _accountServerUrl ?? "";
        string token = _accountToken ?? "";
        string code = MyRawDeviceCode ?? "";
        try { HostBridge.SetAccountLink(url, token, code); } catch { }
        foreach (var s in _sessions.Values)
        {
            try { s.Bridge.SetAccountLink(url, token, code); } catch { }
        }
        if (IsServiceModeActive)
            PushServicePatchIfActive(BuildAccountLinkPatch());
    }

    private ServiceHostConfigPatch BuildAccountLinkPatch() => new()
    {
        AccountServerUrl = _accountServerUrl,
        AccountToken = _accountToken,
        AccountDeviceCode = MyRawDeviceCode
    };

    private async Task<(bool Ok, string Error)> CompleteAccountAuthAsync(string serverUrl, string username, string token)
    {
        ApplyAccountAuth(serverUrl, username, token);
        EnsureAccountTimer();
        _accountErrorText = "";
        AccountStatusText = L10n.T("account.syncing");
        if (AccountAutoHost && !IsHostRunning)
            StartHost();
        await AccountSyncNowAsync();
        StateMutated?.Invoke();
        return (true, "");
    }

    public async Task<(bool Ok, string Error)> AccountLoginAsync(string serverUrl, string username, string password)
    {
        string normalized = AccountApiClient.NormalizeServerUrl(serverUrl);
        var res = await _accountApi.LoginAsync(normalized, username.Trim(), password);
        if (!res.Ok) return (false, res.Error);
        return await CompleteAccountAuthAsync(normalized, res.Username, res.Token);
    }

    public async Task<(bool Ok, string Error)> AccountRegisterAsync(string serverUrl, string username, string password)
    {
        string normalized = AccountApiClient.NormalizeServerUrl(serverUrl);
        var res = await _accountApi.RegisterAsync(normalized, username.Trim(), password);
        if (!res.Ok) return (false, res.Error);
        return await CompleteAccountAuthAsync(normalized, res.Username, res.Token);
    }

    public async Task AccountLogoutAsync()
    {
        string token = _accountToken;
        string url = _accountServerUrl;
        _accountToken = "";
        _accountUsername = "";
        _accountErrorText = "";
        _accountStatusText = "";
        _accountPeerOnlineCount = 0;
        _prefs.AccountToken = "";
        _prefs.AccountUsername = "";
        _prefs.RemovedAccountDeviceIds = new List<string>();
        SavePrefs();
        DeviceBook.ClearAccountDevices();
        ApplyAccountLink();
        OnPropertyChanged(nameof(AccountToken));
        OnPropertyChanged(nameof(AccountUsername));
        OnPropertyChanged(nameof(IsAccountLoggedIn));
        OnPropertyChanged(nameof(AccountDisplayLabel));
        OnPropertyChanged(nameof(AccountStatusText));
        OnPropertyChanged(nameof(AccountErrorText));
        OnPropertyChanged(nameof(AccountPeerOnlineCount));
        StateMutated?.Invoke();
        if (!string.IsNullOrEmpty(token))
            await _accountApi.LogoutAsync(url, token);
    }

    public async Task<bool> AccountSyncNowAsync()
    {
        if (!IsAccountLoggedIn || _accountSyncInFlight) return false;
        _accountSyncInFlight = true;
        try
        {
            // 首次同步前先等服务状态探测落地，避免在服务模式下先用用户态身份上报/登记信令，
            // 造成账号里短暂出现重复设备且信令以错误设备码登记。
            if (!_serviceProbeCompleted && string.IsNullOrWhiteSpace(_customConfigDir))
            {
                _ = RefreshServiceStateAsync(initialSync: true);
                for (int i = 0; i < 40 && !_serviceProbeCompleted; i++)
                    await Task.Delay(50);
            }
            // 服务模式激活时，对外广播/监听的被控端是服务宿主（SYSTEM），账号上报必须使用它的身份，
            // 否则账号设备码与局域网发现里广播的设备码不一致，对方按设备码连接会找不到设备。
            if (!IsServiceModeActive)
            {
                var snap = HostBridge.GetIdentitySnapshot();
                if (snap != null)
                {
                    if (!string.IsNullOrWhiteSpace(snap.DeviceId)) _myDeviceId = snap.DeviceId;
                    if (!string.IsNullOrWhiteSpace(snap.DeviceName)) _myDeviceName = snap.DeviceName;
                    if (!string.IsNullOrWhiteSpace(snap.DeviceCode)) MyRawDeviceCode = snap.DeviceCode;
                }
            }
            if (string.IsNullOrWhiteSpace(_myDeviceId))
            {
                AccountErrorText = L10n.T("account.err_no_identity");
                StateMutated?.Invoke();
                return false;
            }
            string deviceName = GetBaseLocalDeviceName();
            WallpaperSnapshot? wallpaperSnap = null;
            try
            {
                wallpaperSnap = await Task.Run(DesktopWallpaperProvider.GetCurrentSnapshot);
            }
            catch
            {
            }
            string localWallpaperHash = wallpaperSnap?.Hash ?? "";
            string? wallpaperBase64 = null;
            if (wallpaperSnap != null && !string.IsNullOrEmpty(localWallpaperHash) &&
                !string.Equals(localWallpaperHash, _serverWallpaperHash, StringComparison.Ordinal))
            {
                wallpaperBase64 = Convert.ToBase64String(wallpaperSnap.JpegBytes);
            }
            string selfMachineId = MachineIdentity.MachineId;
            ApplyAccountLink();
            var res = await _accountApi.ReportDeviceAsync(
                _accountServerUrl,
                _accountToken,
                _myDeviceId,
                deviceName,
                MyRawDeviceCode,
                IsHostRunning,
                localWallpaperHash,
                wallpaperBase64,
                selfMachineId,
                IsHostRunning ? (int)HostPort : 0);
            if (res.Unauthorized)
            {
                ClearAccountSessionState(res.Error);
                return false;
            }
            if (!res.Ok)
            {
                AccountErrorText = res.Error;
                AccountStatusText = L10n.T("account.sync_failed");
                StateMutated?.Invoke();
                return false;
            }
            AccountErrorText = "";
            XingDuLogger.Shared.Info("ACCOUNT", $"sync ok self={_myDeviceId} devices={res.Devices.Count} hostRunning={IsHostRunning}");
            var selfInfo = res.Devices.FirstOrDefault(d => d.DeviceId == _myDeviceId)
                ?? res.Devices.FirstOrDefault(d => IsSameMachine(d, selfMachineId));
            if (selfInfo != null)
                ApplySyncedCloudDeviceName(selfInfo.CustomName);
            string serverSelfWallpaperHash = selfInfo?.WallpaperHash ?? "";
            if (wallpaperBase64 != null && string.IsNullOrEmpty(serverSelfWallpaperHash))
                _serverWallpaperHash = localWallpaperHash;
            else
                _serverWallpaperHash = serverSelfWallpaperHash;
            var visibleDevices = FilterRemovedAccountDevices(res.Devices);
            DeviceBook.SyncAccountDevices(visibleDevices, _myDeviceId, selfMachineId);
            int peerOnline = visibleDevices.Count(d => d.DeviceId != _myDeviceId && !IsSameMachine(d, selfMachineId) && d.Online);
            XingDuLogger.Shared.Info("ACCOUNT", $"synced book={DeviceBook.Devices.Count} peers_online={peerOnline}");
            AccountPeerOnlineCount = peerOnline;
            AccountStatusText = L10n.F("account.synced_peers", AccountPeerOnlineCount);
            StateMutated?.Invoke();
            _ = SyncAccountDeviceCoversAsync(visibleDevices, selfMachineId);
            return true;
        }
        catch (Exception ex)
        {
            XingDuLogger.Shared.Error("ACCOUNT", $"sync failed: {ex}");
            AccountErrorText = ex.Message;
            AccountStatusText = L10n.T("account.sync_failed");
            StateMutated?.Invoke();
            return false;
        }
        finally
        {
            _accountSyncInFlight = false;
        }
    }

    private static bool IsSameMachine(AccountDeviceInfo info, string selfMachineId)
    {
        return !string.IsNullOrWhiteSpace(selfMachineId) && !string.IsNullOrWhiteSpace(info.MachineId) &&
               string.Equals(info.MachineId.Trim(), selfMachineId.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private async Task SyncAccountDeviceCoversAsync(IReadOnlyList<AccountDeviceInfo> devices, string selfMachineId)
    {
        if (_coverSyncInFlight || !IsAccountLoggedIn) return;
        _coverSyncInFlight = true;
        try
        {
            bool anyChanged = false;
            foreach (var info in devices)
            {
                if (string.IsNullOrWhiteSpace(info.DeviceId) || info.DeviceId == _myDeviceId) continue;
                if (IsSameMachine(info, selfMachineId)) continue;
                if (string.IsNullOrWhiteSpace(info.WallpaperHash)) continue;
                string expectedPath = DeviceBook.GetCoverPath(info.DeviceId, info.WallpaperHash);
                if (File.Exists(expectedPath))
                {
                    DeviceBook.UpdateAccountDeviceWallpaper(info.DeviceId, info.WallpaperHash, expectedPath);
                    continue;
                }
                byte[]? bytes = await _accountApi.GetDeviceWallpaperAsync(_accountServerUrl, _accountToken, info.DeviceId);
                if (bytes == null || bytes.Length == 0) continue;
                Directory.CreateDirectory(DeviceBook.CoverCacheDir);
                string tmpPath = expectedPath + ".tmp";
                await File.WriteAllBytesAsync(tmpPath, bytes);
                File.Move(tmpPath, expectedPath, overwrite: true);
                DeviceBook.UpdateAccountDeviceWallpaper(info.DeviceId, info.WallpaperHash, expectedPath);
                anyChanged = true;
            }
            if (anyChanged)
                StateMutated?.Invoke();
        }
        catch (Exception ex)
        {
            XingDuLogger.Shared.Info("ACCOUNT", $"cover sync failed: {ex.Message}");
        }
        finally
        {
            _coverSyncInFlight = false;
        }
    }

    public void StartDiscovery()
    {
        RefreshIdentitySnapshot(syncWanFields: true);
        _ = RefreshServiceStateAsync(initialSync: true);
        ProbeBridge.StartDiscovery();
        ProbeAllSavedDevicesNow();

        _discoveryTimer?.Stop();
        _discoveryTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(2.0)
        };
        _discoveryTimer.Tick += (_, _) =>
        {
            var peers = ProbeBridge.ListPeers();
            DiscoveredPeers.Clear();
            foreach (var p in peers)
                DiscoveredPeers.Add(p);

            if (string.IsNullOrWhiteSpace(_customConfigDir))
            {
                _ = RefreshServiceStateAsync(initialSync: !_serviceInitialSyncDone);
            }

            if (IsHostRunning && !IsServiceModeActive)
                RefreshIdentitySnapshot(syncWanFields: false);

            _presenceTickCounter++;
            if (_presenceTickCounter % 60 == 0)
            {
                ProbeAllSavedDevicesNow();
            }
            StateMutated?.Invoke();
        };
        _discoveryTimer.Start();

        EnsureAccountTimer();
        if (IsAccountLoggedIn)
        {
            if (AccountAutoHost && !IsHostRunning)
                StartHost();
            _ = AccountSyncNowAsync();
        }
    }

    public void RevokeTrustedPeer(TrustedPeerModel peer)
    {
        Tailscale.Forget(peer.DeviceId);
        HostBridge.RemoveTrustedPeer(peer.DeviceId);
        ProbeBridge.RemoveTrustedPeer(peer.DeviceId);
        foreach (var s in _sessions.Values)
            s.Bridge.RemoveTrustedPeer(peer.DeviceId);
        if (IsServiceModeActive)
        {
            _ = ServiceIpcClient.SendAsync(new ServiceIpcRequest
            {
                Cmd = "revoke_trusted_peer",
                DeviceId = peer.DeviceId
            });
        }
        RefreshIdentitySnapshot();
        StatusLog = L10n.F("state.trust_revoked", peer.DeviceName);
        StateMutated?.Invoke();
    }

    public void RevokeAllInboundTrust()
    {
        HostBridge.RevokeAllInboundTrust();
        ProbeBridge.RevokeAllInboundTrust();
        foreach (var s in _sessions.Values)
            s.Bridge.RevokeAllInboundTrust();
        if (IsServiceModeActive)
        {
            _ = ServiceIpcClient.SendAsync(new ServiceIpcRequest
            {
                Cmd = "revoke_all_inbound_trust"
            });
        }
        RefreshIdentitySnapshot();
        StatusLog = L10n.T("state.trust_revoked_all");
        StateMutated?.Invoke();
    }

    // ========================================================================
    // Windows Background Service Mode (XingDuService + Session-1 SYSTEM Host)
    // ========================================================================

    private ServiceHostConfigPatch BuildCurrentServiceConfigPatch() => new()
    {
        AutoStartHost = true,
        HostPort = _hostPort,
        HostPin = _hostPin.Trim(),
        TargetFps = _targetFps,
        DynamicResolutionBoost = _dynamicResolutionBoost,
        RemoteAudioEnabled = _remoteAudioEnabled,
        MuteHostAudioDuringRemote = _muteHostAudioDuringRemote,
        ClipboardSyncEnabled = _clipboardSyncEnabled,
        NotificationSyncEnabled = _notificationSyncEnabled,
        SilentClickMode = _silentClickMode,
        HoverCursorSync = _hoverCursorSync,
        PreventDisplaySleep = _preventDisplaySleep,
        AppLanguage = L10n.Selection.ToCode(),
        DeviceName = LocalDeviceName,
        RequirePinAlways = RequirePinAlways,
        WanConfig = CurrentWanConfigModel(),
        AccountServerUrl = _accountServerUrl,
        AccountToken = _accountToken,
        AccountDeviceCode = MyRawDeviceCode
    };

    private void PushServicePatchIfActive(ServiceHostConfigPatch patch)
    {
        if (!IsServiceModeActive || _suppressServicePush)
            return;
        _ = Task.Run(async () =>
        {
            var resp = await ServiceIpcClient.SendAsync(new ServiceIpcRequest
            {
                Cmd = "update_config",
                Config = patch,
                SinceLogId = _lastServiceLogId
            }, 2000).ConfigureAwait(false);
            if (resp is { Ok: true, Status: { } st })
            {
                System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
                    ApplyServiceStatus(st, syncWanFields: false));
            }
            // An older background service can acknowledge the patch while silently
            // ignoring a new property. Check what it actually read back.
            if (patch.WanConfig is { } wan &&
                (resp?.Ok != true || resp.Status?.WanConfig?.AllowDirectInterface != wan.AllowDirectInterface))
            {
                System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
                {
                    if (WanAllowDirectInterface == wan.AllowDirectInterface)
                        StatusLog = L10n.T("state.wan_service_unconfirmed");
                });
            }
        });
    }

    private void SchedulePinPushToService(string pin)
    {
        if (!IsServiceModeActive || _suppressServicePush)
            return;
        string trimmed = pin.Trim();
        if (trimmed.Length < 4)
            return;

        _pinSyncDebounceCts?.Cancel();
        var cts = new CancellationTokenSource();
        _pinSyncDebounceCts = cts;
        var ct = cts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(550, ct).ConfigureAwait(false);
                if (!ct.IsCancellationRequested && IsServiceModeActive)
                {
                    await ServiceIpcClient.SendAsync(new ServiceIpcRequest
                    {
                        Cmd = "update_config",
                        Config = new ServiceHostConfigPatch { HostPin = trimmed }
                    }, 2000, ct).ConfigureAwait(false);
                }
            }
            catch
            {
            }
        }, ct);
    }

    public async Task RefreshServiceStateAsync(bool initialSync = false)
    {
        if (!string.IsNullOrWhiteSpace(_customConfigDir) || _servicePollInFlight)
            return;
        _servicePollInFlight = true;
        try
        {
            var svcInfo = await Task.Run(WindowsServiceManager.QueryStatus).ConfigureAwait(false);
            bool userStartup = _cachedUserStartupEnabled;
            if (!svcInfo.IsInstalled && (initialSync || !_userStartupChecked))
            {
                userStartup = await Task.Run(WindowsServiceManager.IsUserStartupEnabled).ConfigureAwait(false);
                _cachedUserStartupEnabled = userStartup;
                _userStartupChecked = true;
            }

            ServiceIpcResponse? ipcResp = null;
            if (svcInfo.IsRunning)
            {
                ipcResp = await ServiceIpcClient.GetStatusAsync(_lastServiceLogId, 1000).ConfigureAwait(false);
            }

            System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                IsServiceInstalled = svcInfo.IsInstalled;
                IsServiceRunning = svcInfo.IsRunning;
                LaunchAtStartup = svcInfo.IsInstalled ? svcInfo.IsAutoStart : userStartup;

                if (svcInfo.IsRunning && ipcResp is { Ok: true, Status: { } st })
                {
                    bool enteredServiceMode = !IsServiceModeActive;
                    if (enteredServiceMode && IsHostRunning)
                    {
                        // Stop any redundant in-process Host so the SYSTEM service exclusively owns Host networking.
                        CaptureManager.StopAll();
                        HostBridge.StopHost();
                        SleepPreventer.SetEnabled(false);
                    }
                    IsServiceModeActive = true;
                    bool shouldSyncWan = initialSync || !_serviceInitialSyncDone || enteredServiceMode;
                    _serviceInitialSyncDone = true;
                    // 先应用服务态身份（设备码/设备ID），再向服务推送账户链路，避免把用户态设备码推给服务宿主。
                    ApplyServiceStatus(st, syncWanFields: shouldSyncWan);
                    if (enteredServiceMode && IsAccountLoggedIn)
                        PushServicePatchIfActive(BuildAccountLinkPatch());
                    _serviceProbeCompleted = true;
                }
                else
                {
                    bool leftServiceMode = IsServiceModeActive;
                    IsServiceModeActive = false;
                    _serviceProbeCompleted = true;
                    if (leftServiceMode)
                    {
                        IsHostRunning = false;
                        ActiveStreamCount = 0;
                        HostLinkBadge = "";
                        _rawCoordStatus = "";
                        CoordStatusText = L10n.T("host.coord_off");
                        RefreshIdentitySnapshot(syncWanFields: false);
                    }
                    StateMutated?.Invoke();
                }
            });
        }
        catch
        {
        }
        finally
        {
            _servicePollInFlight = false;
        }
    }

    private void ApplyServiceStatus(ServiceHostStatusDto st, bool syncWanFields)
    {
        bool desiredTempOnly = _prefs.HostVerifyMode != "trusted_bypass";
        bool serviceVerifyMismatch = st.RequirePinAlways != desiredTempOnly;
        bool pinChangedFromService = false;
        _suppressServicePush = true;
        try
        {
            IsHostRunning = st.IsHostRunning;
            ActiveStreamCount = st.ActiveStreamCount;
            HostPort = st.HostPort > 0 ? st.HostPort : (ushort)39481;
            AutoStartHostOnLaunch = true;

            bool recentLocalPinEdit = Environment.TickCount64 - _lastLocalPinEditTickMs < 1500;
            if (!recentLocalPinEdit && !string.IsNullOrEmpty(st.HostPin) && st.HostPin != _hostPin)
            {
                HostPin = st.HostPin;
                pinChangedFromService = true;
                OnPropertyChanged(nameof(MaskedHostPin));
            }

            if (!string.IsNullOrEmpty(st.FormattedCode))
                MyFormattedDeviceCode = st.FormattedCode;
            if (!string.IsNullOrEmpty(st.DeviceCode))
                MyRawDeviceCode = st.DeviceCode;
            if (!string.IsNullOrEmpty(st.DeviceId))
                _myDeviceId = st.DeviceId;
            if (!string.IsNullOrEmpty(st.DeviceName))
                _myDeviceName = st.DeviceName;
            MyHostTicket = st.HostTicket ?? "";

            if (st.IsHostRunning && !string.IsNullOrEmpty(st.RawCoordStatus))
            {
                _rawCoordStatus = st.RawCoordStatus;
                CoordStatusText = L10n.TranslateCoreMessage(st.RawCoordStatus);
            }
            else if (!st.IsHostRunning)
            {
                _rawCoordStatus = "";
                CoordStatusText = L10n.T("host.coord_off");
            }

            HostLinkBadge = st.HostLinkBadge ?? "";

            var merged = new Dictionary<string, TrustedPeerModel>();
            foreach (var p in st.TrustedPeers)
                merged[p.DeviceId] = p;
            foreach (var s in _sessions.Values)
            {
                var sSnap = s.Bridge.GetIdentitySnapshot();
                if (sSnap == null) continue;
                foreach (var p in sSnap.TrustedPeers)
                {
                    if (!merged.TryGetValue(p.DeviceId, out var ex) || p.LastConnectedMs >= ex.LastConnectedMs)
                        merged[p.DeviceId] = p;
                }
            }

            var sortedTrusted = merged.Values.OrderByDescending(p => p.LastConnectedMs).ToList();
            TrustedPeers.Clear();
            foreach (var tp in sortedTrusted)
                TrustedPeers.Add(tp);
            DeviceBook.SyncFromTrustedPeers(sortedTrusted);

            if (syncWanFields && st.WanConfig != null)
                ApplyWanFields(st.WanConfig);
            RequirePinAlways = desiredTempOnly;

            if (st.RecentLogs is { Count: > 0 })
            {
                foreach (var log in st.RecentLogs)
                {
                    if (log.Id <= _lastServiceLogId) continue;
                    _lastServiceLogId = log.Id;
                    var level = Enum.IsDefined(typeof(XingDuLogLevel), log.Level)
                        ? (XingDuLogLevel)log.Level
                        : XingDuLogLevel.Info;
                    LogEntries.Add(new XingDuLogEntry(log.Id + 1_000_000_000UL, level, $"SVC/{log.Category}", log.Formatted));
                    while (LogEntries.Count > 400)
                        LogEntries.RemoveAt(0);
                }
            }

            StateMutated?.Invoke();
        }
        finally
        {
            _suppressServicePush = false;
        }
        if (pinChangedFromService && IsAccountLoggedIn)
            _ = AccountSyncNowAsync();
        if (serviceVerifyMismatch)
            PushServicePatchIfActive(new ServiceHostConfigPatch { RequirePinAlways = desiredTempOnly });
    }

    public async Task InstallAndEnableWindowsServiceAsync()
    {
        if (IsServiceBusy) return;
        if (!IsRunningAsAdministrator)
        {
            RelaunchAsAdministrator();
            return;
        }

        IsServiceBusy = true;
        StatusLog = L10n.T("svc.log_installing");
        StateMutated?.Invoke();
        try
        {
            // Free UDP port 39481 before starting XingDuService so the SYSTEM worker binds cleanly.
            if (!IsServiceModeActive && IsHostRunning)
                StopHostService();

            string userDir = !string.IsNullOrWhiteSpace(_customConfigDir)
                ? _customConfigDir.Trim()
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "XingDu");

            // Pre-seed ProgramData with the user's current identity & Host settings before starting SCM service.
            XingDuServiceConstants.MigrateUserConfigToProgramDataIfNeeded(userDir);
            var seededCfg = ServiceHostConfigStore.Load(XingDuServiceConstants.ServiceHostConfigPath);
            seededCfg.AutoStartHost = true;
            seededCfg.HostPort = _hostPort;
            if (!string.IsNullOrWhiteSpace(_hostPin)) seededCfg.HostPin = _hostPin.Trim();
            seededCfg.TargetFps = _targetFps;
            seededCfg.DynamicResolutionBoost = _dynamicResolutionBoost;
            seededCfg.RemoteAudioEnabled = _remoteAudioEnabled;
            seededCfg.MuteHostAudioDuringRemote = _muteHostAudioDuringRemote;
            seededCfg.ClipboardSyncEnabled = _clipboardSyncEnabled;
            seededCfg.NotificationSyncEnabled = _notificationSyncEnabled;
            seededCfg.SilentClickMode = _silentClickMode;
            seededCfg.HoverCursorSync = _hoverCursorSync;
            seededCfg.PreventDisplaySleep = _preventDisplaySleep;
            seededCfg.AppLanguage = L10n.Selection.ToCode();
            seededCfg.WanConfig = CurrentWanConfigModel();
            ServiceHostConfigStore.Save(XingDuServiceConstants.ServiceHostConfigPath, seededCfg);

            string? err = null;
            bool ok = await Task.Run(() =>
                WindowsServiceManager.InstallOrUpdateAndStart(Environment.ProcessPath, userDir, out err)
            ).ConfigureAwait(true);

            if (!ok)
            {
                StatusLog = L10n.F("svc.log_install_fail", err ?? "Unknown");
                XingDuLogger.Shared.Error("SERVICE", $"InstallAndEnableWindowsService failed: {err}");
                return;
            }

            await WaitForServicePipeReadyAsync(5500).ConfigureAwait(true);
            _cachedUserStartupEnabled = false;
            _userStartupChecked = true;
            StatusLog = L10n.T("svc.log_installed");
            XingDuLogger.Shared.Info("SERVICE", "XingDuService installed and running.");
        }
        finally
        {
            IsServiceBusy = false;
            StateMutated?.Invoke();
        }
    }

    public async Task StartWindowsServiceAsync()
    {
        if (IsServiceBusy) return;
        if (!IsRunningAsAdministrator)
        {
            RelaunchAsAdministrator();
            return;
        }

        IsServiceBusy = true;
        StatusLog = L10n.T("svc.log_starting");
        StateMutated?.Invoke();
        try
        {
            if (!IsServiceModeActive && IsHostRunning)
                StopHostService();

            string? err = null;
            bool ok = await Task.Run(() => WindowsServiceManager.StartExistingService(out err)).ConfigureAwait(true);
            if (!ok)
            {
                StatusLog = L10n.F("svc.log_start_fail", err ?? "Unknown");
                return;
            }
            await WaitForServicePipeReadyAsync(5500).ConfigureAwait(true);
            StatusLog = L10n.T("svc.log_started");
        }
        finally
        {
            IsServiceBusy = false;
            StateMutated?.Invoke();
        }
    }

    public async Task RestartWindowsServiceAsync()
    {
        if (IsServiceBusy) return;
        if (!IsRunningAsAdministrator)
        {
            RelaunchAsAdministrator();
            return;
        }

        IsServiceBusy = true;
        StatusLog = L10n.T("svc.log_restarting");
        StateMutated?.Invoke();
        try
        {
            string? err = null;
            bool ok = await Task.Run(() => WindowsServiceManager.RestartService(out err)).ConfigureAwait(true);
            if (!ok)
            {
                StatusLog = L10n.F("svc.log_start_fail", err ?? "Unknown");
                return;
            }
            _lastServiceLogId = 0;
            await WaitForServicePipeReadyAsync(5500).ConfigureAwait(true);
            StatusLog = L10n.T("svc.log_restarted");
        }
        finally
        {
            IsServiceBusy = false;
            StateMutated?.Invoke();
        }
    }

    public async Task UninstallWindowsServiceAsync()
    {
        if (IsServiceBusy) return;
        if (!IsRunningAsAdministrator)
        {
            RelaunchAsAdministrator();
            return;
        }

        IsServiceBusy = true;
        StatusLog = L10n.T("svc.log_uninstalling");
        StateMutated?.Invoke();
        try
        {
            string? err = null;
            bool ok = await Task.Run(() => WindowsServiceManager.UninstallService(out err)).ConfigureAwait(true);
            if (!ok)
            {
                StatusLog = L10n.F("svc.log_uninstall_fail", err ?? "Unknown");
                return;
            }
            IsServiceInstalled = false;
            IsServiceRunning = false;
            IsServiceModeActive = false;
            IsHostRunning = false;
            ActiveStreamCount = 0;
            HostLinkBadge = "";
            _rawCoordStatus = "";
            CoordStatusText = L10n.T("host.coord_off");
            _serviceInitialSyncDone = false;
            _serviceProbeCompleted = false;
            _userStartupChecked = false;
            LaunchAtStartup = await Task.Run(WindowsServiceManager.IsUserStartupEnabled).ConfigureAwait(true);
            _cachedUserStartupEnabled = LaunchAtStartup;
            _userStartupChecked = true;
            RefreshIdentitySnapshot(syncWanFields: false);
            StatusLog = L10n.T("svc.log_uninstalled");
        }
        finally
        {
            IsServiceBusy = false;
            StateMutated?.Invoke();
        }
    }

    public async Task SetLaunchAtStartupAsync(bool enabled)
    {
        if (IsServiceBusy) return;
        IsServiceBusy = true;
        StateMutated?.Invoke();
        try
        {
            string? err = null;
            bool ok;
            if (IsServiceInstalled)
            {
                if (!IsRunningAsAdministrator)
                {
                    RelaunchAsAdministrator();
                    return;
                }
                ok = await Task.Run(() => WindowsServiceManager.SetServiceAutoStart(enabled, out err)).ConfigureAwait(true);
                if (ok)
                {
                    LaunchAtStartup = enabled;
                    _cachedUserStartupEnabled = false;
                    _userStartupChecked = true;
                }
            }
            else
            {
                bool isAdmin = IsRunningAsAdministrator;
                ok = await Task.Run(() =>
                    WindowsServiceManager.SetUserStartupEnabled(enabled, Environment.ProcessPath, isAdmin, out err)
                ).ConfigureAwait(true);
                if (ok)
                {
                    LaunchAtStartup = enabled;
                    _cachedUserStartupEnabled = enabled;
                    _userStartupChecked = true;
                }
            }

            if (ok)
            {
                StatusLog = enabled ? L10n.T("svc.log_autostart_on") : L10n.T("svc.log_autostart_off");
            }
            else
            {
                StatusLog = L10n.F("svc.log_autostart_fail", err ?? "Unknown");
            }
        }
        finally
        {
            IsServiceBusy = false;
            StateMutated?.Invoke();
        }
    }

    private async Task WaitForServicePipeReadyAsync(int maxWaitMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < maxWaitMs)
        {
            await RefreshServiceStateAsync(initialSync: true).ConfigureAwait(true);
            if (IsServiceModeActive)
                return;
            await Task.Delay(300).ConfigureAwait(true);
        }
        await RefreshServiceStateAsync(initialSync: true).ConfigureAwait(true);
    }

    private readonly SemaphoreSlim _appListPushGate = new(1, 1);

    private void PushHostAppListToClient() => PushHostAppListToClient(includeInstalled: false);

    private void PushHostAppListToClient(bool includeInstalled)
    {
        _ = Task.Run(async () =>
        {
            await _appListPushGate.WaitAsync().ConfigureAwait(false);
            try
            {
                var apps = WindowCatalog.BuildHostAppSummaries(includeInstalled, MobileViewport, LocalDeviceName);
                HostBridge.SendAppList(apps);
                XingDuLogger.Shared.Info("HOST", $"sent app list count={apps.Count} admin={IsRunningAsAdministrator}");

                System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
                {
                    NotificationMonitor.UpdateWatchedApps(
                        apps.Where(a => a.BundleId != MultiWindowCaptureManager.FullDesktopBundleId)
                            .Select(a => (a.BundleId, a.Name))
                    );
                });
            }
            catch (Exception ex)
            {
                string detail = string.IsNullOrWhiteSpace(ex.Message)
                    ? ex.GetType().FullName ?? "UnknownError"
                    : $"{ex.GetType().Name}: {ex.Message}";
                XingDuLogger.Shared.Error("HOST", $"PushHostAppListToClient failed: {ex}");
                System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
                {
                    StatusLog = L10n.F("state.host_applist_fail", detail);
                });
            }
            finally
            {
                _appListPushGate.Release();
            }
        });
    }

    private void EnqueueClipboardFile(string filePath)
    {
        const uint key = 0;
        if (!_pendingDroppedFiles.TryGetValue(key, out var list))
        {
            list = new List<string>();
            _pendingDroppedFiles[key] = list;
        }
        list.Add(filePath);

        if (_pendingDropCts.Remove(key, out var old)) old.Cancel();
        var cts = new CancellationTokenSource();
        _pendingDropCts[key] = cts;
        var ct = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(140, ct);
                System.Windows.Application.Current?.Dispatcher.Invoke(() =>
                {
                    _pendingDropCts.Remove(key);
                    if (_pendingDroppedFiles.Remove(key, out var files) && files.Count > 0)
                        ClipboardSync.ApplyRemoteClipboardFiles(files);
                });
            }
            catch
            {
            }
        }, ct);
    }

    private void EnqueueDroppedFileForPaste(uint windowId, string filePath)
    {
        if (!_pendingDroppedFiles.TryGetValue(windowId, out var list))
        {
            list = new List<string>();
            _pendingDroppedFiles[windowId] = list;
        }
        list.Add(filePath);

        if (_pendingDropCts.Remove(windowId, out var old)) old.Cancel();
        var cts = new CancellationTokenSource();
        _pendingDropCts[windowId] = cts;
        var ct = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(140, ct);
                System.Windows.Application.Current?.Dispatcher.Invoke(() =>
                {
                    _pendingDropCts.Remove(windowId);
                    if (!_pendingDroppedFiles.Remove(windowId, out var files) || files.Count == 0)
                        return;

                    ClipboardSync.ApplyRemoteClipboardFiles(files, forceWriteForDropPaste: true);
                    InputInjector.PasteDroppedFiles(windowId, files);
                    StatusLog = L10n.F("state.host_pasted_drops", files.Count);
                });
            }
            catch
            {
            }
        }, ct);
    }

    // ========================================================================
    // Clipboard Helpers & Diagnostics
    // ========================================================================

    public void CopyTextWithoutSyncEcho(string text, string statusMessage)
    {
        try
        {
            System.Windows.Forms.Clipboard.SetText(text, System.Windows.Forms.TextDataFormat.UnicodeText);
            ClipboardSync.IgnoreCurrentClipboardChange();
            StatusLog = statusMessage;
        }
        catch
        {
        }
    }

    public void CopyMyDeviceCode()
        => CopyTextWithoutSyncEcho(MyFormattedDeviceCode, L10n.F("state.copied_code", MyFormattedDeviceCode));

    public void CopyInvitationBundle()
    {
        string invite = L10n.F("state.invite_text", MyFormattedDeviceCode, HostPin);
        CopyTextWithoutSyncEcho(invite, L10n.T("state.copied_invite"));
    }

    public void CopyMyHostTicket()
    {
        RefreshIdentitySnapshot();
        if (string.IsNullOrEmpty(MyHostTicket))
        {
            StatusLog = L10n.T("state.ticket_need_host");
            return;
        }
        CopyTextWithoutSyncEcho(MyHostTicket, L10n.T("state.copied_ticket"));
    }

    public void CopyDiagnosticLogs()
    {
        string connDesc = string.Join(",", ConnectedSessions.Select(s => $"{s.Alias}({s.OpenWindowCount}w)"));
        var roles = new List<string>();
        if (IsHostRunning) roles.Add($"Host(port={HostPort}, streams={ActiveStreamCount})");
        if (!string.IsNullOrEmpty(connDesc)) roles.Add($"MultiClient[{connDesc}]");
        string role = roles.Count > 0 ? string.Join(" + ", roles) : "Idle";
        string caps = $"Admin={IsRunningAsAdministrator}, ServiceInstalled={IsServiceInstalled}, ServiceActive={IsServiceModeActive}, Silent={SilentClickMode}, DynRes={DynamicResolutionBoost}";
        string snap = $"savedDevices={DeviceBook.Devices.Count} activeSessions={ConnectedHostCount} totalWindows={TotalOpenRemoteWindows}";

        string report = XingDuLogger.Shared.BuildDiagnosticReport(
            $"{AppVersion.Display}-windows",
            role,
            CaptureScheme,
            caps,
            snap,
            SelectedLogLevel
        );
        CopyTextWithoutSyncEcho(report, L10n.T("state.copied_logs"));
    }

    public void RevealLogDirectoryInExplorer()
    {
        try
        {
            if (File.Exists(XingDuLogger.Shared.LogFilePath))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{XingDuLogger.Shared.LogFilePath}\"")
                {
                    UseShellExecute = true
                });
            }
            else
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{XingDuLogger.Shared.LogDirectoryPath}\"")
                {
                    UseShellExecute = true
                });
            }
        }
        catch
        {
        }
    }

    public void ClearDiagnosticLogs()
    {
        XingDuLogger.Shared.Clear();
        LogEntries.Clear();
        StatusLog = L10n.T("state.cleared_logs");
    }

    public void RelaunchAsAdministrator()
    {
        string? exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe) || !File.Exists(exe)) return;
        bool wasHostRunning = IsHostRunning;
        try
        {
            var proc = Process.Start(new ProcessStartInfo(exe)
            {
                UseShellExecute = true,
                Verb = "runas",
                Arguments = wasHostRunning ? "--relaunch-admin --autostart-host" : "--relaunch-admin"
            });
            if (proc != null)
            {
                if (System.Windows.Application.Current is XingDuApplication app)
                    app.ShutdownCleanly();
                else
                    System.Windows.Application.Current?.Shutdown();
            }
        }
        catch
        {
            StatusLog = L10n.T("state.admin_cancelled");
        }
    }

    public void Dispose()
    {
        L10n.LanguageChanged -= OnLanguageChanged;
        try { _pinSyncDebounceCts?.Cancel(); } catch { }
        try { _pinSyncDebounceCts?.Dispose(); } catch { }
        _pinSyncDebounceCts = null;
        _discoveryTimer?.Stop();
        ClipboardSync.Stop();
        NotificationMonitor.Dispose();
        ClientNotificationManager.Dispose();
        CommunityFeed.Dispose();
        CaptureManager.AudioStreamer.Dispose();
        CaptureManager.Dispose();
        InputInjector.Dispose();
        SleepPreventer.Dispose();

        foreach (var s in _sessions.Values)
            s.Dispose();
        _sessions.Clear();

        Tailscale.Dispose();
        HostBridge.Dispose();
        ProbeBridge.Dispose();
        DiagBridge.Dispose();
    }

    // ========================================================================
    // Link Health Diagnostics ("链路检测")
    // ========================================================================

    public string? DiagSelectedDeviceId { get; private set; }
    public string DiagPasswordInput { get; set; } = "";
    public bool DiagRememberPassword { get; set; } = true;
    public bool DiagNeedsPasswordPrompt { get; private set; }
    /// True while any probe is in flight (it may belong to a device other than the selected one).
    public bool DiagIsRunning { get; private set; }
    /// Device whose probe is currently in flight; stage/progress below belong to this device.
    public string? DiagTestingDeviceId { get; private set; }
    public string DiagStageKey { get; private set; } = "";
    public double DiagProgressValue { get; private set; }
    public string DiagOptimizationFeedback { get; private set; } = "";
    private string? _activeDiagSessionId;
    /// Bumped on every start/cancel so callbacks from superseded probes are ignored.
    private int _diagRunToken;

    // Per-device in-memory report cache. Survives tab switches, window close/reopen and device re-selection.
    private readonly Dictionary<string, LinkDiagReportModel> _diagReportsByDeviceId = new();
    private readonly Dictionary<string, VideoStreamTelemetry> _diagTelemetryByDeviceId = new();
    private readonly Dictionary<string, DateTime> _diagCheckedAtByDeviceId = new();

    public IReadOnlyDictionary<string, LinkDiagReportModel> DiagReportsByDeviceId => _diagReportsByDeviceId;
    public IReadOnlyDictionary<string, VideoStreamTelemetry> DiagTelemetryByDeviceId => _diagTelemetryByDeviceId;
    public IReadOnlyDictionary<string, DateTime> DiagCheckedAtByDeviceId => _diagCheckedAtByDeviceId;

    public LinkDiagReportModel? DiagReport =>
        DiagSelectedDeviceId != null && _diagReportsByDeviceId.TryGetValue(DiagSelectedDeviceId, out var r) ? r : null;

    public VideoStreamTelemetry? DiagLiveTelemetrySnapshot =>
        DiagSelectedDeviceId != null && _diagTelemetryByDeviceId.TryGetValue(DiagSelectedDeviceId, out var t) ? t : null;

    public DateTime? DiagLastCheckedAt =>
        DiagSelectedDeviceId != null && _diagCheckedAtByDeviceId.TryGetValue(DiagSelectedDeviceId, out var at) ? at : null;

    /// True only when the in-flight probe targets the device currently shown in the Link Check pane.
    public bool DiagIsRunningForSelected =>
        DiagIsRunning && DiagTestingDeviceId != null && DiagTestingDeviceId == DiagSelectedDeviceId;

    public void SyncHostDiagState()
    {
        HostBridge.UpdateHostDiagState(
            activeStreams: (uint)Math.Max(0, _activeStreamCount),
            targetFps: (uint)Math.Max(15, _targetFps),
            dynamicResEnabled: DynamicResolutionBoost,
            hasScreenPermission: true,
            hasInputPermission: true
        );
    }

    public List<ManagedRemoteDevice> GetSortedDiagnosticDevices()
    {
        return VisibleDevices
            .OrderByDescending(d => GetSession(d.Id)?.IsConnected == true)
            .ThenByDescending(d => DeviceBook.GetPresence(d.Id).IsOnline())
            .ThenByDescending(d => d.IsFavorite)
            .ThenByDescending(d => d.LastConnectedMs)
            .ToList();
    }

    public ManagedRemoteDevice? SelectedDiagnosticDevice =>
        string.IsNullOrEmpty(DiagSelectedDeviceId)
            ? null
            : VisibleDevices.FirstOrDefault(d => d.Id == DiagSelectedDeviceId);

    public bool IsDeviceTrusted(ManagedRemoteDevice device)
    {
        string cleanTarget = DeviceCodeFormatter.SanitizeForUse(device.Target);
        return TrustedPeers.Any(tp =>
            (!string.IsNullOrEmpty(device.RemoteDeviceId) && tp.DeviceId == device.RemoteDeviceId) ||
            (!string.IsNullOrEmpty(device.DeviceCode) && tp.DeviceCode == device.DeviceCode) ||
            (!string.IsNullOrEmpty(cleanTarget) &&
             (tp.DeviceCode == cleanTarget || tp.EndpointId == cleanTarget || tp.DeviceId == cleanTarget)));
    }

    public bool CanDiagnoseWithoutPasswordPrompt(ManagedRemoteDevice device)
    {
        if (GetSession(device.Id)?.IsConnected == true)
            return true;
        if (!string.IsNullOrWhiteSpace(device.SavedPassword))
            return true;
        return IsDeviceTrusted(device);
    }

    /// Opens the Link Check tab focused on <paramref name="device"/>. Never starts a probe; any cached report is shown as-is.
    public void OpenLinkDiagnostics(ManagedRemoteDevice device)
    {
        SelectedTab = SidebarTab.LinkDiagnostics;
        SelectDeviceForDiagnostics(device, autoStart: false);
    }

    public static bool IsDiagPasswordFailure(LinkDiagReportModel report) =>
        !report.Ok &&
        (report.Error.Contains("密码", StringComparison.OrdinalIgnoreCase) ||
         report.Error.Contains("pin", StringComparison.OrdinalIgnoreCase) ||
         report.Error.Contains("password", StringComparison.OrdinalIgnoreCase));

    /// Focuses <paramref name="device"/> in the Link Check pane. Does not cancel an in-flight probe for another
    /// device and does not wipe cached reports, so switching back to an already-tested device shows its last result.
    /// Probes only start from an explicit Start / Retest click (<paramref name="autoStart"/> stays false on all selection paths).
    public void SelectDeviceForDiagnostics(ManagedRemoteDevice device, bool autoStart = false)
    {
        bool changed = DiagSelectedDeviceId != device.Id;
        DiagSelectedDeviceId = device.Id;
        if (changed)
        {
            DiagOptimizationFeedback = "";
            DiagPasswordInput = device.SavedPassword;
        }

        if (DiagIsRunning && DiagTestingDeviceId == device.Id)
        {
            DiagNeedsPasswordPrompt = false;
            StateMutated?.Invoke();
            return;
        }

        bool isLive = GetSession(device.Id)?.IsConnected == true;
        bool cachedPwFailure = _diagReportsByDeviceId.TryGetValue(device.Id, out var cached) && IsDiagPasswordFailure(cached);
        DiagNeedsPasswordPrompt = !CanDiagnoseWithoutPasswordPrompt(device) || (cachedPwFailure && !isLive);

        if (autoStart && !DiagNeedsPasswordPrompt)
        {
            StartLinkDiagnostics();
            return;
        }
        StateMutated?.Invoke();
    }

    private void PurgeDiagnosticsCache(string deviceId)
    {
        if (DiagTestingDeviceId == deviceId)
            CancelLinkDiagnostics(notifyUi: false);
        _diagReportsByDeviceId.Remove(deviceId);
        _diagTelemetryByDeviceId.Remove(deviceId);
        _diagCheckedAtByDeviceId.Remove(deviceId);
        if (DiagSelectedDeviceId == deviceId)
        {
            DiagSelectedDeviceId = null;
            DiagNeedsPasswordPrompt = false;
            DiagPasswordInput = "";
            DiagOptimizationFeedback = "";
        }
    }

    /// Cancels the in-flight probe (explicit Cancel click, or superseded by a new Start). Cached reports are kept.
    public void CancelLinkDiagnostics(bool notifyUi = true)
    {
        unchecked { _diagRunToken++; }
        DiagBridge.CancelDiagnosis();
        if (!string.IsNullOrEmpty(_activeDiagSessionId) && _sessions.TryGetValue(_activeDiagSessionId, out var sess))
            sess.Bridge.CancelDiagnosis();

        _activeDiagSessionId = null;
        DiagIsRunning = false;
        DiagTestingDeviceId = null;
        DiagStageKey = "";
        DiagProgressValue = 0.0;
        if (notifyUi)
            StateMutated?.Invoke();
    }

    private void StoreDiagResult(LinkDiagReportModel report, VideoStreamTelemetry? telemetry, string deviceId)
    {
        _activeDiagSessionId = null;
        DiagIsRunning = false;
        DiagTestingDeviceId = null;
        DiagProgressValue = 1.0;
        _diagReportsByDeviceId[deviceId] = report;
        if (telemetry != null)
            _diagTelemetryByDeviceId[deviceId] = telemetry;
        else
            _diagTelemetryByDeviceId.Remove(deviceId);
        _diagCheckedAtByDeviceId[deviceId] = DateTime.Now;
    }

    public void StartLinkDiagnostics(string? explicitPassword = null)
    {
        var device = SelectedDiagnosticDevice;
        if (device == null) return;

        CancelLinkDiagnostics(notifyUi: false);
        DiagOptimizationFeedback = "";
        int runToken = _diagRunToken;

        var sess = GetSession(device.Id);
        if (sess is { IsConnected: true })
        {
            DiagNeedsPasswordPrompt = false;
            DiagIsRunning = true;
            DiagTestingDeviceId = device.Id;
            DiagStageKey = "stage:latency";
            DiagProgressValue = 0.35;
            var startSnap = sess.PrimaryVideoTelemetry;
            _activeDiagSessionId = sess.Id;
            string targetId = device.Id;

            bool started = sess.Bridge.DiagnoseActiveSession(
                onProgress: step =>
                {
                    System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
                    {
                        if (_diagRunToken != runToken || !DiagIsRunning) return;
                        UpdateDiagStage(step);
                        StateMutated?.Invoke();
                    });
                },
                onResult: report =>
                {
                    System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
                    {
                        // Store even if the user switched tabs/devices meanwhile; only a Cancel/new Start supersedes it.
                        if (_diagRunToken != runToken) return;
                        StoreDiagResult(report, sess.PrimaryVideoTelemetry ?? startSnap, targetId);
                        StateMutated?.Invoke();
                    });
                }
            );

            if (!started)
            {
                DiagIsRunning = false;
                DiagTestingDeviceId = null;
                _activeDiagSessionId = null;
            }
            StateMutated?.Invoke();
            return;
        }

        string typed = (explicitPassword ?? DiagPasswordInput).Trim();
        string saved = device.SavedPassword.Trim();
        string effectivePin = !string.IsNullOrEmpty(typed) ? typed : saved;

        if (string.IsNullOrEmpty(effectivePin) && !IsDeviceTrusted(device))
        {
            DiagNeedsPasswordPrompt = true;
            StateMutated?.Invoke();
            return;
        }

        if (!string.IsNullOrEmpty(typed) && DiagRememberPassword && typed != device.SavedPassword)
        {
            DeviceBook.AddOrUpdateDevice(
                id: device.Id,
                alias: device.Alias,
                target: DeviceCodeFormatter.SanitizeForUse(device.Target),
                port: device.Port,
                savedPassword: typed,
                groupTag: device.GroupTag,
                isFavorite: device.IsFavorite,
                notes: device.Notes
            );
        }

        DiagNeedsPasswordPrompt = false;
        DiagIsRunning = true;
        DiagTestingDeviceId = device.Id;
        DiagStageKey = "stage:handshake";
        DiagProgressValue = 0.15;
        DiagBridge.SetWanConfig(CurrentWanConfigModel());

        string cleanTarget = DeviceCodeFormatter.SanitizeForUse(device.Target);
        string devId = device.Id;
        bool okStart = DiagBridge.DiagnoseTarget(
            target: cleanTarget,
            defaultPort: device.Port,
            pin: effectivePin,
            onProgress: step =>
            {
                System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
                {
                    if (_diagRunToken != runToken || !DiagIsRunning) return;
                    UpdateDiagStage(step);
                    StateMutated?.Invoke();
                });
            },
            onResult: report =>
            {
                System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
                {
                    if (_diagRunToken != runToken) return;
                    StoreDiagResult(report, null, devId);
                    if (DiagSelectedDeviceId == devId && IsDiagPasswordFailure(report))
                        DiagNeedsPasswordPrompt = true;
                    StateMutated?.Invoke();
                });
            }
        );

        if (!okStart)
        {
            DiagIsRunning = false;
            DiagTestingDeviceId = null;
        }

        StateMutated?.Invoke();
    }

    private void UpdateDiagStage(string rawStep)
    {
        DiagStageKey = rawStep;
        DiagProgressValue = rawStep switch
        {
            "stage:handshake" => 0.20,
            "stage:path" => 0.38,
            "stage:latency" => 0.58,
            "stage:bandwidth" => 0.82,
            "stage:summary" => 0.94,
            _ => DiagProgressValue
        };
    }

    public void ApplyDiagQualityOptimization(uint mode, bool preferHevc = true)
    {
        var device = SelectedDiagnosticDevice;
        if (device == null) return;
        var sess = EnsureSession(device);
        sess.ApplyStreamQuality(mode, preferHevc);
        string modeLabel = mode switch
        {
            1 => L10n.T("diag.preset_high_name"),
            StreamQualityModes.Locked => L10n.T("quality.locked"),
            StreamQualityModes.LanUnlimited => L10n.T("quality.lan_unlimited"),
            3 => L10n.T("diag.preset_smooth_name"),
            2 => L10n.T("diag.preset_balanced_name"),
            _ => L10n.T("diag.preset_auto_name")
        };
        DiagOptimizationFeedback = sess.IsConnected
            ? L10n.F("diag.opt_applied_live", modeLabel)
            : L10n.F("diag.opt_saved_next", modeLabel);
        StatusLog = DiagOptimizationFeedback;
        StateMutated?.Invoke();
    }
}
