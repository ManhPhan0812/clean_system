using System;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;

namespace CleanSystem
{
    internal static class SystemCleanup
    {
        // These folders also hold files that must stay (C:\Windows for MEMORY.DMP),
        // so every group is limited to its own file names and, except LiveKernelReports, to the top level.
        internal static bool IsRecursive(string groupId) { return groupId == "live-kernel-dumps"; }

        // Dumps are evidence for diagnosing blue screens, so bulk selection never ticks them.
        internal static bool IsDiagnosticDump(string groupId) { return groupId == "minidump" || groupId == "live-kernel-dumps" || groupId == "memory-dump"; }

        internal static bool NeedsAdministrator(string groupId) { return groupId == "cbs-logs" || IsDiagnosticDump(groupId); }

        internal static bool Matches(string groupId, string root, string path)
        {
            if (!PathPolicy.IsWithin(path, root)) return false;
            if (!IsRecursive(groupId) &&
                !String.Equals(Path.GetDirectoryName(PathPolicy.Normalize(path)), PathPolicy.Normalize(root), StringComparison.OrdinalIgnoreCase)) return false;
            string pattern;
            switch (groupId)
            {
                case "thumbnail-cache": pattern = @"^(thumbcache|iconcache)_.*\.db$"; break;
                case "cbs-logs": pattern = @"^CbsPersist_.*\.(log|cab)$"; break;
                case "minidump": case "live-kernel-dumps": pattern = @"\.dmp$"; break;
                case "memory-dump": pattern = @"^MEMORY\.DMP$"; break;
                default: return false;
            }
            return Regex.IsMatch(Path.GetFileName(path), pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        // Delivery Optimization and the component store must only be changed through Windows' own tools.
        // /ResetBase is deliberately omitted so installed updates can still be uninstalled.
        internal static ProcessStartInfo CreateDeepCleanStartInfo()
        {
            const string script =
                "Write-Host 'Don cache Delivery Optimization...'; " +
                "Delete-DeliveryOptimizationCache -Force; " +
                "Write-Host 'Don component store (WinSxS), co the mat vai phut...'; " +
                "& ([IO.Path]::Combine([Environment]::SystemDirectory, 'Dism.exe')) /Online /Cleanup-Image /StartComponentCleanup; " +
                "Write-Host 'Da chay xong. Xem ket qua phia tren roi dong cua so nay.'";
            string system = Environment.SystemDirectory;
            return new ProcessStartInfo(Path.Combine(system, @"WindowsPowerShell\v1.0\powershell.exe"), "-NoProfile -NoExit -Command \"" + script + "\"") {
                UseShellExecute = true, Verb = "runas", WorkingDirectory = system
            };
        }
    }
}
