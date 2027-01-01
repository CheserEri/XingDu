using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Windows.Threading;

namespace XingDu.Service;

using XingDu.Host;
using XingDu.Shared;

/// <summary>
/// Headless Session-1 <c>NT AUTHORITY\SYSTEM</c> Host worker (<c>XingDu.exe --service-host</c>).
/// Owns <see cref="XingDuBridge"/> (Host mode), <see cref="MultiWindowCaptureManager"/>, <see cref="InputInjector"/>,
/// <see cref="ClipboardSyncManager"/>, <see cref="NotificationBadgeMonitor"/>, and <see cref="SleepPreventer"/>,
/// and exposes a local ACL-protected Named Pipe (<c>\\.\pipe\XingDu.HostService.v1</c>) for the user-session WPF GUI.
/// </summary>
public sealed class ServiceHostWorker : IDisposable
{
    private static readonly JsonSerializerOptions IpcJsonOpts = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly string _configDir;
    private readonly string _configPath;
    private readonly Dispatcher _dispatcher;
    private readonly int _sessionId;
    private readonly bool _runningAsSystem;

    private readonly XingDuBridge _hostBridge;
    private string _accountServerUrl = "";
    private string _accountToken = "";
    private string _accountDeviceCode = "";
    private readonly MultiWindowCaptureManager _captureManager = new();
    private readonly MobileViewportCoordinator _mobileViewport;
    private readonly InputInjector _inputInjector = new();
    private readonly SleepPreventer _sleepPreventer = new();
    private readonly ClipboardSyncManager _clipboardSync = new();
    private readonly NotificationBadgeMonitor _notificationMonitor = new();

    private readonly SemaphoreSlim _appListPushGate = new(1, 1);
    private readonly Dictionary<uint, List<string>> _pendingDroppedFiles = new();
    private readonly Dictionary<uint, CancellationTokenSource> _pendingDropCts = new();

    private ServiceHostConfigModel _cfg;
    private bool _isHostRunning;
    private int _activeStreamCount;
    private string _rawCoordStatus = "";
    private string _hostLinkBadge = "";
    private string _lastStatusLog = "";
    private bool _clientRequestedAudioEnabled = true;
    private bool? _clientRequestedMuteHost;
    private int _inboundClientCount;
    private bool _isApplyingPinChange;

    private CancellationTokenSource? _cts;
    private EventWaitHandle? _stopEvent;
    private DispatcherTimer? _identityRefreshTimer;
    private IdentitySnapshotModel? _cachedIdentity;
    private bool _disposed;

