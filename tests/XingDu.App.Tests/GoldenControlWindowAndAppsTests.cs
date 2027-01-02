using XingDu.Protocol.V2;
using Xunit;

namespace XingDu.App.Tests;

public class GoldenControlWindowAndAppsTests
{
    [Fact]
    public void WindowTopology_匹配固定字节()
    {
        GoldenAssert.Verify(ControlEnvelope.Parser, GoldenControlSamples.WindowTopology(),
            "A201520A230880FEFFFF071801350000F0443D000087444209E695B4E6A18CE99DA24A0489504E470A2B08AC96681080FEFFFF071802250000F1422D0080A04235000048443D000016444209E8AEB0E4BA8BE69CAC");
    }

    [Fact]
    public void ListAppsRequest_匹配固定字节()
        => GoldenAssert.Verify(ControlEnvelope.Parser, GoldenControlSamples.ListAppsRequest(), "AA01020801");

    [Fact]
    public void ListAppsResponse_匹配固定字节()
    {
        GoldenAssert.Verify(ControlEnvelope.Parser, GoldenControlSamples.ListAppsResponse(),
            "B201790A770A0F77696E2E6170702E6E6F74657061641209E8AEB0E4BA8BE69CAC18E12120022A0301020330013801422208641215E697A0E6A087E9A298202D20E8AEB0E4BA8BE69CAC2A077072696D617279421A08651209E58FA6E5AD98E4B8BA20012A097365636F6E646172794A074E6F746570616458026001");
    }

    [Fact]
    public void StartSession_匹配固定字节()
        => GoldenAssert.Verify(ControlEnvelope.Parser, GoldenControlSamples.StartSession(), "BA01130A0F77696E2E6170702E6E6F74657061641064");

    [Fact]
    public void StopSession_匹配固定字节()
        => GoldenAssert.Verify(ControlEnvelope.Parser, GoldenControlSamples.StopSession(), "C201020864");

    [Fact]
    public void ResizeWindow_匹配固定字节()
        => GoldenAssert.Verify(ControlEnvelope.Parser, GoldenControlSamples.ResizeWindow(), "CA010C086415002048441D00101644");

    [Fact]
    public void RequestKeyframe_匹配固定字节()
        => GoldenAssert.Verify(ControlEnvelope.Parser, GoldenControlSamples.RequestKeyframe(), "D201060880FEFFFF07");

    [Fact]
    public void Cursor_匹配固定字节()
        => GoldenAssert.Verify(ControlEnvelope.Parser, GoldenControlSamples.Cursor(), "DA01020803");

    [Fact]
    public void AppAction_匹配固定字节()
    {
        GoldenAssert.Verify(ControlEnvelope.Parser, GoldenControlSamples.AppAction(),
            "E201180805120F77696E2E6170702E6E6F746570616418E1212064");
    }

    [Fact]
    public void MobileViewport_匹配固定字节()
    {
        GoldenAssert.Verify(ControlEnvelope.Parser, GoldenControlSamples.MobileViewport(),
            "EA012B080115000007441D00007044250000304028860330023864400148FEFFFFFFFFFFFFFFFF0150015801601E");
    }
}
