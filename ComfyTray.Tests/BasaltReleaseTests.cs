using System;
using System.IO;
using System.Text;
using ComfyTray;
using Xunit;

namespace ComfyTray.Tests;

public sealed class BasaltReleaseTests
{
    // Basalt v0.11.0's own manifest and signature, byte for byte. Line endings are normalised
    // because a Windows checkout may have changed them.
    private static readonly string Manifest = """
        {
          "schema": 1,
          "version": "0.11.0",
          "tag": "v0.11.0",
          "commit": "14a54d72362ff3c92d15acc19fd3054cf20bc3b6",
          "min_driver": 580,
          "assets": [
            {
              "name": "basalt-v0.11.0-linux-arm64.tar.gz",
              "platform": "linux-arm64",
              "size": 108422552,
              "sha256": "bb0a8b880d118b54238ae6a092bdcb74f05839545360c92849776731c3321bdb",
              "cuda_version": "13.0.2"
            },
            {
              "name": "basalt-v0.11.0-linux-x64.tar.gz",
              "platform": "linux-x64",
              "size": 111094181,
              "sha256": "393250d0c20e77e64867fb1edc11b9703d5d31d4ea129343b500070515854fdc",
              "cuda_version": "13.0.2"
            },
            {
              "name": "basalt-v0.11.0-windows-arm64.zip",
              "platform": "windows-arm64",
              "size": 104911489,
              "sha256": "ea50cdd760b3433482ca5d22a0e5e05864d06523fc2e59cc18e4d6fd2f894dfc",
              "cuda_version": "13.5.0"
            },
            {
              "name": "basalt-v0.11.0-windows-x64.zip",
              "platform": "windows-x64",
              "size": 106434979,
              "sha256": "9858b53058cb57808cb44b49049cc90360767dee3efe430eceeefa06fdb1db65",
              "cuda_version": "13.0.2"
            }
          ]
        }

        """.ReplaceLineEndings("\n");

    private static readonly string Signature = """
        untrusted comment: signature from minisign secret key
        RURhA2IaIZdjqvSfVpRYZF15Mdxx6Z6SLMzL8t1QDcWnTHhCr7TY2GMgUaXHLbt9Jbr4SEl5FuHaDDHeIxafPCWGzQjdxOHgfAU=
        trusted comment: basalt v0.11.0
        tgbZKspdwoH7VrInNTE9vBtRoQv9AHzrgWTRz19/znHZRMdmugf3y6Z5dOk8rKp2v2w4/SiiUGDYgthxxGvmBA==
        """.ReplaceLineEndings("\n");

    [Fact]
    public void Read_AcceptsARealRelease()
    {
        var release = BasaltRelease.Read(Encoding.UTF8.GetBytes(Manifest), Signature);

        Assert.Equal(new Version(0, 11, 0), release.Version);
        Assert.Equal("basalt-v0.11.0-windows-x64", release.FolderName);
        Assert.Equal(106434979, release.Size);
        Assert.Equal("9858b53058cb57808cb44b49049cc90360767dee3efe430eceeefa06fdb1db65", release.Sha256);
        Assert.Equal(
            "https://github.com/jesdga95/basalt/releases/download/v0.11.0/basalt-v0.11.0-windows-x64.zip",
            release.ArchiveUrl.AbsoluteUri);
        Assert.Equal(release.Version, BasaltLaunch.ParseVersion(release.FolderName));
    }

    [Fact]
    public void Read_RejectsAnAlteredManifest()
    {
        var altered = Encoding.UTF8.GetBytes(Manifest.Replace("9858b530", "00000000", StringComparison.Ordinal));

        Assert.Throws<InvalidDataException>(() => BasaltRelease.Read(altered, Signature));
    }

    [Theory]
    [InlineData("")]
    [InlineData("<html>Not Found</html>")]
    [InlineData("untrusted comment: x\n!!!\ntrusted comment: x\n!!!")]
    public void Read_RejectsANonSignature(string signature) =>
        Assert.Throws<InvalidDataException>(() => BasaltRelease.Read(Encoding.UTF8.GetBytes(Manifest), signature));

    /// <summary>The trusted comment is covered by the second signature.</summary>
    [Fact]
    public void Read_RejectsAnAlteredTrustedComment()
    {
        var altered = Signature.Replace("basalt v0.11.0", "basalt v0.12.0", StringComparison.Ordinal);

        Assert.Throws<InvalidDataException>(() => BasaltRelease.Read(Encoding.UTF8.GetBytes(Manifest), altered));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("not json")]
    [InlineData("""{"schema": 2}""")]
    [InlineData("""{"schema": 1, "version": "../../x", "tag": "v../../x", "assets": []}""")]
    [InlineData("""{"schema": 1, "version": "0.12.0", "tag": "v0.12.0", "assets": []}""")]
    public void Parse_RejectsWhatItCannotUse(string manifest) =>
        Assert.Throws<InvalidDataException>(() => BasaltRelease.Parse(Encoding.UTF8.GetBytes(manifest)));

    [Theory]
    [InlineData("0.10.2", true)]
    [InlineData("0.9.0", true)]
    [InlineData("0.11.0", false)]
    [InlineData("0.12.0", false)]
    public void Update_IsAvailableOnlyWhenNewer(string installed, bool expected)
    {
        var latest = BasaltRelease.Parse(Encoding.UTF8.GetBytes(Manifest));

        Assert.Equal(expected, new BasaltUpdate(Version.Parse(installed), latest).IsAvailable);
    }
}
