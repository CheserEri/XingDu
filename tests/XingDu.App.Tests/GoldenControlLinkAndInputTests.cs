using XingDu.Protocol.V2;
using Xunit;

namespace XingDu.App.Tests;

public class GoldenControlLinkAndInputTests
{
    [Fact]
    public void LinkQuality_匹配固定字节()
    {
        GoldenAssert.Verify(ControlEnvelope.Parser, GoldenControlSamples.LinkQuality(),
            "0A1D08071080E09AF3B6D68A031A10636C69656E742D6465766963652D6964520F080210021820220777696E646F7773");
    }

    [Fact]
    public void RelayBudget_匹配固定字节()
        => GoldenAssert.Verify(ControlEnvelope.Parser, GoldenControlSamples.RelayBudget(), "5A0808800A101E18A01F");

    [Fact]
    public void CongestionHint_匹配固定字节()
        => GoldenAssert.Verify(ControlEnvelope.Parser, GoldenControlSamples.CongestionHint(), "620308B960");

    [Fact]
    public void StreamQuality_匹配固定字节()
        => GoldenAssert.Verify(ControlEnvelope.Parser, GoldenControlSamples.StreamQuality(), "6A0C0805108014182D20C03E2801");

    [Fact]
    public void AudioControl_匹配固定字节()
        => GoldenAssert.Verify(ControlEnvelope.Parser, GoldenControlSamples.AudioControl(), "720408011001");

    [Fact]
    public void Mouse_匹配固定字节()
    {
        GoldenAssert.Verify(ControlEnvelope.Parser, GoldenControlSamples.Mouse(),
            "0A1D08071080E09AF3B6D68A031A10636C69656E742D6465766963652D6964F201160880FEFFFF0715000020441D0000B443200228013001");
    }

    [Fact]
    public void Scroll_匹配固定字节()
    {
        GoldenAssert.Verify(ControlEnvelope.Parser, GoldenControlSamples.Scroll(),
            "FA01220880FEFFFF07150000C9421D00404843250000C0BF2D000020403001380840014802");
    }

    [Fact]
    public void Key_匹配固定字节()
        => GoldenAssert.Verify(ControlEnvelope.Parser, GoldenControlSamples.Key(), "8202090864100D1801288002");

    [Fact]
    public void TextCommit_匹配固定字节()
        => GoldenAssert.Verify(ControlEnvelope.Parser, GoldenControlSamples.TextCommit(),
            "8A021608641212E4BDA0E5A5BDEFBC8CE6989FE6B8A1207632");
}
