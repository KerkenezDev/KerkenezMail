using System;
using System.Runtime.InteropServices;
using System.Text;

namespace KerkenezMail.Services
{
    public static class WorkstationLockDetector
    {
        private const uint DESKTOP_SWITCHDESKTOP = 0x0100;
        private const int UOI_NAME = 2;

        public static Func<bool>? OverrideForTests { get; set; }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr OpenInputDesktop(uint dwFlags, bool fInherit, uint dwDesiredAccess);

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool GetUserObjectInformation(
            IntPtr hObj,
            int nIndex,
            [Out] StringBuilder pvInfo,
            int nLength,
            out int lpnLengthNeeded);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool CloseDesktop(IntPtr hDesktop);

        public static bool IsWorkstationLocked()
        {
            if (OverrideForTests != null)
            {
                return OverrideForTests();
            }

            IntPtr desktop = IntPtr.Zero;
            try
            {
                desktop = OpenInputDesktop(0, false, DESKTOP_SWITCHDESKTOP);
                if (desktop == IntPtr.Zero)
                {
                    // When locked or at UAC secure desktop, OpenInputDesktop fails or returns null
                    return true;
                }

                var sb = new StringBuilder(256);
                if (!GetUserObjectInformation(desktop, UOI_NAME, sb, sb.Capacity * 2, out _))
                {
                    return true;
                }

                string name = sb.ToString();
                return !string.Equals(name, "Default", StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return true;
            }
            finally
            {
                if (desktop != IntPtr.Zero)
                {
                    try { CloseDesktop(desktop); } catch { }
                }
            }
        }
    }
}
