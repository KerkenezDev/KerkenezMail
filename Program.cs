using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;
using KerkenezMail.Languages;
using KerkenezMail.Models;
using KerkenezMail.Services;
using KerkenezMail.UI;

namespace KerkenezMail
{
    static class Program
    {
        private const string TrayDaemonMutexName = @"Global\KerkenezMail_TrayDaemon_Mutex";
        private const string MainUiMutexName = @"Global\KerkenezMail_MainUI_Mutex";

        [STAThread]
        static void Main(string[] args)
        {
            ConfigService.CurrentVersionProvider = () => UninstallRegistrationService.CurrentVersion;
            MailFolderExtensions.DisplayNameResolver = folder => folder switch
            {
                MailFolderType.Inbox => Lang.T(StringKeys.NavInbox),
                MailFolderType.Sent => Lang.T(StringKeys.NavSent),
                MailFolderType.Archive => Lang.T(StringKeys.NavArchived),
                MailFolderType.Spam => Lang.T(StringKeys.NavSpam),
                MailFolderType.Trash => Lang.T(StringKeys.NavTrash),
                _ => folder.ToString()
            };

            // Ensure temp folder cleanup on process exit
            AppDomain.CurrentDomain.ProcessExit += (s, e) => ConfigService.CleanTempFolder();

            // 1. Handle --uninstall switch
            if (args != null && args.Any(a => a.Equals("--uninstall", StringComparison.OrdinalIgnoreCase) ||
                                              a.Equals("/uninstall", StringComparison.OrdinalIgnoreCase) ||
                                              a.Equals("-uninstall", StringComparison.OrdinalIgnoreCase)))
            {
                bool isQuiet = args.Any(a => a.Equals("--quiet", StringComparison.OrdinalIgnoreCase) ||
                                             a.Equals("/quiet", StringComparison.OrdinalIgnoreCase) ||
                                             a.Equals("-quiet", StringComparison.OrdinalIgnoreCase) ||
                                             a.Equals("--silent", StringComparison.OrdinalIgnoreCase) ||
                                             a.Equals("/silent", StringComparison.OrdinalIgnoreCase) ||
                                             a.Equals("-silent", StringComparison.OrdinalIgnoreCase) ||
                                             a.Equals("-s", StringComparison.OrdinalIgnoreCase) ||
                                             a.Equals("-q", StringComparison.OrdinalIgnoreCase));

                if (!isQuiet)
                {
                    ApplicationConfiguration.Initialize();
                    Application.EnableVisualStyles();
                    Application.SetCompatibleTextRenderingDefault(false);
                }
                HandleUninstall(isQuiet);
                return;
            }

            // Always ensure application registration in HKCU Uninstall key is created/updated (e.g. if app moved)
            UninstallRegistrationService.RegisterOrUpdate();

            // Record desktop executable path in db_meta so kmail can invoke --approve-send cleanly
            RecordAppExePathBestEffort();

            // 1B. Handle --approve-send switch (Non-focus-stealing desktop approval popup host)
            if (args != null && args.Any(a => a.Equals("--approve-send", StringComparison.OrdinalIgnoreCase) ||
                                              a.Equals("/approve-send", StringComparison.OrdinalIgnoreCase)))
            {
                SendApprovalHost.Run();
                return;
            }

            // 1C. Handle --open-draft <draftId> switch (Launched from "Edit in Kerkenez Mail")
            if (args != null)
            {
                for (int i = 0; i < args.Length - 1; i++)
                {
                    if (args[i].Equals("--open-draft", StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(args[i + 1]))
                    {
                        try
                        {
                            var mailDb = new MailDatabaseService(
                                ConfigService.MailDatabaseFilePath,
                                new MailDbKeyVaultService(ConfigService.MailDbKeyFilePath));
                            mailDb.SetDbMeta("pending_open_draft_id", args[i + 1].Trim());
                            MailDatabaseService.SignalExternalChange();
                        }
                        catch { }
                        break;
                    }
                }
            }

            // Ensure AUMID is registered for persistent Windows Action Center notifications
            NotificationService.EnsureRegistered();

            // 2. Handle --daemon or --tray switch (Background System Tray Daemon)
            bool isDaemonMode = args != null && args.Any(a => a.Equals("--daemon", StringComparison.OrdinalIgnoreCase) ||
                                                              a.Equals("/daemon", StringComparison.OrdinalIgnoreCase) ||
                                                              a.Equals("-daemon", StringComparison.OrdinalIgnoreCase) ||
                                                              a.Equals("--tray", StringComparison.OrdinalIgnoreCase) ||
                                                              a.Equals("/tray", StringComparison.OrdinalIgnoreCase) ||
                                                              a.Equals("-tray", StringComparison.OrdinalIgnoreCase));

            if (isDaemonMode)
            {
                RunDaemonMode();
                return;
            }

            // 3. Normal Execution (Main GUI Application)
            RunMainUiMode();
        }

        private static void RecordAppExePathBestEffort()
        {
            try
            {
                string exePath = Application.ExecutablePath;
                if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
                {
                    var mailDb = new MailDatabaseService(
                        ConfigService.MailDatabaseFilePath,
                        new MailDbKeyVaultService(ConfigService.MailDbKeyFilePath));
                    mailDb.SetDbMeta("app_exe_path", exePath);
                }
            }
            catch { }
        }

        private static void RunDaemonMode()
        {
            // Acquire single-instance mutex for tray daemon
            using var mutex = new Mutex(true, TrayDaemonMutexName, out bool createdNew);
            if (!createdNew)
            {
                // Another daemon instance is already active
                return;
            }

            try
            {
                NativeTrayDaemon.Run();
            }
            finally
            {
                try { mutex.ReleaseMutex(); } catch { }
            }
        }

        private static void RunMainUiMode()
        {
            // Check if another instance of the Main UI is already running
            using var mainMutex = new Mutex(true, MainUiMutexName, out bool createdNewMain);
            if (!createdNewMain)
            {
                // Focus the existing main window and exit
                FocusExistingMainWindow();
                return;
            }

            try
            {
                // Check if background tray daemon should be active
                var configService = new ConfigService();

                // Initialize Language / Localization
                string langCode = configService.Settings.Language;
                if (string.IsNullOrWhiteSpace(langCode))
                {
                    var sysLang = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
                    langCode = LanguageManager.Instance.AvailableLanguages.Any(l => l.Code.Equals(sysLang, StringComparison.OrdinalIgnoreCase))
                        ? sysLang
                        : "en";
                    configService.Settings.Language = langCode;
                }
                LanguageManager.Instance.SetLanguage(langCode);

                if (configService.Settings.AlwaysKeepOn)
                {
                    StartDaemonIfNotRunning();
                }

                ApplicationConfiguration.Initialize();
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);

                Application.Run(new MainForm(configService));
            }
            finally
            {
                ConfigService.CleanTempFolder();
                try { mainMutex.ReleaseMutex(); } catch { }
            }
        }

