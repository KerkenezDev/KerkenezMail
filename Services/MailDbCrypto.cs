using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using KerkenezMail.Models;

namespace KerkenezMail.Services
{
    /// <summary>
    /// Authenticated AES-256-GCM encryption and optional GZip compression for mail database payloads.
    /// Each encrypted blob binds to its owning (accountId, folder, uid, blobKind) via AAD to prevent row swapping.
    /// </summary>
    public static class MailDbCrypto
    {
        public const byte FormatVersion = 1;
        public const int SaltSize = 16;
        public const int NonceSize = 12;
        public const int TagSize = 16;
        public const int HeaderSize = 1 + 4 + SaltSize + NonceSize + TagSize; // 49 bytes

        private const byte CompressionNone = 0x00;
        private const byte CompressionGZip = 0x01;

        private static readonly byte[] HkdfInfo = Encoding.UTF8.GetBytes("KerkenezMail.MailDb.Aes256Gcm.v1");

        public static string BuildAad(string accountId, MailFolderType folder, uint uid, string blobKind)
        {
            return $"{accountId}|{(int)folder}|{uid}|{blobKind}";
        }

        public static byte[] Encrypt(
            ReadOnlySpan<byte> plaintextUtf8,
            MailDbKeyLease lease,
            string aadContext,
            bool compress = false)
        {
            if (lease == null) throw new ArgumentNullException(nameof(lease));
            if (!lease.HasKeys) throw new InvalidOperationException("No active key available in MailDbKeyLease.");

            byte[]? framedPlaintext = null;
            byte[]? compressedData = null;
            Span<byte> aesKey = stackalloc byte[32];

            try
            {
                bool useGzip = false;
                if (compress && plaintextUtf8.Length > 64)
                {
                    compressedData = CompressGZip(plaintextUtf8);
                    if (compressedData.Length < plaintextUtf8.Length)
                    {
                        useGzip = true;
                    }
                }

                int payloadLen = useGzip ? compressedData!.Length : plaintextUtf8.Length;
                framedPlaintext = new byte[1 + payloadLen];
                if (useGzip)
                {
                    framedPlaintext[0] = CompressionGZip;
                    Buffer.BlockCopy(compressedData!, 0, framedPlaintext, 1, payloadLen);
                }
                else
                {
                    framedPlaintext[0] = CompressionNone;
                    plaintextUtf8.CopyTo(framedPlaintext.AsSpan(1));
                }

                byte[] output = new byte[HeaderSize + framedPlaintext.Length];
                output[0] = FormatVersion;
                BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(1, 4), lease.ActiveKeyId);

                Span<byte> salt = output.AsSpan(5, SaltSize);
                Span<byte> nonce = output.AsSpan(5 + SaltSize, NonceSize);
                Span<byte> tag = output.AsSpan(5 + SaltSize + NonceSize, TagSize);
                Span<byte> ciphertext = output.AsSpan(HeaderSize);

                RandomNumberGenerator.Fill(salt);
                RandomNumberGenerator.Fill(nonce);

                HKDF.DeriveKey(HashAlgorithmName.SHA256, lease.GetActiveKeyBytes(), aesKey, salt, HkdfInfo);

                byte[] aadBytes = Encoding.UTF8.GetBytes(aadContext);
                using var aes = new AesGcm(aesKey, TagSize);
                aes.Encrypt(nonce, framedPlaintext, ciphertext, tag, aadBytes);

                return output;
            }
            finally
            {
                aesKey.Clear();
                if (framedPlaintext != null) CryptographicOperations.ZeroMemory(framedPlaintext);
                if (compressedData != null) CryptographicOperations.ZeroMemory(compressedData);
            }
        }

        public static bool TryDecrypt(
            ReadOnlySpan<byte> blob,
            MailDbKeyLease lease,
            string aadContext,
            out byte[] plaintextUtf8,
            out int usedKeyId)
        {
            plaintextUtf8 = Array.Empty<byte>();
            usedKeyId = 0;

            if (lease == null || blob.Length < HeaderSize + 1)
            {
                return false;
            }

            if (blob[0] != FormatVersion)
            {
                return false;
            }

            usedKeyId = BinaryPrimitives.ReadInt32LittleEndian(blob.Slice(1, 4));
            if (!lease.TryGetKeyBytes(usedKeyId, out ReadOnlySpan<byte> masterKeyBytes))
            {
                return false;
            }

            ReadOnlySpan<byte> salt = blob.Slice(5, SaltSize);
            ReadOnlySpan<byte> nonce = blob.Slice(5 + SaltSize, NonceSize);
            ReadOnlySpan<byte> tag = blob.Slice(5 + SaltSize + NonceSize, TagSize);
            ReadOnlySpan<byte> ciphertext = blob.Slice(HeaderSize);

            Span<byte> aesKey = stackalloc byte[32];
            byte[] decryptedFrame = new byte[ciphertext.Length];

            try
            {
                HKDF.DeriveKey(HashAlgorithmName.SHA256, masterKeyBytes, aesKey, salt, HkdfInfo);

                byte[] aadBytes = Encoding.UTF8.GetBytes(aadContext);
                using var aes = new AesGcm(aesKey, TagSize);
                aes.Decrypt(nonce, ciphertext, tag, decryptedFrame, aadBytes);

                byte compFlag = decryptedFrame[0];
                ReadOnlySpan<byte> innerPayload = decryptedFrame.AsSpan(1);

                if (compFlag == CompressionNone)
                {
                    plaintextUtf8 = innerPayload.ToArray();
                    return true;
                }
                else if (compFlag == CompressionGZip)
                {
                    plaintextUtf8 = DecompressGZip(innerPayload);
                    return true;
                }

                return false;
            }
            catch
            {
                plaintextUtf8 = Array.Empty<byte>();
                return false;
            }
            finally
            {
                aesKey.Clear();
                CryptographicOperations.ZeroMemory(decryptedFrame);
            }
        }

        private static byte[] CompressGZip(ReadOnlySpan<byte> input)
        {
            using var ms = new MemoryStream();
            using (var gzip = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            {
                gzip.Write(input);
            }
            return ms.ToArray();
        }

        private static byte[] DecompressGZip(ReadOnlySpan<byte> compressed)
        {
            using var inputMs = new MemoryStream(compressed.ToArray());
            using var gzip = new GZipStream(inputMs, CompressionMode.Decompress);
            using var outputMs = new MemoryStream();
            try
            {
                gzip.CopyTo(outputMs);
                return outputMs.ToArray();
            }
            finally
            {
                if (inputMs.TryGetBuffer(out var inSeg) && inSeg.Array != null)
                    CryptographicOperations.ZeroMemory(inSeg.Array);
            }
        }
    }
}
