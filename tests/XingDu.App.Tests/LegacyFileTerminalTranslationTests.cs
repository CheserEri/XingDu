using System.Text.Json;
using XingDu.Protocol.V2;
using XingDu.ProtocolV2;
using XingDu.Shared;
using Xunit;

namespace XingDu.App.Tests;

public class LegacyFileTerminalTranslationTests
{
    private static ControlEventMessage RoundTrip(ControlEventMessage input)
    {
        Assert.True(LegacyControlTranslator.TryToV2(input, out ControlEnvelope? envelope));
        Assert.NotNull(envelope);
        byte[] bytes = ProtocolV2Codec.EncodeControl(envelope!);
        Assert.True(ProtocolV2Codec.TryDecodeControl(bytes, out ControlEnvelope? decoded));
        Assert.NotNull(decoded);
        Assert.Equal(envelope, decoded);
        Assert.True(LegacyControlTranslator.TryFromV2(decoded, out ControlEventMessage? output));
        Assert.NotNull(output);
        return output!;
    }

    [Fact]
    public void 文件拖拽_上下文映射到哨兵窗口ID()
    {
        Assert.True(LegacyControlTranslator.TryToV2(
            new ControlEventMessage { Type = "file_drop", WindowId = 0xFFFF_FFFE, LocalPath = "C:\\a.pdf", BlobId = "b1", TotalBytes = 10 },
            out ControlEnvelope? dragOut));
        Assert.Equal(FileTransferContext.DragOut, dragOut!.FileDrop.Context);
        Assert.Equal(0UL, dragOut.FileDrop.WindowId);
        ControlEventMessage dragOutBack = RoundTrip(new ControlEventMessage { Type = "file_drop", WindowId = 0xFFFF_FFFE, LocalPath = "C:\\a.pdf", BlobId = "b1", TotalBytes = 10 });
        Assert.Equal(0xFFFF_FFFEu, dragOutBack.WindowId);
        Assert.Equal("C:\\a.pdf", dragOutBack.LocalPath);

        ControlEventMessage windowBack = RoundTrip(new ControlEventMessage { Type = "file_drop", WindowId = 100, LocalPath = "C:\\b.txt", BlobId = "b2", TotalBytes = 20 });
        Assert.Equal(100u, windowBack.WindowId);
        Assert.Equal(20UL, windowBack.TotalBytes);

        Assert.True(LegacyControlTranslator.TryToV2(
            new ControlEventMessage { Type = "file_drop", WindowId = 0, LocalPath = "C:\\c.txt" },
            out ControlEnvelope? clipboard));
        Assert.Equal(FileTransferContext.Clipboard, clipboard!.FileDrop.Context);
        Assert.Equal(0u, RoundTrip(new ControlEventMessage { Type = "file_drop", WindowId = 0, LocalPath = "C:\\c.txt" }).WindowId);
    }

    [Fact]
    public void 文件传输进度_状态与拖出上下文往返一致()
    {
        Assert.True(LegacyControlTranslator.TryToV2(
            new ControlEventMessage
            {
                Type = "file_transfer_progress",
                WindowId = 0xFFFF_FFFE,
                BlobId = "blob-1",
                Filename = "a.bin",
                ReceivedBytes = 512,
                TotalBytes = 1024,
                TransferState = 2
            },
            out ControlEnvelope? envelope));
        Assert.Equal(FileTransferContext.DragOut, envelope!.FileTransferProgress.Context);
        Assert.Equal(FileTransferState.Progress, envelope.FileTransferProgress.State);

        ControlEventMessage back = RoundTrip(new ControlEventMessage
        {
            Type = "file_transfer_progress",
            WindowId = 100,
            BlobId = "blob-1",
            Filename = "a.bin",
            ReceivedBytes = 512,
            TotalBytes = 1024,
            TransferState = 3
        });
        Assert.Equal(100u, back.WindowId);
        Assert.Equal(512UL, back.ReceivedBytes);
        Assert.Equal(1024UL, back.TotalBytes);
        Assert.Equal(3u, back.TransferState);
    }

