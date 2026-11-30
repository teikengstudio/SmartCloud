using System.Buffers;
using System.Buffers.Text;
using System.Reflection;
using System.Security.Cryptography;

namespace SmartCloud.Desktop;

internal static partial class DesktopUpdate
{
    internal enum PackageSignature { Verified, Missing, Invalid }

    // The caller has already validated the EOCD and bounded the stream length.
    private static PackageSignature CheckSignature(FileStream source, int commentLength, byte[] buffer, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ReadOnlySpan<byte> marker = "SmartCloud-Signature-v1:"u8;
        if (commentLength < marker.Length) return PackageSignature.Missing;

        long position = source.Position;
        try
        {
            long commentOffset = source.Length - commentLength;
            source.Position = commentOffset;
            Span<byte> prefix = stackalloc byte[marker.Length];
            source.ReadExactly(prefix);
            if (!prefix.SequenceEqual(marker)) return PackageSignature.Missing;

            string? pin = typeof(DesktopUpdate).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
                .FirstOrDefault(attribute => attribute.Key == "SmartCloudUpdatePublicKey")?.Value;
            if (string.IsNullOrEmpty(pin)) return PackageSignature.Invalid;

            using var rsa = RSA.Create();
            byte[] spki = Convert.FromBase64String(pin);
            rsa.ImportSubjectPublicKeyInfo(spki, out int bytesRead);
            if (bytesRead != spki.Length) return PackageSignature.Invalid;

            int signatureLength = (rsa.KeySize + 7) / 8;
            int encodedLength = Base64.GetMaxEncodedToUtf8Length(signatureLength);
            if (commentLength - marker.Length != encodedLength) return PackageSignature.Invalid;

            Span<byte> encoded = encodedLength <= 1024 ? stackalloc byte[encodedLength] : new byte[encodedLength];
            Span<byte> signature = signatureLength <= 1024 ? stackalloc byte[signatureLength] : new byte[signatureLength];
            source.ReadExactly(encoded);
            if (Base64.DecodeFromUtf8(encoded, signature, out _, out int written) != OperationStatus.Done ||
                written != signatureLength) return PackageSignature.Invalid;
            Span<byte> canonical = encodedLength <= buffer.Length ? buffer.AsSpan(0, encodedLength) : new byte[encodedLength];
            Base64.EncodeToUtf8(signature, canonical, out _, out _);
            if (!encoded.SequenceEqual(canonical)) return PackageSignature.Invalid;

            // Reconstruct the digest of the original empty-comment ZIP without altering the stream.
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            source.Position = 0;
            for (long remaining = commentOffset - 2; remaining > 0;)
            {
                ct.ThrowIfCancellationRequested();
                Span<byte> chunk = buffer.AsSpan(0, (int)Math.Min(remaining, buffer.Length));
                source.ReadExactly(chunk);
                hash.AppendData(chunk);
                remaining -= chunk.Length;
            }
            hash.AppendData("\0\0"u8);
            Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
            hash.GetHashAndReset(digest);
            ct.ThrowIfCancellationRequested();
            return rsa.VerifyHash(digest, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
                ? PackageSignature.Verified : PackageSignature.Invalid;
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            return PackageSignature.Invalid;
        }
        finally
        {
            source.Position = position;
        }
    }
}
