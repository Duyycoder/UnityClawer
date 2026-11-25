using System.IO.Compression;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace UnityClawer.Core.Detection;

public sealed record SigningCertificate(string Subject, string Sha256);

public sealed record ApkSignature
{
    public bool V1 { get; init; }
    public bool V2 { get; init; }
    public bool V3 { get; init; }
    public List<SigningCertificate> Certificates { get; init; } = [];
    public List<string> Problems { get; init; } = [];
}

/// <summary>
/// Reads which APK signature schemes are present and the certificates they name.
/// </summary>
/// <remarks>
/// Facts only, never verification: the digests are not checked, so this says who claims to
/// have signed the package, not that the claim holds. v2 and v3 live in the APK Signing Block
/// just before the ZIP central directory; their certificates are read from there. A v1-only
/// package reports the scheme without certificates, which would need a PKCS#7 parser.
/// The input is untrusted, so every length is bounds-checked against what was read.
/// </remarks>
public static class ApkSignatureFacts
{
    private const uint V2BlockId = 0x7109871a;
    private const uint V3BlockId = 0xf05368c0;
    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("APK Sig Block 42");
    private const int MaxBlockBytes = 64 * 1024 * 1024;

    public static ApkSignature Read(string apkPath)
    {
        List<string> problems = [];
        bool v1 = false;
        try
        {
            using ZipArchive zip = ZipFile.OpenRead(apkPath);
            v1 = zip.Entries.Any(entry => entry.FullName.StartsWith("META-INF/", StringComparison.OrdinalIgnoreCase)
                && (entry.FullName.EndsWith(".RSA", StringComparison.OrdinalIgnoreCase)
                    || entry.FullName.EndsWith(".DSA", StringComparison.OrdinalIgnoreCase)
                    || entry.FullName.EndsWith(".EC", StringComparison.OrdinalIgnoreCase)));
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            problems.Add($"not a readable ZIP: {exception.Message}");
        }

        Dictionary<uint, byte[]> pairs = [];
        try
        {
            pairs = ReadSigningBlock(apkPath);
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or ArgumentException
            or UnauthorizedAccessException)
        {
            problems.Add($"signing block unreadable: {exception.Message}");
        }

        Dictionary<string, SigningCertificate> certificates = new(StringComparer.Ordinal);
        foreach (uint id in new[] { V3BlockId, V2BlockId })
        {
            if (!pairs.TryGetValue(id, out byte[]? value))
            {
                continue;
            }

            try
            {
                foreach (byte[] der in ReadCertificates(value))
                {
                    string sha = Convert.ToHexString(SHA256.HashData(der));
                    using X509Certificate2 certificate = X509CertificateLoader.LoadCertificate(der);
                    certificates.TryAdd(sha, new SigningCertificate(certificate.Subject, sha));
                }
            }
            catch (Exception exception) when (exception is InvalidDataException or CryptographicException)
            {
                problems.Add($"scheme 0x{id:x8} certificates unreadable: {exception.Message}");
            }
        }

        return new ApkSignature
        {
            V1 = v1,
            V2 = pairs.ContainsKey(V2BlockId),
            V3 = pairs.ContainsKey(V3BlockId),
            Certificates = [.. certificates.Values],
            Problems = problems,
        };
    }

    /// <summary>The id → value pairs of the APK Signing Block, or none if there is no block.</summary>
    private static Dictionary<uint, byte[]> ReadSigningBlock(string apkPath)
    {
        using FileStream stream = File.OpenRead(apkPath);
        long centralDirectory = FindCentralDirectoryOffset(stream);
        if (centralDirectory < 32)
        {
            return [];
        }

        byte[] footer = ReadAt(stream, centralDirectory - 24, 24);
        if (!footer.AsSpan(8).SequenceEqual(Magic))
        {
            return [];
        }

        long size = BitConverter.ToInt64(footer, 0);
        if (size < 24 || size > MaxBlockBytes || size + 8 > centralDirectory)
        {
            throw new InvalidDataException("signing block size is out of range");
        }

        // The block is: size, pairs..., size, magic. Pairs sit between the two sizes.
        byte[] block = ReadAt(stream, centralDirectory - size - 8, (int)(size - 16));
        Dictionary<uint, byte[]> pairs = [];
        int offset = 8;
        while (offset + 12 <= block.Length)
        {
            long length = BitConverter.ToInt64(block, offset);
            if (length < 4 || length > block.Length - offset - 8)
            {
                throw new InvalidDataException("signing block pair length is out of range");
            }

            uint id = BitConverter.ToUInt32(block, offset + 8);
            pairs.TryAdd(id, block.AsSpan(offset + 12, (int)length - 4).ToArray());
            offset += 8 + (int)length;
        }

        return pairs;
    }

    /// <summary>
    /// Certificates from a v2/v3 value: signers → signer → signed data → (digests, certificates).
    /// Both schemes put signed data first in each signer, which is all that is read.
    /// </summary>
    private static IEnumerable<byte[]> ReadCertificates(byte[] value)
    {
        foreach (ReadOnlyMemory<byte> signer in Sequence(Prefixed(value, 0)))
        {
            ReadOnlyMemory<byte> signedData = Prefixed(signer, 0);
            ReadOnlyMemory<byte> digests = Prefixed(signedData, 0);
            ReadOnlyMemory<byte> certificates = Prefixed(signedData, 4 + digests.Length);
            foreach (ReadOnlyMemory<byte> certificate in Sequence(certificates))
            {
                yield return certificate.ToArray();
            }
        }
    }

    private static List<ReadOnlyMemory<byte>> Sequence(ReadOnlyMemory<byte> data)
    {
        List<ReadOnlyMemory<byte>> items = [];
        for (int offset = 0; offset < data.Length;)
        {
            ReadOnlyMemory<byte> item = Prefixed(data, offset);
            items.Add(item);
            offset += 4 + item.Length;
        }

        return items;
    }

    private static ReadOnlyMemory<byte> Prefixed(ReadOnlyMemory<byte> data, int offset)
    {
        if (offset < 0 || offset + 4 > data.Length)
        {
            throw new InvalidDataException("length prefix runs past its container");
        }

        uint length = BitConverter.ToUInt32(data.Span.Slice(offset, 4));
        if (length > data.Length - offset - 4)
        {
            throw new InvalidDataException("length-prefixed value runs past its container");
        }

        return data.Slice(offset + 4, (int)length);
    }

    private static long FindCentralDirectoryOffset(FileStream stream)
    {
        // End-of-central-directory record: 22 bytes plus a comment of up to 64 KB.
        int tail = (int)Math.Min(stream.Length, 22 + 65535);
        byte[] buffer = ReadAt(stream, stream.Length - tail, tail);
        for (int index = buffer.Length - 22; index >= 0; index--)
        {
            if (buffer[index] == 0x50 && buffer[index + 1] == 0x4b && buffer[index + 2] == 0x05 && buffer[index + 3] == 0x06)
            {
                return BitConverter.ToUInt32(buffer, index + 16);
            }
        }

        return -1;
    }

    private static byte[] ReadAt(FileStream stream, long position, int count)
    {
        if (position < 0 || count < 0 || position + count > stream.Length)
        {
            throw new InvalidDataException("read outside the file");
        }

        byte[] buffer = new byte[count];
        stream.Position = position;
        stream.ReadExactly(buffer);
        return buffer;
    }
}
