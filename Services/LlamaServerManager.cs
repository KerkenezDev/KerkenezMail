using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace KerkenezMail.Services
{
    public class LlamaServerManager : IDisposable
    {
        private Process? _process;
        private bool _weStartedServer;
        private string? _startedConfigKey;
        private readonly SemaphoreSlim _lock = new SemaphoreSlim(1, 1);
        private readonly object _stateLock = new object();
        private static readonly HttpClient HttpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        private IntPtr _jobHandle = IntPtr.Zero;

        public bool IsRunning => _process != null && !_process.HasExited;
        public bool OwnsRunningProcess => _weStartedServer && _process != null && !_process.HasExited;

        public LlamaServerManager()
        {
            InitializeJobObject();
            
            // Ensure cleanup on any exit scenario
            AppDomain.CurrentDomain.ProcessExit += (s, e) => Stop();
        }

        #region Windows Job Object (Guarantees OS-level kill on parent exit)

        private void InitializeJobObject()
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                try
                {
                    _jobHandle = CreateJobObject(IntPtr.Zero, null!);
                    var info = new JOBOBJECT_BASIC_LIMIT_INFORMATION
                    {
                        LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                    };
                    var extendedInfo = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
                    {
                        BasicLimitInformation = info
                    };

                    int length = Marshal.SizeOf(typeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION));
                    IntPtr extendedInfoPtr = Marshal.AllocHGlobal(length);
                    try
                    {
                        Marshal.StructureToPtr(extendedInfo, extendedInfoPtr, false);
                        SetInformationJobObject(_jobHandle, 9, extendedInfoPtr, (uint)length);
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(extendedInfoPtr);
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[JobObject] Failed to initialize: {ex.Message}");
                }
            }
        }

        private void AssignToJob(Process process)
        {
            if (_jobHandle != IntPtr.Zero && !process.HasExited)
            {
                try
                {
                    AssignProcessToJobObject(_jobHandle, process.Handle);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[JobObject] Failed to assign process: {ex.Message}");
                }
            }
        }

        private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string lpName);

        [DllImport("kernel32.dll")]
        private static extern bool SetInformationJobObject(IntPtr hJob, int JobObjectInfoClass, IntPtr lpJobObjectInfo, uint cbJobObjectInfoLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IO_COUNTERS
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
            public IO_COUNTERS IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryLimit;
            public UIntPtr PeakJobMemoryLimit;
        }

        #endregion

        public static string ResolveLlamaServerExecutable()
        {
            string[] directCandidates = new[]
            {
                "llama-server.exe",
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "llama-server.exe")
            };

            foreach (var path in directCandidates)
            {
                if (File.Exists(path)) return Path.GetFullPath(path);
            }

            try
            {
                string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                string winGetDir = Path.Combine(localAppData, "Microsoft", "WinGet", "Packages");
                if (Directory.Exists(winGetDir))
                {
                    var matches = Directory.GetFiles(winGetDir, "llama-server.exe", SearchOption.AllDirectories);
                    if (matches.Length > 0)
                    {
                        return matches[0];
                    }
                }
            }
            catch { }

            var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (var folder in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    string candidate = Path.Combine(folder.Trim(), "llama-server.exe");
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }
                catch { }
            }

            return "llama-server.exe";
        }

        public Task<bool> IsServerReadyAsync(string host = "127.0.0.1", int port = 8080, CancellationToken ct = default)
        {
            return IsServerReadyAsync(host, port, "/health", ct);
        }

        public async Task<bool> IsServerReadyAsync(string host, int port, string healthEndpoint, CancellationToken ct = default)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(3));

                string ep = string.IsNullOrWhiteSpace(healthEndpoint)
                    ? "/health"
                    : (healthEndpoint.StartsWith("/", StringComparison.Ordinal) ? healthEndpoint : "/" + healthEndpoint);

                var response = await HttpClient.GetAsync($"http://{host}:{port}{ep}", cts.Token);
                if (!response.IsSuccessStatusCode)
                {
                    return false;
                }

                string content = await response.Content.ReadAsStringAsync(cts.Token);
                if (content.Contains("loading model", StringComparison.OrdinalIgnoreCase) ||
                    content.Contains("\"status\":\"loading", StringComparison.OrdinalIgnoreCase) ||
                    content.Contains("\"status\":\"error", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                string trimmed = content.Trim();
                if (trimmed.StartsWith("{", StringComparison.Ordinal))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(trimmed);
                        if (doc.RootElement.TryGetProperty("status", out var statusProp) &&
                            statusProp.ValueKind == JsonValueKind.String)
                        {
                            string statusVal = statusProp.GetString() ?? string.Empty;
                            return string.Equals(statusVal, "ok", StringComparison.OrdinalIgnoreCase);
                        }
                    }
                    catch
                    {
                        // Non-standard JSON response on HTTP 200
                    }
                }

                return true;
            }
            catch
            {
                return false;
            }
        }

        public static List<string> BuildBundleArguments(EngineBundleManifest manifest, string modelPath, string host, int port, bool cpuOnly)
        {
            var template = cpuOnly ? manifest.CpuFallbackArgs : manifest.DefaultArgs;
            if (template == null || template.Count == 0)
            {
                template = new List<string>
                {
                    "-m", "{model}",
                    "--host", "{host}",
                    "--port", "{port}",
                    "-ngl", cpuOnly ? "0" : "99",
                    "-c", "8192",
                    "--parallel", "1",
                    "--flash-attn", "on",
                    "--cache-type-k", "q8_0",
                    "--cache-type-v", "q8_0",
                    "--reasoning", "off",
                    "--no-webui",
                    "-lv", "0"
                };
            }

            string portStr = port.ToString(CultureInfo.InvariantCulture);
            var resolved = new List<string>(template.Count);
            foreach (var raw in template)
            {
                if (raw == null) continue;
                string arg = raw
                    .Replace("{model}", modelPath, StringComparison.Ordinal)
                    .Replace("{host}", host, StringComparison.Ordinal)
                    .Replace("{port}", portStr, StringComparison.Ordinal);
                resolved.Add(arg);
            }

            return resolved;
        }

        public async Task<bool> StartFromBundleAsync(
            string bundleDir,
            int port,
            bool cpuOnly,
            IProgress<string>? logger = null,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(bundleDir))
            {
                logger?.Report("[!] Kerkenez Summarization Engine directory is not configured.");
                return false;
            }

            var manifest = SummarizationEngineInstallerService.LoadBundleManifest(bundleDir);
            string host = string.IsNullOrWhiteSpace(manifest?.DefaultHost) ? "127.0.0.1" : manifest.DefaultHost.Trim();
            int effectivePort = port > 0 && port <= 65535
                ? port
                : (manifest?.DefaultPort > 0 ? manifest.DefaultPort : SummarizationEngineInstallerService.DefaultPort);
            string healthEndpoint = string.IsNullOrWhiteSpace(manifest?.HealthEndpoint) ? "/health" : manifest.HealthEndpoint.Trim();
            string configKey = $"bundle|{Path.GetFullPath(bundleDir)}|{host}|{effectivePort}|{(cpuOnly ? "cpu" : "gpu")}";

            bool ownsDifferentConfig;
            lock (_stateLock)
            {
                ownsDifferentConfig = _weStartedServer && _process != null && !_process.HasExited &&
                    !string.Equals(_startedConfigKey, configKey, StringComparison.OrdinalIgnoreCase);
            }

            // Fast-path: reuse already running shared engine on this port (e.g. started by KerkenezNews or ourselves with matching config)
            if (!ownsDifferentConfig && await IsServerReadyAsync(host, effectivePort, healthEndpoint, ct))
            {
                if (!OwnsRunningProcess)
                {
                    logger?.Report($"[✓] Reusing shared Kerkenez Summarization Engine on http://{host}:{effectivePort}");
                }
                return true;
            }

            try
            {
                await _lock.WaitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                return false;
            }

            try
            {
                // If we own a running process launched with a different configuration (e.g. GPU vs CPU or different port), stop it cleanly first
                bool needRestartOwned;
                lock (_stateLock)
                {
                    needRestartOwned = _weStartedServer && _process != null && !_process.HasExited &&
                        !string.Equals(_startedConfigKey, configKey, StringComparison.OrdinalIgnoreCase);
                }
                if (needRestartOwned)
                {
                    StopInternal(logger);
                }

                // Re-check readiness after acquiring lock (handles concurrent launch or shared KerkenezNews server)
                if (await IsServerReadyAsync(host, effectivePort, healthEndpoint, ct))
                {
                    if (!OwnsRunningProcess)
                    {
                        logger?.Report($"[✓] Reusing shared Kerkenez Summarization Engine on http://{host}:{effectivePort}");
                    }
                    return true;
                }

                manifest = SummarizationEngineInstallerService.LoadBundleManifest(bundleDir);
                if (manifest == null)
                {
                    logger?.Report($"[!] Kerkenez Summarization Engine bundle.json not found or invalid in: {bundleDir}");
                    return false;
                }

                string binaryPath = Path.Combine(bundleDir, manifest.Binary);
                string modelPath = Path.Combine(bundleDir, manifest.Model);

                if (!File.Exists(binaryPath))
                {
                    logger?.Report($"[!] Kerkenez Summarization Engine binary not found at: {binaryPath}");
                    return false;
                }

                if (!File.Exists(modelPath))
                {
                    logger?.Report($"[!] Kerkenez Summarization Engine model not found at: {modelPath}");
                    return false;
                }

                if (ct.IsCancellationRequested)
                {
                    return false;
                }

                // Clean up exited process handle if any
                lock (_stateLock)
                {
                    if (_process != null && _process.HasExited)
                    {
                        try { _process.Dispose(); } catch { }
                        _process = null;
                        _weStartedServer = false;
                        _startedConfigKey = null;
                    }
                }

                Process? currentProc;
                lock (_stateLock)
                {
                    currentProc = _process;
                }

                if (currentProc == null || currentProc.HasExited)
                {
                    string modeLabel = cpuOnly ? "CPU Only" : "GPU (Vulkan — Auto CPU Fallback)";
                    logger?.Report($"[*] Launching Kerkenez Summarization Engine v{manifest.EngineVersion} ({manifest.ModelId} {manifest.Quant}) on port {effectivePort} [{modeLabel}]...");

                    var psi = new ProcessStartInfo
                    {
                        FileName = binaryPath,
                        WorkingDirectory = bundleDir,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = false,
                        RedirectStandardError = false
                    };

                    var args = BuildBundleArguments(manifest, modelPath, host, effectivePort, cpuOnly);
                    foreach (var arg in args)
                    {
                        psi.ArgumentList.Add(arg);
                    }

                    Process? proc = null;
                    try
                    {
                        proc = Process.Start(psi);
                    }
                    catch (Exception ex)
                    {
                        logger?.Report($"[!] Failed to spawn Kerkenez Summarization Engine: {ex.Message}");
                        return false;
                    }

                    if (proc == null)
                    {
                        logger?.Report("[!] Failed to spawn Kerkenez Summarization Engine process.");
                        return false;
                    }

                    lock (_stateLock)
                    {
                        _process = proc;
                        _weStartedServer = true;
                        _startedConfigKey = configKey;
                        currentProc = proc;
                    }

                    AssignToJob(proc);
                }

                const int waitTimeoutSeconds = 45;
                var startTime = DateTime.UtcNow;
                while ((DateTime.UtcNow - startTime).TotalSeconds < waitTimeoutSeconds)
                {
                    if (ct.IsCancellationRequested)
                    {
                        StopInternal(logger);
                        return false;
                    }

                    if (currentProc.HasExited)
                    {
                        logger?.Report($"[!] Kerkenez Summarization Engine exited early with code {currentProc.ExitCode}");
                        lock (_stateLock)
                        {
                            if (_process == currentProc)
                            {
                                _process = null;
                                _weStartedServer = false;
                                _startedConfigKey = null;
                            }
                        }
                        return false;
                    }

                    if (await IsServerReadyAsync(host, effectivePort, healthEndpoint, ct))
                    {
                        logger?.Report($"[✓] Kerkenez Summarization Engine is ready and listening on http://{host}:{effectivePort}");
                        return true;
                    }

                    await Task.Delay(400, ct);
                }

                logger?.Report("[!] Timed out waiting for Kerkenez Summarization Engine to initialize.");
                StopInternal(logger);
                return false;
            }
            catch (OperationCanceledException)
            {
                StopInternal(logger);
                return false;
            }
            catch (Exception ex)
            {
                logger?.Report($"[!] Failed to launch Kerkenez Summarization Engine: {ex.Message}");
                return false;
            }
            finally
            {
                _lock.Release();
            }
        }

        public async Task<bool> StartAsync(
            string modelPath,
            int port = 8080,
            int ngl = 99,
            string host = "127.0.0.1",
            int contextSize = 8192,
            int waitTimeoutSeconds = 35,
            IProgress<string>? logger = null,
            CancellationToken ct = default)
        {
            string configKey = $"llama|{modelPath}|{host}|{port}|{ngl}|{contextSize}";
            bool ownsDifferentConfig;
            lock (_stateLock)
            {
                ownsDifferentConfig = _weStartedServer && _process != null && !_process.HasExited &&
                    !string.Equals(_startedConfigKey, configKey, StringComparison.OrdinalIgnoreCase);
            }

            // Fast-path: check if server is already running and responsive
            if (!ownsDifferentConfig && await IsServerReadyAsync(host, port, ct))
            {
                return true;
            }

            // Thread-safe mutex lock: Prevent duplicate concurrent server launches
            try
            {
                await _lock.WaitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                return false;
            }

            try
            {
                bool needRestartOwned;
                lock (_stateLock)
                {
                    needRestartOwned = _weStartedServer && _process != null && !_process.HasExited &&
                        !string.Equals(_startedConfigKey, configKey, StringComparison.OrdinalIgnoreCase);
                }
                if (needRestartOwned)
                {
                    StopInternal(logger);
                }

                // Re-check after acquiring lock in case another thread just initialized it
                if (await IsServerReadyAsync(host, port, ct))
                {
                    return true;
                }

                if (string.IsNullOrWhiteSpace(modelPath))
                {
                    logger?.Report("[!] No GGUF model path configured. Please select a model in Settings.");
                    return false;
                }

                if (!File.Exists(modelPath))
                {
                    logger?.Report($"[!] Model file not found at: {modelPath}");
                    return false;
                }

                if (ct.IsCancellationRequested)
                {
                    return false;
                }

                // If existing process exited or died, clean it up
                lock (_stateLock)
                {
                    if (_process != null && _process.HasExited)
                    {
                        try { _process.Dispose(); } catch { }
                        _process = null;
                        _weStartedServer = false;
                        _startedConfigKey = null;
                    }
                }

                // If process is already started and alive, wait for it to become ready
                Process? currentProc;
                lock (_stateLock)
                {
                    currentProc = _process;
                }

                if (currentProc == null || currentProc.HasExited)
                {
                    string exePath = ResolveLlamaServerExecutable();
                    string modelName = Path.GetFileName(modelPath);
                    int ctx = contextSize > 0 ? contextSize : 8192;
                    logger?.Report($"[*] Launching '{Path.GetFileName(exePath)}' with '{modelName}' on port {port} (GPU offload: {ngl} layers, context: {ctx})...");

                    var psi = new ProcessStartInfo
                    {
                        FileName = exePath,
                        Arguments = $"-m \"{modelPath}\" --port {port} --host {host} -ngl {ngl} -c {ctx} --parallel 1 --flash-attn on --cache-type-k q8_0 --cache-type-v q8_0 --reasoning off --no-webui -lv 0",
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = false,
                        RedirectStandardError = false
                    };

                    Process? proc = null;
                    try
                    {
                        proc = Process.Start(psi);
                    }
                    catch (Exception ex)
                    {
                        logger?.Report($"[!] Failed to spawn llama-server process: {ex.Message}");
                        return false;
                    }

                    if (proc == null)
                    {
                        logger?.Report("[!] Failed to spawn llama-server process.");
                        return false;
                    }

                    lock (_stateLock)
                    {
                        _process = proc;
                        _weStartedServer = true;
                        _startedConfigKey = configKey;
                        currentProc = proc;
                    }

                    // Bind child process to Windows Job Object for guaranteed cleanup on parent exit
                    AssignToJob(proc);
                }

                // Wait for server to become responsive on /health
                var startTime = DateTime.UtcNow;
                while ((DateTime.UtcNow - startTime).TotalSeconds < waitTimeoutSeconds)
                {
                    if (ct.IsCancellationRequested)
                    {
                        StopInternal(logger);
                        return false;
                    }

                    if (currentProc.HasExited)
                    {
                        logger?.Report($"[!] llama-server exited early with code {currentProc.ExitCode}");
                        lock (_stateLock)
                        {
                            if (_process == currentProc)
                            {
                                _process = null;
                                _weStartedServer = false;
                                _startedConfigKey = null;
                            }
                        }
                        return false;
                    }

                    if (await IsServerReadyAsync(host, port, ct))
                    {
                        logger?.Report($"[✓] llama-server is ready and listening on http://{host}:{port}");
                        return true;
                    }

                    await Task.Delay(400, ct);
                }

                logger?.Report("[!] Timed out waiting for llama-server to initialize.");
                StopInternal(logger);
                return false;
            }
            catch (OperationCanceledException)
            {
                StopInternal(logger);
                return false;
            }
            catch (Exception ex)
            {
                logger?.Report($"[!] Failed to launch llama-server: {ex.Message}");
                return false;
            }
            finally
            {
                _lock.Release();
            }
        }

        public void Stop(IProgress<string>? logger = null)
        {
            StopInternal(logger);
        }

        private void StopInternal(IProgress<string>? logger = null)
        {
            Process? procToKill = null;
            lock (_stateLock)
            {
                if (_weStartedServer && _process != null)
                {
                    procToKill = _process;
                    _process = null;
                    _weStartedServer = false;
                    _startedConfigKey = null;
                }
            }

            if (procToKill != null)
            {
                logger?.Report("[*] Freeing GPU VRAM: Stopping llama-server...");
                try
                {
                    if (!procToKill.HasExited)
                    {
                        procToKill.Kill(true);
                    }
                    logger?.Report("[✓] llama-server stopped. GPU VRAM released successfully.");
                }
                catch (Exception ex)
                {
                    logger?.Report($"[!] Error stopping llama-server: {ex.Message}");
                }
                finally
                {
                    try
                    {
                        procToKill.Dispose();
                    }
                    catch { }
                }
            }
            // Note: Never kill externally owned shared llama-server instances (e.g., started by KerkenezNews on shared port 18787).
        }

        public static void KillAnyRunningLlamaServer(IProgress<string>? logger = null)
        {
            try
            {
                var procs = Process.GetProcessesByName("llama-server");
                foreach (var p in procs)
                {
                    try
                    {
                        if (!p.HasExited)
                        {
                            logger?.Report("[*] Terminating running llama-server process to free VRAM...");
                            p.Kill(true);
                            p.WaitForExit(2000);
                        }
                        p.Dispose();
                    }
                    catch { }
                }
            }
            catch { }
        }

        public void Dispose()
        {
            Stop();
            if (_jobHandle != IntPtr.Zero)
            {
                CloseHandle(_jobHandle);
                _jobHandle = IntPtr.Zero;
            }
            _lock.Dispose();
        }
    }
}
