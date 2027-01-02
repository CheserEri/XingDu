using System.Text.Json;
using Google.Protobuf;
using XingDu.Protocol.V2;
using XingDu.Shared;

namespace XingDu.ProtocolV2;

internal static partial class LegacyControlTranslator
{
    private const uint DragOutWindowId = 0xFFFF_FFFE;

    private static bool ToV2FileDrop(ControlEventMessage msg, ControlEnvelope envelope)
    {
        uint windowId = msg.WindowId ?? 0;
        FileTransferContext context = msg.WindowId == null
            ? FileTransferContext.Unspecified
            : ToTransferContext(windowId);
        envelope.FileDrop = new FileDrop
        {
            Context = context,
            WindowId = context == FileTransferContext.Window ? windowId : 0,
            LocalPath = msg.LocalPath ?? "",
            BlobId = msg.BlobId ?? "",
            TotalBytes = msg.TotalBytes ?? 0
        };
        return true;
    }

    private static bool FromV2FileDrop(FileDrop value, ControlEventMessage msg)
    {
        msg.Type = "file_drop";
        msg.WindowId = FromTransferContext(value.Context, (uint)value.WindowId);
        msg.LocalPath = value.LocalPath;
        msg.BlobId = value.BlobId;
        msg.TotalBytes = value.TotalBytes;
        return true;
    }

    private static bool ToV2FileTransferProgress(ControlEventMessage msg, ControlEnvelope envelope)
    {
        uint windowId = msg.WindowId ?? 0;
        FileTransferContext context = msg.WindowId == null
            ? FileTransferContext.Unspecified
            : ToTransferContext(windowId);
        envelope.FileTransferProgress = new FileTransferProgress
        {
            Context = context,
            WindowId = context == FileTransferContext.Window ? windowId : 0,
            BlobId = msg.BlobId ?? "",
            Filename = msg.Filename ?? "",
            ReceivedBytes = msg.ReceivedBytes ?? 0,
            TotalBytes = msg.TotalBytes ?? 0,
            State = MapTransferState(msg.TransferState)
        };
        return true;
    }

    private static bool FromV2FileTransferProgress(FileTransferProgress value, ControlEventMessage msg)
    {
        msg.Type = "file_transfer_progress";
        msg.WindowId = FromTransferContext(value.Context, (uint)value.WindowId);
        msg.BlobId = value.BlobId;
        msg.Filename = value.Filename;
        msg.ReceivedBytes = value.ReceivedBytes;
        msg.TotalBytes = value.TotalBytes;
        msg.TransferState = (uint)value.State;
        return true;
    }

    private static bool ToV2FsResponse(ControlEventMessage msg, ControlEnvelope envelope)
    {
        var response = new FsResponse { RequestId = msg.ReqId ?? 0 };
        bool failed = msg.Ok == false || !string.IsNullOrEmpty(msg.Error);
        if (failed)
        {
            response.Error = LegacyErrorMapper.FromLegacyText(msg.Error, ErrorCode.FileTransferFailed);
        }
        else
        {
            var operation = new FsOperationResult
            {
                Path = "",
                ResultKind = msg.ResultKind ?? "",
                ResultJson = msg.ResultJson.HasValue
                    ? ByteString.CopyFromUtf8(msg.ResultJson.Value.GetRawText())
                    : ByteString.Empty
            };
            response.Operation = operation;
        }
        envelope.FsResponse = response;
        return true;
    }

    private static bool FromV2FsResponse(FsResponse value, ControlEventMessage msg)
    {
        msg.Type = "fs_response";
        if (value.RequestId != 0) msg.ReqId = value.RequestId;
        switch (value.OutcomeCase)
        {
            case FsResponse.OutcomeOneofCase.Error:
                msg.Ok = false;
                msg.Error = LegacyErrorMapper.ToLegacyText(value.Error, "文件传输失败");
                break;
            case FsResponse.OutcomeOneofCase.Operation:
                msg.Ok = true;
                msg.ResultKind = value.Operation.ResultKind;
                msg.ResultJson = TryParseJson(value.Operation.ResultJson);
                break;
            case FsResponse.OutcomeOneofCase.List:
                msg.Ok = true;
                msg.ResultKind = "list";
                break;
            case FsResponse.OutcomeOneofCase.TransferAccepted:
                msg.Ok = true;
                msg.ResultKind = "transfer_accepted";
                break;
            default:
                return false;
        }
        return true;
    }

