using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace CleanSystem
{
    internal enum CleanupRule
    {
        Temporary,
        GradleDerived,
        GradleLogs,
        SafeCacheFolder,
        SafeSubcaches,
        BrowserSubcaches,
        StoreAppCache,
        SystemJunk,
        InspectOnly
    }

    internal sealed class CleanupGroup
    {
        public string Id { get; private set; }
        public string Name { get; private set; }
        public string Description { get; private set; }
        public string Root { get; internal set; }
        public bool Selected { get; set; }
        public bool IsDeveloper { get; private set; }
        public CleanupRule Rule { get; private set; }
        public bool CanClean { get { return Rule != CleanupRule.InspectOnly && BlockedReason == null; } }
        public string Guidance { get; private set; }
        public string Commands { get; internal set; }
        public string DocumentationUrl { get; private set; }
        // Policy carried by the group itself, so a row discovered at runtime
        // does not have to be added to the static switches in CommandRunner.
        // Null means "fall back to the reviewed mapping for this Id", which
        // keeps groups built by older callers (including tests) working.
        // Discovered rows leave both null and get EffectiveAction == None.
        public CommandAction? ActionOverride { get; private set; }
        public string RequiredToolOverride { get; private set; }
        public string Source { get; private set; }
        public string OwnerGuard { get; internal set; }
        public bool ProtectedFromRecycle { get; internal set; }
        public CommandAction EffectiveAction { get { return ActionOverride ?? CommandRunner.ActionFor(Id); } }
        public string EffectiveRequiredTool { get { return RequiredToolOverride ?? CommandRunner.ToolFor(Id); } }
        // A root resolved from the environment can fall outside C: keep the row visible but never measure or delete it.
        public string BlockedReason { get; internal set; }
        public bool Present { get; internal set; }
        public bool ToolPresent { get; internal set; }
        public string RequiredTool { get { return EffectiveRequiredTool; } }
        // Visible list filter: a row is relevant when its folder exists or the tool that would create it is installed.
        public bool Applicable { get { return Present || (RequiredTool != null && ToolPresent); } }
        public bool CanRunCommand { get { return IsDeveloper && BlockedReason == null && EffectiveAction != CommandAction.None && ToolPresent; } }
        public bool CanRecycle { get { return IsDeveloper && !ProtectedFromRecycle && BlockedReason == null && Present && Id != WindowsUpdateCache.GroupId; } }
        public bool CanRunRowAction { get { return IsDeveloper && BlockedReason == null && (CanRunCommand || CanClean || Present); } }
        public string RunButtonText
        {
            get
            {
                if (CanRunCommand) return CommandRunner.ButtonTextForAction(EffectiveAction, Id);
                if (CanClean) return "Dọn cache";
                return "Chi tiết…";
            }
        }
        public string RunHint
        {
            get
            {
                if (BlockedReason != null) return BlockedReason;
                string tool = RequiredTool;
                if (EffectiveAction != CommandAction.None && tool != null && !ToolPresent)
                {
                    if (CanClean) return "Chưa có " + tool + " trong PATH · bấm để quét và dọn trực tiếp các file cache đủ điều kiện.";
                    return "Cần cài " + tool + " và có trong PATH để chạy lệnh CLI · bấm để xem chi tiết hoặc chuyển vào Thùng rác.";
                }
                if (CanRunCommand) return "Chạy thao tác cho mục này sau khi xác nhận";
                if (CanClean) return "Quét và dọn riêng phần cache an toàn của thư mục này sau khi xác nhận";
                return "Xem các thư mục con lớn nhất, hướng dẫn dọn hoặc chuyển vào Thùng rác";
            }
        }
        public string AvailabilityText
        {
            get
            {
                if (BlockedReason != null) return BlockedReason;
                string tool = RequiredTool;
                if (Present) return tool != null && !ToolPresent ? "Có dữ liệu · cần " + tool + " trong PATH" : "";
                if (tool == null) return "Chưa có thư mục trên máy này";
                return ToolPresent ? "Chưa có dữ liệu · công cụ đã cài" : "Chưa cài công cụ · chưa có thư mục";
            }
        }
        internal void DetectEnvironment()
        {
            string tool = RequiredTool;
            Present = Directory.Exists(Root);
            ToolPresent = tool == null || ToolPresence.Has(tool);
        }
        internal void Block(string reason)
        {
            BlockedReason = reason; Selected = false;
        }
        public long TotalBytes { get; internal set; }
        public int TotalCount { get; internal set; }
        public int AgeSkippedCount { get; internal set; }
        public long AgeSkippedBytes { get; internal set; }
        public string AgeSkippedText { get { return AgeSkippedCount == 0 ? "" : "Giữ do tuổi file: " + AgeSkippedCount.ToString("N0") + " file (" + Format.Bytes(AgeSkippedBytes) + ")"; } }
        public bool Measured { get; internal set; }
        public bool Partial { get; internal set; }
        public string TotalSizeText { get { return Measured ? (Partial ? "≥ " : "") + Format.Bytes(TotalBytes) : "—"; } }
        public long SortableTotalBytes { get { return Measured ? TotalBytes : -1L; } }
        public string State { get; set; }
        public List<FileCandidate> Files { get; private set; }
        public long Bytes { get { return Files.Where(f => f.Included).Sum(f => f.Length); } }
        public long SortableCleanBytes { get { return CanClean && Measured ? Bytes : -1L; } }
        public string SizeText { get { return CanClean ? Format.Bytes(Bytes) : "—"; } }
        public int Count { get { return Files.Count(f => f.Included); } }
        public CleanupGroup(string id, string name, string description, string root,
            bool developer = false, CleanupRule rule = CleanupRule.Temporary, string guidance = "", string commands = "", string documentationUrl = "",
            CommandAction? action = null, string requiredTool = null, string source = null,
            string ownerGuard = null, bool protectedFromRecycle = false)
        {
            Id = id; Name = name; Description = description;
            Root = PathPolicy.Normalize(root);
            IsDeveloper = developer; Rule = rule; Guidance = guidance; Commands = commands; DocumentationUrl = documentationUrl;
            ActionOverride = action; RequiredToolOverride = requiredTool; Source = source;
            OwnerGuard = ownerGuard ?? ((rule == CleanupRule.GradleDerived || rule == CleanupRule.GradleLogs || id == "gradle-caches" || id == "gradle-daemon") ? "java" : null);
            ProtectedFromRecycle = protectedFromRecycle;
            Selected = id == "user-temp" || id == "windows-temp" || id == "fixture";
            if (!CanClean || developer) Selected = false;
            State = "Chưa quét"; Files = new List<FileCandidate>();
        }
    }

    internal sealed class FileCandidate
    {
        public bool Included { get; set; }
        public string Path { get; internal set; }
        public string Root { get; internal set; }
        public string GroupName { get; internal set; }
        public long Length { get; internal set; }
        public DateTime LastWriteUtc { get; internal set; }
        public DateTime CreatedUtc { get; internal set; }
        public uint Volume { get; internal set; }
        public ulong FileId { get; internal set; }
        public DateTime? ScanCutoffUtc { get; internal set; }
        public string FileName { get { return System.IO.Path.GetFileName(Path); } }
        public string Extension { get { return (System.IO.Path.GetExtension(Path) ?? "").ToLowerInvariant(); } }
        public string SizeText { get { return Format.Bytes(Length); } }
        public string ModifiedText { get { return LastWriteUtc.ToLocalTime().ToString("dd/MM/yyyy HH:mm"); } }
        public FileCandidate() { Included = true; }
    }

    internal sealed class ScanResult
    {
        public List<CleanupGroup> Groups = new List<CleanupGroup>();
        public int Inspected;
        public int Skipped;
        public bool Canceled;
        public bool Limited;
        public DateTime CutoffUtc;

        public long NonOverlappingMeasuredBytes()
        {
            var measured = Groups.Where(g => g.Measured).ToList();
            long sum = 0;
            foreach (var group in measured)
            {
                bool nestedInAnother = measured.Any(other => !Object.ReferenceEquals(other, group) && PathPolicy.IsWithin(group.Root, other.Root));
                if (!nestedInAnother) sum += group.TotalBytes;
            }
            return sum;
        }

        public static ScanResult MergeFolderScan(IEnumerable<CleanupGroup> displayedGroups, ScanResult update, string groupId)
        {
            if (update.Groups.Count != 1 || update.Groups[0].Id != groupId)
                throw new ArgumentException("Kết quả không khớp thư mục cần quét.");
            var groups = displayedGroups.ToList();
            int index = groups.FindIndex(g => g.Id == groupId);
            if (index < 0) throw new ArgumentException("Thư mục không có trong danh sách.");
            CleanupGroup replacement = update.Groups[0];
            replacement.Selected = replacement.CanClean && groups[index].Selected;
            // A canceled folder cannot supply deletion candidates; other completed folders remain usable.
            if (update.Canceled) replacement.Files.Clear();
            groups[index] = replacement;
            return new ScanResult {
                Groups = groups, CutoffUtc = update.CutoffUtc,
                Inspected = update.Inspected, Skipped = update.Skipped, Limited = update.Limited
            };
        }
    }

    internal sealed class CleanResult
    {
        public int Deleted;
        public int DeletedDirectories;
        public int Skipped;
        public long Bytes;
        public bool Canceled;
        public string LogPath;
        public string Error;
    }

    internal static class Format
    {
        public static string Bytes(long value)
        {
            string[] units = { "B", "KB", "MB", "GB", "TB" };
            double size = value < 0 ? 0 : value; int index = 0;
            while (size >= 1024 && index < units.Length - 1) { size /= 1024; index++; }
            return size.ToString(index == 0 ? "0" : "0.##", CultureInfo.GetCultureInfo("vi-VN")) + " " + units[index];
        }
    }

    internal static class PathPolicy
    {
        public static void EnableLongPaths()
        {
            AppContext.SetSwitch("Switch.System.IO.UseLegacyPathHandling", false);
            AppContext.SetSwitch("Switch.System.IO.BlockLongPaths", false);
        }
        public static string IOPath(string path)
        {
            if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) return path;
            string full = System.IO.Path.GetFullPath(path);
            return full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full.Substring(2) : @"\\?\" + full;
        }
        public static string DisplayPath(string path)
        {
            if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return @"\\" + path.Substring(8);
            return path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path.Substring(4) : path;
        }
        public static string Normalize(string path)
        {
            if (String.IsNullOrWhiteSpace(path)) throw new ArgumentException("Đường dẫn trống.");
            return System.IO.Path.GetFullPath(path).TrimEnd('\\', '/');
        }
        public static bool IsWithin(string path, string root)
        {
            return Normalize(path).StartsWith(Normalize(root) + "\\", StringComparison.OrdinalIgnoreCase);
        }
        public static bool HasLinkedAncestor(string path)
        {
            string current = Normalize(path);
            while (!String.IsNullOrEmpty(current))
            {
                if ((File.GetAttributes(IOPath(current)) & FileAttributes.ReparsePoint) != 0) return true;
                DirectoryInfo parent = Directory.GetParent(current);
                current = parent == null ? null : parent.FullName;
            }
            return false;
        }
        public static bool IsOnC(string path)
        {
            return String.Equals(System.IO.Path.GetPathRoot(Normalize(path)), @"C:\", StringComparison.OrdinalIgnoreCase);
        }
    }

    internal static class RootResolution
    {
        // Tools document their own cache variable; a set variable wins over the default path so the row
        // measures (and pins commands to) the cache the tool really uses. Invalid values keep the default.
        internal static string Resolve(string fallback, params string[] variables)
        {
            foreach (string variable in variables)
            {
                if (String.IsNullOrWhiteSpace(variable)) continue;
                string value;
                try { value = Environment.GetEnvironmentVariable(variable); }
                catch (Exception) { continue; }
                if (String.IsNullOrWhiteSpace(value)) continue;
                try
                {
                    value = Environment.ExpandEnvironmentVariables(value.Trim().Trim('"'));
                    if (!System.IO.Path.IsPathRooted(value)) continue;
                    return PathPolicy.Normalize(value);
                }
                catch (Exception) { }
            }
            return PathPolicy.Normalize(fallback);
        }
    }

    internal sealed class Cleaner
    {
        private readonly object sync = new object();
        private List<CleanupGroup> definitions;
        private HashSet<string> allowedRoots;
        private readonly bool requireCDrive;
        private bool cliDiscoveryCompleted;
        private readonly Func<bool> javaIsActive;
        private readonly Func<bool> dotnetIsActive;
        private readonly Func<bool> administrator;
        private const int CandidateLimit = 100000;
        private const int MeasureLimit = 2000000;

        // Production roots cannot be supplied by the UI or command-line arguments.
        public Cleaner(Func<bool> adminActivityProbe = null) : this(DefaultGroups(true), null, adminActivityProbe, true, true, null) { }
        internal Cleaner(Func<bool> adminActivityProbe, bool deferCliDiscovery)
            : this(DefaultGroups(!deferCliDiscovery), null, adminActivityProbe, true, !deferCliDiscovery, null) { }
        internal Cleaner(IEnumerable<CleanupGroup> groups, Func<bool> javaActivityProbe = null, Func<bool> adminActivityProbe = null, bool requireCDrive = false, bool discoveryCompleted = true, Func<bool> dotnetActivityProbe = null)
        {
            this.requireCDrive = requireCDrive;
            this.cliDiscoveryCompleted = discoveryCompleted;
            javaIsActive = javaActivityProbe ?? JavaMayBeActive;
            dotnetIsActive = dotnetActivityProbe ?? DotnetMayBeActive;
            administrator = adminActivityProbe ?? WindowsUpdateCache.IsAdministrator;
            ApplyDefinitions(groups.ToList());
        }

        private void ApplyDefinitions(List<CleanupGroup> updated)
        {
            foreach (var group in updated)
            {
                if (requireCDrive && !PathPolicy.IsOnC(group.Root)) group.Block("Ngoài ổ C · chỉ hiển thị, không quét");
                group.DetectEnvironment();
            }
            lock (sync)
            {
                definitions = updated;
                // Cleanup never receives a root from the UI: only reviewed, cleanable C roots can be deleted.
                allowedRoots = new HashSet<string>(definitions
                    .Where(g => g.CanClean && (!requireCDrive || PathPolicy.IsOnC(g.Root))).Select(g => g.Root), StringComparer.OrdinalIgnoreCase);
            }
        }

        // Complete slow CLI cache resolution asynchronously after UI startup so cold launch never blocks on child processes.
        public bool CompleteCliDiscovery()
        {
            lock (sync) { if (cliDiscoveryCompleted) return false; }
            var resolved = DefaultGroups(true);
            bool changed = false;
            lock (sync)
            {
                if (cliDiscoveryCompleted) return false;
                if (resolved.Count != definitions.Count) changed = true;
                else
                {
                    for (int i = 0; i < resolved.Count; i++)
                    {
                        if (!String.Equals(resolved[i].Id, definitions[i].Id, StringComparison.Ordinal) ||
                            !String.Equals(resolved[i].Root, definitions[i].Root, StringComparison.OrdinalIgnoreCase))
                        {
                            changed = true; break;
                        }
                    }
                }
                cliDiscoveryCompleted = true;
            }
            ApplyDefinitions(resolved);
            return changed;
        }

        // Re-detect presence after the user installs a tool or creates a cache folder, without restarting.
        public void RefreshEnvironment()
        {
            ToolPresence.Reset();
            lock (sync)
            {
                foreach (var group in definitions) group.DetectEnvironment();
            }
        }

        public List<CleanupGroup> NewGroups()
        {
            lock (sync)
            {
                return definitions.Select(g =>
                {
                    var copy = new CleanupGroup(g.Id, g.Name, g.Description, g.Root, g.IsDeveloper, g.Rule, g.Guidance, g.Commands, g.DocumentationUrl, g.ActionOverride, g.RequiredToolOverride, g.Source, g.OwnerGuard, g.ProtectedFromRecycle);
                    copy.BlockedReason = g.BlockedReason; copy.Present = g.Present; copy.ToolPresent = g.ToolPresent;
                    return copy;
                }).ToList();
            }
        }

        private static List<CleanupGroup> DefaultGroups(bool queryCliTools)
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            string common = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            var groups = new List<CleanupGroup> {
                new CleanupGroup("user-temp", "File tạm của bạn", "Dữ liệu tạm trong AppData · không gồm Downloads", Path.Combine(local, "Temp")),
                new CleanupGroup("windows-temp", "File tạm Windows", "Cấp quyền quản trị để quét và dọn các mục hạn chế", Path.Combine(windows, "Temp")),
                new CleanupGroup("user-wer-archive", "Báo cáo lỗi đã lưu", "Báo cáo chẩn đoán cũ của tài khoản hiện tại", Path.Combine(local, @"Microsoft\Windows\WER\ReportArchive")),
                new CleanupGroup("user-wer-queue", "Báo cáo lỗi đang chờ", "Có thể mất báo cáo chưa gửi · tùy chọn", Path.Combine(local, @"Microsoft\Windows\WER\ReportQueue")),
                new CleanupGroup("system-wer-archive", "Báo cáo lỗi hệ thống", "Báo cáo chẩn đoán cũ trong ProgramData", Path.Combine(common, @"Microsoft\Windows\WER\ReportArchive")),
                new CleanupGroup("system-wer-queue", "Báo cáo hệ thống đang chờ", "Có thể mất báo cáo chưa gửi · tùy chọn", Path.Combine(common, @"Microsoft\Windows\WER\ReportQueue")),
                new CleanupGroup("d3d-shader-cache", "DirectX · Shader Cache", "Cache shader DirectX · tự tạo lại khi mở game/ứng dụng · tùy chọn", Path.Combine(local, "D3DSCache")),
                new CleanupGroup("nvidia-dx-cache", "NVIDIA · DXCache", "Cache shader DirectX của NVIDIA · bỏ qua file đang mở · tùy chọn", Path.Combine(local, @"NVIDIA\DXCache")),
                new CleanupGroup("nvidia-gl-cache", "NVIDIA · GLCache", "Cache shader OpenGL của NVIDIA · bỏ qua file đang mở · tùy chọn", Path.Combine(local, @"NVIDIA\GLCache")),
                new CleanupGroup("amd-dx-cache", "AMD · DxCache", "Cache shader DirectX của AMD · bỏ qua file đang mở · tùy chọn", Path.Combine(local, @"AMD\DxCache")),
                new CleanupGroup("user-crash-dumps", "Crash Dumps ứng dụng (.dmp)", "File dump lỗi ứng dụng trong AppData · tùy chọn", Path.Combine(local, "CrashDumps")),
                new CleanupGroup("thumbnail-cache", "Cache ảnh thu nhỏ & biểu tượng", "Windows tự tạo lại · file Explorer đang mở sẽ được bỏ qua · tùy chọn", Path.Combine(local, @"Microsoft\Windows\Explorer"), rule: CleanupRule.SystemJunk),
                new CleanupGroup("cbs-logs", "Log cập nhật Windows cũ (CBS)", "Chỉ file CbsPersist đã đóng · cần quyền quản trị · tùy chọn", Path.Combine(windows, @"Logs\CBS"), rule: CleanupRule.SystemJunk),
                new CleanupGroup("minidump", "Minidump màn hình xanh", "Để tìm nguyên nhân lỗi · cần quyền quản trị · không nằm trong Chọn tất cả", Path.Combine(windows, "Minidump"), rule: CleanupRule.SystemJunk),
                new CleanupGroup("live-kernel-dumps", "Dump lỗi driver (LiveKernelReports)", "Để tìm nguyên nhân lỗi · cần quyền quản trị · không nằm trong Chọn tất cả", Path.Combine(windows, "LiveKernelReports"), rule: CleanupRule.SystemJunk),
                new CleanupGroup("memory-dump", "Memory dump (MEMORY.DMP)", "Chỉ đúng file MEMORY.DMP · cần quyền quản trị · không nằm trong Chọn tất cả", windows, rule: CleanupRule.SystemJunk)
            };
            groups.AddRange(DynamicOtherDiscovery.DiscoverMachineGroups(queryCliTools));
            // System temp/report roots are only in scope on C:. A developer root that resolves to another
            // drive stays visible (blocked) instead of disappearing, so a custom cache is explained, not hidden.
            groups.RemoveAll(g => !g.IsDeveloper && !PathPolicy.IsOnC(g.Root));
            return groups;
        }

        internal static readonly string[] AllowedSystemSuffixes = {
            @"\Temp", @"\WER\ReportArchive", @"\WER\ReportQueue",
            @"\D3DSCache", @"\NVIDIA\DXCache", @"\NVIDIA\GLCache", @"\AMD\DxCache", @"\CrashDumps",
            @"\Microsoft\Windows\Explorer", @"\Logs\CBS", @"\Minidump", @"\LiveKernelReports"
        };

        internal static string FolderResetCommand(string root)
        {
            string quoted = "'" + PathPolicy.Normalize(root).Replace("'", "''") + "'";
            // This is displayed/copied only. Validate the absolute target before the manual recursive delete.
            return "# PowerShell: xóa toàn bộ thư mục dưới đây (không qua Thùng rác)\n" +
                "& {\n" +
                "    $cleanSystemTarget = Get-Item -LiteralPath " + quoted + " -Force -ErrorAction Stop\n" +
                "    if (-not $cleanSystemTarget.PSIsContainer -or $cleanSystemTarget.FullName -ne " + quoted + ") { throw 'Sai thu muc dich.' }\n" +
                "    $cleanSystemAncestor = $cleanSystemTarget\n" +
                "    while ($null -ne $cleanSystemAncestor) {\n" +
                "        if ($cleanSystemAncestor.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Bo qua duong dan lien ket.' }\n" +
                "        $cleanSystemAncestor = $cleanSystemAncestor.Parent\n" +
                "    }\n" +
                "    Write-Host ('Xoa: ' + $cleanSystemTarget.FullName)\n" +
                "    Remove-Item -LiteralPath $cleanSystemTarget.FullName -Recurse -Force -ErrorAction Stop\n" +
                "}";
        }

        internal static bool MatchesRule(CleanupGroup group, string path)
        {
            if (!group.CanClean || !PathPolicy.IsWithin(path, group.Root)) return false;
            string relative = PathPolicy.Normalize(path).Substring(group.Root.Length + 1);
            if (group.Rule == CleanupRule.GradleLogs)
                return Regex.IsMatch(Path.GetFileName(path), @"^daemon-\d+\.out\.log$", RegexOptions.IgnoreCase);
            if (group.Rule == CleanupRule.GradleDerived)
                return Regex.IsMatch(relative, @"^(build-cache|jars|transforms)-\d+\\", RegexOptions.IgnoreCase) &&
                    !path.EndsWith(".lock", StringComparison.OrdinalIgnoreCase) && !Path.GetFileName(path).Equals("CACHEDIR.TAG", StringComparison.OrdinalIgnoreCase);
            if (group.Rule == CleanupRule.SafeCacheFolder)
                return !IsLockOrTagFile(path);
            if (group.Rule == CleanupRule.BrowserSubcaches)
                return OtherRecipeCatalog.MatchesBrowserSubcache(group.Root, path);
            if (group.Rule == CleanupRule.SafeSubcaches)
                return OtherRecipeCatalog.MatchesSafeSubcache(group.Id, group.Root, path);
            if (group.Rule == CleanupRule.StoreAppCache)
                return OtherRecipeCatalog.MatchesStoreAppCache(group.Root, path);
            if (group.Rule == CleanupRule.SystemJunk)
                return SystemCleanup.Matches(group.Id, group.Root, path);
            return true;
        }

        internal static bool IsLockOrTagFile(string path)
        {
            string name = Path.GetFileName(path);
            return path.EndsWith(".lock", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("lock", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("CACHEDIR.TAG", StringComparison.OrdinalIgnoreCase);
        }

        private bool IsOwnerBusy(CleanupGroup group, out string busyState, out string busyError)
        {
            busyState = null;
            busyError = null;
            if (group == null || !group.IsDeveloper) return false;
            if (String.Equals(group.OwnerGuard, "java", StringComparison.OrdinalIgnoreCase) ||
                group.Rule == CleanupRule.GradleDerived || group.Rule == CleanupRule.GradleLogs)
            {
                if (javaIsActive())
                {
                    busyState = "Chưa dọn được · Java/Gradle đang chạy";
                    busyError = "Java/Gradle đang chạy. Đóng IDE và dừng daemon, sau đó quét lại.";
                    return true;
                }
            }
            else if (String.Equals(group.OwnerGuard, "dotnet", StringComparison.OrdinalIgnoreCase))
            {
                if (dotnetIsActive())
                {
                    busyState = "Chưa dọn được · VS/.NET đang chạy";
                    busyError = "Visual Studio / MSBuild / dotnet đang chạy. Đóng IDE và dừng build trước khi dọn.";
                    return true;
                }
            }
            return false;
        }

        internal static bool JavaMayBeActive()
        {
            return AnyProcessActive("java", "javaw", "gradle", "studio64");
        }

        internal static bool DotnetMayBeActive()
        {
            return AnyProcessActive("devenv", "MSBuild", "dotnet", "rider64");
        }

        internal static bool AnyProcessActive(params string[] names)
        {
            foreach (string name in names)
            {
                var processes = Process.GetProcessesByName(name);
                bool active = processes.Length > 0;
                foreach (var process in processes) process.Dispose();
                if (active) return true;
            }
            return false;
        }

        public ScanResult Scan(int days, CancellationToken token, Action<int> progress, bool developer = false, string groupId = null)
        {
            if (days < 0 || days > 365) throw new ArgumentOutOfRangeException("days");
            // Zero disables age retention only. File identity, links, attributes and exclusive
            // deletion handles are still checked at scan/cleanup time.
            var result = new ScanResult { Groups = NewGroups().Where(g => g.IsDeveloper == developer).ToList(), CutoffUtc = days == 0 ? DateTime.MaxValue : DateTime.UtcNow.AddDays(-days) };
            if (groupId != null)
            {
                result.Groups = result.Groups.Where(g => String.Equals(g.Id, groupId, StringComparison.Ordinal)).ToList();
                if (result.Groups.Count != 1) throw new ArgumentException("Thư mục không thuộc phạm vi quét hiện tại.", "groupId");
                if (groupId == WindowsUpdateCache.GroupId && !administrator()) throw new UnauthorizedAccessException(WindowsUpdateCache.AccessWarning);
            }
            foreach (var group in result.Groups)
            {
                if (token.IsCancellationRequested) { result.Canceled = true; break; }
                if (group.BlockedReason != null) { group.State = group.BlockedReason; continue; }
                if (group.Id == WindowsUpdateCache.GroupId && !administrator()) { group.State = "Cần Run as administrator · không được truy cập"; continue; }
                if (!Directory.Exists(group.Root)) { group.State = "Không có / không truy cập được"; continue; }
                group.Measured = true;
                int skippedBefore = result.Skipped;
                int groupInspected = 0;
                bool limited = false;
                string busyState = null; string busyError = null;
                bool ownerBusy = group.CanClean && IsOwnerBusy(group, out busyState, out busyError);
                // InspectOnly/inventory groups do not allocate FileCandidate objects, so they can safely count up to MeasureLimit.
                // Store packages mix a few caches into a large tree; walk all of it and cap only the candidates.
                int entryLimit = (group.CanClean && !ownerBusy && group.Rule != CleanupRule.StoreAppCache) ? CandidateLimit : MeasureLimit;
                bool junk = group.Rule == CleanupRule.SystemJunk;
                bool topLevelOnly = junk && !SystemCleanup.IsRecursive(group.Id);
                try
                {
                    if (PathPolicy.HasLinkedAncestor(group.Root)) { group.State = "Bỏ qua thư mục liên kết"; group.Partial = true; result.Skipped++; continue; }
                    var pending = new Stack<string>(); pending.Push(group.Root);
                    while (pending.Count > 0 && !token.IsCancellationRequested && !limited)
                    {
                        string directory = pending.Pop();
                        try
                        {
                            // Ancestors above group.Root were verified once, and ReparsePoint children are never pushed;
                            // a single attribute check on directory itself catches mid-scan directory-to-junction swaps.
                            if ((File.GetAttributes(PathPolicy.IOPath(directory)) & FileAttributes.ReparsePoint) != 0) { result.Skipped++; group.Partial = true; continue; }
                            foreach (NativeFiles.DirectoryEntry found in NativeFiles.EnumerateEntries(directory))
                            {
                                if (token.IsCancellationRequested) break;
                                if (groupInspected >= entryLimit || group.Files.Count >= CandidateLimit) { limited = true; result.Limited = true; break; }
                                result.Inspected++; groupInspected++;
                                try
                                {
                                    FileAttributes attributes = found.Attributes;
                                    if (topLevelOnly && (attributes & FileAttributes.Directory) != 0) continue;
                                    if ((attributes & FileAttributes.ReparsePoint) != 0) { result.Skipped++; group.Partial = true; continue; }
                                    if ((attributes & FileAttributes.Directory) != 0) { pending.Push(found.FullPath); continue; }
                                    // Junk rows report only their own files, not everything else sharing the folder.
                                    if (junk && !MatchesRule(group, found.FullPath)) continue;
                                    group.TotalBytes += found.Length; group.TotalCount++;
                                    if (!group.CanClean || ownerBusy || !MatchesRule(group, found.FullPath)) continue;
                                    if (UnsafeAttributes(attributes)) { result.Skipped++; continue; }
                                    if (found.LastWriteUtc > result.CutoffUtc || found.CreatedUtc > result.CutoffUtc) { result.Skipped++; group.AgeSkippedCount++; group.AgeSkippedBytes += found.Length; continue; }
                                    FileCandidate file = NativeFiles.Snapshot(found.FullPath, group.Root, group.Name, false);
                                    if (file.LastWriteUtc > result.CutoffUtc || file.CreatedUtc > result.CutoffUtc) { result.Skipped++; group.AgeSkippedCount++; group.AgeSkippedBytes += file.Length; continue; }
                                    file.ScanCutoffUtc = result.CutoffUtc;
                                    group.Files.Add(file);
                                }
                                catch (Exception e) { if (!ExpectedFileError(e)) throw; result.Skipped++; group.Partial = true; }
                                finally { if (result.Inspected % 250 == 0 && progress != null) progress(result.Inspected); }
                            }
                        }
                        catch (Exception e) { if (!ExpectedFileError(e)) throw; result.Skipped++; group.Partial = true; }
                    }
                    group.Partial = group.Partial || limited || token.IsCancellationRequested;
                    group.State = limited ? "Quét một phần (giới hạn)" : token.IsCancellationRequested ? "Đã dừng" : ownerBusy ? busyState : !group.CanClean ? "Chỉ thống kê · xem Cách dọn" : result.Skipped > skippedBefore ? "Đã quét · có mục bỏ qua" : "Đã quét";
                    if (SystemCleanup.NeedsAdministrator(group.Id) && !administrator() && (group.Files.Count > 0 || result.Skipped > skippedBefore))
                        group.State = "Cần quyền quản trị để đọc đầy đủ và dọn";
                }
                catch (Exception e)
                {
                    if (!ExpectedFileError(e)) throw;
                    group.State = SystemCleanup.NeedsAdministrator(group.Id) && !administrator() ? "Cần quyền quản trị để đọc đầy đủ và dọn" : "Không truy cập được";
                    group.Partial = true; result.Skipped++;
                }
            }
            result.Canceled = token.IsCancellationRequested;
            return result;
        }

        public CleanResult Clean(IList<FileCandidate> files, DateTime cutoffUtc, string logDirectory, CancellationToken token, Action<int> progress, bool removeEmptyDirectories = false, IEnumerable<string> emptyDirectoryRoots = null)
        {
            var result = new CleanResult();
            List<CleanupGroup> snapshotDefinitions;
            HashSet<string> snapshotAllowedRoots;
            lock (sync)
            {
                snapshotDefinitions = definitions.ToList();
                snapshotAllowedRoots = new HashSet<string>(allowedRoots, StringComparer.OrdinalIgnoreCase);
            }
            try
            {
                Directory.CreateDirectory(logDirectory);
                result.LogPath = Path.Combine(logDirectory, "cleanup-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tsv");
                // Fail closed: no file is deleted unless the audit log can first be written.
                using (var stream = new FileStream(result.LogPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 4096, FileOptions.WriteThrough))
                using (var writer = new StreamWriter(stream, new UTF8Encoding(true)))
                {
                    writer.AutoFlush = true;
                    writer.WriteLine("time_utc\taction\tbytes\tpath\tdetail");
                    WriteLog(writer, "BEGIN", 0, "", "cutoff_utc=" + cutoffUtc.ToString("o") + "; planned=" + files.Count + "; empty_dirs=" + removeEmptyDirectories);
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    int processed = 0;
                    foreach (var file in files)
                    {
                        if (token.IsCancellationRequested) { result.Canceled = true; break; }
                        if (!file.Included) { processed++; continue; }
                        string error = null;
                        string busyState; string busyError;
                        CleanupGroup policy = snapshotDefinitions.FirstOrDefault(g => String.Equals(g.Root, file.Root, StringComparison.OrdinalIgnoreCase));
                        if (!snapshotAllowedRoots.Contains(file.Root) || !PathPolicy.IsWithin(file.Path, file.Root)) error = "Ngoài phạm vi cho phép.";
                        else if (policy == null || !MatchesRule(policy, file.Path)) error = "Mục này chỉ được thống kê hoặc không thuộc loại file được dọn.";
                        else if (IsOwnerBusy(policy, out busyState, out busyError)) error = busyError;
                        else if (!seen.Add(PathPolicy.Normalize(file.Path))) error = "File trùng lặp.";
                        else
                        {
                            WriteLog(writer, "ATTEMPT", file.Length, file.Path, "");
                            stream.Flush(true);
                            try { NativeFiles.DeleteUnchanged(file, file.ScanCutoffUtc.HasValue && file.ScanCutoffUtc.Value < cutoffUtc ? file.ScanCutoffUtc.Value : cutoffUtc); }
                            catch (Exception e) { if (!ExpectedFileError(e)) throw; error = e.Message; }
                        }
                        if (error == null)
                        {
                            result.Deleted++; result.Bytes += file.Length;
                            WriteLog(writer, "DELETED", file.Length, file.Path, "");
                        }
                        else { result.Skipped++; WriteLog(writer, "SKIPPED", file.Length, file.Path, error); }
                        processed++;
                        if (progress != null && (processed % 25 == 0 || processed == files.Count)) progress(processed);
                    }
                    if (removeEmptyDirectories && !result.Canceled)
                    {
                        var rootsToPrune = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var file in files) if (file.Included && !String.IsNullOrEmpty(file.Root)) rootsToPrune.Add(PathPolicy.Normalize(file.Root));
                        if (emptyDirectoryRoots != null)
                            foreach (string extraRoot in emptyDirectoryRoots) if (!String.IsNullOrWhiteSpace(extraRoot)) rootsToPrune.Add(PathPolicy.Normalize(extraRoot));
                        foreach (string root in rootsToPrune)
                        {
                            if (token.IsCancellationRequested) { result.Canceled = true; break; }
                            CleanupGroup policy = snapshotDefinitions.FirstOrDefault(g => String.Equals(g.Root, root, StringComparison.OrdinalIgnoreCase));
                            if (policy == null || policy.IsDeveloper || policy.Rule != CleanupRule.Temporary || !snapshotAllowedRoots.Contains(root)) continue;
                            PruneEmptySubdirectories(root, writer, stream, result, token);
                        }
                    }
                    WriteLog(writer, "END", result.Bytes, "", "deleted=" + result.Deleted + "; deleted_dirs=" + result.DeletedDirectories + "; skipped=" + result.Skipped + "; canceled=" + result.Canceled);
                    stream.Flush(true);
                }
            }
            catch (Exception e) { result.Error = "Đã dừng dọn dẹp: " + e.Message; }
            return result;
        }

        private static void PruneEmptySubdirectories(string root, StreamWriter writer, FileStream stream, CleanResult result, CancellationToken token)
        {
            try
            {
                if (!Directory.Exists(root) || PathPolicy.HasLinkedAncestor(root)) return;
                var visited = new List<string>();
                var pending = new Stack<string>();
                pending.Push(root);
                while (pending.Count > 0 && !token.IsCancellationRequested && visited.Count < CandidateLimit)
                {
                    string current = pending.Pop();
                    try
                    {
                        foreach (NativeFiles.DirectoryEntry entry in NativeFiles.EnumerateEntries(current))
                        {
                            if (token.IsCancellationRequested) break;
                            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                            if ((entry.Attributes & FileAttributes.Directory) != 0)
                            {
                                visited.Add(entry.FullPath);
                                pending.Push(entry.FullPath);
                            }
                        }
                    }
                    catch (Exception e) { if (!ExpectedFileError(e)) throw; }
                }
                // Bottom-up order: deepest subdirectories first, never touching root itself.
                for (int i = visited.Count - 1; i >= 0 && !token.IsCancellationRequested; i--)
                {
                    string dir = visited[i];
                    if (!PathPolicy.IsWithin(dir, root)) continue;
                    try
                    {
                        FileAttributes attrs = File.GetAttributes(PathPolicy.IOPath(dir));
                        if ((attrs & (FileAttributes.ReparsePoint | FileAttributes.System | FileAttributes.ReadOnly)) != 0) continue;
                        if (PathPolicy.HasLinkedAncestor(dir)) continue;
                        if (NativeFiles.TryRemoveEmptyDirectory(dir))
                        {
                            result.DeletedDirectories++;
                            WriteLog(writer, "DELETED_DIR", 0, dir, "");
                            stream.Flush(true);
                        }
                    }
                    catch (Exception e) { if (!ExpectedFileError(e)) throw; }
                }
            }
            catch (Exception e) { if (!ExpectedFileError(e)) throw; }
        }

        internal static bool UnsafeAttributes(FileAttributes attributes)
        {
            return (attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.System | FileAttributes.ReadOnly | FileAttributes.Offline)) != 0;
        }
        internal static bool ExpectedFileError(Exception e)
        {
            return e is IOException || e is UnauthorizedAccessException || e is System.Security.SecurityException || e is Win32Exception || e is ArgumentException || e is NotSupportedException;
        }
        private static void WriteLog(StreamWriter writer, string action, long bytes, string path, string detail)
        {
            writer.WriteLine(DateTime.UtcNow.ToString("o") + "\t" + action + "\t" + bytes + "\t" + Escape(path) + "\t" + Escape(detail));
        }
        private static string Escape(string value) { return value.Replace("\t", "\\t").Replace("\r", "\\r").Replace("\n", "\\n"); }
    }

    internal static class NativeFiles
    {
        internal struct DirectoryEntry
        {
            public string FullPath;
            public string Name;
            public FileAttributes Attributes;
            public long Length;
            public DateTime CreatedUtc;
            public DateTime LastWriteUtc;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FileTime { public uint Low; public uint High; }

        [StructLayout(LayoutKind.Sequential)]
        private struct FileInformation
        {
            public uint Attributes;
            public FileTime Creation, Access, Write;
            public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct Win32FindData
        {
            public FileAttributes FileAttributes;
            public FileTime CreationTime;
            public FileTime LastAccessTime;
            public FileTime LastWriteTime;
            public uint FileSizeHigh;
            public uint FileSizeLow;
            public uint Reserved0;
            public uint Reserved1;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string FileName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)]
            public string AlternateFileName;
        }

        private sealed class SafeFindHandle : SafeHandleZeroOrMinusOneIsInvalid
        {
            private SafeFindHandle() : base(true) { }
            protected override bool ReleaseHandle() { return FindClose(handle); }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string path, uint access, uint sharing, IntPtr security, uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation information);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint length, uint flags);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int informationClass, byte[] information, uint size);
        [DllImport("kernel32.dll", EntryPoint = "FindFirstFileExW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFindHandle FindFirstFileEx(string fileName, int infoLevelId, out Win32FindData data, int searchOp, IntPtr searchFilter, int additionalFlags);
        [DllImport("kernel32.dll", EntryPoint = "FindNextFileW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool FindNextFile(SafeFindHandle handle, out Win32FindData data);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool FindClose(IntPtr handle);
        [DllImport("kernel32.dll", EntryPoint = "RemoveDirectoryW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool RemoveDirectoryNative(string path);
        [DllImport("kernel32.dll", EntryPoint = "DeleteFileW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool DeleteFileNative(string path);

        // Single-pass kernel directory enumeration (FindExInfoBasic=1, FIND_FIRST_EX_LARGE_FETCH=2)
        // avoids 3 separate Win32 metadata calls per entry.
        internal static IEnumerable<DirectoryEntry> EnumerateEntries(string directory)
        {
            string normalized = PathPolicy.Normalize(directory);
            string pattern = PathPolicy.IOPath(normalized).TrimEnd('\\') + @"\*";
            Win32FindData data;
            using (SafeFindHandle find = FindFirstFileEx(pattern, 1, out data, 0, IntPtr.Zero, 2))
            {
                if (find.IsInvalid)
                {
                    int error = Marshal.GetLastWin32Error();
                    if (error == 2 || error == 18) yield break;
                    throw new Win32Exception(error);
                }
                do
                {
                    string name = data.FileName;
                    if (String.IsNullOrEmpty(name) || name == "." || name == "..") continue;
                    yield return new DirectoryEntry {
                        Name = name,
                        FullPath = Path.Combine(normalized, name),
                        Attributes = data.FileAttributes,
                        Length = (long)(((ulong)data.FileSizeHigh << 32) | data.FileSizeLow),
                        CreatedUtc = ToDateTimeSafe(data.CreationTime),
                        LastWriteUtc = ToDateTimeSafe(data.LastWriteTime)
                    };
                }
                while (FindNextFile(find, out data));
                int lastError = Marshal.GetLastWin32Error();
                if (lastError != 0 && lastError != 18) throw new Win32Exception(lastError);
            }
        }

        internal static bool TryRemoveEmptyDirectory(string directory)
        {
            return RemoveDirectoryNative(PathPolicy.IOPath(directory));
        }

        internal static void RemoveEmptyOrReparseDirectory(string directory)
        {
            if (!RemoveDirectoryNative(PathPolicy.IOPath(directory)))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        internal static void DeleteFileOrLink(string filePath)
        {
            if (!DeleteFileNative(PathPolicy.IOPath(filePath)))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        internal static bool IsUnsafeHandleMetadata(uint attributes, uint links)
        {
            return Cleaner.UnsafeAttributes((FileAttributes)attributes) || links != 1;
        }

        private static SafeFileHandle Open(string path, bool deleting)
        {
            // OPEN_REPARSE_POINT prevents following the final component; zero sharing blocks active readers/writers on deletion.
            var handle = CreateFile(PathPolicy.IOPath(path), deleting ? 0x00010080u : 0x00000080u, deleting ? 0u : 7u, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
            if (handle.IsInvalid) { int error = Marshal.GetLastWin32Error(); handle.Dispose(); throw new Win32Exception(error); }
            return handle;
        }
        public static FileCandidate Snapshot(string path, string root, string group, bool deleting)
        {
            using (var handle = Open(path, deleting)) { return Read(handle, path, root, group); }
        }
        private static FileCandidate Read(SafeFileHandle handle, string path, string root, string group)
        {
            FileInformation info;
            if (!GetFileInformationByHandle(handle, out info)) throw new Win32Exception(Marshal.GetLastWin32Error());
            if (IsUnsafeHandleMetadata(info.Attributes, info.Links)) throw new IOException("Bỏ qua file được bảo vệ hoặc có liên kết.");
            var buffer = new StringBuilder(32768);
            uint count = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 0);
            if (count == 0 || count >= buffer.Capacity) throw new IOException("Không xác minh được đường dẫn thực tế.");
            string actual = buffer.ToString();
            if (actual.StartsWith(@"\\?\", StringComparison.Ordinal)) actual = actual.Substring(4);
            if (!String.Equals(PathPolicy.Normalize(actual), PathPolicy.Normalize(path), StringComparison.OrdinalIgnoreCase) || !PathPolicy.IsWithin(actual, root))
                throw new IOException("Đường dẫn thực tế không thuộc phạm vi dọn dẹp.");
            return new FileCandidate {
                Path = PathPolicy.Normalize(path), Root = root, GroupName = group,
                Length = (long)(((ulong)info.SizeHigh << 32) | info.SizeLow),
                LastWriteUtc = ToDateTime(info.Write), CreatedUtc = ToDateTime(info.Creation),
                Volume = info.Volume, FileId = ((ulong)info.IndexHigh << 32) | info.IndexLow
            };
        }
        private static DateTime ToDateTime(FileTime time) { return DateTime.FromFileTimeUtc((long)(((ulong)time.High << 32) | time.Low)); }
        private static DateTime ToDateTimeSafe(FileTime time)
        {
            long raw = (long)(((ulong)time.High << 32) | time.Low);
            return raw <= 0 ? DateTime.MinValue : DateTime.FromFileTimeUtc(raw);
        }
        public static void DeleteUnchanged(FileCandidate expected, DateTime cutoffUtc)
        {
            if (PathPolicy.HasLinkedAncestor(expected.Path)) throw new IOException("Bỏ qua đường dẫn liên kết.");
            using (var handle = Open(expected.Path, true))
            {
                FileCandidate current = Read(handle, expected.Path, expected.Root, expected.GroupName);
                if (current.Volume != expected.Volume || current.FileId != expected.FileId || current.Length != expected.Length ||
                    current.LastWriteUtc != expected.LastWriteUtc || current.CreatedUtc != expected.CreatedUtc ||
                    current.LastWriteUtc > cutoffUtc || current.CreatedUtc > cutoffUtc)
                    throw new IOException("File đã thay đổi sau lần quét; hãy quét lại.");
                if (!SetFileInformationByHandle(handle, 4, new byte[] { 1 }, 1)) throw new Win32Exception(Marshal.GetLastWin32Error());
            }
        }
    }
}
