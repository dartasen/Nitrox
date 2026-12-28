using Nitrox.Model.Networking.P2P;

namespace Nitrox.Test.Model.Networking.P2P;

[TestClass]
public class InviteCodeTests
{
    private const string HOST_ID = "0002a1b2c3d4e5f60718293a4b5c6d7e";
    private const string SECRET = "00112233445566778899aabbccddeeff";

    [TestMethod]
    public void ShouldRoundTrip()
    {
        InviteCode code = new(HOST_ID, InviteCode.GenerateSecret());

        InviteCode.TryParse(code.ToString(), out InviteCode parsed).Should().BeTrue();

        parsed.Should().Be(code);
    }

    [TestMethod]
    public void ShouldIgnoreSurroundingWhitespaceAndPrefixCase()
    {
        InviteCode.TryParse($"  nx1-{HOST_ID}-{SECRET}\r\n", out InviteCode parsed).Should().BeTrue();

        parsed.Should().Be(new InviteCode(HOST_ID, SECRET));
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("127.0.0.1")]
    [DataRow("nx1-my-server.example.com")]
    [DataRow("NX1-short-short")]
    [DataRow($"NX1-{HOST_ID}")]
    [DataRow($"NX1-{HOST_ID}-{SECRET}-extra")]
    [DataRow($"NX1-{HOST_ID}-{SECRET}0")]
    [DataRow($"NX1-{HOST_ID}-0011223344556677|8899")]
    [DataRow($"NX-{HOST_ID}-{SECRET}")]
    public void ShouldRejectOtherText(string text)
    {
        InviteCode.TryParse(text, out _).Should().BeFalse();
        InviteCode.IsUnsupportedVersion(text).Should().BeFalse();
    }

    [TestMethod]
    public void ShouldRecognizeUnsupportedVersion()
    {
        string text = $"NX2-{HOST_ID}-{SECRET}";

        InviteCode.TryParse(text, out _).Should().BeFalse();
        InviteCode.IsUnsupportedVersion(text).Should().BeTrue();
    }
}
