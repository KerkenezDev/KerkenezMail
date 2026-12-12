using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using KerkenezMail.Models;

namespace KerkenezMail.Services
{
    /// <summary>
    /// DPAPI-protected storage for kmail agent permissions and policies.
    /// Written exclusively by the desktop KerkenezMail UI and read-only for kmail.
    /// </summary>
    public sealed class AgentSettingsService
    {
        private static readonly byte[] PolicyEntropy = Encoding.UTF8.GetBytes("KerkenezMail.AgentPolicy.v1");

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            WriteIndented = false,
            PropertyNameCaseInsensitive = true
        };

        private readonly string _policyFilePath;

        public AgentSettingsService(string? policyFilePath = null)
        {
            _policyFilePath = string.IsNullOrWhiteSpace(policyFilePath)
                ? ConfigService.AgentPolicyFilePath
                : Path.GetFullPath(policyFilePath);
        }

        public string PolicyFilePath => _policyFilePath;

        public AgentSettings Load()
        {
            try
            {
                if (!File.Exists(_policyFilePath))
                {
                    return AgentSettings.CreateDefault();
                }

                byte[] cipherBytes = File.ReadAllBytes(_policyFilePath);
                if (cipherBytes.Length == 0)
                {
                    return AgentSettings.CreateDefault();
                }

                byte[] plainBytes = ProtectedData.Unprotect(cipherBytes, PolicyEntropy, DataProtectionScope.CurrentUser);
                try
                {
                    var settings = JsonSerializer.Deserialize<AgentSettings>(plainBytes, JsonOptions);
                    return Heal(settings);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(plainBytes);
                }
            }
            catch
            {
                return AgentSettings.CreateDefault();
            }
        }

        public bool Save(AgentSettings settings)
        {
            if (settings == null) throw new ArgumentNullException(nameof(settings));

            try
            {
                var normalized = Heal(settings);
                string? dir = Path.GetDirectoryName(_policyFilePath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                byte[] plainBytes = JsonSerializer.SerializeToUtf8Bytes(normalized, JsonOptions);
                byte[] cipherBytes;
                try
                {
                    cipherBytes = ProtectedData.Protect(plainBytes, PolicyEntropy, DataProtectionScope.CurrentUser);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(plainBytes);
                }

                string tempFile = _policyFilePath + ".tmp";
                File.WriteAllBytes(tempFile, cipherBytes);
                File.Move(tempFile, _policyFilePath, overwrite: true);
                return true;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[AgentSettingsService] Save failed: {ex.Message}");
                return false;
            }
        }

        private static AgentSettings Heal(AgentSettings? s)
        {
            s ??= AgentSettings.CreateDefault();
            s.InstalledKmailVersion ??= string.Empty;

            var normalizedPerms = new Dictionary<string, AgentAccountPermission>(StringComparer.OrdinalIgnoreCase);
            if (s.AccountPermissions != null)
            {
                foreach (var kv in s.AccountPermissions)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value != null)
                    {
                        normalizedPerms[kv.Key] = new AgentAccountPermission
                        {
                            AllowReadAndDraft = kv.Value.AllowReadAndDraft,
                            AllowSend = kv.Value.AllowSend
                        };
                    }
                }
            }
            s.AccountPermissions = normalizedPerms;

            s.MaxIncomingAttachmentSizeMb = Math.Clamp(s.MaxIncomingAttachmentSizeMb, 1, 100);
            s.MaxSendsPerHour = Math.Clamp(s.MaxSendsPerHour, 1, 200);
            s.MaxRecipientsPerEmail = Math.Clamp(s.MaxRecipientsPerEmail, 1, 50);
            s.TrustedRecipientAllowlist ??= new List<string>();
            s.AllowedOutboundAttachmentFolders ??= new List<string>();
            return s;
        }
    }
}
