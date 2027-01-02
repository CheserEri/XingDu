using System.Text;
using Google.Protobuf;
using XingDu.Protocol.V2;

namespace XingDu.ProtocolV2;

internal enum ProtocolRejectReason
{
    None = 0,
    EmptyPayload,
    TooLarge,
    MalformedWire,
    RateLimited,
    TooManyItems,
    ItemTooLarge,
    FieldTooLong,
    NonFiniteFloat,
    WindowIdOutOfRange,
    UnsupportedMessage,
    TranslationFailed
}

internal static class ProtocolV2Validator
{
    public const int MaxTopologyWindows = 512;
    public const int MaxAppItems = 4096;
    public const int MaxWindowsPerApp = 128;
    public const int MaxIconBytes = 512 * 1024;
    public const int MaxClipboardImageBytes = 16 << 20;
    public const int MaxResultJsonBytes = 4 << 20;
    public const int MaxTermDataBytes = 4 << 20;
    public const int MaxStringBytes = 4096;
    public const int MaxTextBytes = 64 * 1024;
    public const int MaxPathBytes = 16 * 1024;

    public static bool ValidateControlEnvelope(ControlEnvelope envelope, out ProtocolRejectReason reason)
    {
        reason = ProtocolRejectReason.None;
        if (envelope.Header != null && !Utf8Within(envelope.Header.SenderDeviceId, MaxStringBytes))
            return Fail(ProtocolRejectReason.FieldTooLong, out reason);

        switch (envelope.BodyCase)
        {
            case ControlEnvelope.BodyOneofCase.WindowTopology:
                return ValidateTopology(envelope.WindowTopology, out reason);
            case ControlEnvelope.BodyOneofCase.ListAppsResp:
                return ValidateApps(envelope.ListAppsResp, out reason);
            case ControlEnvelope.BodyOneofCase.ClipboardSync:
                return ValidateClipboard(envelope.ClipboardSync, out reason);
            case ControlEnvelope.BodyOneofCase.TextCommit:
                if (!IdWithinUInt(envelope.TextCommit.WindowId)) return Fail(ProtocolRejectReason.WindowIdOutOfRange, out reason);
                if (!Utf8Within(envelope.TextCommit.Text, MaxTextBytes)) return Fail(ProtocolRejectReason.FieldTooLong, out reason);
                break;
            case ControlEnvelope.BodyOneofCase.Mouse:
                return ValidateMouse(envelope.Mouse, out reason);
            case ControlEnvelope.BodyOneofCase.Scroll:
                return ValidateScroll(envelope.Scroll, out reason);
            case ControlEnvelope.BodyOneofCase.Key:
                if (!IdWithinUInt(envelope.Key.WindowId)) return Fail(ProtocolRejectReason.WindowIdOutOfRange, out reason);
                break;
            case ControlEnvelope.BodyOneofCase.ResizeWindow:
                if (!IdWithinUInt(envelope.ResizeWindow.WindowId)) return Fail(ProtocolRejectReason.WindowIdOutOfRange, out reason);
                if (!IsFinite(envelope.ResizeWindow.Width, envelope.ResizeWindow.Height)) return Fail(ProtocolRejectReason.NonFiniteFloat, out reason);
                break;
            case ControlEnvelope.BodyOneofCase.MobileViewport:
                if (!IdWithinUInt(envelope.MobileViewport.TargetWindowId)) return Fail(ProtocolRejectReason.WindowIdOutOfRange, out reason);
                if (!IsFinite(envelope.MobileViewport.CanvasWidthPt, envelope.MobileViewport.CanvasHeightPt, envelope.MobileViewport.DevicePixelRatio))
                    return Fail(ProtocolRejectReason.NonFiniteFloat, out reason);
                break;
            case ControlEnvelope.BodyOneofCase.FsRequest:
                return ValidateFsRequest(envelope.FsRequest, out reason);
            case ControlEnvelope.BodyOneofCase.FsResponse:
                return ValidateFsResponse(envelope.FsResponse, out reason);
            case ControlEnvelope.BodyOneofCase.TermData:
                if (!BytesWithin(envelope.TermData.Data, MaxTermDataBytes)) return Fail(ProtocolRejectReason.ItemTooLarge, out reason);
                break;
        }
        return true;
    }

    private static bool ValidateTopology(WindowTopology topology, out ProtocolRejectReason reason)
    {
        if (topology.Windows.Count > MaxTopologyWindows) return Fail(ProtocolRejectReason.TooManyItems, out reason);
        foreach (WindowTopologyItem item in topology.Windows)
        {
            if (!IdWithinUInt(item.WindowId) || !IdWithinUInt(item.ParentWindowId))
                return Fail(ProtocolRejectReason.WindowIdOutOfRange, out reason);
            if (!IsFinite(item.RelX, item.RelY, item.Width, item.Height))
                return Fail(ProtocolRejectReason.NonFiniteFloat, out reason);
            if (!Utf8Within(item.Title, MaxStringBytes)) return Fail(ProtocolRejectReason.FieldTooLong, out reason);
            if (!BytesWithin(item.IconPng, MaxIconBytes)) return Fail(ProtocolRejectReason.ItemTooLarge, out reason);
        }
        reason = ProtocolRejectReason.None;
        return true;
    }

