using System;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace KerkenezMail.Services
{
    public static class ShortcutService
    {
        public static string StartMenuFolderPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Programs),
            "Kerkenez");

        public static string StartMenuShortcutPath => Path.Combine(
            StartMenuFolderPath,
            "Kerkenez Mail.lnk");

        public static string LegacyStartMenuShortcutPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Programs),
            "Kerkenez Mail.lnk");

        public static string DesktopShortcutPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            "Kerkenez Mail.lnk");

        public static bool ShortcutsExist =>
            File.Exists(StartMenuShortcutPath) ||
            File.Exists(LegacyStartMenuShortcutPath) ||
            File.Exists(DesktopShortcutPath);

        private static void CreateShortcutFile(dynamic shell, string shortcutPath, string exePath)
        {
            string dir = Path.GetDirectoryName(shortcutPath) ?? "";
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            dynamic shortcut = shell.CreateShortcut(shortcutPath);
            shortcut.TargetPath = exePath;
            shortcut.WorkingDirectory = Path.GetDirectoryName(exePath);
            shortcut.Description = "Kerkenez Mail - AI Email Assistant";
            shortcut.IconLocation = exePath + ",0";
            shortcut.Save();
        }

        public static bool CreateShortcuts(bool createDesktop = true, bool createStartMenu = true)
        {
            try
            {
                string exePath = Application.ExecutablePath;
                if (!File.Exists(exePath)) return false;

                Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
                if (shellType == null) return false;

                dynamic shell = Activator.CreateInstance(shellType)!;

                if (createStartMenu)
                {
                    CreateShortcutFile(shell, StartMenuShortcutPath, exePath);
                }

                if (createDesktop)
                {
                    CreateShortcutFile(shell, DesktopShortcutPath, exePath);
                }

                return true;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[ShortcutService] Error creating shortcuts: {ex.Message}");
                return false;
            }
        }

        public static void UpdateShortcutsIfMoved()
        {
            try
            {
                bool hasStartMenu = File.Exists(StartMenuShortcutPath);
                bool hasLegacyStartMenu = File.Exists(LegacyStartMenuShortcutPath);
                bool hasDesktop = File.Exists(DesktopShortcutPath);

                if (hasStartMenu || hasDesktop)
                {
                    CreateShortcuts(createDesktop: hasDesktop, createStartMenu: hasStartMenu);
                }

                if (hasLegacyStartMenu)
                {
                    string exePath = Application.ExecutablePath;
                    if (!File.Exists(exePath)) return;

                    Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
                    if (shellType == null) return;

                    dynamic shell = Activator.CreateInstance(shellType)!;
                    CreateShortcutFile(shell, LegacyStartMenuShortcutPath, exePath);
                }
            }
            catch { }
        }

        public static void DeleteShortcuts()
        {
            var candidatePaths = new[]
            {
                StartMenuShortcutPath,
                LegacyStartMenuShortcutPath,
                DesktopShortcutPath,
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), "Kerkenez Mail.lnk"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), "Kerkenez", "Kerkenez Mail.lnk"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), "Kerkenez Mail.lnk"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), "Kerkenez Mail.lnk"),
                // Legacy shortcuts cleanup
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Email Summarizer.lnk"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Email Summarizer.lnk"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), "Email Summarizer.lnk"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), "Email Summarizer.lnk"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), "Email Summarizer.lnk")
            };

            foreach (var path in candidatePaths)
            {
                try
                {
                    if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                    {
                        File.Delete(path);
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[ShortcutService] Error deleting shortcut at '{path}': {ex.Message}");
                }
            }

            try
            {
                if (Directory.Exists(StartMenuFolderPath) &&
                    !Directory.EnumerateFileSystemEntries(StartMenuFolderPath).Any())
                {
                    Directory.Delete(StartMenuFolderPath, recursive: false);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[ShortcutService] Error deleting empty Start Menu folder '{StartMenuFolderPath}': {ex.Message}");
            }
        }
    }
}
