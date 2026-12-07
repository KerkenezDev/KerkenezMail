using System;
using System.Diagnostics;
using System.Threading;
using Microsoft.Win32;

namespace KerkenezMail.Services
{
    public static class AppUninstallService
    {
        public static bool Uninstall()
        {
            try
            {
                // Remove Windows logon startup registry entry
                try
                {
                    using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true);
                    key?.DeleteValue("KerkenezMailTray", false);
                    key?.DeleteValue("EmailSummarizerTray", false);
                }
                catch { }

                // Remove Windows Uninstall / Add-Remove Programs registration
                UninstallRegistrationService.Unregister();

                // Remove Desktop and Start Menu shortcuts
                ShortcutService.DeleteShortcuts();

                // Clean temporary folder
                ConfigService.CleanTempFolder();

                // Remove kmail.exe and clean shared suite bin PATH entry only if folder becomes empty
                try
                {
                    KmailInstallerService.Uninstall(removePathIfEmpty: true);
                }
                catch { }

                // Signal background daemon to exit cleanly so mailcache.db / dbkey.dat handles are released before removal
                try
                {
                    if (EventWaitHandle.TryOpenExisting(NativeTrayDaemon.ExitEventName, out var exitEvt))
                    {
                        exitEvt.Set();
                        exitEvt.Dispose();
                        Thread.Sleep(500);
                    }
                }
                catch { }

                return ConfigService.DeleteAppDataFolder();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[AppUninstallService] Error during uninstall: {ex.Message}");
                return false;
            }
        }
    }
}