    private static bool ValidateApps(ListAppsResponse response, out ProtocolRejectReason reason)
    {
        if (response.Apps.Count > MaxAppItems) return Fail(ProtocolRejectReason.TooManyItems, out reason);
        foreach (RemoteAppSummary app in response.Apps)
        {
            if (app.Windows.Count > MaxWindowsPerApp) return Fail(ProtocolRejectReason.TooManyItems, out reason);
            if (!BytesWithin(app.IconPng, MaxIconBytes) || !Utf8Within(app.BundleId, MaxStringBytes) || !Utf8Within(app.Name, MaxStringBytes))
                return Fail(!BytesWithin(app.IconPng, MaxIconBytes) ? ProtocolRejectReason.ItemTooLarge : ProtocolRejectReason.FieldTooLong, out reason);
            foreach (RemoteAppWindowBrief brief in app.Windows)
            {
                if (!IdWithinUInt(brief.WindowId)) return Fail(ProtocolRejectReason.WindowIdOutOfRange, out reason);
                if (!Utf8Within(brief.Title, MaxStringBytes)) return Fail(ProtocolRejectReason.FieldTooLong, out reason);
            }
        }
        reason = ProtocolRejectReason.None;
        return true;
    }

    private static bool ValidateClipboard(ClipboardSync clipboard, out ProtocolRejectReason reason)
    {
        reason = ProtocolRejectReason.None;
        if (!Utf8Within(clipboard.ContentHash, 256)) return Fail(ProtocolRejectReason.FieldTooLong, out reason);
        if (clipboard.ContentCase == ClipboardSync.ContentOneofCase.Text)
        {
            if (!Utf8Within(clipboard.Text.Text, MaxTextBytes)) return Fail(ProtocolRejectReason.FieldTooLong, out reason);
        }
        if (clipboard.ContentCase == ClipboardSync.ContentOneofCase.Image)
        {
            if (!BytesWithin(clipboard.Image.ImageData, MaxClipboardImageBytes)) return Fail(ProtocolRejectReason.ItemTooLarge, out reason);
            if (!Utf8Within(clipboard.Image.MimeType, MaxStringBytes)) return Fail(ProtocolRejectReason.FieldTooLong, out reason);
        }
        return true;
    }

    private static bool ValidateMouse(MouseEvent mouse, out ProtocolRejectReason reason)
    {
        if (!IdWithinUInt(mouse.WindowId)) return Fail(ProtocolRejectReason.WindowIdOutOfRange, out reason);
        if (!IsFinite(mouse.X, mouse.Y)) return Fail(ProtocolRejectReason.NonFiniteFloat, out reason);
        reason = ProtocolRejectReason.None;
        return true;
    }

    private static bool ValidateScroll(ScrollEvent scroll, out ProtocolRejectReason reason)
    {
        if (!IdWithinUInt(scroll.WindowId)) return Fail(ProtocolRejectReason.WindowIdOutOfRange, out reason);
        if (!IsFinite(scroll.X, scroll.Y, scroll.DeltaX, scroll.DeltaY)) return Fail(ProtocolRejectReason.NonFiniteFloat, out reason);
        reason = ProtocolRejectReason.None;
        return true;
    }

    private static bool ValidateFsRequest(FsRequest request, out ProtocolRejectReason reason)
    {
        string? path = request.List?.Path ?? request.Download?.Path ?? request.UploadBegin?.Path ?? request.Mkdir?.Path ?? request.Delete?.Path;
        string? newPath = request.Rename?.NewPath ?? request.Rename?.Path;
        if (!Utf8Within(path, MaxPathBytes) || !Utf8Within(newPath, MaxPathBytes)) return Fail(ProtocolRejectReason.FieldTooLong, out reason);
        reason = ProtocolRejectReason.None;
        return true;
    }

    private static bool ValidateFsResponse(FsResponse response, out ProtocolRejectReason reason)
    {
        if (response.List != null)
        {
            if (response.List.Entries.Count > MaxAppItems) return Fail(ProtocolRejectReason.TooManyItems, out reason);
            foreach (FsEntry entry in response.List.Entries)
            {
                if (!Utf8Within(entry.Name, MaxPathBytes)) return Fail(ProtocolRejectReason.FieldTooLong, out reason);
            }
        }
        if (response.Operation != null && !BytesWithin(response.Operation.ResultJson, MaxResultJsonBytes))
            return Fail(ProtocolRejectReason.ItemTooLarge, out reason);
        reason = ProtocolRejectReason.None;
        return true;
    }

    private static bool IdWithinUInt(ulong value) => value <= uint.MaxValue;

    private static bool BytesWithin(ByteString? bytes, int maxBytes) => bytes == null || bytes.Length <= maxBytes;

    private static bool IsFinite(params float[] values)
    {
        foreach (float value in values)
        {
            if (float.IsNaN(value) || float.IsInfinity(value)) return false;
        }
        return true;
    }

    private static bool Utf8Within(string? value, int maxBytes)
    {
        if (string.IsNullOrEmpty(value)) return true;
        if (value.Length <= maxBytes / 3) return true;
        return Encoding.UTF8.GetByteCount(value) <= maxBytes;
    }

    private static bool Fail(ProtocolRejectReason value, out ProtocolRejectReason reason)
    {
        reason = value;
        return false;
    }
}
