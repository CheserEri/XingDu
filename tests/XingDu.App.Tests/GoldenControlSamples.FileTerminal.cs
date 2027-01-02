using Google.Protobuf;
using XingDu.Protocol.V2;

namespace XingDu.App.Tests;

internal static partial class GoldenControlSamples
{
    public static ControlEnvelope FileDrop() => new()
    {
        FileDrop = new FileDrop
        {
            Context = FileTransferContext.DragOut,
            WindowId = 0,
            LocalPath = "C:\\Users\\test\\文档.pdf",
            BlobId = "blob-1",
            TotalBytes = 1048576
        }
    };

    public static ControlEnvelope FileTransferProgress() => new()
    {
        FileTransferProgress = new FileTransferProgress
        {
            Context = FileTransferContext.Window,
            WindowId = 100,
            BlobId = "blob-1",
            Filename = "文档.pdf",
            ReceivedBytes = 512,
            TotalBytes = 1024,
            State = FileTransferState.Progress
        }
    };

    public static ControlEnvelope FsRequest() => new()
    {
        FsRequest = new FsRequest
        {
            RequestId = 99,
            List = new FsListRequest { Path = "C:\\Users", Offset = 0, Limit = 100 }
        }
    };

    public static ControlEnvelope FsResponse() => new()
    {
        FsResponse = new FsResponse
        {
            RequestId = 99,
            Operation = new FsOperationResult
            {
                Path = "C:\\Users",
                ResultKind = "mkdir",
                ResultJson = ByteString.CopyFromUtf8("{\"ok\":true}")
            }
        }
    };

    public static ControlEnvelope FsTransferProgress() => new()
    {
        FsTransferProgress = new FsTransferProgress
        {
            TransferId = "t-1",
            RequestId = 99,
            Direction = FileDirection.Download,
            RemotePath = "C:\\files\\a.bin",
            Filename = "a.bin",
            TotalBytes = 2048,
            TransferredBytes = 1024,
            Offset = 1024,
            State = FileTransferState.Progress
        }
    };

    public static ControlEnvelope TermOpenRequest() => new()
    {
        TermOpenReq = new TermOpenRequest { TermId = 1, Cols = 80, Rows = 24, Shell = "powershell.exe", Cwd = "C:\\Users" }
    };

    public static ControlEnvelope TermOpenResponse() => new()
    {
        TermOpenResp = new TermOpenResponse
        {
            TermId = 1,
            Opened = new TermOpened { ShellName = "PowerShell", Cwd = "C:\\Users" }
        }
    };

    public static ControlEnvelope TermData() => new()
    {
        TermData = new TermData { TermId = 1, Data = ByteString.CopyFromUtf8("ls\r\n"), Seq = 42 }
    };

    public static ControlEnvelope TermResize() => new()
    {
        TermResize = new TermResize { TermId = 1, Cols = 120, Rows = 40 }
    };

    public static ControlEnvelope TermClose() => new()
    {
        TermClose = new TermClose { TermId = 1 }
    };

    public static ControlEnvelope TermExit() => new()
    {
        TermExit = new TermExit { TermId = 1, ExitCode = 0, Reason = "normal" }
    };

    public static ControlEnvelope ErrorEnvelope() => new()
    {
        Header = new ControlHeader { CorrelationId = 100 },
        Error = new Error
        {
            Code = ErrorCode.WindowNotFound,
            MessageKey = "control.err.window_not_found",
            Args = { new ErrorArg { Key = "window_id", Value = "100" } },
            Detail = "window 100 not found"
        }
    };
}
