using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace ComfyTray;

/// <summary>
/// What a Basalt release says about itself, from the signed <c>release.json</c> attached to it.
/// See <c>docs/release-manifest.md</c> in the Basalt repository.
/// </summary>
/// <param name="Version">The release's version.</param>
/// <param name="ArchiveName">File name of the Windows x64 archive.</param>
/// <param name="ArchiveUrl">Where that archive is downloaded from.</param>
/// <param name="Size">The archive's size in bytes.</param>
/// <param name="Sha256">The archive's SHA-256, in hex.</param>
internal sealed record BasaltRelease(Version Version, string ArchiveName, Uri ArchiveUrl, long Size, string Sha256)
{
    /// <summary>The key Basalt's releases are signed with, published in its release-manifest.md.</summary>
    private const string PublicKey = "RWRhA2IaIZdjqpYwsI09d0kn79OedZqql6BE0BIpxuM49IRvLdET+a65";

    private const string ReleasesUrl = "https://github.com/jesdga95/basalt/releases";
    private const string Platform = "windows-x64";

    private const int KeyIdLength = 8;
    private const int SignatureLength = 64;

    public static Uri LatestManifestUrl { get; } = new($"{ReleasesUrl}/latest/download/release.json");

    public static Uri LatestSignatureUrl { get; } = new($"{ReleasesUrl}/latest/download/release.json.minisig");

    /// <summary>The folder the archive unpacks to, which is also where it is installed under <c>app</c>.</summary>
    public string FolderName => Path.GetFileNameWithoutExtension(ArchiveName);

    /// <summary>Reads a manifest, having first checked that Basalt's author signed it.</summary>
    /// <exception cref="InvalidDataException">The signature is wrong, or the manifest is not one we understand.</exception>
    public static BasaltRelease Read(byte[] manifest, string signature)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(signature);

        return IsSigned(manifest, signature)
            ? Parse(manifest)
            : throw new InvalidDataException("The Basalt release manifest is not signed with Basalt's key.");
    }

    /// <summary>
    /// Checks a minisign signature: Ed25519 over the BLAKE2b-512 hash of the file, plus a second
    /// signature that covers the first and the trusted comment.
    /// </summary>
    internal static bool IsSigned(byte[] content, string signature)
    {
        const string trustedPrefix = "trusted comment: ";

        var lines = signature.Split('\n').Select(line => line.TrimEnd('\r')).ToArray();
        if (lines.Length < 4 || !lines[2].StartsWith(trustedPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        byte[] signed;
        byte[] globalSignature;
        try
        {
            signed = Convert.FromBase64String(lines[1]);
            globalSignature = Convert.FromBase64String(lines[3]);
        }
        catch (FormatException)
        {
            return false;
        }

        // Each blob is a two-byte algorithm, the key's id, then the key or signature itself.
        // "ED" is the hashed form, the only one current minisign writes.
        var key = Convert.FromBase64String(PublicKey);
        if (signed.Length != 2 + KeyIdLength + SignatureLength ||
            globalSignature.Length != SignatureLength ||
            signed[0] != 'E' || signed[1] != 'D' ||
            !signed.AsSpan(2, KeyIdLength).SequenceEqual(key.AsSpan(2, KeyIdLength)))
        {
            return false;
        }

        var digest = new Blake2bDigest(512);
        digest.BlockUpdate(content, 0, content.Length);
        var hash = new byte[digest.GetDigestSize()];
        digest.DoFinal(hash, 0);

        var publicKey = new Ed25519PublicKeyParameters(key, 2 + KeyIdLength);
        var fileSignature = signed[(2 + KeyIdLength)..];
        byte[] commented = [.. fileSignature, .. Encoding.UTF8.GetBytes(lines[2][trustedPrefix.Length..])];
        return Verify(publicKey, hash, fileSignature) && Verify(publicKey, commented, globalSignature);
    }

    private static bool Verify(Ed25519PublicKeyParameters key, byte[] message, byte[] signature)
    {
        var verifier = new Ed25519Signer();
        verifier.Init(forSigning: false, key);
        verifier.BlockUpdate(message, 0, message.Length);
        return verifier.VerifySignature(signature);
    }

    /// <summary>Reads the manifest's contents, without checking who wrote it.</summary>
    internal static BasaltRelease Parse(byte[] manifest)
    {
        try
        {
            using var document = JsonDocument.Parse(manifest);
            var root = document.RootElement;
            if (root.GetProperty("schema").GetInt32() != 1)
            {
                throw new InvalidDataException(
                    "The Basalt release manifest is in a newer format than this version of ComfyUI Tray understands.");
            }

            var text = root.GetProperty("version").GetString();
            var tag = $"v{text}";
            var name = $"basalt-{tag}-{Platform}.zip";

            // The name becomes a path and a URL, so it is built from a version known to be only a
            // version, and the manifest has to agree with it.
            if (!Version.TryParse(text, out var version) || version.ToString() != text ||
                root.GetProperty("tag").GetString() != tag)
            {
                throw new InvalidDataException($"The Basalt release manifest has an unexpected version: {text}");
            }

            foreach (var asset in root.GetProperty("assets").EnumerateArray())
            {
                if (asset.GetProperty("platform").GetString() == Platform &&
                    asset.GetProperty("name").GetString() == name)
                {
                    return new BasaltRelease(
                        version,
                        name,
                        new Uri($"{ReleasesUrl}/download/{tag}/{name}"),
                        asset.GetProperty("size").GetInt64(),
                        asset.GetProperty("sha256").GetString() ?? string.Empty);
                }
            }

            throw new InvalidDataException($"Basalt {text} has no {Platform} archive.");
        }
        catch (Exception ex) when (
            ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new InvalidDataException("The Basalt release manifest could not be read.", ex);
        }
    }
}

/// <summary>The installed version of Basalt set against the latest release.</summary>
internal sealed record BasaltUpdate(Version Installed, BasaltRelease Latest)
{
    public bool IsAvailable => Latest.Version > Installed;
}