        private static void StartDaemonIfNotRunning()
        {
            try
            {
                bool daemonRunning = Mutex.TryOpenExisting(TrayDaemonMutexName, out var existingMutex);
                if (daemonRunning)
                {
                    existingMutex?.Dispose();
                    return;
                }

                Process.Start(new ProcessStartInfo
                {
                    FileName = Application.ExecutablePath,
                    Arguments = "--daemon",
                    CreateNoWindow = true,
                    UseShellExecute = false
                });
            }
            catch
            {
                // Fallback
            }
        }

        private static void FocusExistingMainWindow()
        {
            try
            {
                int currentPid = Process.GetCurrentProcess().Id;
                string currentExe = Application.ExecutablePath;
                string procName = Path.GetFileNameWithoutExtension(currentExe);

                var existingMain = Process.GetProcessesByName(procName)
                    .FirstOrDefault(p => p.Id != currentPid && p.MainWindowHandle != IntPtr.Zero);

                if (existingMain != null)
                {
                    NativeMethods.FocusMainWindow(existingMain);
                }
            }
            catch
            {
                // Fallback
            }
        }

        private static void HandleUninstall(bool isQuiet)
        {
            if (isQuiet)
            {
                try
                {
                    AppUninstallService.Uninstall();
                }
                catch { }
                return;
            }

            var res = MessageBox.Show(
                "Are you sure you want to uninstall Kerkenez Mail?\n\nThis will remove Desktop and Start Menu shortcuts, Windows startup entries, Add/Remove Programs registration, and delete all configuration and cached data from %APPDATA%\\Kerkenez\\mail.",
                "Uninstall Kerkenez Mail",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning);

            if (res == DialogResult.Yes)
            {
                bool success = AppUninstallService.Uninstall();
                if (success)
                {
                    MessageBox.Show(
                        "Kerkenez Mail shortcuts, startup entries, Windows Add/Remove registration, configuration, and data have been successfully removed.",
                        "Uninstall Complete",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Information);
                }
                else
                {
                    MessageBox.Show(
                        "Failed to completely remove all configuration files or shortcuts.",
                        "Uninstall Warning",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Warning);
                }
            }
        }
    }
}