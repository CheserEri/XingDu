using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using XingDu.ProtocolV2;
using XingDu.Shared;
using Xunit;

namespace XingDu.App.Tests;

public class BridgeLoopbackTests
{
    private const uint FullDesktopWindowId = 2147483392;

    private static ushort GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return (ushort)port;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 6000)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            Assert.True(Environment.TickCount64 <= deadline, "等待回环事件超时");
            await Task.Delay(20);
        }
    }

    private static string NewTempDir(string prefix)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"xingdu-test-{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
        catch (IOException ex)
        {
            Debug.WriteLine(ex.Message);
        }
        catch (UnauthorizedAccessException ex)
        {
            Debug.WriteLine(ex.Message);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 本机回环_握手认证与双向控制消息(bool useV2)
    {
        ProtocolV2Feature.SetOverrideForTests(useV2);
        string hostDir = NewTempDir("host");
        string clientDir = NewTempDir("client");
        try
        {
            using var host = new XingDuBridge("测试被控端", hostDir);
            using var client = new XingDuBridge("测试控制端", clientDir);
            var connected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var clientEvents = new ConcurrentQueue<ControlEventMessage>();
            var hostEvents = new ConcurrentQueue<ControlEventMessage>();
            client.OnStatus = status =>
            {
                if (status.StartsWith("connected to host:", StringComparison.OrdinalIgnoreCase))
                    connected.TrySetResult(true);
                else if (status.StartsWith("connect failed:", StringComparison.OrdinalIgnoreCase))
                    connected.TrySetException(new InvalidOperationException(status));
            };
            client.OnControlEvent = evt => clientEvents.Enqueue(evt);
            host.OnControlEvent = evt => hostEvents.Enqueue(evt);

            ushort port = GetFreePort();
            var started = host.StartHost(port, "123456");
            Assert.NotNull(started);
            Assert.True(client.ConnectClient("127.0.0.1", started!.Value.BoundPort, "123456"));
            await connected.Task.WaitAsync(TimeSpan.FromSeconds(10));

            client.SendMouse(FullDesktopWindowId, 100, 200, 1, 0, 1, 0);
            await WaitUntilAsync(() => hostEvents.Any(e => e.Type == "mouse"));
            ControlEventMessage mouse = hostEvents.First(e => e.Type == "mouse");
            Assert.Equal(FullDesktopWindowId, mouse.WindowId);
            Assert.Equal(100f, mouse.X);
            Assert.Equal(200f, mouse.Y);
            Assert.Equal(1, mouse.EventType);
            Assert.Equal(0u, mouse.Button);

            host.SendWindowTopology(new[]
            {
                new WindowTopologyItem
                {
                    WindowId = FullDesktopWindowId,
                    ParentWindowId = 0,
                    Kind = 0,
                    Width = 1920,
                    Height = 1080,
                    Title = "测试桌面"
                }
            });
            await WaitUntilAsync(() => clientEvents.Any(e => e.Type == "window_topology"));
            ControlEventMessage topology = clientEvents.First(e => e.Type == "window_topology");
            Assert.Single(topology.Windows!);
            Assert.Equal("测试桌面", topology.Windows![0].Title);

            host.SendClipboardText("hash-loopback", "v2 hello");
            await WaitUntilAsync(() => clientEvents.Any(e => e.Type == "clipboard_sync" && e.Text == "v2 hello"));
            ControlEventMessage clipboard = clientEvents.First(e => e.Type == "clipboard_sync");
            Assert.Equal(0, clipboard.ClipKind);
            Assert.Equal("hash-loopback", clipboard.ContentHash);

            client.SendAudioControl(false, true);
            await WaitUntilAsync(() => hostEvents.Any(e => e.Type == "audio_control"));
            ControlEventMessage audio = hostEvents.First(e => e.Type == "audio_control");
            Assert.False(audio.AudioEnabled ?? true);
            Assert.True(audio.MuteHost);

            client.SendTextCommit(100, "你好 v2");
            await WaitUntilAsync(() => hostEvents.Any(e => e.Type == "text_commit" && e.Text == "你好 v2"));

            client.Disconnect();
            host.StopHost();
        }
        finally
        {
            ProtocolV2Feature.ResetOverrideForTests();
            TryDeleteDir(hostDir);
            TryDeleteDir(clientDir);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 本机回环_错误PIN时可凭设备证书挑战免密(bool useV2)
    {
        ProtocolV2Feature.SetOverrideForTests(useV2);
        string hostDir = NewTempDir("host");
        string clientDir = NewTempDir("client");
        try
        {
            using var host = new XingDuBridge("测试被控端", hostDir);
            using var client = new XingDuBridge("测试控制端", clientDir);
            var connected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.OnStatus = status =>
            {
                if (status.StartsWith("connected to host:", StringComparison.OrdinalIgnoreCase))
                    connected.TrySetResult(true);
                else if (status.StartsWith("connect failed:", StringComparison.OrdinalIgnoreCase))
                    connected.TrySetException(new InvalidOperationException(status));
            };

            ushort port = GetFreePort();
            var started = host.StartHost(port, "123456");
            Assert.NotNull(started);
            Assert.True(client.ConnectClient("127.0.0.1", started!.Value.BoundPort, "123456"));
            await connected.Task.WaitAsync(TimeSpan.FromSeconds(10));
            client.Disconnect();
            await Task.Delay(150);

            var reconnected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.OnStatus = status =>
            {
                if (status.StartsWith("connected to host:", StringComparison.OrdinalIgnoreCase))
                    reconnected.TrySetResult(true);
                else if (status.StartsWith("connect failed:", StringComparison.OrdinalIgnoreCase))
                    reconnected.TrySetException(new InvalidOperationException(status));
            };
            Assert.True(client.ConnectClient("127.0.0.1", started.Value.BoundPort, "000000"));
            await reconnected.Task.WaitAsync(TimeSpan.FromSeconds(10));

            client.Disconnect();
            host.StopHost();
        }
        finally
        {
            ProtocolV2Feature.ResetOverrideForTests();
            TryDeleteDir(hostDir);
            TryDeleteDir(clientDir);
        }
    }
}
