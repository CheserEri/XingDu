using XingDu.Protocol.V2;
using Xunit;

namespace XingDu.App.Tests;

public class GoldenSignalingTests
{
    [Fact]
    public void ClientHello_匹配固定字节()
    {
        GoldenAssert.Verify(SignalingMessage.Parser, GoldenSignalingSamples.ClientHello(),
            "0A94010A0208021204080210021A170A13636F6E74726F6C2E696E7075742E6D6F75736510011A1A0A16636F6E74726F6C2E696E7075742E6B6579626F617264100122160A127369676E616C696E672E617574682E70696E10012A3B0A0777696E646F77731206302E31342E361A10636C69656E742D6465766963652D6964220FE6B58BE8AF95E68EA7E588B6E7ABAF2A057A682D434E");
    }

    [Fact]
    public void ServerHello_匹配固定字节()
    {
        GoldenAssert.Verify(SignalingMessage.Parser, GoldenSignalingSamples.ServerHello(),
            "12A8010A02080212170A13636F6E74726F6C2E696E7075742E6D6F757365100112160A127369676E616C696E672E617574682E70696E10011A670A0E686F73742D6465766963652D6964120FE6B58BE8AF95E8A2ABE68EA7E7ABAF1A09313233343536373839222030303131323233333434353536363737383839396161626263636464656566662A0777696E646F7773320678696E6764753A06302E31342E3622080102030405060708");
    }

    [Fact]
    public void AuthRequest_匹配固定字节()
    {
        GoldenAssert.Verify(SignalingMessage.Parser, GoldenSignalingSamples.AuthRequest(),
            "1A6F0A10636C69656E742D6465766963652D6964120FE6B58BE8AF95E68EA7E588B6E7ABAF1A09393837363534333231222066666565646463636262616139393838373736363535343433333232313130302A0777696E646F7773320678696E6764753A06313233343536420430820102");
    }

    [Fact]
    public void AuthChallenge_匹配固定字节()
        => GoldenAssert.Verify(SignalingMessage.Parser, GoldenSignalingSamples.AuthChallenge(), "22060A0409080706");

    [Fact]
    public void AuthProof_匹配固定字节()
        => GoldenAssert.Verify(SignalingMessage.Parser, GoldenSignalingSamples.AuthProof(), "2A060A04AABBCCDD");

    [Fact]
    public void AuthResultOk_匹配固定字节()
    {
        GoldenAssert.Verify(SignalingMessage.Parser, GoldenSignalingSamples.AuthResultOk(),
            "32690A670A0E686F73742D6465766963652D6964120FE6B58BE8AF95E8A2ABE68EA7E7ABAF1A09313233343536373839222030303131323233333434353536363737383839396161626263636464656566662A0777696E646F7773320678696E6764753A06302E31342E36");
    }

    [Fact]
    public void AuthResultError_匹配固定字节()
    {
        GoldenAssert.Verify(SignalingMessage.Parser, GoldenSignalingSamples.AuthResultError(),
            "3247124508D20F1214617574682E6572722E70696E5F696E76616C6964322AE8AEBEE5A487E4BBA3E7A081E4B88DE5AD98E59CA8E68896E8AEBFE997AEE5AF86E7A081E99499E8AFAF");
    }

    [Fact]
    public void SignalingError_匹配固定字节()
    {
        GoldenAssert.Verify(SignalingMessage.Parser, GoldenSignalingSamples.SignalingError(),
            "D2056708E907122070726F746F636F6C2E6572722E76657273696F6E5F756E737570706F727465641A110A0A636C69656E745F6D696E1203322E301A110A0A636C69656E745F6D61781203322E30321A6E6F20636F6D6D6F6E2070726F746F636F6C2076657273696F6E");
    }

    [Fact]
    public void RendezvousRegister_匹配固定字节()
    {
        GoldenAssert.Verify(SignalingMessage.Parser, GoldenSignalingSamples.RendezvousRegister(),
            "52410A30303132333435363738396162636465663031323334353637383961626364656630313233343536373839616263646566120931323334353637383918B9B402");
    }

    [Fact]
    public void RendezvousQuery_匹配固定字节()
    {
        GoldenAssert.Verify(SignalingMessage.Parser, GoldenSignalingSamples.RendezvousQuery(),
            "5A3D0A306162636465663031323334353637383961626364656630313233343536373839616263646566303132333435363738391209313233343536373839");
    }

    [Fact]
    public void RendezvousRegisterAck_匹配固定字节()
        => GoldenAssert.Verify(SignalingMessage.Parser, GoldenSignalingSamples.RendezvousRegisterAck(), "62080890BF0510A8C301");

    [Fact]
    public void RendezvousPeer_匹配固定字节()
        => GoldenAssert.Verify(SignalingMessage.Parser, GoldenSignalingSamples.RendezvousPeer(),
            "6A180A0B3230332E302E3131332E3510C3B40218CB89EC8FF723");

    [Fact]
    public void RendezvousPunch_匹配固定字节()
        => GoldenAssert.Verify(SignalingMessage.Parser, GoldenSignalingSamples.RendezvousPunch(),
            "721908CB89EC8FF723120C3139382E35312E3130302E3718BEB402");

    [Fact]
    public void Rendezvous保活与退出消息_匹配固定字节()
    {
        GoldenAssert.Verify(SignalingMessage.Parser, GoldenSignalingSamples.RendezvousPing(), "7A00");
        GoldenAssert.Verify(SignalingMessage.Parser, GoldenSignalingSamples.RendezvousPong(), "820100");
        GoldenAssert.Verify(SignalingMessage.Parser, GoldenSignalingSamples.RendezvousBye(), "8A0100");
    }
}