    public static int Run(string[] args)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            XingDuServiceConstants.AppendSupervisorLog($"ServiceHostWorker unhandled domain exception (terminating={e.IsTerminating}): {e.ExceptionObject}");
            try { XingDuLogger.Shared.Error("SERVICE", $"Unhandled domain exception: {e.ExceptionObject}"); } catch { }
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            try { XingDuLogger.Shared.Warn("SERVICE", $"Unobserved task exception: {e.Exception}"); } catch { }
            e.SetObserved();
        };

        try
        {
            try
            {
                Win32Interop.SetProcessDpiAwarenessContext(Win32Interop.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
            }
            catch
            {
            }

            string configDir = ParseFlag(args, "--config-dir") ?? XingDuServiceConstants.ProgramDataConfigDir;
            string logDir = ParseFlag(args, "--log-dir") ?? XingDuServiceConstants.ProgramDataLogDir;

            XingDuServiceConstants.EnsureProgramDataDirectories();
            Directory.CreateDirectory(configDir);
            Directory.CreateDirectory(logDir);

            Environment.SetEnvironmentVariable("XingDu_LOG_DIR", logDir);
            string cacheDir = Path.Combine(configDir, "cache");
            Directory.CreateDirectory(cacheDir);
            XingDuBridge.SetGlobalAppDirs(configDir, cacheDir);

            int sessionId = -1;
            try { sessionId = Process.GetCurrentProcess().SessionId; } catch { }

            XingDuLogger.Shared.Info(
                "SERVICE",
                $"ServiceHostWorker starting pid={Environment.ProcessId} session={sessionId} system={Win32Interop.IsCurrentProcessSystem()} configDir={configDir}"
            );

            using var worker = new ServiceHostWorker(configDir, sessionId);
            worker.RunDispatcherLoop();
            return 0;
        }
        catch (Exception ex)
        {
            XingDuServiceConstants.AppendSupervisorLog($"ServiceHostWorker fatal exception: {ex}");
            try { XingDuLogger.Shared.Error("SERVICE", $"ServiceHostWorker fatal exception: {ex}"); } catch { }
            return 1;
        }
    }

    private ServiceHostWorker(string configDir, int sessionId)
    {
        _configDir = configDir;
        _configPath = Path.Combine(configDir, "service_host_config.json");
        _dispatcher = Dispatcher.CurrentDispatcher;
        _dispatcher.UnhandledException += (_, exArgs) =>
        {
            XingDuLogger.Shared.Error("SERVICE", $"Unhandled dispatcher exception: {exArgs.Exception}");
            XingDuServiceConstants.AppendSupervisorLog($"ServiceHostWorker dispatcher exception: {exArgs.Exception.GetType().Name}: {exArgs.Exception.Message}");
            exArgs.Handled = true;
        };
        _sessionId = sessionId;
        _runningAsSystem = Win32Interop.IsCurrentProcessSystem();
        _mobileViewport = new MobileViewportCoordinator(_configDir);

        _cfg = ServiceHostConfigStore.Load(_configPath);
        L10n.Initialize(_cfg.AppLanguage);
        _lastStatusLog = L10n.T("status.ready");

        _hostBridge = new XingDuBridge(configDir: _configDir);
        if (!string.IsNullOrWhiteSpace(_cfg.DeviceName))
            _hostBridge.SetDeviceName(_cfg.DeviceName);
        _cachedIdentity = _hostBridge.GetIdentitySnapshot();
        _captureManager.HostDisplayName = _cachedIdentity?.DeviceName ?? _cfg.DeviceName;

        if (_cfg.WanConfig != null)
        {
            _hostBridge.SetWanConfig(_cfg.WanConfig);
            _cachedIdentity = _hostBridge.GetIdentitySnapshot();
        }
        else if (_cachedIdentity?.WanConfig != null)
        {
            _cfg.WanConfig = _cachedIdentity.WanConfig;
            ServiceHostConfigStore.Save(_configPath, _cfg);
        }

        SetupManagers();
        SetupHostCallbacks();
    }

    private void RunDispatcherLoop()
    {
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        _stopEvent = XingDuWindowsService.CreateSystemAdminAutoResetEvent(XingDuServiceConstants.HostStopEventName);
        if (_stopEvent != null)
        {
            var ev = _stopEvent;
            _ = Task.Factory.StartNew(() =>
            {
                var handles = new WaitHandle[] { ev, ct.WaitHandle };
                int idx = WaitHandle.WaitAny(handles);
                if (idx == 0 && !ct.IsCancellationRequested)
                {
                    XingDuLogger.Shared.Info("SERVICE", "Received HostStopEvent; shutting down ServiceHostWorker.");
                    _dispatcher.BeginInvoke(RequestShutdown);
                }
            }, ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        _ = Task.Factory.StartNew(
            () => RunNamedPipeServerLoop(ct),
            ct,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default
        );

        _identityRefreshTimer = new DispatcherTimer(
            TimeSpan.FromSeconds(2.0),
            DispatcherPriority.Background,
            (_, _) => RefreshIdentitySnapshot(),
            _dispatcher
        );
        _identityRefreshTimer.Start();

        // T-20: 被控始终随服务/软件启动自动开启，不再受 auto_start_host 开关控制
        _dispatcher.BeginInvoke(() => StartHostInternal(_cfg.HostPort, _cfg.HostPin));

        Dispatcher.Run();
    }

    private void RequestShutdown()
    {
        if (_disposed) return;
        try { _cts?.Cancel(); } catch { }
        StopHostInternal();
        _identityRefreshTimer?.Stop();
        _dispatcher.BeginInvokeShutdown(DispatcherPriority.Normal);
    }

    private void SetupManagers()
    {
        _captureManager.UiDispatcher = _dispatcher;
        _captureManager.DynamicResolutionEnabled = _cfg.DynamicResolutionBoost;
        _captureManager.TargetFps = _cfg.TargetFps;
        _captureManager.OnEncodedFrame = (codec, flags, wid, pts, rw, rh, data) =>
        {
            _hostBridge.SendVideoFrame(codec, flags, wid, pts, rw, rh, data);
        };
        _captureManager.OnEncodedAudio = (codec, flags, channels, sampleRate, pts, data) =>
        {
            _hostBridge.SendAudioFrame(codec, flags, channels, sampleRate, pts, data);
        };
        _captureManager.OnTopologyChanged = items =>
        {
            _activeStreamCount = items.Count;
            _hostBridge.SendWindowTopology(items);
            var firstNormal = items.FirstOrDefault(i => i.Kind == 0);
            if (firstNormal != null && _mobileViewport.CurrentSpec is { Enabled: true, TargetWindowId: 0 })
            {
                uint adopted = firstNormal.WindowId;
                _ = Task.Run(() =>
                {
                    _mobileViewport.FitNewlyAdoptedWindowIfNeeded(adopted);
                    _dispatcher.BeginInvoke(() => _captureManager.SyncNow());
                });
            }
        };
        _mobileViewport.OnWindowFitted = wid => _dispatcher.BeginInvoke(() => _captureManager.RequestKeyframe(wid));
        _inputInjector.OnBeforeCloseWindow = wid => _mobileViewport.RestoreBeforeClosing(wid);
        _captureManager.OnStatus = msg =>
        {
            _dispatcher.BeginInvoke(() => _lastStatusLog = L10n.F("host.log_prefix", msg));
        };
        SyncAudioPreferences();

        _inputInjector.IsCurrentProcessAdmin = true;
        _inputInjector.IsRunningAsSystem = _runningAsSystem;
        _inputInjector.SilentMode = _cfg.SilentClickMode;
        _inputInjector.HoverCursorSync = _cfg.HoverCursorSync;
        _inputInjector.OnDebugLog = msg =>
        {
            _dispatcher.BeginInvoke(() => _lastStatusLog = L10n.F("input.log_prefix", msg));
        };
        _inputInjector.OnCursorKindChanged = kind => _hostBridge.SendCursorUpdate(kind);
        _inputInjector.OnNormalWindowInteracted = wid => _captureManager.NotifyWindowInteracted(wid);
        _inputInjector.OnUserInputActivity = wid => _captureManager.NotifyUserInput(wid);
        _inputInjector.OnRequestSas = TriggerSoftwareSas;

        _clipboardSync.UiDispatcher = _dispatcher;
        _clipboardSync.IsEnabled = _cfg.ClipboardSyncEnabled;
        _clipboardSync.OnSendText = (hash, text) =>
        {
            if (_isHostRunning) _hostBridge.SendClipboardText(hash, text);
        };
        _clipboardSync.OnSendImage = (hash, mime, data) =>
        {
            if (_isHostRunning) _hostBridge.SendClipboardImage(hash, mime, data);
        };
        _clipboardSync.OnSendFiles = paths =>
        {
            if (!_isHostRunning) return;
            foreach (var p in paths)
                _hostBridge.SendFileBlob(0, 0, 0, p);
        };
        _clipboardSync.OnStatusLog = msg => _lastStatusLog = L10n.F("clip.log_prefix", msg);

        _notificationMonitor.UiDispatcher = _dispatcher;
        _notificationMonitor.SetEnabled(_cfg.NotificationSyncEnabled);
        _notificationMonitor.OnNotification = (bid, title, sub, body) =>
            _hostBridge.SendNotification(bid, title, sub, body);
        _notificationMonitor.OnBadgeChanged = (bid, badge) =>
            _hostBridge.SendBadgeUpdate(bid, badge);
    }

    private void SetupHostCallbacks()
    {
        _hostBridge.OnStatus = msg =>
        {
            _dispatcher.BeginInvoke(() =>
            {
                _lastStatusLog = L10n.F("host.log_prefix", L10n.TranslateCoreMessage(msg));
                XingDuLogger.Shared.Info("HOST", msg);

                if (msg.StartsWith("client connected:", StringComparison.OrdinalIgnoreCase))
                {
                    _inboundClientCount++;
                    _mobileViewport.CancelDisconnectGrace();
                    _clientRequestedAudioEnabled = true;
                    _clientRequestedMuteHost = null;
                    _captureManager.RelayBudget = null;
                    _captureManager.ClientQuality = new();
                    SyncAudioPreferences();
                    RefreshIdentitySnapshot();
                    _clipboardSync.Start();
                    PushHostAppListToClient();
                    _notificationMonitor.Start();
                    _captureManager.RequestAllKeyframes();
                }
                else if (msg.Contains("disconnected", StringComparison.OrdinalIgnoreCase))
                {
                    bool hadInboundClient = _inboundClientCount > 0;
                    if (hadInboundClient) _inboundClientCount--;
                    bool allInboundEnded = hadInboundClient && _inboundClientCount == 0;
                    _clientRequestedAudioEnabled = true;
                    _clientRequestedMuteHost = null;
                    _hostLinkBadge = "";
                    _captureManager.NetworkTier = StreamNetworkTier.Lan;
                    _captureManager.LinkRttMs = 0;
                    _captureManager.ClientQuality = new();
                    _notificationMonitor.Stop();
                    _clipboardSync.Stop();
                    StopAllStreams();
                    // 仅“每次连接都需要访问密码”模式才轮换临时验证码；已信任设备免密模式保留用户固定的设备密码
                    if (allInboundEnded && _isHostRunning && !_isApplyingPinChange && _cachedIdentity?.RequirePinAlways == true)
                        RegeneratePinInternal(strong: false);
                }
            });
        };

        _hostBridge.OnControlEvent = evt =>
        {
            switch (evt.Type)
            {
                case "link_quality":
                {
                    var tier = StreamNetworkTierExtensions.Parse(evt.LinkMode);
                    uint rtt = evt.RttMs ?? 0;
                    _dispatcher.BeginInvoke(() =>
                    {
                        _captureManager.NetworkTier = tier;
                        _captureManager.LinkRttMs = rtt;
                        _hostLinkBadge = tier.RouteLabel(evt.LinkTransport, rtt);
                    });
                    break;
                }
                case "relay_budget":
                {
                    var budget = RelayStreamBudget.FromEvent(evt);
                    _dispatcher.BeginInvoke(() => _captureManager.RelayBudget = budget);
                    break;
                }
                case "stream_quality":
                {
                    bool hevcUnsupported = evt.HevcUnsupported ?? false;
                    var cfg = new ClientStreamQualityConfig(
                        Mode: evt.QualityMode ?? 0,
                        MaxLongEdge: (int)(evt.MaxLongEdge ?? 0),
                        MaxFps: (int)(evt.MaxFps ?? 0),
                        MaxBitrateKbps: (int)(evt.MaxBitrateKbps ?? 0),
                        PreferHevc: (evt.PreferHevc ?? false) && !hevcUnsupported,
                        HevcUnsupported: hevcUnsupported
                    );
                    _dispatcher.BeginInvoke(() => _captureManager.ClientQuality = cfg);
                    break;
                }
                case "congestion_hint":
                {
                    uint wid = evt.WindowId ?? 0;
                    _dispatcher.BeginInvoke(() => _captureManager.HandleCongestion(wid));
                    break;
                }
                case "list_apps_req":
                {
                    bool includeInstalled = evt.IncludeInstalled ?? false;
                    _dispatcher.BeginInvoke(() => PushHostAppListToClient(includeInstalled));
                    break;
                }
                case "mobile_viewport":
                {
                    long seqBefore = _captureManager.MobileSessionOrderSeq;
                    bool vpEnabled = evt.Enabled ?? false;
                    uint vpTargetWid = evt.TargetWindowId ?? 0;
                    _ = Task.Run(() =>
                    {
                        _mobileViewport.HandleViewportRequest(evt);
                        _dispatcher.BeginInvoke(() =>
                        {
                            if (_captureManager.MobileSessionOrderSeq == seqBefore)
                                _captureManager.OnMobileViewportTargetReceived(vpEnabled, vpTargetWid);
                            _captureManager.SyncNow();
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
                        WindowCatalog.ExecuteAppAction(action, bid, pid, wid, _captureManager, _mobileViewport);
                        _dispatcher.BeginInvoke(() => PushHostAppListToClient(includeInstalled: false));
                    });
                    break;
                }
                case "start_session":
                {
                    string bid = evt.BundleId ?? "";
                    uint wid = evt.WindowId ?? 0;
                    _dispatcher.BeginInvoke(() =>
                    {
                        if (wid != 0) _captureManager.FocusAndShareSpecificWindow(bid, wid);
                        else _captureManager.AddSharedApp(bid);
                    });
                    break;
                }
                case "stop_session":
                {
                    if (evt.WindowId is { } wid)
                    {
                        _dispatcher.BeginInvoke(() => _captureManager.StopWindow(wid));
                    }
                    break;
                }
                case "request_keyframe":
                {
                    uint targetWid = evt.WindowId ?? 0;
                    _dispatcher.BeginInvoke(() => _captureManager.RequestKeyframe(targetWid));
                    break;
                }
                case "audio_control":
                {
                    bool enabled = evt.AudioEnabled ?? true;
                    bool? muteHost = evt.MuteHost;
                    _dispatcher.BeginInvoke(() =>
                    {
                        _clientRequestedAudioEnabled = enabled;
                        _clientRequestedMuteHost = muteHost;
                        SyncAudioPreferences();
                    });
                    break;
                }
                case "clipboard_sync":
                {
                    var commitToken = _inputInjector.BeginPendingClipboardCommit();
                    _dispatcher.BeginInvoke(() =>
                    {
                        try
                        {
                            _clipboardSync.ApplyRemoteClipboard(
                                evt.ContentHash ?? "",
                                evt.ClipKind ?? 0,
                                evt.Text,
                                evt.MimeType,
                                evt.ImageB64
                            );
                        }
                        finally
                        {
                            commitToken.Complete();
                        }
                    });
                    break;
                }
                case "file_drop":
                {
                    if (evt.WindowId is { } wid && !string.IsNullOrEmpty(evt.LocalPath) && File.Exists(evt.LocalPath))
                    {
                        string path = evt.LocalPath;
                        _dispatcher.BeginInvoke(() =>
                        {
                            if (wid == 0) EnqueueClipboardFile(path);
                            else EnqueueDroppedFileForPaste(wid, path);
                        });
                    }
                    break;
                }
                default:
                    _inputInjector.HandleControlEvent(evt);
                    break;
            }
        };
    }

    private void SyncAudioPreferences()
    {
        bool effectiveEnabled = _cfg.RemoteAudioEnabled && _clientRequestedAudioEnabled;
        bool effectiveMuteHost = _clientRequestedMuteHost ?? _cfg.MuteHostAudioDuringRemote;
        _captureManager.SetAudioPreferences(effectiveEnabled, effectiveMuteHost);
    }

    private bool StartHostInternal(ushort port, string? pin)
    {
        if (_isHostRunning) return true;

        ushort targetPort = port > 0 ? port : _cfg.HostPort;
        string preferredPin = !string.IsNullOrWhiteSpace(pin) ? pin.Trim() : _cfg.HostPin.Trim();
        if (_cfg.WanConfig != null)
            _hostBridge.SetWanConfig(_cfg.WanConfig);

        var res = _hostBridge.StartHost(targetPort, string.IsNullOrEmpty(preferredPin) ? null : preferredPin);
        if (res == null)
        {
            _lastStatusLog = L10n.T("state.host_start_fail");
            XingDuLogger.Shared.Error("SERVICE", $"StartHost failed on port={targetPort}");
            return false;
        }

        _cfg.HostPort = res.Value.BoundPort;
        _cfg.HostPin = res.Value.Pin;
        ServiceHostConfigStore.Save(_configPath, _cfg);

        _isHostRunning = true;
        _hostBridge.UpdateHostDiagState(
            activeStreams: (uint)Math.Max(0, _activeStreamCount),
            targetFps: (uint)Math.Max(15, _cfg.TargetFps),
            dynamicResEnabled: _cfg.DynamicResolutionBoost,
            hasScreenPermission: true,
            hasInputPermission: true
        );
        if (_cfg.PreventDisplaySleep)
            _sleepPreventer.SetEnabled(true);
        RefreshIdentitySnapshot();
        XingDuLogger.Shared.Info("SERVICE", $"Host started port={_cfg.HostPort} code={_cachedIdentity?.DeviceCode} system={_runningAsSystem}");
        return true;
    }

    private void StopHostInternal()
    {
        if (!_isHostRunning) return;
        _inboundClientCount = 0;
        _mobileViewport.RestoreAll();
        _captureManager.StopAll();
        _notificationMonitor.Stop();
        _clipboardSync.Stop();
        _activeStreamCount = 0;
        _hostLinkBadge = "";
        _captureManager.NetworkTier = StreamNetworkTier.Lan;
        _hostBridge.StopHost();
        _sleepPreventer.SetEnabled(false);
        _isHostRunning = false;
        _rawCoordStatus = "";
        _lastStatusLog = L10n.T("state.host_stopped");
        XingDuLogger.Shared.Info("SERVICE", "Host stopped.");
    }

    private void StopAllStreams()
    {
        _captureManager.StopAll();
        _activeStreamCount = 0;
        _hostBridge.SendWindowTopology(Array.Empty<WindowTopologyItem>());
        _mobileViewport.ScheduleDisconnectGraceRestore();
        _lastStatusLog = L10n.T("state.host_streams_stopped");
    }

    private void RegeneratePinInternal(bool strong)
    {
        if (_isApplyingPinChange) return;
        _isApplyingPinChange = true;
        try
        {
            string newPin = strong
                ? _hostBridge.GenerateAccessCode(true)
                : Random.Shared.Next(0, 100_000_000).ToString("D8");
            _cfg.HostPin = newPin;
            ServiceHostConfigStore.Save(_configPath, _cfg);
            _hostBridge.RevokeAllInboundTrust();
            RefreshIdentitySnapshot();
            if (_isHostRunning)
            {
                StopHostInternal();
                StartHostInternal(_cfg.HostPort, newPin);
            }
        }
        finally
        {
            _isApplyingPinChange = false;
        }
    }

    private void RefreshIdentitySnapshot()
    {
        var snap = _hostBridge.GetIdentitySnapshot();
        if (snap == null) return;
        _cachedIdentity = snap;
        if (_isHostRunning && !string.IsNullOrEmpty(snap.CoordStatus))
            _rawCoordStatus = snap.CoordStatus;
    }

    private void PushHostAppListToClient() => PushHostAppListToClient(includeInstalled: false);

    private void PushHostAppListToClient(bool includeInstalled)
    {
        _ = Task.Run(async () =>
        {
            await _appListPushGate.WaitAsync().ConfigureAwait(false);
            try
            {
                var apps = WindowCatalog.BuildHostAppSummaries(includeInstalled, _mobileViewport, _cachedIdentity?.DeviceName ?? _captureManager.HostDisplayName);
                _hostBridge.SendAppList(apps);
                XingDuLogger.Shared.Info("HOST", $"sent app list count={apps.Count} system={_runningAsSystem}");
                _ = _dispatcher.BeginInvoke(() =>
                {
                    _notificationMonitor.UpdateWatchedApps(
                        apps.Where(a => a.BundleId != MultiWindowCaptureManager.FullDesktopBundleId)
                            .Select(a => (a.BundleId, a.Name))
                    );
                });
            }
            catch (Exception ex)
            {
                XingDuLogger.Shared.Error("HOST", $"PushHostAppListToClient failed: {ex}");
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
                _dispatcher.Invoke(() =>
                {
                    _pendingDropCts.Remove(key);
                    if (_pendingDroppedFiles.Remove(key, out var files) && files.Count > 0)
                        _clipboardSync.ApplyRemoteClipboardFiles(files);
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
                _dispatcher.Invoke(() =>
                {
                    _pendingDropCts.Remove(windowId);
                    if (!_pendingDroppedFiles.Remove(windowId, out var files) || files.Count == 0)
                        return;

                    _clipboardSync.ApplyRemoteClipboardFiles(files, forceWriteForDropPaste: true);
                    _inputInjector.PasteDroppedFiles(windowId, files);
                });
            }
            catch
            {
            }
        }, ct);
    }

    private static void TriggerSoftwareSas()
    {
        try
        {
            using var ev = EventWaitHandle.OpenExisting(XingDuServiceConstants.TriggerSasEventName);
            ev.Set();
            return;
        }
        catch
        {
        }
        Win32Interop.TrySendSoftwareSas();
    }

    // ========================================================================
    // ACL-Protected Named Pipe Control Server (for User-Session WPF GUI)
    // ========================================================================

    private static PipeSecurity BuildPipeSecurity()
    {
        var sec = new PipeSecurity();
        sec.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow
        ));
        sec.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.ReadWrite,
            AccessControlType.Allow
        ));
        return sec;
    }

    private void RunNamedPipeServerLoop(CancellationToken ct)
    {
        var pipeSecurity = BuildPipeSecurity();
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = NamedPipeServerStreamAcl.Create(
                    XingDuServiceConstants.PipeName,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous,
                    0,
                    0,
                    pipeSecurity
                );

                server.WaitForConnectionAsync(ct).GetAwaiter().GetResult();
                var connectedPipe = server;
                server = null;

                _ = Task.Run(() => HandlePipeClient(connectedPipe, ct), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                XingDuLogger.Shared.Warn("SERVICE", $"Named pipe accept error: {ex.Message}");
                Thread.Sleep(250);
            }
            finally
            {
                server?.Dispose();
            }
        }
    }

    private void HandlePipeClient(NamedPipeServerStream pipe, CancellationToken ct)
    {
        using (pipe)
        {
            try
            {
                using var reader = new StreamReader(pipe, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
                using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };

                string? line = reader.ReadLine();
                if (string.IsNullOrWhiteSpace(line))
                    return;

                var req = JsonSerializer.Deserialize<ServiceIpcRequest>(line, IpcJsonOpts);
                ServiceIpcResponse resp = req == null
                    ? new ServiceIpcResponse { Ok = false, Error = "Invalid IPC request." }
                    : _dispatcher.Invoke(() => ProcessIpcRequestOnDispatcher(req));

                writer.WriteLine(JsonSerializer.Serialize(resp, IpcJsonOpts));
            }
            catch
            {
            }
        }
    }

    private ServiceIpcResponse ProcessIpcRequestOnDispatcher(ServiceIpcRequest req)
    {
        try
        {
            switch ((req.Cmd ?? "").Trim().ToLowerInvariant())
            {
                case "get_status":
                    RefreshIdentitySnapshot();
                    return new ServiceIpcResponse
                    {
                        Ok = true,
                        Status = BuildStatusDto(req.SinceLogId ?? 0)
                    };

                case "start_host":
                {
                    if (req.Config != null) ApplyConfigPatch(req.Config, allowRestartIfNeeded: false);
                    ushort port = req.Port ?? _cfg.HostPort;
                    string pin = !string.IsNullOrWhiteSpace(req.Pin) ? req.Pin! : _cfg.HostPin;
                    bool started = StartHostInternal(port, pin);
                    return new ServiceIpcResponse
                    {
                        Ok = started,
                        Error = started ? null : _lastStatusLog,
                        Status = BuildStatusDto(req.SinceLogId ?? 0)
                    };
                }

                case "stop_host":
                    StopHostInternal();
                    return new ServiceIpcResponse
                    {
                        Ok = true,
                        Status = BuildStatusDto(req.SinceLogId ?? 0)
                    };

                case "update_config":
                    if (req.Config != null)
                        ApplyConfigPatch(req.Config, allowRestartIfNeeded: true);
                    RefreshIdentitySnapshot();
                    return new ServiceIpcResponse
                    {
                        Ok = true,
                        Status = BuildStatusDto(req.SinceLogId ?? 0)
                    };

                case "regenerate_pin":
                    RegeneratePinInternal(req.Strong == true);
                    return new ServiceIpcResponse
                    {
                        Ok = true,
                        Status = BuildStatusDto(req.SinceLogId ?? 0)
                    };

                case "revoke_trusted_peer":
                    if (!string.IsNullOrWhiteSpace(req.DeviceId))
                        _hostBridge.RemoveTrustedPeer(req.DeviceId);
                    RefreshIdentitySnapshot();
                    return new ServiceIpcResponse
                    {
                        Ok = true,
                        Status = BuildStatusDto(req.SinceLogId ?? 0)
                    };

                case "revoke_all_inbound_trust":
                    _hostBridge.RevokeAllInboundTrust();
                    RefreshIdentitySnapshot();
                    return new ServiceIpcResponse
                    {
                        Ok = true,
                        Status = BuildStatusDto(req.SinceLogId ?? 0)
                    };

                case "trigger_sas":
                    TriggerSoftwareSas();
                    return new ServiceIpcResponse { Ok = true };

                case "shutdown":
                    _dispatcher.BeginInvoke(RequestShutdown);
                    return new ServiceIpcResponse { Ok = true };

                default:
                    return new ServiceIpcResponse { Ok = false, Error = $"Unknown command: {req.Cmd}" };
            }
        }
        catch (Exception ex)
        {
            return new ServiceIpcResponse { Ok = false, Error = ex.Message };
        }
    }

    private void ApplyConfigPatch(ServiceHostConfigPatch p, bool allowRestartIfNeeded)
    {
        bool pinOrPortChanged = false;
        bool wanChanged = false;

        // T-20: 忽略任何关闭自动被控的配置同步，始终强制开启
        if (p.AutoStartHost.HasValue) _cfg.AutoStartHost = true;
        if (p.HostPort.HasValue && p.HostPort.Value > 0 && p.HostPort.Value != _cfg.HostPort)
        {
            _cfg.HostPort = p.HostPort.Value;
            pinOrPortChanged = true;
        }
        if (p.HostPin != null)
        {
            string trimmed = p.HostPin.Trim();
            if (!string.IsNullOrEmpty(trimmed) && trimmed != _cfg.HostPin)
            {
                _cfg.HostPin = trimmed;
                _hostBridge.RevokeAllInboundTrust();
                RefreshIdentitySnapshot();
                pinOrPortChanged = true;
            }
        }
        if (p.RequirePinAlways.HasValue)
        {
            _hostBridge.SetRequirePinAlways(p.RequirePinAlways.Value);
            RefreshIdentitySnapshot();
        }
        if (p.TargetFps.HasValue && p.TargetFps.Value is 30 or 45 or 60)
        {
            _cfg.TargetFps = p.TargetFps.Value;
            _captureManager.TargetFps = _cfg.TargetFps;
        }
        if (p.DynamicResolutionBoost.HasValue)
        {
            _cfg.DynamicResolutionBoost = p.DynamicResolutionBoost.Value;
            _captureManager.DynamicResolutionEnabled = _cfg.DynamicResolutionBoost;
        }
        if (p.RemoteAudioEnabled.HasValue)
        {
            _cfg.RemoteAudioEnabled = p.RemoteAudioEnabled.Value;
            SyncAudioPreferences();
        }
        if (p.MuteHostAudioDuringRemote.HasValue)
        {
            _cfg.MuteHostAudioDuringRemote = p.MuteHostAudioDuringRemote.Value;
            _clientRequestedMuteHost = null;
            SyncAudioPreferences();
        }
        if (p.ClipboardSyncEnabled.HasValue)
        {
            _cfg.ClipboardSyncEnabled = p.ClipboardSyncEnabled.Value;
            _clipboardSync.IsEnabled = _cfg.ClipboardSyncEnabled;
        }
        if (p.NotificationSyncEnabled.HasValue)
        {
            _cfg.NotificationSyncEnabled = p.NotificationSyncEnabled.Value;
            _notificationMonitor.SetEnabled(_cfg.NotificationSyncEnabled);
        }
        if (p.SilentClickMode.HasValue)
        {
            _cfg.SilentClickMode = p.SilentClickMode.Value;
            _inputInjector.SilentMode = _cfg.SilentClickMode;
        }
        if (p.HoverCursorSync.HasValue)
        {
            _cfg.HoverCursorSync = p.HoverCursorSync.Value;
            _inputInjector.HoverCursorSync = _cfg.HoverCursorSync;
        }
        if (p.PreventDisplaySleep.HasValue)
        {
            _cfg.PreventDisplaySleep = p.PreventDisplaySleep.Value;
            if (_isHostRunning)
                _sleepPreventer.SetEnabled(_cfg.PreventDisplaySleep);
        }
        if (!string.IsNullOrWhiteSpace(p.AppLanguage))
        {
            _cfg.AppLanguage = p.AppLanguage.Trim();
            L10n.Initialize(_cfg.AppLanguage);
        }
        if (p.DeviceName != null)
        {
            _cfg.DeviceName = p.DeviceName.Trim();
            _hostBridge.SetDeviceName(_cfg.DeviceName);
            var snap = _hostBridge.GetIdentitySnapshot();
            if (snap != null) _captureManager.HostDisplayName = snap.DeviceName;
            RefreshIdentitySnapshot();
        }
        if (p.WanConfig != null)
        {
            // A routing preference takes effect on the next endpoint bind. Saving it
            // alone must not stop the service or disconnect an active desktop.
            wanChanged = !p.WanConfig.HasSameServerSettings(_cfg.WanConfig);
            if (!_hostBridge.SetWanConfig(p.WanConfig))
                throw new IOException(L10n.T("state.wan_save_failed"));
            _cfg.WanConfig = p.WanConfig;
        }
        if (p.AccountServerUrl != null || p.AccountToken != null || p.AccountDeviceCode != null)
        {
            // 跨网握手账户上下文（仅运行时，不落盘）：会话令牌只在 GUI 偏好里保存
            if (p.AccountServerUrl != null) _accountServerUrl = p.AccountServerUrl;
            if (p.AccountToken != null) _accountToken = p.AccountToken;
            if (p.AccountDeviceCode != null) _accountDeviceCode = p.AccountDeviceCode;
            _hostBridge.SetAccountLink(_accountServerUrl, _accountToken, _accountDeviceCode);
        }

        if (!ServiceHostConfigStore.Save(_configPath, _cfg) && p.WanConfig != null)
            throw new IOException(L10n.T("state.wan_save_failed"));

        // Apply server, PIN or port changes only when no stream is active.
        if (allowRestartIfNeeded && _isHostRunning && _activeStreamCount == 0 && (pinOrPortChanged || wanChanged))
        {
            StopHostInternal();
            StartHostInternal(_cfg.HostPort, _cfg.HostPin);
        }
    }

    private ServiceHostStatusDto BuildStatusDto(ulong sinceLogId)
    {
        Win32Interop.GetInputDesktopState(out string activeDesk);
        if (string.IsNullOrWhiteSpace(activeDesk)) activeDesk = "Default";

        var snap = _cachedIdentity ?? new IdentitySnapshotModel();
        var recent = XingDuLogger.Shared.RecentEntries(XingDuLogLevel.Debug, 120)
            .Where(e => e.Id > sinceLogId)
            .TakeLast(60)
            .Select(e => new ServiceLogEntryDto
            {
                Id = e.Id,
                Level = (int)e.Level,
                Category = e.Category,
                Formatted = e.Formatted
            })
            .ToList();

        return new ServiceHostStatusDto
        {
            IsHostRunning = _isHostRunning,
            RunningAsSystem = _runningAsSystem,
            SessionId = _sessionId,
            ActiveDesktop = activeDesk,
            ActiveStreamCount = _activeStreamCount,
            HostPort = _cfg.HostPort,
            HostPin = _cfg.HostPin,
            AutoStartHost = _cfg.AutoStartHost,
            DeviceId = snap.DeviceId,
            DeviceName = snap.DeviceName,
            DeviceCode = snap.DeviceCode,
            FormattedCode = snap.FormattedCode,
            HostTicket = snap.HostTicket,
            RawCoordStatus = _isHostRunning ? _rawCoordStatus : "",
            HostLinkBadge = _hostLinkBadge,
            LastStatusLog = _lastStatusLog,
            WanConfig = _cfg.WanConfig ?? snap.WanConfig,
            RequirePinAlways = snap.RequirePinAlways,
            TrustedPeers = snap.TrustedPeers,
            RecentLogs = recent
        };
    }

    private static string? ParseFlag(string[] args, string flag)
    {
        for (int i = 0; i + 1 < args.Length; i++)
        {
            if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        }
        return null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cts?.Cancel(); } catch { }
        _identityRefreshTimer?.Stop();
        _captureManager.Dispose();
        _inputInjector.Dispose();
        _sleepPreventer.Dispose();
        _notificationMonitor.Dispose();
        _clipboardSync.Stop();
        foreach (var cts in _pendingDropCts.Values)
            try { cts.Cancel(); } catch { }
        _pendingDropCts.Clear();
        _hostBridge.Dispose();
        try { _stopEvent?.Dispose(); } catch { }
        try { _cts?.Dispose(); } catch { }
    }
}