    private static bool ToV2FsTransferProgress(ControlEventMessage msg, ControlEnvelope envelope)
    {
        envelope.FsTransferProgress = new FsTransferProgress
        {
            TransferId = msg.TransferId ?? "",
            Direction = MapFileDirection(msg.Direction),
            RemotePath = msg.RemotePath ?? "",
            Filename = msg.Filename ?? "",
            TotalBytes = msg.TotalBytes ?? 0,
            TransferredBytes = msg.TransferredBytes ?? 0,
            Offset = msg.Offset ?? 0,
            State = MapTransferState(msg.State),
            ErrorMessageKey = msg.Error ?? ""
        };
        return true;
    }

    private static bool FromV2FsTransferProgress(FsTransferProgress value, ControlEventMessage msg)
    {
        msg.Type = "fs_transfer_progress";
        msg.TransferId = value.TransferId;
        msg.Direction = (uint)value.Direction;
        msg.RemotePath = value.RemotePath;
        msg.Filename = value.Filename;
        msg.TotalBytes = value.TotalBytes;
        msg.TransferredBytes = value.TransferredBytes;
        msg.Offset = value.Offset;
        msg.State = (uint)value.State;
        msg.Error = value.ErrorMessageKey;
        msg.LinkMode = "";
        return true;
    }

    private static bool ToV2TermOpenResp(ControlEventMessage msg, ControlEnvelope envelope)
    {
        var response = new TermOpenResponse { TermId = msg.TermId ?? 0 };
        if (msg.Ok == true)
        {
            response.Opened = new TermOpened
            {
                ShellName = msg.ShellName ?? "",
                Cwd = msg.Cwd ?? ""
            };
        }
        else
        {
            response.Error = LegacyErrorMapper.FromLegacyText(msg.Error, ErrorCode.TerminalDisabled);
        }
        envelope.TermOpenResp = response;
        return true;
    }

    private static bool FromV2TermOpenResp(TermOpenResponse value, ControlEventMessage msg)
    {
        msg.Type = "term_open_resp";
        msg.TermId = value.TermId;
        switch (value.OutcomeCase)
        {
            case TermOpenResponse.OutcomeOneofCase.Opened:
                msg.Ok = true;
                msg.ShellName = value.Opened.ShellName;
                msg.Cwd = value.Opened.Cwd;
                break;
            case TermOpenResponse.OutcomeOneofCase.Error:
                msg.Ok = false;
                msg.Error = LegacyErrorMapper.ToLegacyText(value.Error, "");
                break;
            default:
                return false;
        }
        return true;
    }

    private static FileTransferContext ToTransferContext(uint windowId)
    {
        if (windowId == 0) return FileTransferContext.Clipboard;
        if (windowId == DragOutWindowId) return FileTransferContext.DragOut;
        return FileTransferContext.Window;
    }

    private static uint FromTransferContext(FileTransferContext context, uint windowId) => context switch
    {
        FileTransferContext.DragOut => DragOutWindowId,
        FileTransferContext.Clipboard => 0,
        FileTransferContext.Window => windowId,
        _ => windowId
    };

    private static FileTransferState MapTransferState(uint? state) => state switch
    {
        1 => FileTransferState.Started,
        2 => FileTransferState.Progress,
        3 => FileTransferState.Failed,
        4 => FileTransferState.Completed,
        _ => FileTransferState.Unspecified
    };

    private static FileDirection MapFileDirection(uint? direction) => direction switch
    {
        1 => FileDirection.Upload,
        2 => FileDirection.Download,
        _ => FileDirection.Unspecified
    };

    private static JsonElement? TryParseJson(ByteString bytes)
    {
        if (bytes == null || bytes.IsEmpty) return null;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(bytes.ToStringUtf8(), new JsonDocumentOptions { MaxDepth = BridgeWire.MaxJsonDepth });
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
