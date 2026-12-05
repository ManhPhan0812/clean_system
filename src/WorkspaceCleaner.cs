using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace CleanSystem
{
    internal sealed class WorkspaceArtifact
    {
        public bool Selected { get; set; }
        public string Path { get; internal set; }
        public string ProjectPath { get; internal set; }
        public string ProjectName { get; internal set; }
        public string ArtifactName { get; internal set; }
        public string Category { get; internal set; }
        public bool IsVirtualEnv { get; internal set; }
        public long Bytes { get; internal set; }
        public int FileCount { get; internal set; }
        public bool Partial { get; internal set; }
        public DateTime LastProjectWriteUtc { get; internal set; }
        public int IdleDays
        {
            get
            {
                if (LastProjectWriteUtc <= DateTime.MinValue) return 0;
                double days = (DateTime.UtcNow - LastProjectWriteUtc).TotalDays;
                return days < 0 ? 0 : (int)Math.Floor(days);
            }
        }
        public string SizeText { get { return (Partial ? "≥ " : "") + Format.Bytes(Bytes); } }
        public string LastActiveText
        {
            get
            {
                if (LastProjectWriteUtc <= DateTime.MinValue) return "Không rõ";
                int days = IdleDays;
                string date = LastProjectWriteUtc.ToLocalTime().ToString("dd/MM/yyyy");
                return (days == 0 ? "Hôm nay" : days.ToString("N0") + " ngày trước") + " · " + date;
            }
        }
        public string Description
        {
            get
            {
                return Category + " · " + FileCount.ToString("N0") + " file" + (IsVirtualEnv ? " · môi trường ảo (tùy chọn)" : "");
            }
        }
    }

    internal sealed class WorkspaceScanResult
    {
        public string WorkspaceRoot;
        public List<WorkspaceArtifact> Artifacts = new List<WorkspaceArtifact>();
        public int InspectedDirectories;
        public int Skipped;
        public bool Canceled;
        public bool Limited;
    }

    internal sealed class WorkspaceCleanResult
    {
        public int DeletedFolders;
        public int DeletedEntries;
        public int SkippedEntries;
        public long FreedBytes;
        public bool Canceled;
        public string LogPath;
        public string Error;
    }

    internal sealed class WorkspaceCleaner
    {
        private const int MaxDirectories = 250000;
        private const int MaxArtifactEntries = 1000000;
        private const int MaxProjectActivityFiles = 2000;

        public static void ValidateWorkspaceRoot(string root)
        {
            if (String.IsNullOrWhiteSpace(root)) throw new ArgumentException("Hãy chọn một thư mục chứa các dự án.");
            string normalized = PathPolicy.Normalize(root);
            if (!Path.IsPathRooted(normalized)) throw new ArgumentException("Đường dẫn thư mục dự án phải là đường dẫn tuyệt đối.");
            string driveRoot = PathPolicy.Normalize(Path.GetPathRoot(normalized));
            if (String.Equals(normalized, driveRoot, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Không quét trực tiếp gốc ổ đĩa (" + driveRoot + "). Hãy chọn một thư mục con chứa dự án, ví dụ D:\\Source.");
            if (!Directory.Exists(normalized)) throw new IOException("Thư mục đã chọn không tồn tại hoặc không truy cập được.");
            if (PathPolicy.HasLinkedAncestor(normalized)) throw new IOException("Không quét thư mục dự án đi qua đường dẫn liên kết (symlink/junction).");

            string[] forbiddenContainers = new[] {
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)
            };
            foreach (string forbidden in forbiddenContainers)
            {
                if (String.IsNullOrWhiteSpace(forbidden)) continue;
                string normForbidden = PathPolicy.Normalize(forbidden);
                if (String.Equals(normalized, normForbidden, StringComparison.OrdinalIgnoreCase) || PathPolicy.IsWithin(normalized, normForbidden))
                    throw new IOException("Không quét thư mục hệ thống hoặc AppData trong mục Dự án cũ: " + normForbidden);
            }
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!String.IsNullOrWhiteSpace(userProfile) && String.Equals(normalized, PathPolicy.Normalize(userProfile), StringComparison.OrdinalIgnoreCase))
                throw new IOException("Không quét trực tiếp toàn bộ thư mục tài khoản người dùng. Hãy chọn thư mục con chứa mã nguồn.");
        }

        internal static bool TryClassifyArtifact(string parentDir, string dirName, out string category, out bool isVirtualEnv)
        {
            category = null;
            isVirtualEnv = false;
            string lower = dirName.ToLowerInvariant();
            switch (lower)
            {
                case "node_modules":
                    if (HasMarkerFile(parentDir, "package.json")) { category = "Node.js · node_modules"; return true; }
                    return false;
                case ".next":
                case ".nuxt":
                case ".svelte-kit":
                case ".turbo":
                case ".angular":
                    if (HasMarkerFile(parentDir, "package.json")) { category = "Web framework · " + dirName; return true; }
                    return false;
                case "target":
                    if (HasMarkerFile(parentDir, "Cargo.toml")) { category = "Rust / Cargo · target"; return true; }
                    if (HasMarkerFile(parentDir, "pom.xml")) { category = "Java / Maven · target"; return true; }
                    return false;
                case "bin":
                case "obj":
                    if (HasProjectExtension(parentDir, ".csproj", ".fsproj", ".vbproj")) { category = ".NET · " + dirName; return true; }
                    return false;
                case ".dart_tool":
                    if (HasMarkerFile(parentDir, "pubspec.yaml")) { category = "Dart / Flutter · .dart_tool"; return true; }
                    return false;
                case "build":
                    if (HasMarkerFile(parentDir, "pubspec.yaml")) { category = "Flutter · build"; return true; }
                    if (HasMarkerFile(parentDir, "build.gradle") || HasMarkerFile(parentDir, "build.gradle.kts")) { category = "Gradle · build"; return true; }
                    return false;
                case ".gradle":
                    if (HasMarkerFile(parentDir, "build.gradle") || HasMarkerFile(parentDir, "build.gradle.kts") ||
                        HasMarkerFile(parentDir, "settings.gradle") || HasMarkerFile(parentDir, "settings.gradle.kts"))
                    { category = "Gradle cục bộ · .gradle"; return true; }
                    return false;
                case "__pycache__":
                case ".pytest_cache":
                case ".mypy_cache":
                case ".ruff_cache":
                    if (HasMarkerFile(parentDir, "pyproject.toml") || HasMarkerFile(parentDir, "requirements.txt") ||
                        HasMarkerFile(parentDir, "setup.py") || HasProjectExtension(parentDir, ".py"))
                    { category = "Python · " + dirName; return true; }
                    return false;
                case ".venv":
                case "venv":
                    if (HasMarkerFile(parentDir, "pyproject.toml") || HasMarkerFile(parentDir, "requirements.txt"))
                    { category = "Python · " + dirName; isVirtualEnv = true; return true; }
                    return false;
                default:
                    return false;
            }
        }

        private static bool HasMarkerFile(string directory, string fileName)
        {
            return File.Exists(PathPolicy.IOPath(Path.Combine(directory, fileName)));
        }

        private static bool HasProjectExtension(string directory, params string[] extensions)
        {
            try
            {
                foreach (NativeFiles.DirectoryEntry entry in NativeFiles.EnumerateEntries(directory))
                {
                    if ((entry.Attributes & FileAttributes.Directory) != 0) continue;
                    foreach (string ext in extensions)
                        if (entry.Name.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
            catch (Exception) { }
            return false;
        }

        private static bool IsIgnoredSourceContainer(string name)
        {
            string lower = name.ToLowerInvariant();
            return lower == ".git" || lower == ".hg" || lower == ".svn" || lower == ".vs" || lower == ".idea" ||
                lower == "$recycle.bin" || lower == "system volume information";
        }

        public WorkspaceScanResult Scan(string workspaceRoot, int minIdleDays, CancellationToken token, Action<int, string> progress)
        {
            if (minIdleDays < 0 || minIdleDays > 3650) throw new ArgumentOutOfRangeException("minIdleDays");
            ValidateWorkspaceRoot(workspaceRoot);
            string root = PathPolicy.Normalize(workspaceRoot);
            var result = new WorkspaceScanResult { WorkspaceRoot = root };
            var projectTimestamps = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
            var pending = new Stack<string>();
            pending.Push(root);

            while (pending.Count > 0 && !token.IsCancellationRequested)
            {
                if (result.InspectedDirectories >= MaxDirectories) { result.Limited = true; break; }
                string current = pending.Pop();
                result.InspectedDirectories++;
                if (progress != null && result.InspectedDirectories % 50 == 0) progress(result.InspectedDirectories, current);
                try
                {
                    if ((File.GetAttributes(PathPolicy.IOPath(current)) & FileAttributes.ReparsePoint) != 0) { result.Skipped++; continue; }
                    foreach (NativeFiles.DirectoryEntry entry in NativeFiles.EnumerateEntries(current))
                    {
                        if (token.IsCancellationRequested) break;
                        if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) { result.Skipped++; continue; }
                        if ((entry.Attributes & FileAttributes.Directory) == 0) continue;
                        if (IsIgnoredSourceContainer(entry.Name)) continue;

                        string category;
                        bool isVenv;
                        if (TryClassifyArtifact(current, entry.Name, out category, out isVenv))
                        {
                            DateTime lastWrite;
                            if (!projectTimestamps.TryGetValue(current, out lastWrite))
                            {
                                lastWrite = ComputeProjectLastWriteUtc(current, token);
                                projectTimestamps[current] = lastWrite;
                            }
                            long bytes; int files; bool partial;
                            MeasureArtifactDirectory(entry.FullPath, token, out bytes, out files, out partial);
                            if (token.IsCancellationRequested) break;
                            string relativeProject = String.Equals(current, root, StringComparison.OrdinalIgnoreCase)
                                ? Path.GetFileName(root)
                                : current.Substring(root.Length + 1);
                            var artifact = new WorkspaceArtifact
                            {
                                Path = PathPolicy.Normalize(entry.FullPath),
                                ProjectPath = PathPolicy.Normalize(current),
                                ProjectName = relativeProject,
                                ArtifactName = entry.Name,
                                Category = category,
                                IsVirtualEnv = isVenv,
                                Bytes = bytes,
                                FileCount = files,
                                Partial = partial,
                                LastProjectWriteUtc = lastWrite
                            };
                            if (minIdleDays == 0 || artifact.IdleDays >= minIdleDays)
                            {
                                artifact.Selected = !isVenv && minIdleDays > 0 && artifact.Bytes > 0;
                                result.Artifacts.Add(artifact);
                            }
                        }
                        else
                        {
                            pending.Push(entry.FullPath);
                        }
                    }
                }
                catch (Exception e) { if (!Cleaner.ExpectedFileError(e)) throw; result.Skipped++; }
            }
            result.Artifacts = result.Artifacts.OrderByDescending(a => a.Bytes).ThenBy(a => a.ProjectName, StringComparer.OrdinalIgnoreCase).ToList();
            result.Canceled = token.IsCancellationRequested;
            if (result.Canceled) result.Artifacts.Clear();
            return result;
        }

        private static DateTime ComputeProjectLastWriteUtc(string projectDir, CancellationToken token)
        {
            DateTime latest = DateTime.MinValue;
            int checkedFiles = 0;
            var stack = new Stack<string>();
            stack.Push(projectDir);
            while (stack.Count > 0 && !token.IsCancellationRequested && checkedFiles < MaxProjectActivityFiles)
            {
                string current = stack.Pop();
                try
                {
                    foreach (NativeFiles.DirectoryEntry entry in NativeFiles.EnumerateEntries(current))
                    {
                        if (token.IsCancellationRequested || checkedFiles >= MaxProjectActivityFiles) break;
                        if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                        if ((entry.Attributes & FileAttributes.Directory) != 0)
                        {
                            if (IsIgnoredSourceContainer(entry.Name)) continue;
                            string ignoredCat; bool ignoredVenv;
                            if (TryClassifyArtifact(current, entry.Name, out ignoredCat, out ignoredVenv)) continue;
                            stack.Push(entry.FullPath);
                        }
                        else
                        {
                            checkedFiles++;
                            if (entry.LastWriteUtc > latest) latest = entry.LastWriteUtc;
                        }
                    }
                }
                catch (Exception) { }
            }
            if (latest == DateTime.MinValue)
            {
                try { latest = Directory.GetLastWriteTimeUtc(PathPolicy.IOPath(projectDir)); } catch (Exception) { }
            }
            return latest;
        }

        private static void MeasureArtifactDirectory(string artifactPath, CancellationToken token, out long totalBytes, out int fileCount, out bool partial)
        {
            totalBytes = 0; fileCount = 0; partial = false;
            var pending = new Stack<string>();
            pending.Push(artifactPath);
            int inspected = 0;
            while (pending.Count > 0 && !token.IsCancellationRequested)
            {
                string current = pending.Pop();
                try
                {
                    foreach (NativeFiles.DirectoryEntry entry in NativeFiles.EnumerateEntries(current))
                    {
                        if (token.IsCancellationRequested) return;
                        inspected++;
                        if (inspected > MaxArtifactEntries) { partial = true; return; }
                        // Never follow junctions/symlinks (e.g. pnpm or workspace links inside node_modules).
                        if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                        if ((entry.Attributes & FileAttributes.Directory) != 0) pending.Push(entry.FullPath);
                        else { totalBytes += entry.Length; fileCount++; }
                    }
                }
                catch (Exception e) { if (!Cleaner.ExpectedFileError(e)) throw; partial = true; }
            }
        }

        public WorkspaceCleanResult Clean(string workspaceRoot, IList<WorkspaceArtifact> selectedArtifacts, string logDirectory, CancellationToken token, Action<int, string> progress)
        {
            var result = new WorkspaceCleanResult();
            try
            {
                ValidateWorkspaceRoot(workspaceRoot);
                string root = PathPolicy.Normalize(workspaceRoot);
                Directory.CreateDirectory(logDirectory);
                result.LogPath = Path.Combine(logDirectory, "workspace-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".log");
                using (var stream = new FileStream(result.LogPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 4096, FileOptions.WriteThrough))
                using (var writer = new StreamWriter(stream, new UTF8Encoding(true)))
                {
                    writer.AutoFlush = true;
                    writer.WriteLine(DateTime.UtcNow.ToString("o") + " BEGIN workspace=" + root + "; planned=" + selectedArtifacts.Count);
                    stream.Flush(true);
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    int index = 0;
                    foreach (WorkspaceArtifact artifact in selectedArtifacts)
                    {
                        if (token.IsCancellationRequested) { result.Canceled = true; break; }
                        index++;
                        if (progress != null) progress(index, artifact.ProjectName + @"\" + artifact.ArtifactName);
                        string target = PathPolicy.Normalize(artifact.Path);
                        string parent = Path.GetDirectoryName(target);
                        string name = Path.GetFileName(target);
                        string verifiedCategory; bool verifiedVenv;
                        if (!PathPolicy.IsWithin(target, root) || String.IsNullOrEmpty(parent))
                        {
                            result.SkippedEntries++;
                            writer.WriteLine(DateTime.UtcNow.ToString("o") + " SKIPPED " + target + "; Ngoài phạm vi thư mục gốc đã chọn.");
                            continue;
                        }
                        if (!seen.Add(target)) continue;
                        if (!Directory.Exists(PathPolicy.IOPath(target)))
                        {
                            writer.WriteLine(DateTime.UtcNow.ToString("o") + " SKIPPED " + target + "; Thư mục không còn tồn tại.");
                            continue;
                        }
                        if (PathPolicy.HasLinkedAncestor(target))
                        {
                            result.SkippedEntries++;
                            writer.WriteLine(DateTime.UtcNow.ToString("o") + " SKIPPED " + target + "; Phát hiện đường dẫn liên kết ở thư mục đích hoặc tổ tiên.");
                            continue;
                        }
                        if (!TryClassifyArtifact(parent, name, out verifiedCategory, out verifiedVenv))
                        {
                            result.SkippedEntries++;
                            writer.WriteLine(DateTime.UtcNow.ToString("o") + " SKIPPED " + target + "; Không xác minh được file nhận diện dự án ở thư mục cha.");
                            continue;
                        }

                        writer.WriteLine(DateTime.UtcNow.ToString("o") + " ATTEMPT " + target + "; expected_bytes=" + artifact.Bytes);
                        stream.Flush(true);

                        int deletedInFolder = 0, skippedInFolder = 0;
                        bool removedRoot = DeleteArtifactTree(target, token, ref deletedInFolder, ref skippedInFolder);
                        result.DeletedEntries += deletedInFolder;
                        result.SkippedEntries += skippedInFolder;
                        if (removedRoot)
                        {
                            result.DeletedFolders++;
                            result.FreedBytes += artifact.Bytes;
                            writer.WriteLine(DateTime.UtcNow.ToString("o") + " DELETED " + target + "; entries=" + deletedInFolder + "; bytes=" + artifact.Bytes);
                        }
                        else
                        {
                            writer.WriteLine(DateTime.UtcNow.ToString("o") + " PARTIAL " + target + "; deleted_entries=" + deletedInFolder + "; skipped_entries=" + skippedInFolder);
                        }
                        stream.Flush(true);
                    }
                    writer.WriteLine(DateTime.UtcNow.ToString("o") + " END deleted_folders=" + result.DeletedFolders + "; deleted_entries=" + result.DeletedEntries + "; skipped_entries=" + result.SkippedEntries + "; bytes=" + result.FreedBytes + "; canceled=" + result.Canceled);
                    stream.Flush(true);
                }
            }
            catch (Exception e) { result.Error = "Không thể hoàn tất dọn dự án: " + e.Message; }
            return result;
        }

        // Safely removes an artifact tree. Any junction or symlink INSIDE the artifact (such as pnpm links
        // inside node_modules) is unlinked directly without ever recursing into its target directory.
        private static bool DeleteArtifactTree(string directory, CancellationToken token, ref int deleted, ref int skipped)
        {
            if (token.IsCancellationRequested) return false;
            try
            {
                FileAttributes dirAttrs = File.GetAttributes(PathPolicy.IOPath(directory));
                if ((dirAttrs & FileAttributes.ReparsePoint) != 0)
                {
                    if ((dirAttrs & FileAttributes.ReadOnly) != 0)
                        File.SetAttributes(PathPolicy.IOPath(directory), dirAttrs & ~FileAttributes.ReadOnly);
                    NativeFiles.RemoveEmptyOrReparseDirectory(directory);
                    deleted++;
                    return true;
                }

                bool allChildrenRemoved = true;
                foreach (NativeFiles.DirectoryEntry entry in NativeFiles.EnumerateEntries(directory))
                {
                    if (token.IsCancellationRequested) return false;
                    try
                    {
                        FileAttributes attrs = entry.Attributes;
                        if ((attrs & FileAttributes.ReparsePoint) != 0)
                        {
                            if ((attrs & FileAttributes.ReadOnly) != 0)
                                File.SetAttributes(PathPolicy.IOPath(entry.FullPath), attrs & ~FileAttributes.ReadOnly);
                            if ((attrs & FileAttributes.Directory) != 0) NativeFiles.RemoveEmptyOrReparseDirectory(entry.FullPath);
                            else NativeFiles.DeleteFileOrLink(entry.FullPath);
                            deleted++;
                        }
                        else if ((attrs & FileAttributes.Directory) != 0)
                        {
                            if (!DeleteArtifactTree(entry.FullPath, token, ref deleted, ref skipped))
                                allChildrenRemoved = false;
                        }
                        else
                        {
                            if ((attrs & FileAttributes.ReadOnly) != 0)
                                File.SetAttributes(PathPolicy.IOPath(entry.FullPath), attrs & ~FileAttributes.ReadOnly);
                            NativeFiles.DeleteFileOrLink(entry.FullPath);
                            deleted++;
                        }
                    }
                    catch (Exception e)
                    {
                        if (!Cleaner.ExpectedFileError(e)) throw;
                        skipped++;
                        allChildrenRemoved = false;
                    }
                }
                if (!allChildrenRemoved || token.IsCancellationRequested) return false;
                if ((dirAttrs & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(PathPolicy.IOPath(directory), dirAttrs & ~FileAttributes.ReadOnly);
                NativeFiles.RemoveEmptyOrReparseDirectory(directory);
                deleted++;
                return true;
            }
            catch (Exception e)
            {
                if (!Cleaner.ExpectedFileError(e)) throw;
                skipped++;
                return false;
            }
        }
    }

    internal static class NativeFolderDialog
    {
        [ComImport, Guid("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7")]
        private class FileOpenDialogRCW { }

        [ComImport, Guid("42f85136-db7e-439c-85f1-e4075d135fc8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IFileOpenDialog
        {
            [PreserveSig] int Show(IntPtr parent);
            void SetFileTypes(uint cFileTypes, IntPtr rgFilterSpec);
            void SetFileTypeIndex(uint iFileType);
            void GetFileTypeIndex(out uint piFileType);
            void Advise(IntPtr pfde, out uint pdwCookie);
            void Unadvise(uint dwCookie);
            void SetOptions(uint fos);
            void GetOptions(out uint pfos);
            void SetDefaultFolder(IShellItem psi);
            void SetFolder(IShellItem psi);
            void GetFolder(out IShellItem ppsi);
            void GetCurrentSelection(out IShellItem ppsi);
            void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string pszName);
            void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string pszName);
            void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string pszTitle);
            void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string pszText);
            void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string pszLabel);
            void GetResult(out IShellItem ppsi);
        }

        public static string PickFolder(IntPtr owner, string title)
        {
            IFileOpenDialog dialog = null;
            IShellItem resultItem = null;
            try
            {
                dialog = (IFileOpenDialog)new FileOpenDialogRCW();
                uint options;
                dialog.GetOptions(out options);
                // FOS_PICKFOLDERS (0x20) | FOS_FORCEFILESYSTEM (0x40) | FOS_PATHMUSTEXIST (0x800) | FOS_DONTADDTORECENT (0x02000000)
                dialog.SetOptions(options | 0x00000020u | 0x00000040u | 0x00000800u | 0x02000000u);
                if (!String.IsNullOrEmpty(title)) dialog.SetTitle(title);
                int hr = dialog.Show(owner);
                if (hr < 0) return null; // Canceled (ERROR_CANCELLED = 0x800704C7)
                dialog.GetResult(out resultItem);
                if (resultItem == null) return null;
                IntPtr pszPath;
                // SIGDN_FILESYSPATH = 0x80058000
                Marshal.ThrowExceptionForHR(resultItem.GetDisplayName(0x80058000u, out pszPath));
                try { return Marshal.PtrToStringUni(pszPath); }
                finally { Marshal.FreeCoTaskMem(pszPath); }
            }
            finally
            {
                if (resultItem != null) Marshal.ReleaseComObject(resultItem);
                if (dialog != null) Marshal.ReleaseComObject(dialog);
            }
        }
    }
}
