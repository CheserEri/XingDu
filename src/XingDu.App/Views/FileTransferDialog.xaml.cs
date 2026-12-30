using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using XingDu.Client;
using XingDu.Shared;

namespace XingDu.Views;

public sealed partial class FileTransferDialog : Window
{
    public RemotePeerSession Session { get; }

    private readonly ManagedRemoteDevice _device;
    private readonly ObservableCollection<RemoteFsEntry> _entries = new();
    private readonly ObservableCollection<TransferTask> _tasks = new();
    private string _remotePath = "";
    private string _parentPath = "";
    private string _remoteSep = "\\";
    private bool _loading;
    private bool _rootLoaded;
    private bool _suppressRootSelection;

    public FileTransferDialog(ManagedRemoteDevice device, RemotePeerSession session)
    {
        _device = device;
        Session = session;
        InitializeComponent();
        HeaderTitleText.Text = L10n.T("file.title");
        DeviceLabel.Text = device.Alias;
        BackBtn.Content = L10n.T("file.up");
        RefreshBtn.Content = L10n.T("file.refresh");
        LocationLabel.Text = L10n.T("file.location");
        UploadBtn.Content = L10n.T("file.upload");
        DownloadBtn.Content = L10n.T("file.download");
        RemoteEmptyText.Text = L10n.T("file.empty");
        TransferTitleText.Text = L10n.T("file.transfers");
        TransfersEmptyText.Text = L10n.T("file.no_transfers");
        NameColHeader.Text = L10n.T("file.name_col");
        SizeColHeader.Text = L10n.T("file.size_col");
        ModifiedColHeader.Text = L10n.T("file.modified_col");
        Title = $"{L10n.T("file.title")} - {device.Alias}";
        RemoteList.ItemsSource = _entries;
        TransfersList.ItemsSource = _tasks;
        Session.OnFsTransferProgress += OnTransferProgress;
        Loaded += async (_, _) => await InitializeAsync();
        Closed += (_, _) => Session.OnFsTransferProgress -= OnTransferProgress;
    }

