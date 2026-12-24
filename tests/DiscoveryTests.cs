using System;
using System.IO;
using System.Linq;
using System.Threading;
using CleanSystem;

internal static class DiscoveryTests
{
    private static string sandbox;

    public static void RunAll(string parent, Action<string, Action> run)
    {
        sandbox = Path.Combine(parent, "discovery-fixtures");
        Directory.CreateDirectory(sandbox);
        run("tool query resolves a Go cache, query failure falls back to the variable", TestToolCacheResolution);
        run("discovered rows are InspectOnly, deduplicated and never runnable", TestDiscoveredRows);
        run("discovered rows outside C are blocked, never measured or deleted", TestDiscoveredOffDriveBlocked);
        run("a group with an explicit policy override runs its own command, not the Id mapping", TestPolicyOverride);
        run("dynamic machine Other discovery omits absent tools, surfaces present apps/caches, and protects system roots", TestDynamicMachineOtherDiscovery);
        run("SafeSubcaches and BrowserSubcaches strictly protect user profiles, cookies, tdata, and project folders", TestSafeSubcacheAndBrowserRules);
        run("Other recycle sink refuses permanent fallback and service enforces protected roots and durable audit", TestOtherRecycleSafetyAndAudit);
        run("old extension cleanup keeps versions any profile uses, waits for the editor and fails closed", TestOldExtensionVersions);
    }

