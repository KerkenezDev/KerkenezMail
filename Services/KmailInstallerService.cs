using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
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
        public const string EmbeddedResourceName = "KerkenezMail.Embedded.kmail.exe";
        private static bool _lastUpdateLocked;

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

        public static bool HasEmbeddedBinary()
        {
            return typeof(KmailInstallerService).Assembly.GetManifestResourceInfo(EmbeddedResourceName) != null;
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

        public static KmailInstallResult InstallOrUpdate(AgentSettingsService? agentSettingsService = null)
        {
            agentSettingsService ??= new AgentSettingsService();
            string binDir = ConfigService.SuiteCliBinFolder;
            string targetExe = ConfigService.KmailExePath;
            string tempExe = targetExe + ".tmp";

            try
            {
                using var stream = typeof(KmailInstallerService).Assembly.GetManifestResourceStream(EmbeddedResourceName);
                if (stream == null)
                {
                    return new KmailInstallResult
                    {
                        Success = false,
                        Message = "Embedded kmail.exe resource was not found in this build."
                    };
                }

                Directory.CreateDirectory(binDir);

                using (var fs = new FileStream(tempExe, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    stream.CopyTo(fs);
                }

                try
                {
                    File.Move(tempExe, targetExe, overwrite: true);
                    _lastUpdateLocked = false;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    try { if (File.Exists(tempExe)) File.Delete(tempExe); } catch { }
                    _lastUpdateLocked = true;
                    return new KmailInstallResult
                    {
                        Success = false,
                        UpdatePendingLocked = true,
                        Message = "kmail.exe is currently in use by a running agent/MCP session. Restart the agent and retry."
                    };
                }

                EnsureBinFolderOnUserPath();

                var currentSettings = agentSettingsService.Load();
                currentSettings.InstalledKmailVersion = ConfigService.GetCurrentVersion();
                agentSettingsService.Save(currentSettings);

                return new KmailInstallResult
                {
                    Success = true,
                    Message = $"Installed kmail v{currentSettings.InstalledKmailVersion} to {targetExe}."
                };
            }
            catch (Exception ex)
            {
                try { if (File.Exists(tempExe)) File.Delete(tempExe); } catch { }
                return new KmailInstallResult
                {
                    Success = false,
                    Message = $"Failed to install kmail.exe: {ex.Message}"
                };
            }
        }

        public static KmailInstallResult Uninstall(bool removePathIfEmpty = true)
        {
            string binDir = ConfigService.SuiteCliBinFolder;
            string targetExe = ConfigService.KmailExePath;

            try
            {
                if (File.Exists(targetExe))
                {
                    try
                    {
                        File.Delete(targetExe);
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

                if (removePathIfEmpty && Directory.Exists(binDir))
                {
                    bool isEmpty = !Directory.EnumerateFileSystemEntries(binDir).Any();
                    if (isEmpty)
                    {
                        RemoveBinFolderFromUserPath();
                        try { Directory.Delete(binDir, recursive: false); } catch { }
                    }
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
            var obj = new
            {
                mcpServers = new Dictionary<string, object>
                {
                    ["kmail"] = new
                    {
                        command = ConfigService.KmailExePath,
                        args = new[] { "mcp" }
                    }
                }
            };

            return JsonSerializer.Serialize(obj, new JsonSerializerOptions { WriteIndented = true });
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

        private static void EnsureBinFolderOnUserPath()
        {
            using var envKey = Registry.CurrentUser.OpenSubKey("Environment", writable: true)
                ?? Registry.CurrentUser.CreateSubKey("Environment", writable: true);
            if (envKey == null) return;

            string rawPath = envKey.GetValue("Path", "", RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? string.Empty;
            var entries = SplitPathEntries(rawPath);
            string target = ConfigService.SuiteCliBinFolder;
            string targetNorm = NormalizeDirPath(target);

            if (!entries.Any(p => string.Equals(NormalizeDirPath(p), targetNorm, StringComparison.OrdinalIgnoreCase)))
            {
                entries.Add(target);
                string updated = string.Join(";", entries);
                envKey.SetValue("Path", updated, RegistryValueKind.ExpandString);
                BroadcastEnvironmentChanged();
            }
        }

        private static void RemoveBinFolderFromUserPath()
        {
            using var envKey = Registry.CurrentUser.OpenSubKey("Environment", writable: true);
            if (envKey == null) return;

            string rawPath = envKey.GetValue("Path", "", RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? string.Empty;
            if (string.IsNullOrWhiteSpace(rawPath)) return;

            string targetNorm = NormalizeDirPath(ConfigService.SuiteCliBinFolder);
            var entries = SplitPathEntries(rawPath);
            int before = entries.Count;
            entries = entries.Where(p => !string.Equals(NormalizeDirPath(p), targetNorm, StringComparison.OrdinalIgnoreCase)).ToList();

            if (entries.Count != before)
            {
                string updated = string.Join(";", entries);
                envKey.SetValue("Path", updated, RegistryValueKind.ExpandString);
                BroadcastEnvironmentChanged();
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