    private async Task InitializeAsync()
    {
        try
        {
            StatusText.Text = L10n.T("file.loading");
            var res = await Session.FsRequestAsync("get_roots");
            if (!res.Ok)
            {
                StatusText.Text = res.Error;
                return;
            }
            var roots = res.Result;
            _remoteSep = roots.TryGetProperty("path_separator", out var sep) && sep.ValueKind == JsonValueKind.String
                ? sep.GetString() ?? "\\"
                : "\\";
            _suppressRootSelection = true;
            RootCombo.Items.Clear();
            string homePath = roots.TryGetProperty("home_path", out var hp) && hp.ValueKind == JsonValueKind.String
                ? hp.GetString() ?? ""
                : "";
            if (roots.TryGetProperty("roots", out var rootsArr) && rootsArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var root in rootsArr.EnumerateArray())
                {
                    string label = root.TryGetProperty("label", out var l) ? l.GetString() ?? "" : "";
                    string path = root.TryGetProperty("path", out var p) ? p.GetString() ?? "" : "";
                    if (string.IsNullOrWhiteSpace(path)) continue;
                    RootCombo.Items.Add(new ComboBoxItem { Content = label, Tag = path });
                }
            }
            if (RootCombo.Items.Count > 0)
            {
                int selected = 0;
                for (int i = 0; i < RootCombo.Items.Count; i++)
                {
                    if (RootCombo.Items[i] is ComboBoxItem ci && ci.Tag is string rootPath &&
                        !string.IsNullOrEmpty(homePath) &&
                        homePath.StartsWith(rootPath.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
                    {
                        selected = i;
                        break;
                    }
                }
                RootCombo.SelectedIndex = selected;
            }
            _suppressRootSelection = false;
            string initialPath = homePath;
            if (string.IsNullOrWhiteSpace(initialPath) && RootCombo.SelectedItem is ComboBoxItem selectedItem)
                initialPath = selectedItem.Tag as string ?? "";
            _rootLoaded = true;
            if (!string.IsNullOrWhiteSpace(initialPath))
                await LoadDirAsync(initialPath);
            else
                StatusText.Text = "";
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.Message;
        }
    }

    private async void RootCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressRootSelection || !_rootLoaded) return;
        if (RootCombo.SelectedItem is ComboBoxItem item && item.Tag is string rootPath)
            await LoadDirAsync(rootPath);
    }

    private async Task LoadDirAsync(string path)
    {
        if (_loading) return;
        _loading = true;
        BackBtn.IsEnabled = false;
        try
        {
            StatusText.Text = L10n.T("file.loading");
            var res = await Session.FsRequestAsync("list_dir", new Dictionary<string, object?>
            {
                ["path"] = path ?? "",
                ["show_hidden"] = false
            });
            if (!res.Ok)
            {
                StatusText.Text = res.Error;
                return;
            }
            var result = res.Result;
            _remotePath = result.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.String
                ? p.GetString() ?? (path ?? "")
                : (path ?? "");
            _parentPath = result.TryGetProperty("parent_path", out var pp) && pp.ValueKind == JsonValueKind.String
                ? pp.GetString() ?? ""
                : "";
            PathText.Text = _remotePath.StartsWith(@"\\?\", StringComparison.Ordinal) ? _remotePath[4..] : _remotePath;
            BackBtn.IsEnabled = !string.IsNullOrEmpty(_parentPath);
            _entries.Clear();
            if (result.TryGetProperty("entries", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                var items = new List<RemoteFsEntry>();
                foreach (var entry in arr.EnumerateArray())
                {
                    string name = entry.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                    string entryPath = entry.TryGetProperty("path", out var ep) ? ep.GetString() ?? "" : "";
                    bool isDir = entry.TryGetProperty("is_dir", out var isd) && isd.ValueKind == JsonValueKind.True;
                    ulong size = entry.TryGetProperty("size", out var sz) && sz.ValueKind == JsonValueKind.Number ? sz.GetUInt64() : 0;
                    ulong modified = entry.TryGetProperty("modified_ms", out var mm) && mm.ValueKind == JsonValueKind.Number ? mm.GetUInt64() : 0;
                    items.Add(new RemoteFsEntry
                    {
                        Name = name,
                        Path = entryPath,
                        IsDir = isDir,
                        Size = size,
                        ModifiedMs = modified
                    });
                }
                foreach (var item in items.OrderByDescending(x => x.IsDir).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
                    _entries.Add(item);
            }
            RemoteEmptyText.Visibility = _entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            StatusText.Text = "";
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.Message;
        }
        finally
        {
            _loading = false;
        }
    }

    private async void BackBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_parentPath))
            await LoadDirAsync(_parentPath);
    }

    private async void RefreshBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_remotePath))
            await LoadDirAsync(_remotePath);
    }

    private void RemoteList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source) return;
        if (ItemsControl.ContainerFromElement(RemoteList, source) is not ListBoxItem) return;
        if (RemoteList.SelectedItem is not RemoteFsEntry entry) return;
        if (entry.IsDir)
            _ = LoadDirAsync(entry.Path);
        else
            StartDownload(entry);
    }

    private void UploadBtn_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_remotePath))
        {
            StatusText.Text = L10n.T("file.loading");
            return;
        }
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Multiselect = true,
            Title = L10n.T("file.upload")
        };
        if (dlg.ShowDialog(this) != true) return;
        foreach (string file in dlg.FileNames)
        {
            try
            {
                string name = Path.GetFileName(file);
                string remotePath = JoinRemotePath(_remotePath, name);
                long length = new FileInfo(file).Length;
                string transferId = Session.FsUploadFile(file, remotePath);
                if (string.IsNullOrEmpty(transferId))
                {
                    StatusText.Text = L10n.T("file.err_not_connected");
                    continue;
                }
                AddTask(transferId, name, L10n.T("file.uploading"), (ulong)Math.Max(0, length));
            }
            catch (Exception ex)
            {
                StatusText.Text = ex.Message;
            }
        }
    }

    private void DownloadBtn_Click(object sender, RoutedEventArgs e)
    {
        if (RemoteList.SelectedItem is not RemoteFsEntry entry)
        {
            StatusText.Text = L10n.T("file.select_file");
            return;
        }
        if (entry.IsDir)
        {
            _ = LoadDirAsync(entry.Path);
            return;
        }
        StartDownload(entry);
    }

    private void StartDownload(RemoteFsEntry entry)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            FileName = entry.Name,
            Title = L10n.T("file.download")
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            string transferId = Session.FsDownloadFile(entry.Path, dlg.FileName);
            if (string.IsNullOrEmpty(transferId))
            {
                StatusText.Text = L10n.T("file.err_not_connected");
                return;
            }
            AddTask(transferId, entry.Name, L10n.T("file.downloading"), entry.Size);
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.Message;
        }
    }

    private void AddTask(string transferId, string filename, string directionLabel, ulong totalBytes)
    {
        var task = new TransferTask
        {
            TransferId = transferId,
            Filename = filename,
            DirectionLabel = directionLabel,
            StatusText = L10n.T("file.waiting"),
            SizeText = totalBytes > 0 ? FormatSize(totalBytes) : ""
        };
        _tasks.Insert(0, task);
        TransfersEmptyText.Visibility = Visibility.Collapsed;
    }

    private void CancelTaskBtn_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not TransferTask task || !task.IsActive) return;
        Session.FsCancelTransfer(task.TransferId);
        task.StatusText = L10n.T("file.cancelled");
        task.IsActive = false;
    }

    private void OnTransferProgress(RemotePeerSession.FsTransferProgressInfo evt)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => OnTransferProgress(evt)));
            return;
        }
        if (string.IsNullOrWhiteSpace(evt.TransferId)) return;
        var task = _tasks.FirstOrDefault(t => t.TransferId == evt.TransferId);
        if (task == null)
        {
            string fallbackName = string.IsNullOrWhiteSpace(evt.Filename) ? Path.GetFileName(evt.RemotePath) : evt.Filename;
            task = new TransferTask
            {
                TransferId = evt.TransferId,
                Filename = fallbackName,
                DirectionLabel = L10n.T(evt.Direction == 0 ? "file.uploading" : "file.downloading"),
                StatusText = L10n.T("file.waiting"),
                SizeText = evt.TotalBytes > 0 ? FormatSize(evt.TotalBytes) : ""
            };
            _tasks.Insert(0, task);
            TransfersEmptyText.Visibility = Visibility.Collapsed;
        }
        switch (evt.State)
        {
            case 0: // completed
                task.Percent = 100;
                task.IsActive = false;
                task.StatusText = L10n.T("file.done");
                task.SizeText = evt.TotalBytes > 0 ? FormatSize(evt.TotalBytes) : task.SizeText;
                if (evt.Direction == 0 && IsInCurrentRemoteDir(evt.RemotePath))
                    _ = LoadDirAsync(_remotePath);
                break;
            case 1: // started
                task.StatusText = L10n.T("file.transferring");
                break;
            case 2: // progress
                task.StatusText = L10n.T("file.transferring");
                if (evt.TotalBytes > 0)
                    task.Percent = Math.Clamp(evt.TransferredBytes * 100.0 / evt.TotalBytes, 0, 100);
                task.SizeText = evt.TotalBytes > 0
                    ? $"{FormatSize(evt.TransferredBytes)} / {FormatSize(evt.TotalBytes)}"
                    : FormatSize(evt.TransferredBytes);
                break;
            case 4: // cancelled
                task.IsActive = false;
                task.StatusText = L10n.T("file.cancelled");
                break;
            default: // failed
                task.IsActive = false;
                task.StatusText = string.IsNullOrWhiteSpace(evt.Error)
                    ? L10n.T("file.failed")
                    : $"{L10n.T("file.failed")}: {evt.Error}";
                break;
        }
    }

    private bool IsInCurrentRemoteDir(string remoteFilePath)
    {
        try
        {
            string? dir = Path.GetDirectoryName(remoteFilePath);
            if (string.IsNullOrEmpty(dir)) return false;
            return string.Equals(
                dir.TrimEnd('\\', '/'),
                _remotePath.TrimEnd('\\', '/'),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private string JoinRemotePath(string dir, string name)
    {
        char sep = string.IsNullOrEmpty(_remoteSep) ? '\\' : _remoteSep[0];
        string trimmed = dir.TrimEnd('\\', '/');
        if (dir.EndsWith("\\", StringComparison.Ordinal) || dir.EndsWith("/", StringComparison.Ordinal))
            return dir + name;
        return trimmed + sep + name;
    }

    private static string FormatSize(ulong bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        double kb = bytes / 1024.0;
        if (kb < 1024) return $"{kb:0.#} KB";
        double mb = kb / 1024.0;
        if (mb < 1024) return $"{mb:0.#} MB";
        return $"{mb / 1024.0:0.##} GB";
    }
}

public sealed class RemoteFsEntry
{
    public string Name { get; init; } = "";
    public string Path { get; init; } = "";
    public bool IsDir { get; init; }
    public ulong Size { get; init; }
    public ulong ModifiedMs { get; init; }
    public string IconGlyph => IsDir ? "\uE8B7" : "\uE7C3";
    public string SizeText => IsDir ? "—" : FormatSize(Size);
    public string ModifiedText => ModifiedMs > 0
        ? DateTimeOffset.FromUnixTimeMilliseconds((long)ModifiedMs).LocalDateTime.ToString("yyyy-MM-dd HH:mm")
        : "";

    private static string FormatSize(ulong bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        double kb = bytes / 1024.0;
        if (kb < 1024) return $"{kb:0.#} KB";
        double mb = kb / 1024.0;
        if (mb < 1024) return $"{mb:0.#} MB";
        return $"{mb / 1024.0:0.##} GB";
    }
}

public sealed class TransferTask : ObservableBase
{
    private double _percent;
    private string _statusText = "";
    private string _sizeText = "";
    private bool _isActive = true;

    public string TransferId { get; init; } = "";
    public string Filename { get; init; } = "";
    public string DirectionLabel { get; init; } = "";

    public double Percent
    {
        get => _percent;
        set => SetField(ref _percent, value);
    }

    public string StatusText
    {
        get => _statusText;
        set => SetField(ref _statusText, value);
    }

    public string SizeText
    {
        get => _sizeText;
        set => SetField(ref _sizeText, value);
    }

    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (SetField(ref _isActive, value))
                OnPropertyChanged(nameof(CancelVisibility));
        }
    }

    public Visibility CancelVisibility => IsActive ? Visibility.Visible : Visibility.Collapsed;
}
