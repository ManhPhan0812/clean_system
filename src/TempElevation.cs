using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;

namespace CleanSystem
{
    internal static class TempElevation
    {
        private static bool ValidDays(int days) { return days == 0 || days == 1 || days == 7 || days == 14 || days == 30; }
        public static bool TryReadArguments(string[] args, out int days)
        {
            string[] rows;
            return TryReadArguments(args, out days, out rows);
        }
        // rows are the system junk groups that were ticked before elevating; only those known ids are accepted.
        public static bool TryReadArguments(string[] args, out int days, out string[] rows)
        {
            days = 0; rows = new string[0];
            if (args.Length == 0 || args[0] != "--windows-temp-admin") return false;
            if (args.Length < 2 || args.Length > 3 || !Int32.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out days) || !ValidDays(days))
                throw new ArgumentException("Tham số mở Windows Temp không hợp lệ.");
            if (args.Length == 3)
            {
                rows = args[2].Split(',');
                if (!rows.All(SystemCleanup.NeedsAdministrator)) throw new ArgumentException("Tham số mở Windows Temp không hợp lệ.");
            }
            return true;
        }
        public static ProcessStartInfo CreateStartInfo(string executable, int days, IntPtr owner, params string[] rows)
        {
            if (!ValidDays(days)) throw new ArgumentOutOfRangeException("days");
            if (!rows.All(SystemCleanup.NeedsAdministrator)) throw new ArgumentException("Nhóm không được phép truyền sang bản quản trị.", "rows");
            string arguments = "--windows-temp-admin " + days.ToString(CultureInfo.InvariantCulture) + (rows.Length == 0 ? "" : " " + String.Join(",", rows));
            return new ProcessStartInfo(Path.GetFullPath(executable), arguments) {
                UseShellExecute = true, Verb = "runas", WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(executable)),
                ErrorDialog = false, ErrorDialogParentHandle = owner
            };
        }
    }
}
