using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace CleanSystem
{
    internal sealed class EditorExtensions
    {
        public string Name { get; private set; }
        public string ExtensionsRoot { get; private set; }
        public string ProfilesDirectory { get; private set; }
        public string ProcessName { get; private set; }
        public EditorExtensions(string name, string extensionsRoot, string profilesDirectory, string processName)
        {
            Name = name; ExtensionsRoot = PathPolicy.Normalize(extensionsRoot); ProfilesDirectory = profilesDirectory; ProcessName = processName;
        }
    }

    internal sealed class OldExtensionVersion
    {
        public bool Selected { get; set; }
        public EditorExtensions Editor { get; internal set; }
        public string EditorName { get { return Editor.Name; } }
        public string Id { get; internal set; }
        public string Version { get; internal set; }
        public string CurrentVersion { get; internal set; }
        public string FolderPath { get; internal set; }
        public long Bytes { get; internal set; }
        public string SizeText { get { return Format.Bytes(Bytes); } }
    }

    internal sealed class ExtensionScanResult
    {
        public List<OldExtensionVersion> Items = new List<OldExtensionVersion>();
        public List<string> Warnings = new List<string>();
    }

    // Removes superseded extension versions (no profile lists the folder and a newer listed version
    // exists on disk) and the hidden .<guid> folders an editor left behind.
    internal sealed class ExtensionCleanup
    {
        private readonly List<EditorExtensions> editors;
        private readonly OtherRecycleService recycle;
        private readonly Func<string, bool> isRunning;

        public ExtensionCleanup(OtherRecycleService recycleService)
            : this(DefaultEditors(), recycleService, name => Cleaner.AnyProcessActive(name)) { }

        internal ExtensionCleanup(IEnumerable<EditorExtensions> editorList, OtherRecycleService recycleService, Func<string, bool> runningProbe)
        {
            editors = editorList.ToList(); recycle = recycleService; isRunning = runningProbe;
        }

        private static List<EditorExtensions> DefaultEditors()
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return new List<EditorExtensions> {
                new EditorExtensions("VS Code", Path.Combine(home, @".vscode\extensions"), Path.Combine(roaming, @"Code\User\profiles"), "Code"),
                new EditorExtensions("Cursor", Path.Combine(home, @".cursor\extensions"), Path.Combine(roaming, @"Cursor\User\profiles"), "Cursor")
            };
        }

        public bool IsRunning(EditorExtensions editor) { return isRunning(editor.ProcessName); }

        public ExtensionScanResult Scan(CancellationToken token)
        {
            var result = new ExtensionScanResult();
            foreach (var editor in editors)
            {
                try
                {
                    foreach (var item in FindOldVersions(editor))
                    {
                        long bytes; int count; bool partial;
                        DynamicOtherDiscovery.MeasureSubtree(item.FolderPath, token, out bytes, out count, out partial);
                        item.Bytes = bytes;
                        result.Items.Add(item);
                    }
                }
                catch (Exception e) { result.Warnings.Add(editor.Name + ": " + e.Message); }
            }
            result.Items = result.Items.OrderByDescending(i => i.Bytes).ToList();
            return result;
        }

        internal OtherRecycleOutcome Remove(OldExtensionVersion item, string logDirectory, IntPtr owner)
        {
            try
            {
                if (IsRunning(item.Editor)) return new OtherRecycleOutcome { Error = "Đóng " + item.EditorName + " trước khi dọn extension." };
                // The editor may have updated or rolled back since the list was shown.
                if (!FindOldVersions(item.Editor).Any(current => String.Equals(current.FolderPath, item.FolderPath, StringComparison.OrdinalIgnoreCase)))
                    return new OtherRecycleOutcome { Error = "Thư mục này không còn là bản cũ; hãy quét lại." };
            }
            catch (Exception e) { return new OtherRecycleOutcome { Error = e.Message }; }
            var group = new CleanupGroup("editor-extensions", item.EditorName + " · extension", "", item.Editor.ExtensionsRoot, true, CleanupRule.InspectOnly);
            return recycle.MoveCore(item.FolderPath, group, item.Bytes, logDirectory, owner);
        }

        // Throws rather than guessing when any profile's list cannot be fully understood.
        internal static List<OldExtensionVersion> FindOldVersions(EditorExtensions editor)
        {
            var found = new List<OldExtensionVersion>();
            string root = editor.ExtensionsRoot;
            if (!Directory.Exists(root)) return found;
            if (PathPolicy.HasLinkedAncestor(root)) throw new IOException("Thư mục extension là đường dẫn liên kết.");

            string defaultList = Path.Combine(root, "extensions.json");
            if (!File.Exists(defaultList)) throw new IOException("Không có extensions.json nên không xác định được bản đang dùng.");
            var lists = new List<string> { defaultList };
            if (Directory.Exists(editor.ProfilesDirectory))
                lists.AddRange(Directory.GetDirectories(editor.ProfilesDirectory).Select(d => Path.Combine(d, "extensions.json")).Where(File.Exists));

            var usedFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var newestInUse = new Dictionary<string, Version>(StringComparer.OrdinalIgnoreCase);
            foreach (string list in lists)
            {
                var entries = ReadJson(list) as object[];
                if (entries == null) throw new IOException("Danh sách extension không đúng định dạng: " + list);
                foreach (object entry in entries)
                {
                    string id = Text(Child(entry, "identifier"), "id");
                    string folder = Text(entry, "relativeLocation") ?? Text(Child(entry, "location"), "path") ?? Text(Child(entry, "location"), "fsPath");
                    if (folder != null) folder = folder.TrimEnd('/', '\\').Split('/', '\\').Last();
                    if (String.IsNullOrEmpty(id) || String.IsNullOrEmpty(folder)) throw new IOException("Danh sách extension thiếu thông tin: " + list);
                    usedFolders.Add(folder);
                    Version version;
                    if (!System.Version.TryParse(Text(entry, "version"), out version) || !Directory.Exists(Path.Combine(root, folder))) continue;
                    Version newest;
                    if (!newestInUse.TryGetValue(id, out newest) || version > newest) newestInUse[id] = version;
                }
            }

            foreach (string directory in Directory.GetDirectories(root))
            {
                string name = Path.GetFileName(directory);
                // Editors rename a version to .<guid> before deleting it, and also unpack new installs that way.
                // Removal requires the editor to be closed, so a remaining one is an unfinished delete or install.
                Guid ignored;
                bool leftover = name.StartsWith(".", StringComparison.Ordinal) && Guid.TryParseExact(name.Substring(1), "D", out ignored);
                if ((name.StartsWith(".", StringComparison.Ordinal) && !leftover) || usedFolders.Contains(name)) continue;
                if ((File.GetAttributes(PathPolicy.IOPath(directory)) & FileAttributes.ReparsePoint) != 0) continue;
                object manifest;
                try { manifest = ReadJson(Path.Combine(directory, "package.json")); }
                catch (Exception) { continue; }
                string publisher = Text(manifest, "publisher"), extension = Text(manifest, "name");
                if (String.IsNullOrEmpty(publisher) || String.IsNullOrEmpty(extension)) continue;
                string id = publisher + "." + extension;
                Version version, newest;
                if (!System.Version.TryParse(Text(manifest, "version"), out version)) continue;
                if (!leftover && (!newestInUse.TryGetValue(id, out newest) || version >= newest)) continue;
                found.Add(new OldExtensionVersion {
                    Selected = true, Editor = editor, Id = id, Version = version.ToString(),
                    CurrentVersion = leftover ? "Thư mục ẩn còn sót" : newestInUse[id].ToString(),
                    FolderPath = PathPolicy.Normalize(directory)
                });
            }
            return found;
        }

        private static object ReadJson(string path)
        {
            var serializer = new JavaScriptSerializer { MaxJsonLength = Int32.MaxValue };
            return serializer.DeserializeObject(File.ReadAllText(path, Encoding.UTF8));
        }

        private static object Child(object node, string key)
        {
            var map = node as Dictionary<string, object>;
            object value;
            return map != null && map.TryGetValue(key, out value) ? value : null;
        }

        private static string Text(object node, string key) { return Child(node, key) as string; }
    }
}
