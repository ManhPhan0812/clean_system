using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace CleanSystem
{
    internal sealed class LogHistoryEntry
    {
        public string FilePath { get; internal set; }
        public string FileName { get; internal set; }
        public DateTime TimestampUtc { get; internal set; }
        public string Kind { get; internal set; }
        public string Summary { get; internal set; }
        public long FreedBytes { get; internal set; }
        public int DeletedCount { get; internal set; }
        public string TimeText { get { return TimestampUtc.ToLocalTime().ToString("dd/MM/yyyy HH:mm:ss"); } }
        public string FreedText { get { return FreedBytes > 0 ? Format.Bytes(FreedBytes) : "—"; } }
    }

    internal sealed class LogHistorySummary
    {
        public List<LogHistoryEntry> Entries = new List<LogHistoryEntry>();
        public int TotalRuns { get { return Entries.Count; } }
        public long TotalFreedBytes { get { return Entries.Sum(e => e.FreedBytes); } }
        public int TotalDeletedItems { get { return Entries.Sum(e => e.DeletedCount); } }
    }

    internal static class LogHistory
    {
        private static bool IsManagedLogFile(string fileName)
        {
            if (String.IsNullOrEmpty(fileName)) return false;
            return (fileName.StartsWith("cleanup-", StringComparison.OrdinalIgnoreCase) && fileName.EndsWith(".tsv", StringComparison.OrdinalIgnoreCase)) ||
                   (fileName.StartsWith("command-", StringComparison.OrdinalIgnoreCase) && fileName.EndsWith(".log", StringComparison.OrdinalIgnoreCase)) ||
                   (fileName.StartsWith("recycle-bin-", StringComparison.OrdinalIgnoreCase) && fileName.EndsWith(".log", StringComparison.OrdinalIgnoreCase)) ||
                   (fileName.StartsWith("recycle-move-", StringComparison.OrdinalIgnoreCase) && fileName.EndsWith(".log", StringComparison.OrdinalIgnoreCase)) ||
                   (fileName.StartsWith("workspace-", StringComparison.OrdinalIgnoreCase) && fileName.EndsWith(".log", StringComparison.OrdinalIgnoreCase));
        }

        public static LogHistorySummary Load(string logDirectory)
        {
            var summary = new LogHistorySummary();
            if (String.IsNullOrWhiteSpace(logDirectory) || !Directory.Exists(logDirectory)) return summary;
            string[] files;
            try { files = Directory.GetFiles(logDirectory); }
            catch (Exception) { return summary; }

            foreach (string path in files)
            {
                string name = Path.GetFileName(path);
                if (!IsManagedLogFile(name)) continue;
                try
                {
                    LogHistoryEntry entry = ParseLogFile(path, name);
                    if (entry != null) summary.Entries.Add(entry);
                }
                catch (Exception) { }
            }
            summary.Entries = summary.Entries.OrderByDescending(e => e.TimestampUtc).ToList();
            return summary;
        }

        private static LogHistoryEntry ParseLogFile(string path, string name)
        {
            var info = new FileInfo(path);
            var entry = new LogHistoryEntry
            {
                FilePath = path,
                FileName = name,
                TimestampUtc = info.LastWriteTimeUtc,
                Summary = "Xem chi tiết nhật ký"
            };
            string text = ReadContent(path, 32768);
            string[] lines = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);

            if (name.StartsWith("cleanup-", StringComparison.OrdinalIgnoreCase))
            {
                entry.Kind = "Dọn file tạm";
                for (int i = lines.Length - 1; i >= 0; i--)
                {
                    string[] parts = lines[i].Split('\t');
                    if (parts.Length >= 5 && parts[1] == "END")
                    {
                        DateTime parsedTime;
                        if (DateTime.TryParse(parts[0], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out parsedTime))
                            entry.TimestampUtc = parsedTime.ToUniversalTime();
                        long bytes;
                        if (Int64.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out bytes))
                            entry.FreedBytes = bytes;
                        int deleted = ExtractInt(parts[4], @"deleted=(\d+)");
                        int dirs = ExtractInt(parts[4], @"deleted_dirs=(\d+)");
                        int skipped = ExtractInt(parts[4], @"skipped=(\d+)");
                        entry.DeletedCount = deleted;
                        entry.Summary = "Đã xóa " + deleted.ToString("N0") + " file" +
                            (dirs > 0 ? ", " + dirs.ToString("N0") + " thư mục rỗng" : "") +
                            " · bỏ qua " + skipped.ToString("N0");
                        break;
                    }
                }
            }
            else if (name.StartsWith("command-", StringComparison.OrdinalIgnoreCase))
            {
                entry.Kind = "Lệnh Other";
                string groupId = "";
                if (lines.Length > 0)
                {
                    var mBegin = Regex.Match(lines[0], @"BEGIN\s+(\S+)");
                    if (mBegin.Success) groupId = mBegin.Groups[1].Value;
                }
                int summaryDeleted = 0, summarySkipped = 0; bool hasSummary = false;
                string endLine = null;
                foreach (string line in lines)
                {
                    var mSum = Regex.Match(line, @"SUMMARY deleted=(\d+); skipped=(\d+)");
                    if (mSum.Success)
                    {
                        hasSummary = true;
                        Int32.TryParse(mSum.Groups[1].Value, out summaryDeleted);
                        Int32.TryParse(mSum.Groups[2].Value, out summarySkipped);
                    }
                    if (line.Contains(" END ")) endLine = line;
                }
                entry.DeletedCount = summaryDeleted;
                if (hasSummary)
                    entry.Summary = (groupId.Length > 0 ? groupId + " · " : "") + "Đã xóa " + summaryDeleted.ToString("N0") + " mục, bỏ qua " + summarySkipped.ToString("N0");
                else if (endLine != null)
                {
                    int exitCode = ExtractInt(endLine, @"exit=(-?\d+)");
                    entry.Summary = (groupId.Length > 0 ? groupId + " · " : "") + (endLine.Contains("precheck=") ? "Dừng bước kiểm tra" : "Mã thoát " + exitCode);
                }
                else if (groupId.Length > 0) entry.Summary = groupId;
            }
            else if (name.StartsWith("recycle-move-", StringComparison.OrdinalIgnoreCase))
            {
                entry.Kind = "Đưa vào Thùng rác";
                string target = "";
                if (lines.Length > 0)
                {
                    var mTarget = Regex.Match(lines[0], @"target=([^;]+)");
                    if (mTarget.Success) target = Path.GetFileName(mTarget.Groups[1].Value.Trim());
                }
                for (int i = lines.Length - 1; i >= 0; i--)
                {
                    if (lines[i].Contains(" END "))
                    {
                        int moved = ExtractInt(lines[i], @"moved=(\d+)");
                        // Moving to the Recycle Bin frees nothing; emptying the bin is logged and counted separately.
                        entry.Summary = (moved > 0 ? "Đã đưa vào Thùng rác (" + Format.Bytes(ExtractLong(lines[i], @"bytes=(\d+)")) + ")" : "Không đưa được vào Thùng rác") +
                            (target.Length > 0 ? " · " + target : "");
                        break;
                    }
                }
            }
            else if (name.StartsWith("recycle-bin-", StringComparison.OrdinalIgnoreCase))
            {
                entry.Kind = "Thùng rác";
                long beforeBytes = lines.Length > 0 ? ExtractLong(lines[0], @"bytes=(\d+)") : 0;
                for (int i = lines.Length - 1; i >= 0; i--)
                {
                    if (lines[i].Contains(" END "))
                    {
                        int deleted = ExtractInt(lines[i], @"deleted=(\d+)");
                        int skipped = ExtractInt(lines[i], @"skipped=(\d+)");
                        long remainingBytes = ExtractLong(lines[i], @"remaining_bytes=(\d+)");
                        entry.DeletedCount = deleted;
                        if (beforeBytes > remainingBytes) entry.FreedBytes = beforeBytes - remainingBytes;
                        entry.Summary = "Đã xóa " + deleted.ToString("N0") + " mục · bỏ qua " + skipped.ToString("N0");
                        break;
                    }
                }
            }
            else if (name.StartsWith("workspace-", StringComparison.OrdinalIgnoreCase))
            {
                entry.Kind = "Dự án cũ";
                for (int i = lines.Length - 1; i >= 0; i--)
                {
                    if (lines[i].Contains(" END "))
                    {
                        int folders = ExtractInt(lines[i], @"deleted_folders=(\d+)");
                        int skipped = ExtractInt(lines[i], @"skipped_entries=(\d+)");
                        entry.DeletedCount = folders;
                        entry.FreedBytes = ExtractLong(lines[i], @"bytes=(\d+)");
                        entry.Summary = "Đã xóa " + folders.ToString("N0") + " thư mục build" + (skipped > 0 ? " · bỏ qua " + skipped.ToString("N0") + " mục" : "");
                        break;
                    }
                }
            }
            return entry;
        }

        private static int ExtractInt(string input, string pattern)
        {
            var match = Regex.Match(input ?? "", pattern);
            int value;
            return match.Success && Int32.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out value) ? value : 0;
        }

        private static long ExtractLong(string input, string pattern)
        {
            var match = Regex.Match(input ?? "", pattern);
            long value;
            return match.Success && Int64.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out value) ? value : 0;
        }

        public static string ReadContent(string path, int maxChars = 65536)
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var reader = new StreamReader(stream, Encoding.UTF8, true))
            {
                if (stream.Length <= maxChars * 2) return reader.ReadToEnd();
                char[] head = new char[maxChars / 2];
                int headRead = reader.ReadBlock(head, 0, head.Length);
                stream.Seek(-Math.Min(stream.Length, maxChars / 2), SeekOrigin.End);
                var tailReader = new StreamReader(stream, Encoding.UTF8, false);
                tailReader.ReadLine(); // align to next line boundary
                string tail = tailReader.ReadToEnd();
                return new string(head, 0, headRead) + "\n\n... [Đã lược bớt phần giữa nhật ký dài] ...\n\n" + tail;
            }
        }

        public static int PurgeOldLogs(string logDirectory, int olderThanDays)
        {
            if (olderThanDays < 1) throw new ArgumentOutOfRangeException("olderThanDays");
            if (String.IsNullOrWhiteSpace(logDirectory) || !Directory.Exists(logDirectory)) return 0;
            if (PathPolicy.HasLinkedAncestor(logDirectory)) throw new IOException("Không xóa nhật ký qua đường dẫn liên kết.");
            DateTime cutoff = DateTime.UtcNow.AddDays(-olderThanDays);
            int deleted = 0;
            foreach (string path in Directory.GetFiles(logDirectory))
            {
                string name = Path.GetFileName(path);
                if (!IsManagedLogFile(name)) continue;
                try
                {
                    var info = new FileInfo(path);
                    if ((info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.ReadOnly | FileAttributes.System)) != 0) continue;
                    if (info.LastWriteTimeUtc < cutoff)
                    {
                        File.Delete(path);
                        deleted++;
                    }
                }
                catch (Exception) { }
            }
            return deleted;
        }
    }
}