    private static string Extension(string root, string folder, string name, string version)
    {
        string path = Path.Combine(root, folder);
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "package.json"), "{\"publisher\":\"Pub\",\"name\":\"" + name + "\",\"version\":\"" + version + "\"}");
        return PathPolicy.Normalize(path);
    }

    private static string Listed(string folder, string name, string version)
    {
        return "{\"identifier\":{\"id\":\"pub." + name + "\"},\"version\":\"" + version + "\",\"relativeLocation\":\"" + folder + "\"}";
    }

    private static void TestOldExtensionVersions()
    {
        string root = Folder("extensions"), profiles = Folder("extension-profiles");
        string old = Extension(root, "pub.tool-1.9.0", "tool", "1.9.0");
        Extension(root, "pub.tool-1.10.0", "tool", "1.10.0");
        Extension(root, "pub.tool-2.0.0", "tool", "2.0.0");                  // newer than anything in use
        Extension(root, "pub.shared-1.0.0", "shared", "1.0.0");              // still used by a profile
        Extension(root, "pub.shared-2.0.0", "shared", "2.0.0");
        Extension(root, "pub.orphan-1.0.0", "orphan", "1.0.0");              // not listed, no replacement
        Extension(root, "pub.gone-1.0.0", "gone", "1.0.0");                  // replacement listed but missing on disk
        Extension(root, ".staging", "tool", "0.1.0");
        string leftover = Extension(root, ".791165ce-d40a-4b20-8b0a-59cba438d651", "removed", "3.0.0");
        string list = Path.Combine(root, "extensions.json");
        File.WriteAllText(list, "[" + Listed("pub.tool-1.10.0", "tool", "1.10.0") + "," + Listed("pub.shared-2.0.0", "shared", "2.0.0") + "," + Listed("pub.gone-2.0.0", "gone", "2.0.0") + "]");
        string profile = Path.Combine(profiles, "p1"); Directory.CreateDirectory(profile);
        File.WriteAllText(Path.Combine(profile, "extensions.json"), "[" + Listed("pub.shared-1.0.0", "shared", "1.0.0") + "]");

        var editor = new EditorExtensions("Editor", root, profiles, "editor");
        var backend = new MockOtherRecycleBackend();
        bool running = true;
        var cleanup = new ExtensionCleanup(new[] { editor }, new OtherRecycleService(backend), name => running);
        var scan = cleanup.Scan(CancellationToken.None);
        Assert(scan.Warnings.Count == 0 && scan.Items.Count == 2 && scan.Items.Any(i => i.FolderPath == leftover), "Hidden leftover folder was not offered.");
        var superseded = scan.Items.SingleOrDefault(i => i.FolderPath == old);
        Assert(superseded != null && superseded.CurrentVersion == "1.10.0" && superseded.Bytes > 0, "Old version detection picked the wrong folders.");

        string logs = Path.Combine(sandbox, "logs-extensions");
        Assert(!cleanup.Remove(superseded, logs, IntPtr.Zero).Moved && backend.LastPath == null, "Removed while the editor was running.");
        running = false;
        Assert(cleanup.Remove(superseded, logs, IntPtr.Zero).Moved && backend.LastPath == old, "Old version was not sent to the Recycle Bin.");

        backend.LastPath = null;
        File.WriteAllText(list, "[" + Listed("pub.tool-1.9.0", "tool", "1.9.0") + "]");
        Assert(!cleanup.Remove(superseded, logs, IntPtr.Zero).Moved && backend.LastPath == null, "A rolled-back version was removed from a stale list.");

        File.WriteAllText(Path.Combine(profile, "extensions.json"), "{broken");
        var broken = cleanup.Scan(CancellationToken.None);
        Assert(broken.Items.Count == 0 && broken.Warnings.Count == 1, "An unreadable profile list did not stop cleanup.");
    }

    private static void Assert(bool condition, string message) { if (!condition) throw new Exception(message); }

    private static string Folder(string name)
    {
        string path = Path.Combine(sandbox, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TestToolCacheResolution()
    {
        string queried = Folder("tool-go-modcache");
        string fallback = Folder("env-go-modcache");
        var saved = SystemDiscovery.QueryToolOutput;
        try
        {
            SystemDiscovery.QueryToolOutput = (tool, args) => tool == "go" && args == "env GOMODCACHE" ? queried : null;
            Assert(SystemDiscovery.ResolveToolCache("go", "env GOMODCACHE", fallback, "GOMODCACHE") == PathPolicy.Normalize(queried),
                "Tool answer did not win over the fallback path.");
            SystemDiscovery.QueryToolOutput = (tool, args) => "not-a-path";
            string previous = Environment.GetEnvironmentVariable("GOMODCACHE");
            try
            {
                Environment.SetEnvironmentVariable("GOMODCACHE", fallback);
                Assert(SystemDiscovery.ResolveToolCache("go", "env GOMODCACHE", Path.Combine(sandbox, "unused-default"), "GOMODCACHE") == PathPolicy.Normalize(fallback),
                    "Unusable tool answer did not fall back to the environment variable.");
            }
            finally { Environment.SetEnvironmentVariable("GOMODCACHE", previous); }
            SystemDiscovery.QueryToolOutput = (tool, args) => { throw new InvalidOperationException("query failed"); };
            Assert(SystemDiscovery.ResolveToolCache("go", "env GOMODCACHE", fallback, "GOMODCACHE") == PathPolicy.Normalize(fallback),
                "Throwing tool query did not fall back to the default path.");
        }
        finally { SystemDiscovery.QueryToolOutput = saved; }
    }

    private static void TestDiscoveredRows()
    {
        string home = Folder("fake-home");
        string cacheLike = Path.Combine(home, ".my-cache");
        Directory.CreateDirectory(cacheLike);
        File.WriteAllText(Path.Combine(cacheLike, "data.bin"), "cached");
        string sensitive = Path.Combine(home, ".ssh");
        Directory.CreateDirectory(sensitive);
        string known = Folder("known-cache");
        string npmCache = Folder("npm-cache");
        var saved = SystemDiscovery.QueryToolOutput;
        try
        {
            SystemDiscovery.QueryToolOutput = (tool, args) =>
            {
                if (tool == "npm") return npmCache;
                if (tool == "pip") return known;
                return null;
            };
            var groups = SystemDiscovery.DiscoverExtraGroups(home, new[] { known });
            Assert(groups.Any(g => g.Root == PathPolicy.Normalize(npmCache) && g.Id == "discovered-npm-cache"), "npm tool cache was not discovered.");
            Assert(groups.Any(g => g.Root == PathPolicy.Normalize(cacheLike)), "Cache-like home folder was not discovered.");
            Assert(!groups.Any(g => g.Root == PathPolicy.Normalize(known)), "Known root was discovered a second time.");
            Assert(!groups.Any(g => g.Root == PathPolicy.Normalize(sensitive)), "Non-cache home folder was surfaced as a cache.");
            Assert(groups.All(g => g.IsDeveloper && g.Rule == CleanupRule.InspectOnly && !g.CanClean && g.EffectiveAction == CommandAction.None && !g.CanRunCommand),
                "A discovered row was cleanable or runnable.");
            bool rejected = false;
            try { new CommandRunner(groups, false, name => null, () => false, () => false).Prepare(groups[0].Id); }
            catch (ArgumentException) { rejected = true; }
            Assert(rejected, "CommandRunner accepted a discovered row.");
            var engine = new Cleaner(groups);
            var scanned = engine.Scan(0, CancellationToken.None, null, true).Groups.Single(g => g.Root == PathPolicy.Normalize(cacheLike));
            Assert(scanned.Measured && scanned.TotalCount == 1 && scanned.Files.Count == 0, "Discovered row was not measured, or it produced deletion candidates.");
        }
        finally { SystemDiscovery.QueryToolOutput = saved; }
    }

    private static void TestDiscoveredOffDriveBlocked()
    {
        var groups = new[]
        {
            new CleanupGroup("discovered-off-drive", "Off-drive cache", "", @"D:\clean-system-discovered", true, CleanupRule.InspectOnly)
        };
        var engine = new Cleaner(groups, null, null, true);
        var blocked = engine.NewGroups().Single();
        Assert(blocked.BlockedReason != null && !blocked.CanClean && !blocked.CanRunCommand && !blocked.Selected, "Off-drive discovered row was not blocked.");
        var scan = engine.Scan(0, CancellationToken.None, null, true);
        Assert(scan.Groups.Count == 1 && !scan.Groups[0].Measured, "Scan measured an off-drive discovered row.");
    }

    private static void TestPolicyOverride()
    {
        string root = Folder("override-root");
        File.WriteAllText(Path.Combine(root, "file.txt"), "data");
        var group = new CleanupGroup("custom-id", "Custom", "", root, true, CleanupRule.InspectOnly, "", "", "", CommandAction.ClearContents, null, "test-override");
        group = new Cleaner(new[] { group }).NewGroups().Single();
        Assert(group.EffectiveAction == CommandAction.ClearContents && group.CanRunCommand, "Policy override did not take effect.");
        var runner = new CommandRunner(new[] { group }, false, name => null, () => false, () => false);
        var plan = runner.Prepare("custom-id");
        Assert(plan.Action == CommandAction.ClearContents, "Runner ignored the group's policy override.");
        var result = runner.Run(plan, Path.Combine(sandbox, "logs-override"), CancellationToken.None, null);
        Assert(result.Error == null && Directory.Exists(root) && !Directory.EnumerateFileSystemEntries(root).Any(), "Override clear command did not run: " + result.Error);
    }

    private sealed class MockOtherRecycleBackend : IOtherRecycleBackend
    {
        public string LastPath;
        public OtherRecycleOutcome NextOutcome = new OtherRecycleOutcome { Moved = true };
        public OtherRecycleOutcome MoveToRecycleBin(string targetPath, IntPtr owner)
        {
            LastPath = targetPath;
            return NextOutcome;
        }
    }

    private static void TestDynamicMachineOtherDiscovery()
    {
        string machine = Folder("fake-machine");
        string user = Path.Combine(machine, @"Users\Dev");
        string local = Path.Combine(user, @"AppData\Local");
        string localLow = Path.Combine(user, @"AppData\LocalLow");
        string roaming = Path.Combine(user, @"AppData\Roaming");
        string programData = Path.Combine(machine, "ProgramData");
        string windows = Path.Combine(machine, "Windows");
        string driveC = Path.Combine(machine, "DriveC");

        // Present machine directories
        Directory.CreateDirectory(Path.Combine(user, @".gradle\caches"));
        Directory.CreateDirectory(Path.Combine(user, ".ssh"));
        Directory.CreateDirectory(Path.Combine(user, "Documents"));
        Directory.CreateDirectory(Path.Combine(local, "npm-cache"));
        Directory.CreateDirectory(Path.Combine(local, "SquirrelTemp"));
        Directory.CreateDirectory(Path.Combine(local, "@demo-updater"));
        Directory.CreateDirectory(Path.Combine(local, @"Google\Chrome\User Data"));
        Directory.CreateDirectory(Path.Combine(local, "Programs"));
        Directory.CreateDirectory(Path.Combine(localLow, @"Unity\Cache"));
        Directory.CreateDirectory(Path.Combine(roaming, "Code"));
        Directory.CreateDirectory(Path.Combine(roaming, "Telegram Desktop"));
        Directory.CreateDirectory(Path.Combine(programData, "Package Cache"));
        Directory.CreateDirectory(Path.Combine(driveC, "AMD"));
        Directory.CreateDirectory(Path.Combine(driveC, "dev"));
        Directory.CreateDirectory(Path.Combine(driveC, "Windows"));

        var roots = new DynamicOtherRoots
        {
            UserProfile = user,
            LocalAppData = local,
            LocalLowAppData = localLow,
            RoamingAppData = roaming,
            ProgramData = programData,
            WindowsDir = windows,
            DriveCRoot = driveC,
            ToolAnswers = new System.Collections.Generic.Dictionary<string, string>(StringComparer.Ordinal),
            EnvironmentVariables = new System.Collections.Generic.Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        };

        var groups = DynamicOtherDiscovery.DiscoverFromRoots(roots, false);
        // Absent tools like Cypress/Ollama/Flutter must NOT appear
        Assert(!groups.Any(g => g.Id == "cypress-cache" || g.Id == "ollama-models" || g.Id == "pub-cache"), "Absent tools appeared as phantom rows.");
        // Sensitive / OS library folders must NOT appear
        Assert(!groups.Any(g => g.Root.EndsWith(@"\.ssh", StringComparison.OrdinalIgnoreCase) || g.Root.EndsWith(@"\Documents", StringComparison.OrdinalIgnoreCase)),
            "Sensitive or OS library folder appeared in Other.");

        Assert(groups.Any(g => g.Id == "gradle-caches" && g.Rule == CleanupRule.GradleDerived && g.OwnerGuard == "java"), "Gradle caches missing or wrong guard.");
        Assert(groups.Any(g => g.Id == "npm-cache" && g.CanClean && g.Rule == CleanupRule.SafeCacheFolder), "npm-cache not mapped as cleanable.");
        Assert(groups.Any(g => g.Root.EndsWith("SquirrelTemp", StringComparison.OrdinalIgnoreCase) && g.CanClean), "SquirrelTemp not mapped as cleanable.");
        Assert(groups.Any(g => g.Root.EndsWith("@demo-updater", StringComparison.OrdinalIgnoreCase) && g.CanClean), "Electron updater not mapped as cleanable.");
        Assert(groups.Any(g => g.Id == "chrome-user-data" && g.Rule == CleanupRule.BrowserSubcaches && g.ProtectedFromRecycle), "Chrome User Data missing or not protected from Recycle.");
        Assert(groups.Any(g => g.Root.EndsWith(@"\Code", StringComparison.OrdinalIgnoreCase) && g.Rule == CleanupRule.SafeSubcaches), "VS Code Roaming not mapped to SafeSubcaches.");
        Assert(groups.Any(g => g.Root.EndsWith(@"\Telegram Desktop", StringComparison.OrdinalIgnoreCase) && g.Rule == CleanupRule.InspectOnly), "Telegram Desktop was not protected as InspectOnly.");
        Assert(groups.Any(g => g.Id == "package-cache" && g.Rule == CleanupRule.InspectOnly && g.ProtectedFromRecycle), "Package Cache not protected.");
        Assert(groups.Any(g => g.Id == "local-programs" && g.Rule == CleanupRule.InspectOnly && g.ProtectedFromRecycle), "Local Programs not protected.");
        Assert(groups.Any(g => g.Id == "drive-c-amd" && g.CanClean), "C:\\AMD not mapped as cleanable.");
        Assert(groups.Any(g => g.Root.EndsWith(@"\dev", StringComparison.OrdinalIgnoreCase) && g.Rule == CleanupRule.InspectOnly && g.ProtectedFromRecycle), "C:\\dev not protected.");

        // Verify subfolder drill-down classification
        Directory.CreateDirectory(Path.Combine(roaming, @"Code\Cache"));
        File.WriteAllText(Path.Combine(roaming, @"Code\Cache\data.bin"), "12345");
        Directory.CreateDirectory(Path.Combine(roaming, @"Code\User"));
        File.WriteAllText(Path.Combine(roaming, @"Code\User\settings.json"), "{}");
        var subs = DynamicOtherDiscovery.InspectSubfolders("vscode-roaming", Path.Combine(roaming, "Code"), CancellationToken.None);
        Assert(subs.Single(s => s.Name == "Cache").Bytes == 5 && !subs.Single(s => s.Name == "Cache").Protected, "Drill-down failed on Cache subfolder.");
        Assert(subs.Single(s => s.Name == "User").Protected, "Drill-down failed to mark User subfolder as Protected.");
    }

    private static void TestSafeSubcacheAndBrowserRules()
    {
        string codeRoot = Folder("subcache-vscode");
        var codeGroup = new CleanupGroup("vscode-roaming", "VS Code", "", codeRoot, true, CleanupRule.SafeSubcaches);
        Assert(Cleaner.MatchesRule(codeGroup, Path.Combine(codeRoot, @"Cache\Cache_Data\f_0001")), "VS Code Cache rejected.");
        Assert(Cleaner.MatchesRule(codeGroup, Path.Combine(codeRoot, @"GPUCache\data_0")), "VS Code GPUCache rejected.");
        Assert(Cleaner.MatchesRule(codeGroup, Path.Combine(codeRoot, @"CachedData\abc\main.js")), "VS Code CachedData rejected.");
        Assert(!Cleaner.MatchesRule(codeGroup, Path.Combine(codeRoot, @"User\settings.json")), "VS Code User settings allowed!");
        Assert(!Cleaner.MatchesRule(codeGroup, Path.Combine(codeRoot, @"User\globalStorage\state.vscdb")), "VS Code globalStorage allowed!");
        Assert(!Cleaner.MatchesRule(codeGroup, Path.Combine(codeRoot, @"Cache\lock")), "Lock file allowed!");

        string chromeRoot = Folder("subcache-chrome");
        var chromeGroup = new CleanupGroup("chrome-user-data", "Chrome", "", chromeRoot, true, CleanupRule.BrowserSubcaches);
        Assert(Cleaner.MatchesRule(chromeGroup, Path.Combine(chromeRoot, @"Default\Cache\Cache_Data\f_0001")), "Chrome Profile Cache_Data rejected.");
        Assert(Cleaner.MatchesRule(chromeGroup, Path.Combine(chromeRoot, @"Profile 1\GPUCache\data_0")), "Chrome Profile 1 GPUCache rejected.");
        Assert(Cleaner.MatchesRule(chromeGroup, Path.Combine(chromeRoot, @"ShaderCache\data_0")), "Chrome ShaderCache rejected.");
        Assert(!Cleaner.MatchesRule(chromeGroup, Path.Combine(chromeRoot, @"Default\Cookies")), "Chrome Cookies allowed!");
        Assert(!Cleaner.MatchesRule(chromeGroup, Path.Combine(chromeRoot, @"Default\Login Data")), "Chrome Login Data allowed!");
        Assert(!Cleaner.MatchesRule(chromeGroup, Path.Combine(chromeRoot, @"Default\Local Storage\leveldb\000003.log")), "Chrome Local Storage allowed!");

        string capcutRoot = Folder("subcache-bytedance");
        var capcutGroup = new CleanupGroup("bytedance", "CapCut", "", capcutRoot, true, CleanupRule.SafeSubcaches);
        Assert(Cleaner.MatchesRule(capcutGroup, Path.Combine(capcutRoot, @"User Data\Cache\clip.bin")), "CapCut Cache rejected.");
        Assert(!Cleaner.MatchesRule(capcutGroup, Path.Combine(capcutRoot, @"User Data\Projects\my-video\draft.json")), "CapCut Projects allowed!");

        string spotifyRoot = Path.Combine(sandbox, "Spotify");
        Directory.CreateDirectory(spotifyRoot);
        var spotifyGroup = new CleanupGroup("spotify", "Spotify", "", spotifyRoot, true, CleanupRule.SafeSubcaches);
        Assert(Cleaner.MatchesRule(spotifyGroup, Path.Combine(spotifyRoot, @"Data\00\stream.file")), "Spotify Data cache rejected.");
        Assert(Cleaner.MatchesRule(spotifyGroup, Path.Combine(spotifyRoot, @"Storage\00\cache.file")), "Spotify Storage cache rejected.");
        Assert(!Cleaner.MatchesRule(spotifyGroup, Path.Combine(spotifyRoot, @"Users\me-user\prefs")), "Spotify Users prefs allowed!");

        string adobeRoot = Path.Combine(sandbox, "Adobe");
        Directory.CreateDirectory(adobeRoot);
        var adobeGroup = new CleanupGroup("adobe", "Adobe", "", adobeRoot, true, CleanupRule.SafeSubcaches);
        Assert(Cleaner.MatchesRule(adobeGroup, Path.Combine(adobeRoot, @"Common\Media Cache Files\clip.pek")), "Adobe Media Cache Files rejected.");
        Assert(!Cleaner.MatchesRule(adobeGroup, Path.Combine(adobeRoot, @"Premiere Pro\24.0\Profile\presets.prfpset")), "Adobe presets allowed!");
    }

    private static void TestOtherRecycleSafetyAndAudit()
    {
        var sink = new ShellRecycleSink();
        // Without TSF_DELETE_RECYCLE_IF_POSSIBLE (0x0080), PreDeleteItem MUST abort to prevent permanent delete!
        int abortHr = sink.PreDeleteItem(0x00000000u, null);
        Assert(abortHr == ShellRecycleSink.CopyEngineEUserCancelled && sink.RefusedPermanent, "ShellRecycleSink did not block permanent deletion fallback.");
        int allowHr = sink.PreDeleteItem(ShellRecycleSink.TsfDeleteRecycleIfPossible, null);
        Assert(allowHr == 0, "ShellRecycleSink blocked valid recycle operation.");

        string appRoot = Folder("recycle-app");
        string subCache = Path.Combine(appRoot, "Cache");
        Directory.CreateDirectory(subCache);
        File.WriteAllText(Path.Combine(subCache, "a.bin"), "123456");

        var protectedGroup = new CleanupGroup("package-cache", "Package Cache", "", appRoot, true, CleanupRule.InspectOnly, "", "", "", null, null, null, null, true);
        var mockBackend = new MockOtherRecycleBackend();
        var service = new OtherRecycleService(mockBackend);

        // Protected group must be rejected before invoking backend
        var blockedRes = service.MoveCore(appRoot, protectedGroup, 6, Folder("recycle-move-logs-blocked"), IntPtr.Zero);
        Assert(!blockedRes.Moved && mockBackend.LastPath == null && blockedRes.Error != null, "Protected group reached Recycle backend.");

        // Audit log failure must fail closed
        var safeGroup = new CleanupGroup("dyn-app", "Demo App", "", appRoot, true, CleanupRule.SafeSubcaches);
        string badLog = Path.Combine(sandbox, "recycle-move-bad-log");
        File.WriteAllText(badLog, "file-blocking-dir");
        var auditFail = service.MoveCore(subCache, safeGroup, 6, badLog, IntPtr.Zero);
        Assert(!auditFail.Moved && mockBackend.LastPath == null, "Recycle proceeded without durable audit log.");

        // Valid move records recycle-move-*.log and is parsed by LogHistory
        string goodLogs = Folder("recycle-move-logs-ok");
        var okRes = service.MoveCore(subCache, safeGroup, 6, goodLogs, IntPtr.Zero);
        Assert(okRes.Moved && mockBackend.LastPath == PathPolicy.Normalize(subCache) && File.Exists(okRes.LogPath), "Valid Other recycle failed: " + okRes.Error);
        var history = LogHistory.Load(goodLogs);
        Assert(history.TotalRuns == 1 && history.TotalFreedBytes == 0 && history.Entries[0].Kind == "Đưa vào Thùng rác", "LogHistory did not parse recycle-move log.");
    }
}
