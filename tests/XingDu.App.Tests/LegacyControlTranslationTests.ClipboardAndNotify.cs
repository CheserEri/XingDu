using Google.Protobuf;
using XingDu.Protocol.V2;
using XingDu.ProtocolV2;
using XingDu.Shared;
using Xunit;

namespace XingDu.App.Tests;

public partial class LegacyControlTranslationTests
{
    [Fact]
    public void 剪贴板_文本与图片往返一致且对应固定v2字节()
    {
        var clipboardText = new ControlEventMessage
        {
            Type = "clipboard_sync",
            ContentHash = "sha256-of-text",
            ClipKind = 0,
            Text = "hello from XingDu v2"
        };
        Assert.True(LegacyControlTranslator.TryToV2(clipboardText, out ControlEnvelope? textEnvelope));
        Assert.Null(textEnvelope!.Header);
        Assert.Equal(GoldenControlSamples.ClipboardText().ToByteArray(), textEnvelope.ToByteArray());
        ControlEventMessage textBack = RoundTrip(clipboardText);
        Assert.Equal(0, textBack.ClipKind);
        Assert.Equal("sha256-of-text", textBack.ContentHash);
        Assert.Equal("hello from XingDu v2", textBack.Text);

        byte[] imageBytes = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        ControlEventMessage imageBack = RoundTrip(new ControlEventMessage
        {
            Type = "clipboard_sync",
            ContentHash = "sha256-of-image",
            ClipKind = 1,
            MimeType = "image/png",
            ImageB64 = Convert.ToBase64String(imageBytes)
        });
        Assert.Equal(1, imageBack.ClipKind);
        Assert.Equal("image/png", imageBack.MimeType);
        Assert.Equal(imageBytes, Convert.FromBase64String(imageBack.ImageB64!));

        Assert.False(LegacyControlTranslator.TryToV2(new ControlEventMessage { Type = "clipboard_sync", ContentHash = "h", ClipKind = 9 }, out _));
        Assert.False(LegacyControlTranslator.TryToV2(new ControlEventMessage { Type = "clipboard_sync", ContentHash = "h", ClipKind = 1, ImageB64 = "not-base64!!" }, out _));
    }

    [Fact]
    public void 通知与息屏消息_语义往返一致()
    {
        ControlEventMessage notification = RoundTrip(new ControlEventMessage
        {
            Type = "notification",
            AppBundleId = "win.app.notepad",
            Title = "星渡",
            Subtitle = "新通知",
            Body = "文件已保存"
        });
        Assert.Equal("星渡", notification.Title);
        Assert.Equal("文件已保存", notification.Body);

        ControlEventMessage badge = RoundTrip(new ControlEventMessage { Type = "badge_update", AppBundleId = "win.app.notepad", BadgeText = "3" });
        Assert.Equal("3", badge.BadgeText);

        ControlEventMessage power = RoundTrip(new ControlEventMessage
        {
            Type = "host_screen_power_state",
            Supported = true,
            AllowedByHost = true,
            PhysicalLan = false,
            ScreenOffActive = true,
            StatusHint = "已息屏"
        });
        Assert.Equal(true, power.Supported);
        Assert.Equal("已息屏", power.StatusHint);

        Assert.Equal(true, RoundTrip(new ControlEventMessage { Type = "host_screen_power_req", ScreenOff = true }).ScreenOff);
    }
}
