using XingDu.Protocol.V2;
using Xunit;

namespace XingDu.App.Tests;

public class GoldenControlClipboardAndMiscTests
{
    [Fact]
    public void ClipboardText_匹配固定字节()
    {
        GoldenAssert.Verify(ControlEnvelope.Parser, GoldenControlSamples.ClipboardText(),
            "C202280A0E7368613235362D6F662D7465787412160A1468656C6C6F2066726F6D2058696E674475207632");
    }

    [Fact]
    public void ClipboardImage_匹配固定字节()
    {
        GoldenAssert.Verify(ControlEnvelope.Parser, GoldenControlSamples.ClipboardImage(),
            "C202280A0F7368613235362D6F662D696D6167651A150A09696D6167652F706E67120889504E470D0A1A0A");
    }

    [Fact]
    public void Notification_匹配固定字节()
    {
        GoldenAssert.Verify(ControlEnvelope.Parser, GoldenControlSamples.Notification(),
            "9203350A0F77696E2E6170702E6E6F74657061641206E6989FE6B8A11A09E696B0E9809AE79FA5220FE69687E4BBB6E5B7B2E4BF9DE5AD98");
    }

    [Fact]
    public void BadgeUpdate_匹配固定字节()
    {
        GoldenAssert.Verify(ControlEnvelope.Parser, GoldenControlSamples.BadgeUpdate(),
            "9A03140A0F77696E2E6170702E6E6F7465706164120133");
    }

    [Fact]
    public void HostScreenPowerState_匹配固定字节()
    {
        GoldenAssert.Verify(ControlEnvelope.Parser, GoldenControlSamples.HostScreenPowerState(),
            "E203110801100120012A09E5B7B2E681AFE5B18F");
    }

    [Fact]
    public void HostScreenPowerRequest_匹配固定字节()
        => GoldenAssert.Verify(ControlEnvelope.Parser, GoldenControlSamples.HostScreenPowerRequest(), "EA03020801");

    [Fact]
    public void FileDrop_匹配固定字节()
    {
        GoldenAssert.Verify(ControlEnvelope.Parser, GoldenControlSamples.FileDrop(),
            "B2042808031A18433A5C55736572735C746573745CE69687E6A1A32E7064662206626C6F622D3128808040");
    }

    [Fact]
    public void FileTransferProgress_匹配固定字节()
    {
        GoldenAssert.Verify(ControlEnvelope.Parser, GoldenControlSamples.FileTransferProgress(),
            "BA0420080110641A06626C6F622D31220AE69687E6A1A32E7064662880043080083802");
    }

    [Fact]
    public void FsRequest_匹配固定字节()
    {
        GoldenAssert.Verify(ControlEnvelope.Parser, GoldenControlSamples.FsRequest(),
            "C204100863520C0A08433A5C55736572731864");
    }

    [Fact]
    public void FsResponse_匹配固定字节()
    {
        GoldenAssert.Verify(ControlEnvelope.Parser, GoldenControlSamples.FsResponse(),
            "CA042208635A1E0A08433A5C557365727312056D6B6469721A0B7B226F6B223A747275657D");
    }

    [Fact]
    public void FsTransferProgress_匹配固定字节()
    {
        GoldenAssert.Verify(ControlEnvelope.Parser, GoldenControlSamples.FsTransferProgress(),
            "D2042B0A03742D3110631802220E433A5C66696C65735C612E62696E2A05612E62696E3080103880084080084802");
    }

    [Fact]
    public void TermOpenRequest_匹配固定字节()
    {
        GoldenAssert.Verify(ControlEnvelope.Parser, GoldenControlSamples.TermOpenRequest(),
            "820520080110501818220E706F7765727368656C6C2E6578652A08433A5C5573657273");
    }

    [Fact]
    public void TermOpenResponse_匹配固定字节()
    {
        GoldenAssert.Verify(ControlEnvelope.Parser, GoldenControlSamples.TermOpenResponse(),
            "8A051A080112160A0A506F7765725368656C6C1208433A5C5573657273");
    }

    [Fact]
    public void TermData_匹配固定字节()
        => GoldenAssert.Verify(ControlEnvelope.Parser, GoldenControlSamples.TermData(), "92050A080112046C730D0A182A");

    [Fact]
    public void TermResize_匹配固定字节()
        => GoldenAssert.Verify(ControlEnvelope.Parser, GoldenControlSamples.TermResize(), "9A0506080110781828");

    [Fact]
    public void TermClose_匹配固定字节()
        => GoldenAssert.Verify(ControlEnvelope.Parser, GoldenControlSamples.TermClose(), "A205020801");

    [Fact]
    public void TermExit_匹配固定字节()
        => GoldenAssert.Verify(ControlEnvelope.Parser, GoldenControlSamples.TermExit(), "AA050A08011A066E6F726D616C");

    [Fact]
    public void ErrorEnvelope_匹配固定字节()
    {
        GoldenAssert.Verify(ControlEnvelope.Parser, GoldenControlSamples.ErrorEnvelope(),
            "0A020864D20549088A27121C636F6E74726F6C2E6572722E77696E646F775F6E6F745F666F756E641A100A0977696E646F775F69641203313030321477696E646F7720313030206E6F7420666F756E64");
    }
}
