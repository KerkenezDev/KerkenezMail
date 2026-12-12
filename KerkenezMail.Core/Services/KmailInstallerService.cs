using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using KerkenezMail.Models;

namespace KerkenezMail.Services
{
    public sealed class KmailInstallInfo
    {
        public bool IsEnabled { get; init; }
        public bool IsBinaryPresent { get; init; }
        public string InstalledVersion { get; init; } = string.Empty;
        public string AppVersion { get; init; } = string.Empty;
        public bool NeedsUpdate { get; init; }
        public bool IsOnUserPath { get; init; }
        public bool IsUpdatePendingLocked { get; init; }
        public string BinaryPath { get; init; } = ConfigService.KmailExePath;
    }

    public sealed class KmailInstallResult
    {
        public bool Success { get; init; }
        public bool UpdatePendingLocked { get; init; }
        public string Message { get; init; } = string.Empty;
    }

    public static class KmailInstallerService
    {
        public const string ReleaseDownloadBaseUrl = "https://github.com/KerkenezDev/KerkenezMail/releases/download";
        public const string CliExeFileName = "kmail.exe";
        public const string CliSha256FileName = "kmail.exe.sha256";

        private static bool _lastUpdateLocked;
        private static readonly HttpClient SharedHttpClient = CreateHttpClient();

        private const int HWND_BROADCAST = 0xffff;
        private const uint WM_SETTINGCHANGE = 0x001A;
        private const uint SMTO_ABORTIFHUNG = 0x0002;

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern IntPtr SendMessageTimeout(
            IntPtr hWnd,
            uint Msg,
            UIntPtr wParam,
            string lParam,
            uint fuFlags,
            uint uTimeout,
            out UIntPtr lpdwResult);

        private static HttpClient CreateHttpClient()
        {
            var handler = new HttpClientHandler
            {
                AllowAutoRedirect = true,
                MaxAutomaticRedirections = 5
            };
            var client = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(60)
            };
            client.DefaultRequestHeaders.UserAgent.Clear();
            client.DefaultRequestHeaders.UserAgent.Add(
                new ProductInfoHeaderValue("KerkenezMail", NormalizeVersion(ConfigService.GetCurrentVersion())));
            return client;
        }

        public static string BuildReleaseAssetUrl(string version, string assetFileName)
        {
            string norm = NormalizeVersion(version);
            if (string.IsNullOrWhiteSpace(norm))
            {
                norm = "1.0.0";
            }
            return $"{ReleaseDownloadBaseUrl}/v{norm}/{assetFileName}";
        }

        public static KmailInstallInfo GetStatus(AgentSettings? settings = null)
        {
            settings ??= new AgentSettingsService().Load();
            string binPath = ConfigService.KmailExePath;
            bool exists = File.Exists(binPath);
            string appVer = ConfigService.GetCurrentVersion();
            string installedVer = exists ? ReadBinaryVersion(binPath, settings.InstalledKmailVersion) : string.Empty;
            bool needsUpdate = !exists ||
                !string.Equals(NormalizeVersion(installedVer), NormalizeVersion(appVer), StringComparison.OrdinalIgnoreCase);

            return new KmailInstallInfo
            {
                IsEnabled = settings.KmailEnabled,
                IsBinaryPresent = exists,
                InstalledVersion = installedVer,
                AppVersion = appVer,
                NeedsUpdate = needsUpdate,
                IsOnUserPath = IsBinFolderOnUserPath(),
                IsUpdatePendingLocked = _lastUpdateLocked,
                BinaryPath = binPath
            };
        }

        /// <summary>
        /// Parses a SHA-256 checksum manifest (e.g. "&lt;hex&gt;  kmail.exe", "&lt;hex&gt; *kmail.exe", or bare "&lt;hex&gt;")
        /// and returns the normalized lowercase 64-character hex digest, or null if malformed or mismatched filename.
        /// </summary>
        public static string? ParseExpectedSha256(string manifestContent, string expectedFileName = CliExeFileName)
        {
            if (string.IsNullOrWhiteSpace(manifestContent) || string.IsNullOrWhiteSpace(expectedFileName))
            {
                return null;
            }

            string targetName = expectedFileName.Trim();
            string[] lines = manifestContent.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);

            foreach (string rawLine in lines)
            {
                string line = rawLine.Trim();
                if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#'))
                {
                    continue;
                }

                string[] parts = line.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0)
                {
                    continue;
                }

                string hashCandidate = parts[0].Trim();
                if (!IsValidSha256Hex(hashCandidate))
                {
                    return null;
                }

                if (parts.Length == 1)
                {
                    return hashCandidate.ToLowerInvariant();
                }

                string fileToken = parts[1].Trim().TrimStart('*').Trim();
                if (fileToken.StartsWith("./", StringComparison.Ordinal) || fileToken.StartsWith(".\\", StringComparison.Ordinal))
                {
                    fileToken = fileToken.Substring(2);
                }