    [Fact]
    public void FsResponse_成功结果JSON与失败错误文本保持()
    {
        JsonElement resultJson = JsonDocument.Parse("{\"ok\":true}").RootElement.Clone();
        var success = new ControlEventMessage
        {
            Type = "fs_response",
            ReqId = 99,
            Ok = true,
            ResultKind = "mkdir",
            ResultJson = resultJson
        };
        Assert.True(LegacyControlTranslator.TryToV2(success, out ControlEnvelope? envelope));
        Assert.Equal(99UL, envelope!.Header.CorrelationId);
        Assert.Equal(99UL, envelope.FsResponse.RequestId);
        Assert.Equal(FsResponse.OutcomeOneofCase.Operation, envelope.FsResponse.OutcomeCase);

        ControlEventMessage successBack = RoundTrip(success);
        Assert.Equal(99UL, successBack.ReqId);
        Assert.Equal(true, successBack.Ok);
        Assert.Equal("mkdir", successBack.ResultKind);
        Assert.Equal("{\"ok\":true}", successBack.ResultJson!.Value.GetRawText());

        ControlEventMessage errorBack = RoundTrip(new ControlEventMessage
        {
            Type = "fs_response",
            ReqId = 100,
            Ok = false,
            Error = "权限不足"
        });
        Assert.Equal(100UL, errorBack.ReqId);
        Assert.Equal(false, errorBack.Ok);
        Assert.Equal("权限不足", errorBack.Error);
        Assert.Null(errorBack.ResultKind);
    }

    [Fact]
    public void FsTransferProgress_方向状态与错误文本往返一致()
    {
        ControlEventMessage back = RoundTrip(new ControlEventMessage
        {
            Type = "fs_transfer_progress",
            TransferId = "t-1",
            Direction = 2,
            RemotePath = "C:\\files\\a.bin",
            Filename = "a.bin",
            TotalBytes = 2048,
            TransferredBytes = 1024,
            Offset = 1024,
            State = 2,
            Error = "网络中断",
            LinkMode = "udp"
        });
        Assert.Equal("t-1", back.TransferId);
        Assert.Equal(2u, back.Direction);
        Assert.Equal("C:\\files\\a.bin", back.RemotePath);
        Assert.Equal(2048UL, back.TotalBytes);
        Assert.Equal(1024UL, back.TransferredBytes);
        Assert.Equal(1024UL, back.Offset);
        Assert.Equal(2u, back.State);
        Assert.Equal("网络中断", back.Error);
        // v2 FsTransferProgress 未定义 link_mode 字段：该字段降级为空串（已知有损映射）。
        Assert.Equal("", back.LinkMode);
    }

    [Fact]
    public void TermOpenResp_成功与失败分支往返一致()
    {
        ControlEventMessage okBack = RoundTrip(new ControlEventMessage
        {
            Type = "term_open_resp",
            TermId = 1,
            Ok = true,
            ShellName = "PowerShell",
            Cwd = "C:\\Users"
        });
        Assert.Equal(1u, okBack.TermId);
        Assert.Equal(true, okBack.Ok);
        Assert.Equal("PowerShell", okBack.ShellName);
        Assert.Equal("C:\\Users", okBack.Cwd);

        ControlEventMessage errBack = RoundTrip(new ControlEventMessage
        {
            Type = "term_open_resp",
            TermId = 2,
            Ok = false,
            Error = "终端已禁用"
        });
        Assert.Equal(2u, errBack.TermId);
        Assert.Equal(false, errBack.Ok);
        Assert.Equal("终端已禁用", errBack.Error);
    }

    [Fact]
    public void 未知类型与空信封返回失败()
    {
        Assert.False(LegacyControlTranslator.TryToV2(new ControlEventMessage { Type = "ping" }, out ControlEnvelope? envelope));
        Assert.Null(envelope);
        Assert.False(LegacyControlTranslator.TryFromV2(new ControlEnvelope(), out ControlEventMessage? empty));
        Assert.Null(empty);
        Assert.False(LegacyControlTranslator.TryFromV2(GoldenControlSamples.ErrorEnvelope(), out _));
    }

    [Fact]
    public void 头部关联ID_在消息无专用字段时回填v1的req_id()
    {
        var envelope = new ControlEnvelope
        {
            Header = new ControlHeader { CorrelationId = 55 },
            Mouse = new MouseEvent { WindowId = 100, EventType = MouseEventType.MouseEventDown }
        };
        Assert.True(LegacyControlTranslator.TryFromV2(envelope, out ControlEventMessage? msg));
        Assert.Equal(55UL, msg!.ReqId);
    }
}
