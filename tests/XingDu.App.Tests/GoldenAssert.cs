using Google.Protobuf;
using Xunit;

namespace XingDu.App.Tests;

internal static class GoldenAssert
{
    public static void Verify<T>(MessageParser<T> parser, T message, string expectedHex)
        where T : IMessage<T>
    {
        byte[] expected = Convert.FromHexString(expectedHex);
        Assert.Equal(expectedHex, Convert.ToHexString(message.ToByteArray()));
        T parsed = parser.ParseFrom(expected);
        Assert.Equal(message, parsed);
        Assert.Equal(expectedHex, Convert.ToHexString(parsed.ToByteArray()));
    }
}
