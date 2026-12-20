using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace KerkenezMail.Services
{
    public sealed class EngineSamplingPreset
    {
        [JsonPropertyName("temperature")]
        public double Temperature { get; set; }

        [JsonPropertyName("max_tokens")]
        public int MaxTokens { get; set; }
    }

    public sealed class EngineBundleManifest
    {
        [JsonPropertyName("schema_version")]
        public int SchemaVersion { get; set; }

        [JsonPropertyName("repo")]
        public string Repo { get; set; } = string.Empty;

        [JsonPropertyName("engine_version")]
        public string EngineVersion { get; set; } = string.Empty;

        [JsonPropertyName("upstream_llama_cpp_tag")]
        public string UpstreamLlamaCppTag { get; set; } = string.Empty;

        [JsonPropertyName("binary")]
        public string Binary { get; set; } = "llama-server.exe";

        [JsonPropertyName("binary_sha256")]
        public string? BinarySha256 { get; set; }

        [JsonPropertyName("binary_size_mb")]
        public double? BinarySizeMb { get; set; }

        [JsonPropertyName("model")]
        public string Model { get; set; } = "model.gguf";

        [JsonPropertyName("model_id")]
        public string ModelId { get; set; } = SummarizationEngineInstallerService.DefaultModelId;

        [JsonPropertyName("quant")]
        public string Quant { get; set; } = "IQ4_XS";

        [JsonPropertyName("model_sha256")]
        public string? ModelSha256 { get; set; }

        [JsonPropertyName("model_size_mb")]
        public double? ModelSizeMb { get; set; }

        [JsonPropertyName("health_endpoint")]
        public string HealthEndpoint { get; set; } = "/health";

        [JsonPropertyName("chat_endpoint")]
        public string ChatEndpoint { get; set; } = "/v1/chat/completions";

        [JsonPropertyName("default_host")]
        public string DefaultHost { get; set; } = "127.0.0.1";

        [JsonPropertyName("default_port")]
        public int DefaultPort { get; set; } = SummarizationEngineInstallerService.DefaultPort;

        [JsonPropertyName("default_args")]
        public List<string> DefaultArgs { get; set; } = new();

        [JsonPropertyName("cpu_fallback_args")]
        public List<string> CpuFallbackArgs { get; set; } = new();

        [JsonPropertyName("recommended_max_chars")]
        public Dictionary<string, int> RecommendedMaxChars { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        [JsonPropertyName("recommended_sampling")]
        public Dictionary<string, EngineSamplingPreset> RecommendedSampling { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    public sealed class SummarizationEngineStatus
    {
        public bool IsInstalled { get; init; }
        public bool IsBundleValid { get; init; }
        public string InstalledVersion { get; init; } = string.Empty;
        public string InstallDirectory { get; init; } = string.Empty;
        public string BinaryPath { get; init; } = string.Empty;
        public string ModelPath { get; init; } = string.Empty;
        public string ModelId { get; init; } = SummarizationEngineInstallerService.DefaultModelId;
        public string Quant { get; init; } = "IQ4_XS";
        public EngineBundleManifest? Manifest { get; init; }
    }

    public sealed class SummarizationEngineUpdateCheckResult
    {
        public bool Success { get; init; }
        public bool UpdateAvailable { get; init; }
        public string InstalledVersion { get; init; } = string.Empty;
        public string LatestVersion { get; init; } = string.Empty;
        public string LatestTag { get; init; } = string.Empty;
        public string? ZipDownloadUrl { get; init; }
        public string? Sha256DownloadUrl { get; init; }
        public string Message { get; init; } = string.Empty;
    }

    public sealed class SummarizationEngineInstallResult
    {
        public bool Success { get; init; }
        public bool FilesLocked { get; init; }
        public string InstalledVersion { get; init; } = string.Empty;
        public string Message { get; init; } = string.Empty;
    }

    public static class SummarizationEngineInstallerService
    {
        public const string RepoOwnerAndName = "KerkenezDev/summarization-engine";
        public const string LatestReleaseApiUrl = "https://api.github.com/repos/KerkenezDev/summarization-engine/releases/latest";
        public const string ReleaseDownloadBaseUrl = "https://github.com/KerkenezDev/summarization-engine/releases/download";
        public const string WindowsBundleZipFileName = "kerkenez-summarization-engine-win-x64.zip";
        public const string WindowsBundleSha256FileName = "kerkenez-summarization-engine-win-x64.zip.sha256";
        public const string BundleManifestFileName = "bundle.json";
        public const int DefaultPort = 18787;
        public const string DefaultModelId = "kerkenez-sum-qwen3-1.7b";

        private static readonly JsonSerializerOptions BundleJsonOptions = new()
        {
            PropertyNameCaseInsensitive = true
        };

        private static readonly HttpClient ApiHttpClient = CreateHttpClient(TimeSpan.FromSeconds(25));
        private static readonly HttpClient DownloadHttpClient = CreateHttpClient(TimeSpan.FromMinutes(30));

        private static HttpClient CreateHttpClient(TimeSpan timeout)
        {
            var handler = new HttpClientHandler
            {
                AllowAutoRedirect = true,
                MaxAutomaticRedirections = 5
            };
            var client = new HttpClient(handler)
            {
                Timeout = timeout
            };
            ApplyDefaultHeaders(client.DefaultRequestHeaders);
            return client;
        }

        private static void ApplyDefaultHeaders(HttpRequestHeaders headers)
        {
            string ver = NormalizeVersion(ConfigService.GetCurrentVersion());
            if (string.IsNullOrWhiteSpace(ver)) ver = "1.0.0";
            headers.UserAgent.Clear();
            headers.UserAgent.Add(new ProductInfoHeaderValue("KerkenezMail", ver));
        }

        public static string BuildReleaseAssetUrl(string tagOrVersion, string assetFileName)
        {
            string norm = NormalizeVersion(tagOrVersion);
            if (string.IsNullOrWhiteSpace(norm))
            {
                norm = "1.0.0";
            }
            return $"{ReleaseDownloadBaseUrl}/v{norm}/{assetFileName}";
        }

        public static EngineBundleManifest? LoadBundleManifest(string? engineFolder = null)
        {
            string dir = string.IsNullOrWhiteSpace(engineFolder) ? ConfigService.SummarizationEngineFolder : engineFolder;
            string manifestPath = Path.Combine(dir, BundleManifestFileName);
            if (!File.Exists(manifestPath))
            {
                return null;
            }

            try
            {
                string json = File.ReadAllText(manifestPath);
                var manifest = JsonSerializer.Deserialize<EngineBundleManifest>(json, BundleJsonOptions);
                if (manifest == null)
                {
                    return null;
                }

                if (string.IsNullOrWhiteSpace(manifest.EngineVersion) ||
                    string.IsNullOrWhiteSpace(manifest.Binary) ||
                    string.IsNullOrWhiteSpace(manifest.Model))
                {
                    return null;
                }

                return manifest;
            }
            catch
            {
                return null;
            }
        }

        public static SummarizationEngineStatus GetStatus(string? engineFolder = null)
        {
            string dir = string.IsNullOrWhiteSpace(engineFolder) ? ConfigService.SummarizationEngineFolder : engineFolder;
            var manifest = LoadBundleManifest(dir);
            if (manifest == null)
            {
                return new SummarizationEngineStatus
                {
                    IsInstalled = false,
                    IsBundleValid = false,
                    InstalledVersion = string.Empty,
                    InstallDirectory = dir,
                    BinaryPath = Path.Combine(dir, "llama-server.exe"),
                    ModelPath = Path.Combine(dir, "model.gguf"),
                    ModelId = DefaultModelId,
                    Quant = "IQ4_XS",
                    Manifest = null
                };
            }

            string binaryPath = Path.Combine(dir, manifest.Binary);
            string modelPath = Path.Combine(dir, manifest.Model);
            bool filesExist = File.Exists(binaryPath) && File.Exists(modelPath);

            return new SummarizationEngineStatus
            {
                IsInstalled = filesExist,
                IsBundleValid = true,
                InstalledVersion = NormalizeVersion(manifest.EngineVersion),
                InstallDirectory = dir,
                BinaryPath = binaryPath,
                ModelPath = modelPath,
                ModelId = string.IsNullOrWhiteSpace(manifest.ModelId) ? DefaultModelId : manifest.ModelId.Trim(),
                Quant = string.IsNullOrWhiteSpace(manifest.Quant) ? "IQ4_XS" : manifest.Quant.Trim(),
                Manifest = manifest
            };
        }

        public static (double Temperature, int MaxTokens) GetRecommendedSampling(
            string taskKey,
            double fallbackTemperature,
            int fallbackMaxTokens,
            string? engineFolder = null)
        {
            var manifest = LoadBundleManifest(engineFolder);
            if (manifest?.RecommendedSampling != null &&
                manifest.RecommendedSampling.TryGetValue(taskKey, out var preset) &&
                preset != null)
            {
                double temp = preset.Temperature >= 0.0 && preset.Temperature <= 2.0
                    ? preset.Temperature
                    : fallbackTemperature;
                int maxTokens = preset.MaxTokens > 0
                    ? preset.MaxTokens
                    : fallbackMaxTokens;
                return (temp, maxTokens);
            }

            return (fallbackTemperature, fallbackMaxTokens);
        }

        public static string NormalizeVersion(string? version)
        {
            if (string.IsNullOrWhiteSpace(version)) return string.Empty;
            string clean = version.Trim().TrimStart('v', 'V');
            int plusIdx = clean.IndexOf('+');
            if (plusIdx > 0)
            {
                clean = clean.Substring(0, plusIdx).Trim();
            }

            var parts = clean.Split('.');
            if (parts.Length == 4 && parts[3] == "0")
            {
                return $"{parts[0]}.{parts[1]}.{parts[2]}";
            }

            return clean;
        }

        public static bool IsNewerVersion(string? installedVersion, string? latestVersion)
        {
            string latest = NormalizeVersion(latestVersion);
            if (string.IsNullOrWhiteSpace(latest)) return false;

            string installed = NormalizeVersion(installedVersion);
            if (string.IsNullOrWhiteSpace(installed)) return true;

            string installedCore = StripPrerelease(installed);
            string latestCore = StripPrerelease(latest);

            if (Version.TryParse(PadVersion(installedCore), out var instVer) &&
                Version.TryParse(PadVersion(latestCore), out var latVer))
            {
                int cmp = latVer.CompareTo(instVer);
                if (cmp != 0) return cmp > 0;

                // Same numeric version: stable release > prerelease
                bool instPre = installed.Contains('-', StringComparison.Ordinal);
                bool latPre = latest.Contains('-', StringComparison.Ordinal);
                if (instPre && !latPre) return true;
                if (!instPre && latPre) return false;
                return false;
            }

            return !string.Equals(installed, latest, StringComparison.OrdinalIgnoreCase);
        }

        private static string StripPrerelease(string v)
        {
            int dash = v.IndexOf('-');
            return dash > 0 ? v.Substring(0, dash) : v;
        }

        private static string PadVersion(string v)
        {
            var parts = v.Split('.');
            return parts.Length == 1 ? $"{v}.0.0" : (parts.Length == 2 ? $"{v}.0" : v);
        }

        public static string? ParseExpectedSha256(string manifestContent, string expectedFileName = WindowsBundleZipFileName)
        {
            return KmailInstallerService.ParseExpectedSha256(manifestContent, expectedFileName);
        }

        public static bool VerifyFileSha256(string filePath, string expectedHex)
        {
            return KmailInstallerService.VerifyFileSha256(filePath, expectedHex);
        }

        private static async Task<HttpResponseMessage> SendHttpsGetAsync(
            HttpClient client,
            string url,
            HttpCompletionOption completionOption,
            bool isGitHubApi,
            CancellationToken ct)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Refusing non-HTTPS URL: {url}");
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            ApplyDefaultHeaders(request.Headers);
            if (isGitHubApi)
            {
                request.Headers.Accept.Clear();
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            }

            var response = await client.SendAsync(request, completionOption, ct).ConfigureAwait(false);
            if (response.RequestMessage?.RequestUri is Uri finalUri &&
                !string.Equals(finalUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                response.Dispose();
                throw new InvalidOperationException($"Refusing non-HTTPS redirect target: {finalUri}");
            }

            return response;
        }

        /// <summary>
        /// On-demand check against GitHub releases/latest (triggered explicitly by user button click).
        /// </summary>
        public static async Task<SummarizationEngineUpdateCheckResult> CheckForUpdateAsync(
            string? engineFolder = null,
            CancellationToken ct = default)
        {
            var status = GetStatus(engineFolder);

            try
            {
                using var response = await SendHttpsGetAsync(
                    ApiHttpClient,
                    LatestReleaseApiUrl,
                    HttpCompletionOption.ResponseContentRead,
                    isGitHubApi: true,
                    ct).ConfigureAwait(false);

                if (response.StatusCode == HttpStatusCode.Forbidden || response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    return new SummarizationEngineUpdateCheckResult
                    {
                        Success = false,
                        InstalledVersion = status.InstalledVersion,
                        Message = "GitHub API rate limit reached. Please try again in a few minutes."
                    };
                }

                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    return new SummarizationEngineUpdateCheckResult
                    {
                        Success = false,
                        InstalledVersion = status.InstalledVersion,
                        Message = "No published release found for Kerkenez Summarization Engine."
                    };
                }

                response.EnsureSuccessStatusCode();
                string json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

                return ParseLatestReleaseResponse(json, status);
            }
            catch (OperationCanceledException)
            {
                return new SummarizationEngineUpdateCheckResult
                {
                    Success = false,
                    InstalledVersion = status.InstalledVersion,
                    Message = "Engine update check was cancelled."
                };
            }
            catch (Exception ex)
            {
                return new SummarizationEngineUpdateCheckResult
                {
                    Success = false,
                    InstalledVersion = status.InstalledVersion,
                    Message = $"Could not check for engine updates: {ex.Message}"
                };
            }
        }

        public static SummarizationEngineUpdateCheckResult ParseLatestReleaseResponse(
            string releaseJson,
            SummarizationEngineStatus currentStatus)
        {
            using var doc = JsonDocument.Parse(releaseJson);
            var root = doc.RootElement;

            string rawTag = root.TryGetProperty("tag_name", out var tagProp) && tagProp.ValueKind == JsonValueKind.String
                ? (tagProp.GetString() ?? string.Empty).Trim()
                : string.Empty;

            if (string.IsNullOrWhiteSpace(rawTag))
            {
                return new SummarizationEngineUpdateCheckResult
                {
                    Success = false,
                    InstalledVersion = currentStatus.InstalledVersion,
                    Message = "Latest GitHub release metadata did not include a tag_name."
                };
            }

            string latestVersion = NormalizeVersion(rawTag);
            string? zipUrl = null;
            string? shaUrl = null;

            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    string name = asset.TryGetProperty("name", out var nProp) && nProp.ValueKind == JsonValueKind.String
                        ? nProp.GetString() ?? string.Empty
                        : string.Empty;
                    string url = asset.TryGetProperty("browser_download_url", out var uProp) && uProp.ValueKind == JsonValueKind.String
                        ? uProp.GetString() ?? string.Empty
                        : string.Empty;

                    if (string.Equals(name, WindowsBundleZipFileName, StringComparison.OrdinalIgnoreCase))
                    {
                        zipUrl = url;
                    }
                    else if (string.Equals(name, WindowsBundleSha256FileName, StringComparison.OrdinalIgnoreCase))
                    {
                        shaUrl = url;
                    }
                }
            }

            zipUrl ??= BuildReleaseAssetUrl(latestVersion, WindowsBundleZipFileName);
            shaUrl ??= BuildReleaseAssetUrl(latestVersion, WindowsBundleSha256FileName);

            bool updateAvailable = !currentStatus.IsInstalled || IsNewerVersion(currentStatus.InstalledVersion, latestVersion);
            string msg = !currentStatus.IsInstalled
                ? $"Kerkenez Summarization Engine v{latestVersion} is ready to install."
                : (updateAvailable
                    ? $"Engine update available: v{currentStatus.InstalledVersion} → v{latestVersion}"
                    : $"Kerkenez Engine is up to date (v{currentStatus.InstalledVersion}).");

            return new SummarizationEngineUpdateCheckResult
            {
                Success = true,
                UpdateAvailable = updateAvailable,
                InstalledVersion = currentStatus.InstalledVersion,
                LatestVersion = latestVersion,
                LatestTag = rawTag,
                ZipDownloadUrl = zipUrl,
                Sha256DownloadUrl = shaUrl,
                Message = msg
            };
        }

        public static async Task<SummarizationEngineInstallResult> InstallOrUpdateFromReleaseAsync(
            IProgress<string>? progress = null,
            CancellationToken ct = default,
            Action? stopOwnedEngine = null,
            string? engineFolder = null)
        {
            string targetDir = string.IsNullOrWhiteSpace(engineFolder) ? ConfigService.SummarizationEngineFolder : engineFolder;
            string parentDir = Path.GetDirectoryName(targetDir) ?? Path.GetTempPath();
            string opId = Guid.NewGuid().ToString("N").Substring(0, 8);
            string tempZip = Path.Combine(parentDir, $"SummarizationEngine.{opId}.zip.tmp");
            string stagingDir = Path.Combine(parentDir, $"SummarizationEngine.staging.{opId}");
            string backupDir = Path.Combine(parentDir, $"SummarizationEngine.backup.{opId}");

            try
            {
                progress?.Report("Checking latest Kerkenez Summarization Engine release...");
                var releaseInfo = await CheckForUpdateAsync(targetDir, ct).ConfigureAwait(false);
                if (!releaseInfo.Success || string.IsNullOrWhiteSpace(releaseInfo.ZipDownloadUrl) || string.IsNullOrWhiteSpace(releaseInfo.Sha256DownloadUrl))
                {
                    return new SummarizationEngineInstallResult
                    {
                        Success = false,
                        Message = string.IsNullOrWhiteSpace(releaseInfo.Message)
                            ? "Could not resolve latest release assets for Kerkenez Summarization Engine."
                            : releaseInfo.Message
                    };
                }

                string latestVer = releaseInfo.LatestVersion;

                progress?.Report($"Fetching SHA-256 checksum for v{latestVer}...");
                string shaManifest;
                using (var shaResp = await SendHttpsGetAsync(
                    ApiHttpClient,
                    releaseInfo.Sha256DownloadUrl,
                    HttpCompletionOption.ResponseContentRead,
                    isGitHubApi: false,
                    ct).ConfigureAwait(false))
                {
                    if (shaResp.StatusCode == HttpStatusCode.NotFound)
                    {
                        return new SummarizationEngineInstallResult
                        {
                            Success = false,
                            Message = $"Release checksum ({WindowsBundleSha256FileName}) was not found for v{latestVer}."
                        };
                    }
                    shaResp.EnsureSuccessStatusCode();
                    shaManifest = await shaResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                }

                string? expectedHash = ParseExpectedSha256(shaManifest, WindowsBundleZipFileName);
                if (string.IsNullOrWhiteSpace(expectedHash))
                {
                    return new SummarizationEngineInstallResult
                    {
                        Success = false,
                        Message = $"Published checksum file ({WindowsBundleSha256FileName}) was empty or malformed. Aborting download."
                    };
                }

                Directory.CreateDirectory(parentDir);

                progress?.Report($"Downloading Kerkenez Engine v{latestVer}...");
                using (var zipResp = await SendHttpsGetAsync(
                    DownloadHttpClient,
                    releaseInfo.ZipDownloadUrl,
                    HttpCompletionOption.ResponseHeadersRead,
                    isGitHubApi: false,
                    ct).ConfigureAwait(false))
                {
                    if (zipResp.StatusCode == HttpStatusCode.NotFound)
                    {
                        return new SummarizationEngineInstallResult
                        {
                            Success = false,
                            Message = $"Release bundle ({WindowsBundleZipFileName}) was not found for v{latestVer}."
                        };
                    }
                    zipResp.EnsureSuccessStatusCode();

                    long? totalBytes = zipResp.Content.Headers.ContentLength;
                    await using var remoteStream = await zipResp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    await using var fs = new FileStream(tempZip, FileMode.Create, FileAccess.Write, FileShare.None, 262144, useAsync: true);

                    byte[] buffer = new byte[262144];
                    long downloaded = 0;
                    long lastReportedBytes = 0;
                    int bytesRead;

                    while ((bytesRead = await remoteStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                    {
                        await fs.WriteAsync(buffer.AsMemory(0, bytesRead), ct).ConfigureAwait(false);
                        downloaded += bytesRead;

                        if (downloaded - lastReportedBytes >= 4L * 1024 * 1024 || (totalBytes.HasValue && downloaded == totalBytes.Value))
                        {
                            lastReportedBytes = downloaded;
                            double dlMb = downloaded / (1024.0 * 1024.0);
                            if (totalBytes.HasValue && totalBytes.Value > 0)
                            {
                                double totMb = totalBytes.Value / (1024.0 * 1024.0);
                                int pct = (int)Math.Clamp(Math.Round(downloaded * 100.0 / totalBytes.Value), 0, 100);
                                progress?.Report($"Downloading v{latestVer}: {dlMb.ToString("F0", CultureInfo.InvariantCulture)} / {totMb.ToString("F0", CultureInfo.InvariantCulture)} MB ({pct}%)...");
                            }
                            else
                            {
                                progress?.Report($"Downloading v{latestVer}: {dlMb.ToString("F0", CultureInfo.InvariantCulture)} MB...");
                            }
                        }
                    }
                }

                progress?.Report("Verifying SHA-256 checksum...");
                if (!VerifyFileSha256(tempZip, expectedHash))
                {
                    TryDeleteFile(tempZip);
                    return new SummarizationEngineInstallResult
                    {
                        Success = false,
                        Message = "SHA-256 checksum verification failed for downloaded engine bundle. The unverified archive was deleted."
                    };
                }

                progress?.Report("Extracting verified bundle...");
                return InstallFromVerifiedArchive(tempZip, targetDir, stagingDir, backupDir, stopOwnedEngine, progress);
            }
            catch (OperationCanceledException)
            {
                TryDeleteFile(tempZip);
                TryDeleteDirectory(stagingDir);
                return new SummarizationEngineInstallResult
                {
                    Success = false,
                    Message = "Engine installation was cancelled."
                };
            }
            catch (Exception ex)
            {
                TryDeleteFile(tempZip);
                TryDeleteDirectory(stagingDir);
                return new SummarizationEngineInstallResult
                {
                    Success = false,
                    Message = $"Failed to install Kerkenez Summarization Engine: {ex.Message}"
                };
            }
            finally
            {
                TryDeleteFile(tempZip);
            }
        }

        /// <summary>
        /// Extracts a verified bundle archive into a staging directory, validates bundle.json + binary + model,
        /// stops any owned engine process, and atomically swaps into targetDir.
        /// </summary>
        public static SummarizationEngineInstallResult InstallFromVerifiedArchive(
            string zipFilePath,
            string targetDir,
            string stagingDir,
            string backupDir,
            Action? stopOwnedEngine = null,
            IProgress<string>? progress = null)
        {
            try
            {
                TryDeleteDirectory(stagingDir);
                Directory.CreateDirectory(stagingDir);
                ExtractZipSafely(zipFilePath, stagingDir);

                // Support both flat archive layout (bundle.json at root) and single-root-folder layout
                string payloadRoot = stagingDir;
                if (!File.Exists(Path.Combine(payloadRoot, BundleManifestFileName)))
                {
                    var subDirs = Directory.GetDirectories(stagingDir);
                    if (subDirs.Length == 1 && File.Exists(Path.Combine(subDirs[0], BundleManifestFileName)))
                    {
                        payloadRoot = subDirs[0];
                    }
                }

                var stagedStatus = GetStatus(payloadRoot);
                if (!stagedStatus.IsInstalled || !stagedStatus.IsBundleValid)
                {
                    TryDeleteDirectory(stagingDir);
                    return new SummarizationEngineInstallResult
                    {
                        Success = false,
                        Message = "Downloaded engine archive is missing bundle.json, llama-server.exe, or model.gguf."
                    };
                }

                progress?.Report("Finalizing installation...");
                try
                {
                    stopOwnedEngine?.Invoke();
                }
                catch { }

                string? targetParent = Path.GetDirectoryName(targetDir);
                if (!string.IsNullOrWhiteSpace(targetParent))
                {
                    Directory.CreateDirectory(targetParent);
                }

                bool movedExistingToBackup = false;
                if (Directory.Exists(targetDir))
                {
                    TryDeleteDirectory(backupDir);
                    try
                    {
                        Directory.Move(targetDir, backupDir);
                        movedExistingToBackup = true;
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                    {
                        TryDeleteDirectory(stagingDir);
                        return new SummarizationEngineInstallResult
                        {
                            Success = false,
                            FilesLocked = true,
                            Message = "Kerkenez Summarization Engine is currently in use by another app (such as KerkenezNews). Close it and try again."
                        };
                    }
                }

                try
                {
                    Directory.Move(payloadRoot, targetDir);
                }
                catch (Exception ex)
                {
                    if (movedExistingToBackup && Directory.Exists(backupDir) && !Directory.Exists(targetDir))
                    {
                        try { Directory.Move(backupDir, targetDir); } catch { }
                    }
                    TryDeleteDirectory(stagingDir);
                    return new SummarizationEngineInstallResult
                    {
                        Success = false,
                        FilesLocked = ex is IOException || ex is UnauthorizedAccessException,
                        Message = $"Could not swap engine directory into place: {ex.Message}"
                    };
                }

                if (movedExistingToBackup)
                {
                    TryDeleteDirectory(backupDir);
                }
                if (!string.Equals(payloadRoot, stagingDir, StringComparison.OrdinalIgnoreCase))
                {
                    TryDeleteDirectory(stagingDir);
                }

                return new SummarizationEngineInstallResult
                {
                    Success = true,
                    InstalledVersion = stagedStatus.InstalledVersion,
                    Message = $"Verified (SHA-256) and installed Kerkenez Summarization Engine v{stagedStatus.InstalledVersion} to {targetDir}."
                };
            }
            catch (Exception ex)
            {
                TryDeleteDirectory(stagingDir);
                return new SummarizationEngineInstallResult
                {
                    Success = false,
                    Message = $"Failed to extract/install engine archive: {ex.Message}"
                };
            }
        }

        private static void ExtractZipSafely(string zipPath, string destinationDir)
        {
            string fullDestRoot = Path.GetFullPath(destinationDir);
            if (!fullDestRoot.EndsWith(Path.DirectorySeparatorChar))
            {
                fullDestRoot += Path.DirectorySeparatorChar;
            }

            using var archive = ZipFile.OpenRead(zipPath);
            foreach (var entry in archive.Entries)
            {
                string destPath = Path.GetFullPath(Path.Combine(fullDestRoot, entry.FullName));
                if (!destPath.StartsWith(fullDestRoot, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"Archive contains unsafe path traversal entry: {entry.FullName}");
                }

                if (string.IsNullOrEmpty(entry.Name))
                {
                    Directory.CreateDirectory(destPath);
                    continue;
                }

                string? entryParent = Path.GetDirectoryName(destPath);
                if (!string.IsNullOrWhiteSpace(entryParent))
                {
                    Directory.CreateDirectory(entryParent);
                }

                entry.ExtractToFile(destPath, overwrite: true);
            }
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch { }
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
            }
            catch { }
        }
    }
}
