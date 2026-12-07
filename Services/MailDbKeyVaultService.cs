using System;
using System.Buffers.Text;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using KerkenezMail.Models;

namespace KerkenezMail.Services
{
    /// <summary>
    /// Short-lived disposable lease holding decrypted 256-character key material in unmanaged-like byte arrays.
    /// Zeroes all key bytes immediately upon disposal so secrets are never cached in memory.
    /// </summary>
    public sealed class MailDbKeyLease : IDisposable
    {
        private readonly Dictionary<int, byte[]> _keys;
        private bool _disposed;

        public int ActiveKeyId { get; }
        public DateTime? LastRotatedUtc { get; }

        internal MailDbKeyLease(int activeKeyId, DateTime? lastRotatedUtc, Dictionary<int, byte[]> keys)
        {
            ActiveKeyId = activeKeyId;
            LastRotatedUtc = lastRotatedUtc;
            _keys = keys;
        }

        public bool HasKeys => !_disposed && _keys.Count > 0 && _keys.ContainsKey(ActiveKeyId);

        public IReadOnlyCollection<int> KeyIds => _keys.Keys;

        public ReadOnlySpan<byte> GetActiveKeyBytes()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(MailDbKeyLease));
            if (!_keys.TryGetValue(ActiveKeyId, out var keyBytes))
            {
                throw new InvalidOperationException($"Active key ID {ActiveKeyId} is missing from key lease.");
            }
            return keyBytes;
        }

        public bool TryGetKeyBytes(int keyId, out ReadOnlySpan<byte> keyBytes)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(MailDbKeyLease));
            if (_keys.TryGetValue(keyId, out var arr))
            {
                keyBytes = arr;
                return true;
            }
            keyBytes = ReadOnlySpan<byte>.Empty;
            return false;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            foreach (var arr in _keys.Values)
            {
                CryptographicOperations.ZeroMemory(arr);
            }
            _keys.Clear();
        }
    }

    /// <summary>
    /// Manages the rotating 256-character master secret vault stored in DPAPI-encrypted dbkey.dat.
    /// Safe across concurrent UI and Tray Daemon processes via a named Windows Mutex and atomic writes.
    /// </summary>
    public sealed class MailDbKeyVaultService
    {
        private static readonly byte[] VaultEntropy = Encoding.UTF8.GetBytes("KerkenezMail.SecureMailDbKey.v1");
        private const int RawRandomBytesFor256Chars = 192; // 192 * 4 / 3 = 256 ASCII URL-safe Base64 chars

        private readonly string _vaultFilePath;
        private readonly string _mutexName;

        public MailDbKeyVaultService(string? vaultFilePath = null)
        {
            _vaultFilePath = string.IsNullOrWhiteSpace(vaultFilePath)
                ? ConfigService.MailDbKeyFilePath
                : Path.GetFullPath(vaultFilePath);

            _mutexName = BuildMutexName(_vaultFilePath);
        }

        public string VaultFilePath => _vaultFilePath;

        private static string BuildMutexName(string fullPath)
        {
            byte[] pathBytes = Encoding.UTF8.GetBytes(fullPath.ToUpperInvariant());
            byte[] hash = SHA256.HashData(pathBytes);
            string hex = Convert.ToHexString(hash, 0, 8);
            return $@"Local\KerkenezMail_DbKeyVault_{hex}";
        }

        private T ExecuteWithVaultLock<T>(Func<T> action)
        {
            using var mutex = new Mutex(false, _mutexName);
            bool acquired = false;
            try
            {
                try
                {
                    acquired = mutex.WaitOne(TimeSpan.FromSeconds(10));
                }
                catch (AbandonedMutexException)
                {
                    acquired = true;
                }

                if (!acquired)
                {
                    throw new TimeoutException("Timed out waiting for mail database key vault mutex.");
                }

                return action();
            }
            finally
            {
                if (acquired)
                {
                    try { mutex.ReleaseMutex(); } catch { }
                }
            }
        }

        private void ExecuteWithVaultLock(Action action)
        {
            ExecuteWithVaultLock<object?>(() =>
            {
                action();
                return null;
            });
        }

        /// <summary>
        /// Generates an exact 256-character URL-safe Base64 secret (1,536 bits of CSPRNG entropy)
        /// directly into a UTF-8 byte array without creating a managed string.
        /// </summary>
        public static byte[] Generate256CharKeyUtf8()
        {
            byte[] randomBytes = new byte[RawRandomBytesFor256Chars];
            byte[] keyBytes = new byte[256];
            try
            {
                RandomNumberGenerator.Fill(randomBytes);
                Base64.EncodeToUtf8(randomBytes, keyBytes, out _, out int bytesWritten);
                if (bytesWritten != 256)
                {
                    throw new CryptographicException($"Expected 256-character encoded key, got {bytesWritten}.");
                }

                for (int i = 0; i < keyBytes.Length; i++)
                {
                    if (keyBytes[i] == (byte)'+') keyBytes[i] = (byte)'-';
                    else if (keyBytes[i] == (byte)'/') keyBytes[i] = (byte)'_';
                }

                return keyBytes;
            }
            catch
            {
                CryptographicOperations.ZeroMemory(keyBytes);
                throw;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(randomBytes);
            }
        }

        /// <summary>
        /// Pulls the key ring from dbkey.dat into a short-lived disposable lease.
        /// </summary>
        public MailDbKeyLease AcquireKeyLease(bool createIfMissing = true)
        {
            return ExecuteWithVaultLock(() =>
            {
                if (!File.Exists(_vaultFilePath))
                {
                    if (!createIfMissing)
                    {
                        return new MailDbKeyLease(0, null, new Dictionary<int, byte[]>());
                    }

                    DateTime now = DateTime.UtcNow;
                    byte[] initialKey = Generate256CharKeyUtf8();
                    var keys = new Dictionary<int, byte[]> { { 1, initialKey } };
                    var createdTimes = new Dictionary<int, DateTime> { { 1, now } };

                    try
                    {
                        SaveVaultInternal(1, now, keys, createdTimes);
                        return new MailDbKeyLease(1, now, keys);
                    }
                    catch
                    {
                        CryptographicOperations.ZeroMemory(initialKey);
                        throw;
                    }
                }

                var (activeKeyId, lastRotatedUtc, keysLoaded, _) = LoadVaultInternal();
                if (keysLoaded.Count == 0 || !keysLoaded.ContainsKey(activeKeyId))
                {
                    foreach (var arr in keysLoaded.Values) CryptographicOperations.ZeroMemory(arr);

                    if (!createIfMissing)
                    {
                        return new MailDbKeyLease(0, null, new Dictionary<int, byte[]>());
                    }

                    DateTime now = DateTime.UtcNow;
                    byte[] recoveryKey = Generate256CharKeyUtf8();
                    var keys = new Dictionary<int, byte[]> { { 1, recoveryKey } };
                    var createdTimes = new Dictionary<int, DateTime> { { 1, now } };
                    SaveVaultInternal(1, now, keys, createdTimes);
                    return new MailDbKeyLease(1, now, keys);
                }

                return new MailDbKeyLease(activeKeyId, lastRotatedUtc, keysLoaded);
            });
        }

        /// <summary>
        /// Reads vault metadata without retaining any secret key material.
        /// </summary>
        public MailDbKeyVaultMetadata GetMetadataOnly()
        {
            return ExecuteWithVaultLock(() =>
            {
                if (!File.Exists(_vaultFilePath))
                {
                    return new MailDbKeyVaultMetadata
                    {
                        Exists = false,
                        ActiveKeyId = 0,
                        KeyCount = 0,
                        LastRotatedUtc = null
                    };
                }

                byte[] encryptedBytes = ReadAllBytesWithRetry(_vaultFilePath);
                byte[]? plainBytes = null;
                try
                {
                    plainBytes = ProtectedData.Unprotect(encryptedBytes, VaultEntropy, DataProtectionScope.CurrentUser);
                    var reader = new Utf8JsonReader(plainBytes);

                    int activeKeyId = 0;
                    DateTime? lastRotatedUtc = null;
                    int keyCount = 0;
                    bool inKeysArray = false;
                    int arrayDepth = 0;

                    while (reader.Read())
                    {
                        if (reader.TokenType == JsonTokenType.PropertyName)
                        {
                            if (!inKeysArray)
                            {
                                if (reader.ValueTextEquals("activeKeyId"u8))
                                {
                                    reader.Read();
                                    if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int id))
                                        activeKeyId = id;
                                }
                                else if (reader.ValueTextEquals("lastRotatedUtc"u8))
                                {
                                    reader.Read();
                                    if (reader.TokenType == JsonTokenType.String && reader.TryGetDateTime(out DateTime dt))
                                        lastRotatedUtc = DateTime.SpecifyKind(dt, DateTimeKind.Utc);
                                }
                                else if (reader.ValueTextEquals("keys"u8))
                                {
                                    reader.Read();
                                    if (reader.TokenType == JsonTokenType.StartArray)
                                    {
                                        inKeysArray = true;
                                        arrayDepth = reader.CurrentDepth;
                                    }
                                }
                            }
                        }
                        else if (inKeysArray)
                        {
                            if (reader.TokenType == JsonTokenType.StartObject && reader.CurrentDepth == arrayDepth + 1)
                            {
                                keyCount++;
                            }
                            else if (reader.TokenType == JsonTokenType.EndArray && reader.CurrentDepth == arrayDepth)
                            {
                                inKeysArray = false;
                            }
                        }
                    }

                    return new MailDbKeyVaultMetadata
                    {
                        Exists = true,
                        ActiveKeyId = activeKeyId,
                        KeyCount = keyCount,
                        LastRotatedUtc = lastRotatedUtc
                    };
                }
                catch
                {
                    return new MailDbKeyVaultMetadata
                    {
                        Exists = true,
                        ActiveKeyId = 0,
                        KeyCount = 0,
                        LastRotatedUtc = null
                    };
                }
                finally
                {
                    if (plainBytes != null)
                    {
                        CryptographicOperations.ZeroMemory(plainBytes);
                    }
                }
            });
        }

        public bool IsRotationDue(int rotationDays)
        {
            var meta = GetMetadataOnly();
            if (!meta.Exists) return false;
            if (meta.KeyCount > 1) return true; // Resume incomplete rotation
            if (rotationDays <= 0) return false;
            if (!meta.LastRotatedUtc.HasValue) return true;
            return (DateTime.UtcNow - meta.LastRotatedUtc.Value).TotalDays >= rotationDays;
        }

        /// <summary>
        /// Appends a new 256-character key and marks it active while retaining prior keys for crash-safe re-encryption.
        /// </summary>
        public int BeginKeyRotation()
        {
            return ExecuteWithVaultLock(() =>
            {
                if (!File.Exists(_vaultFilePath))
                {
                    DateTime now = DateTime.UtcNow;
                    byte[] initialKey = Generate256CharKeyUtf8();
                    var keys = new Dictionary<int, byte[]> { { 1, initialKey } };
                    var createdTimes = new Dictionary<int, DateTime> { { 1, now } };
                    try
                    {
                        SaveVaultInternal(1, now, keys, createdTimes);
                        return 1;
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(initialKey);
                    }
                }

                var (activeKeyId, _, keysLoaded, createdTimesLoaded) = LoadVaultInternal();
                try
                {
                    int newKeyId = keysLoaded.Count > 0 ? keysLoaded.Keys.Max() + 1 : 1;
                    DateTime now = DateTime.UtcNow;
                    byte[] newKey = Generate256CharKeyUtf8();
                    keysLoaded[newKeyId] = newKey;
                    createdTimesLoaded[newKeyId] = now;

                    SaveVaultInternal(newKeyId, now, keysLoaded, createdTimesLoaded);
                    return newKeyId;
                }
                finally
                {
                    foreach (var arr in keysLoaded.Values)
                    {
                        CryptographicOperations.ZeroMemory(arr);
                    }
                }
            });
        }

        /// <summary>
        /// Retires all old keys once every row in the database has been re-encrypted with activeKeyId.
        /// </summary>
        public void RetireKeysExcept(int activeKeyId)
        {
            ExecuteWithVaultLock(() =>
            {
                if (!File.Exists(_vaultFilePath)) return;

                var (loadedActiveKeyId, lastRotatedUtc, keysLoaded, createdTimesLoaded) = LoadVaultInternal();
                try
                {
                    if (loadedActiveKeyId != activeKeyId || !keysLoaded.ContainsKey(activeKeyId)) return;

                    var toRemove = keysLoaded.Keys.Where(k => k < activeKeyId).ToList();
                    if (toRemove.Count == 0) return;

                    foreach (int oldId in toRemove)
                    {
                        if (keysLoaded.TryGetValue(oldId, out var oldBytes))
                        {
                            CryptographicOperations.ZeroMemory(oldBytes);
                            keysLoaded.Remove(oldId);
                        }
                        createdTimesLoaded.Remove(oldId);
                    }

                    SaveVaultInternal(activeKeyId, lastRotatedUtc ?? DateTime.UtcNow, keysLoaded, createdTimesLoaded);
                }
                finally
                {
                    foreach (var arr in keysLoaded.Values)
                    {
                        CryptographicOperations.ZeroMemory(arr);
                    }
                }
            });
        }

        public void ResetVault()
        {
            ExecuteWithVaultLock(() =>
            {
                if (File.Exists(_vaultFilePath))
                {
                    File.Delete(_vaultFilePath);
                }
                string tmpFile = _vaultFilePath + ".tmp";
                if (File.Exists(tmpFile))
                {
                    try { File.Delete(tmpFile); } catch { }
                }
            });
        }

        private (int ActiveKeyId, DateTime? LastRotatedUtc, Dictionary<int, byte[]> Keys, Dictionary<int, DateTime> CreatedTimes) LoadVaultInternal()
        {
            byte[] encryptedBytes = ReadAllBytesWithRetry(_vaultFilePath);
            byte[]? plainBytes = null;
            var keys = new Dictionary<int, byte[]>();
            var createdTimes = new Dictionary<int, DateTime>();

            try
            {
                plainBytes = ProtectedData.Unprotect(encryptedBytes, VaultEntropy, DataProtectionScope.CurrentUser);
                var reader = new Utf8JsonReader(plainBytes);

                int activeKeyId = 0;
                DateTime? lastRotatedUtc = null;
                bool inKeysArray = false;
                int arrayDepth = 0;

                int currentEntryId = 0;
                byte[]? currentEntrySecret = null;
                DateTime? currentEntryCreated = null;

                while (reader.Read())
                {
                    if (!inKeysArray)
                    {
                        if (reader.TokenType == JsonTokenType.PropertyName)
                        {
                            if (reader.ValueTextEquals("activeKeyId"u8))
                            {
                                reader.Read();
                                if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int id))
                                    activeKeyId = id;
                            }
                            else if (reader.ValueTextEquals("lastRotatedUtc"u8))
                            {
                                reader.Read();
                                if (reader.TokenType == JsonTokenType.String && reader.TryGetDateTime(out DateTime dt))
                                    lastRotatedUtc = DateTime.SpecifyKind(dt, DateTimeKind.Utc);
                            }
                            else if (reader.ValueTextEquals("keys"u8))
                            {
                                reader.Read();
                                if (reader.TokenType == JsonTokenType.StartArray)
                                {
                                    inKeysArray = true;
                                    arrayDepth = reader.CurrentDepth;
                                }
                            }
                        }
                    }
                    else
                    {
                        if (reader.TokenType == JsonTokenType.StartObject && reader.CurrentDepth == arrayDepth + 1)
                        {
                            currentEntryId = 0;
                            currentEntrySecret = null;
                            currentEntryCreated = null;
                        }
                        else if (reader.TokenType == JsonTokenType.PropertyName && reader.CurrentDepth == arrayDepth + 2)
                        {
                            if (reader.ValueTextEquals("id"u8))
                            {
                                reader.Read();
                                if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int id))
                                    currentEntryId = id;
                            }
                            else if (reader.ValueTextEquals("secret"u8))
                            {
                                reader.Read();
                                if (reader.TokenType == JsonTokenType.String)
                                {
                                    int maxLen = reader.HasValueSequence ? (int)reader.ValueSequence.Length : reader.ValueSpan.Length;
                                    byte[] buf = new byte[maxLen];
                                    int written = reader.CopyString(buf);
                                    if (written == maxLen)
                                    {
                                        currentEntrySecret = buf;
                                    }
                                    else
                                    {
                                        byte[] exact = new byte[written];
                                        Buffer.BlockCopy(buf, 0, exact, 0, written);
                                        CryptographicOperations.ZeroMemory(buf);
                                        currentEntrySecret = exact;
                                    }
                                }
                            }
                            else if (reader.ValueTextEquals("createdUtc"u8))
                            {
                                reader.Read();
                                if (reader.TokenType == JsonTokenType.String && reader.TryGetDateTime(out DateTime dt))
                                    currentEntryCreated = DateTime.SpecifyKind(dt, DateTimeKind.Utc);
                            }
                        }
                        else if (reader.TokenType == JsonTokenType.EndObject && reader.CurrentDepth == arrayDepth + 1)
                        {
                            if (currentEntryId > 0 && currentEntrySecret != null && currentEntrySecret.Length > 0)
                            {
                                if (keys.TryGetValue(currentEntryId, out var prev))
                                {
                                    CryptographicOperations.ZeroMemory(prev);
                                }
                                keys[currentEntryId] = currentEntrySecret;
                                createdTimes[currentEntryId] = currentEntryCreated ?? DateTime.UtcNow;
                                currentEntrySecret = null;
                            }
                            else if (currentEntrySecret != null)
                            {
                                CryptographicOperations.ZeroMemory(currentEntrySecret);
                                currentEntrySecret = null;
                            }
                        }
                        else if (reader.TokenType == JsonTokenType.EndArray && reader.CurrentDepth == arrayDepth)
                        {
                            inKeysArray = false;
                        }
                    }
                }

                if (currentEntrySecret != null)
                {
                    CryptographicOperations.ZeroMemory(currentEntrySecret);
                }

                return (activeKeyId, lastRotatedUtc, keys, createdTimes);
            }
            catch
            {
                foreach (var arr in keys.Values) CryptographicOperations.ZeroMemory(arr);
                keys.Clear();
                createdTimes.Clear();
                return (0, null, keys, createdTimes);
            }
            finally
            {
                if (plainBytes != null)
                {
                    CryptographicOperations.ZeroMemory(plainBytes);
                }
            }
        }

        private void SaveVaultInternal(
            int activeKeyId,
            DateTime lastRotatedUtc,
            Dictionary<int, byte[]> keys,
            Dictionary<int, DateTime> createdTimes)
        {
            string? dir = Path.GetDirectoryName(_vaultFilePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            using var ms = new MemoryStream(1024);
            try
            {
                using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = false }))
                {
                    writer.WriteStartObject();
                    writer.WriteNumber("version"u8, 1);
                    writer.WriteNumber("activeKeyId"u8, activeKeyId);
                    writer.WriteString("lastRotatedUtc"u8, lastRotatedUtc.ToUniversalTime().ToString("O"));
                    writer.WriteStartArray("keys"u8);

                    foreach (var kvp in keys.OrderBy(k => k.Key))
                    {
                        writer.WriteStartObject();
                        writer.WriteNumber("id"u8, kvp.Key);
                        writer.WriteString("secret"u8, kvp.Value);
                        DateTime created = createdTimes.TryGetValue(kvp.Key, out var dt) ? dt : lastRotatedUtc;
                        writer.WriteString("createdUtc"u8, created.ToUniversalTime().ToString("O"));
                        writer.WriteEndObject();
                    }

                    writer.WriteEndArray();
                    writer.WriteEndObject();
                }

                byte[] plainSpan = ms.ToArray();
                byte[] cipherBytes;
                try
                {
                    cipherBytes = ProtectedData.Protect(plainSpan, VaultEntropy, DataProtectionScope.CurrentUser);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(plainSpan);
                }

                string tempFile = _vaultFilePath + ".tmp";
                File.WriteAllBytes(tempFile, cipherBytes);
                File.Move(tempFile, _vaultFilePath, overwrite: true);
            }
            finally
            {
                if (ms.TryGetBuffer(out var seg) && seg.Array != null)
                {
                    CryptographicOperations.ZeroMemory(seg.Array);
                }
            }
        }

        private static byte[] ReadAllBytesWithRetry(string path)
        {
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    byte[] data = new byte[fs.Length];
                    int read = 0;
                    while (read < data.Length)
                    {
                        int n = fs.Read(data, read, data.Length - read);
                        if (n == 0) break;
                        read += n;
                    }
                    return data;
                }
                catch (IOException) when (attempt < 4)
                {
                    Thread.Sleep(25 * (attempt + 1));
                }
            }

            return File.ReadAllBytes(path);
        }
    }
}