                if (string.Equals(fileToken, targetName, StringComparison.OrdinalIgnoreCase))
                {
                    return hashCandidate.ToLowerInvariant();
                }

                // Explicit filename mismatch in single-entry manifest
                if (lines.Length == 1)
                {
                    return null;
                }
            }

            return null;
        }

        /// <summary>
        /// Computes SHA-256 over the target file and compares it against expectedHex in constant time.
        /// </summary>
        public static bool VerifyFileSha256(string filePath, string expectedHex)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath) || !IsValidSha256Hex(expectedHex))
            {
                return false;
            }

            byte[] expectedBytes = Convert.FromHexString(expectedHex.Trim());
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            byte[] actualBytes = SHA256.HashData(fs);
            return CryptographicOperations.FixedTimeEquals(actualBytes, expectedBytes);
        }

        private static bool IsValidSha256Hex(string? hex)
        {
            if (string.IsNullOrWhiteSpace(hex)) return false;
            string s = hex.Trim();
            if (s.Length != 64) return false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                bool isHex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!isHex) return false;
            }
            return true;
        }

        private static async Task<HttpResponseMessage> SendHttpsGetAsync(string url, HttpCompletionOption completionOption, CancellationToken ct)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Refusing non-HTTPS release URL: {url}");
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            string ver = NormalizeVersion(ConfigService.GetCurrentVersion());
            if (string.IsNullOrWhiteSpace(ver)) ver = "1.0.0";
            request.Headers.UserAgent.Clear();
            request.Headers.UserAgent.Add(new ProductInfoHeaderValue("KerkenezMail", ver));

            var response = await SharedHttpClient.SendAsync(request, completionOption, ct).ConfigureAwait(false);
            if (response.RequestMessage?.RequestUri is Uri finalUri &&
                !string.Equals(finalUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                response.Dispose();
                throw new InvalidOperationException($"Refusing non-HTTPS redirect target: {finalUri}");
            }

            return response;
        }

        /// <summary>
        /// Explicitly downloads kmail.exe and kmail.exe.sha256 from the matching GitHub Release,
        /// verifies the SHA-256 digest before placing the binary, and never modifies PATH.
        /// </summary>
        public static async Task<KmailInstallResult> InstallOrUpdateFromReleaseAsync(
            AgentSettingsService? agentSettingsService = null,
            IProgress<string>? progress = null,
            CancellationToken ct = default)
        {
            agentSettingsService ??= new AgentSettingsService();
            string appVer = NormalizeVersion(ConfigService.GetCurrentVersion());
            if (string.IsNullOrWhiteSpace(appVer)) appVer = ConfigService.GetCurrentVersion();

            string shaUrl = BuildReleaseAssetUrl(appVer, CliSha256FileName);
            string exeUrl = BuildReleaseAssetUrl(appVer, CliExeFileName);
            string binDir = ConfigService.SuiteCliBinFolder;
            string targetExe = ConfigService.KmailExePath;
            string tempExe = targetExe + ".tmp";

            try
            {
                progress?.Report($"Fetching SHA-256 checksum for v{appVer}...");
                string manifestText;
                using (var shaResp = await SendHttpsGetAsync(shaUrl, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false))
                {
                    if (shaResp.StatusCode == HttpStatusCode.NotFound)
                    {
                        return new KmailInstallResult
                        {
                            Success = false,
                            Message = $"Release checksum ({CliSha256FileName}) was not found for v{appVer} at {shaUrl}."
                        };
                    }
                    shaResp.EnsureSuccessStatusCode();
                    manifestText = await shaResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                }

                string? expectedHash = ParseExpectedSha256(manifestText, CliExeFileName);
                if (string.IsNullOrWhiteSpace(expectedHash))
                {
                    return new KmailInstallResult
                    {
                        Success = false,
                        Message = $"Published checksum file ({CliSha256FileName}) was empty or malformed. Aborting download."
                    };
                }

                progress?.Report($"Downloading {CliExeFileName} (v{appVer})...");
                Directory.CreateDirectory(binDir);

                using (var exeResp = await SendHttpsGetAsync(exeUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                {
                    if (exeResp.StatusCode == HttpStatusCode.NotFound)
                    {
                        return new KmailInstallResult
                        {
                            Success = false,
                            Message = $"Release binary ({CliExeFileName}) was not found for v{appVer} at {exeUrl}."
                        };
                    }
                    exeResp.EnsureSuccessStatusCode();

                    await using var remoteStream = await exeResp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    await using var fs = new FileStream(tempExe, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                    await remoteStream.CopyToAsync(fs, ct).ConfigureAwait(false);
                }

                progress?.Report("Verifying SHA-256 checksum...");
                if (!VerifyFileSha256(tempExe, expectedHash))
                {
                    TryDeleteFile(tempExe);
                    return new KmailInstallResult
                    {
                        Success = false,
                        Message = "SHA-256 checksum verification failed for downloaded kmail.exe. The unverified file was deleted."
                    };
                }

                try
                {
                    File.Move(tempExe, targetExe, overwrite: true);
                    _lastUpdateLocked = false;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    TryDeleteFile(tempExe);
                    _lastUpdateLocked = true;
                    return new KmailInstallResult
                    {
                        Success = false,
                        UpdatePendingLocked = true,
                        Message = "kmail.exe is currently in use by a running agent/MCP session. Restart the agent and retry."
                    };
                }

                var currentSettings = agentSettingsService.Load();
                currentSettings.InstalledKmailVersion = appVer;
                agentSettingsService.Save(currentSettings);

                return new KmailInstallResult
                {
                    Success = true,
                    Message = $"Verified (SHA-256) and installed kmail v{appVer} to {targetExe}."
                };
            }
            catch (OperationCanceledException)
            {
                TryDeleteFile(tempExe);
                return new KmailInstallResult
                {
                    Success = false,
                    Message = "CLI download was cancelled."
                };
            }
            catch (Exception ex)
            {
                TryDeleteFile(tempExe);
                return new KmailInstallResult
                {
                    Success = false,
                    Message = $"Failed to download/verify kmail.exe: {ex.Message}"
                };
            }
        }

        public static KmailInstallResult AddBinFolderToUserPath()
        {
            try
            {
                using var envKey = Registry.CurrentUser.OpenSubKey("Environment", writable: true)
                    ?? Registry.CurrentUser.CreateSubKey("Environment", writable: true);
                if (envKey == null)
                {
                    return new KmailInstallResult
                    {
                        Success = false,
                        Message = "Could not open HKCU\\Environment registry key."
                    };
                }

                string rawPath = envKey.GetValue("Path", "", RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? string.Empty;
                var entries = SplitPathEntries(rawPath);
                string target = ConfigService.SuiteCliBinFolder;
                string targetNorm = NormalizeDirPath(target);

                if (entries.Any(p => string.Equals(NormalizeDirPath(p), targetNorm, StringComparison.OrdinalIgnoreCase)))
                {
                    return new KmailInstallResult
                    {
                        Success = true,
                        Message = $"{target} is already on your User PATH."
                    };
                }

                entries.Add(target);
                string updated = string.Join(";", entries);
                envKey.SetValue("Path", updated, RegistryValueKind.ExpandString);
                BroadcastEnvironmentChanged();

                return new KmailInstallResult
                {
                    Success = true,
                    Message = $"Added {target} to User PATH (HKCU\\Environment\\Path). Restart open terminals to pick up the change."
                };
            }
            catch (Exception ex)
            {
                return new KmailInstallResult
                {
                    Success = false,
                    Message = $"Failed to add folder to User PATH: {ex.Message}"
                };
            }
        }

        public static KmailInstallResult RemoveBinFolderFromUserPath()
        {
            try
            {
                using var envKey = Registry.CurrentUser.OpenSubKey("Environment", writable: true);
                if (envKey == null)
                {
                    return new KmailInstallResult
                    {
                        Success = true,
                        Message = "User PATH was not modified (HKCU\\Environment key not found)."
                    };
                }

                string rawPath = envKey.GetValue("Path", "", RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? string.Empty;
                if (string.IsNullOrWhiteSpace(rawPath))
                {
                    return new KmailInstallResult
                    {
                        Success = true,
                        Message = "User PATH was already empty."
                    };
                }

                string targetNorm = NormalizeDirPath(ConfigService.SuiteCliBinFolder);
                var entries = SplitPathEntries(rawPath);
                int before = entries.Count;
                entries = entries.Where(p => !string.Equals(NormalizeDirPath(p), targetNorm, StringComparison.OrdinalIgnoreCase)).ToList();

                if (entries.Count != before)
                {
                    string updated = string.Join(";", entries);
                    envKey.SetValue("Path", updated, RegistryValueKind.ExpandString);
                    BroadcastEnvironmentChanged();
                    return new KmailInstallResult
                    {
                        Success = true,
                        Message = $"Removed {ConfigService.SuiteCliBinFolder} from User PATH."
                    };
                }

                return new KmailInstallResult
                {
                    Success = true,
                    Message = $"{ConfigService.SuiteCliBinFolder} was not present on User PATH."
                };
            }
            catch (Exception ex)
            {
                return new KmailInstallResult
                {
                    Success = false,
                    Message = $"Failed to remove folder from User PATH: {ex.Message}"
                };
            }
        }

        public static KmailInstallResult Uninstall(bool removePathIfEmpty = true, AgentSettingsService? agentSettingsService = null)
        {
            agentSettingsService ??= new AgentSettingsService();
            string binDir = ConfigService.SuiteCliBinFolder;
            string targetExe = ConfigService.KmailExePath;

            try
            {
                if (File.Exists(targetExe))
                {
                    try
                    {
                        File.Delete(targetExe);
                        _lastUpdateLocked = false;
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                    {
                        return new KmailInstallResult
                        {
                            Success = false,
                            UpdatePendingLocked = true,
                            Message = "kmail.exe is currently locked by a running agent/MCP process."
                        };
                    }
                }

                TryDeleteFile(targetExe + ".tmp");

                var currentSettings = agentSettingsService.Load();
                currentSettings.InstalledKmailVersion = string.Empty;
                agentSettingsService.Save(currentSettings);

                if (removePathIfEmpty && Directory.Exists(binDir))
                {
                    bool isEmpty = !Directory.EnumerateFileSystemEntries(binDir).Any();
                    if (isEmpty)
                    {
                        var pathRes = RemoveBinFolderFromUserPath();
                        try { Directory.Delete(binDir, recursive: false); } catch { }
                        return new KmailInstallResult
                        {
                            Success = true,
                            Message = pathRes.Success
                                ? "Removed kmail.exe and cleaned up empty bin folder and User PATH entry."
                                : $"Removed kmail.exe and empty bin folder, but PATH cleanup reported: {pathRes.Message}"
                        };
                    }

                    return new KmailInstallResult
                    {
                        Success = true,
                        Message = "Removed kmail.exe. User PATH was preserved because other Kerkenez suite tools remain in the bin folder."
                    };
                }

                return new KmailInstallResult
                {
                    Success = true,
                    Message = "Removed kmail.exe cleanly."
                };
            }
            catch (Exception ex)
            {
                return new KmailInstallResult
                {
                    Success = false,
                    Message = $"Failed to uninstall kmail.exe: {ex.Message}"
                };
            }
        }

        public static string BuildMcpConfigJson()
        {
            string commandValue = IsBinFolderOnUserPath()
                ? "\"kmail\""
                : JsonSerializer.Serialize(ConfigService.KmailExePath);

            return string.Join(Environment.NewLine,
                "\"kmail\": {",
                $"  \"command\": {commandValue},",
                "  \"args\": [\"mcp\"]",
                "}");
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch { }
        }

        private static string ReadBinaryVersion(string exePath, string fallback)
        {
            try
            {
                var fvi = FileVersionInfo.GetVersionInfo(exePath);
                string? ver = !string.IsNullOrWhiteSpace(fvi.ProductVersion) ? fvi.ProductVersion : fvi.FileVersion;
                if (!string.IsNullOrWhiteSpace(ver))
                {
                    int plusIdx = ver.IndexOf('+');
                    return (plusIdx > 0 ? ver.Substring(0, plusIdx) : ver).Trim();
                }
            }
            catch { }
            return fallback ?? string.Empty;
        }

        private static string NormalizeVersion(string? v)
        {
            if (string.IsNullOrWhiteSpace(v)) return string.Empty;
            string clean = v.Trim().TrimStart('v', 'V');
            var parts = clean.Split('.');
            if (parts.Length == 4 && parts[3] == "0")
            {
                return $"{parts[0]}.{parts[1]}.{parts[2]}";
            }
            return clean;
        }

        public static bool IsBinFolderOnUserPath()
        {
            try
            {
                using var envKey = Registry.CurrentUser.OpenSubKey("Environment", writable: false);
                string? rawPath = envKey?.GetValue("Path", "", RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
                if (string.IsNullOrWhiteSpace(rawPath)) return false;

                string expected = NormalizeDirPath(ConfigService.SuiteCliBinFolder);
                return SplitPathEntries(rawPath).Any(p => string.Equals(NormalizeDirPath(p), expected, StringComparison.OrdinalIgnoreCase));
            }
            catch
            {
                return false;
            }
        }

        private static List<string> SplitPathEntries(string rawPath)
        {
            return rawPath
                .Split(';', StringSplitOptions.RemoveEmptyEntries)
                .Select(p => p.Trim())
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .ToList();
        }

        private static string NormalizeDirPath(string path)
        {
            try
            {
                string expanded = Environment.ExpandEnvironmentVariables(path).Trim().Trim('"');
                return Path.GetFullPath(expanded).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch
            {
                return path.Trim().Trim('"').TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
        }

        private static void BroadcastEnvironmentChanged()
        {
            try
            {
                SendMessageTimeout(
                    (IntPtr)HWND_BROADCAST,
                    WM_SETTINGCHANGE,
                    UIntPtr.Zero,
                    "Environment",
                    SMTO_ABORTIFHUNG,
                    2000,
                    out _);
            }
            catch { }
        }
    }
}
