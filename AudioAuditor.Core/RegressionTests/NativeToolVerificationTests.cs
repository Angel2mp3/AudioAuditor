using AudioQualityChecker.Services;

namespace AudioAuditor.Core.Tests;

public sealed class NativeToolVerificationTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "native-tool-verification-" + Guid.NewGuid().ToString("N"));
    private string Tool => Path.Combine(_directory, "tool");
    public NativeToolVerificationTests() { Directory.CreateDirectory(_directory); File.WriteAllBytes(Tool, [1, 2, 3]); }
    public void Dispose() => Directory.Delete(_directory, true);

    [Fact]
    public void MissingOrVersionOnlyMarkerKeepsTheUnsignedReleaseDigest()
    {
        const string digest = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        Assert.Equal(digest, NativeToolVerification.ExpectedReleaseDigest(Tool, "1.0", digest));
        File.WriteAllText(Tool + ".audioauditor-release", "1.0\n");
        Assert.Equal(digest, NativeToolVerification.ExpectedReleaseDigest(Tool, "1.0", digest));
    }

    [Fact]
    public void SignedPackageMarkerSuppliesTheDigestOfTheSignedExecutable()
    {
        string signed = new string('b', 64);
        File.WriteAllText(Tool + ".audioauditor-release", "1.0\nsha256=" + signed + "\n");
        Assert.Equal(signed.ToUpperInvariant(), NativeToolVerification.ExpectedReleaseDigest(Tool, "1.0", new string('a', 64)));
    }

    [Theory]
    [InlineData("2.0\n")]
    [InlineData("1.0\nnot-a-digest\n")]
    [InlineData("1.0\nsha256=abc\n")]
    [InlineData("1.0\nsha256=" + "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb\nextra\n")]
    public void InvalidSignedPackageMetadataFailsClosed(string marker)
    {
        File.WriteAllText(Tool + ".audioauditor-release", marker);
        Assert.Null(NativeToolVerification.ExpectedReleaseDigest(Tool, "1.0", new string('a', 64)));
    }
}
