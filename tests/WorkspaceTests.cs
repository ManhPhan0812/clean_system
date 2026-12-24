using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using CleanSystem;

internal static class WorkspaceTests
{
    private static string sandbox;

    public static void RunAll(string parent, Action<string, Action> run)
    {
        sandbox = Path.Combine(parent, "workspace-fixtures");
        Directory.CreateDirectory(sandbox);
        run("workspace scanner requires project markers, respects idle days, and keeps .venv unselected", TestMarkersAndIdleFilter);
        run("workspace scanner rejects drive roots, system folders, and linked roots", TestRootValidation);
        run("workspace cleanup unlinks junctions inside node_modules without touching junction targets or source code", TestJunctionSafeCleanup);
        run("workspace cleanup refuses missing project markers and fails closed when audit log fails", TestMarkerRecheckAndAudit);
        run("log history parser summarizes all four log types and purges only old managed logs", TestLogHistory);
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static string Folder(string relative)
    {
        string full = Path.Combine(sandbox, relative);
        Directory.CreateDirectory(full);
        return full;
    }

    private static void WriteDatedFile(string path, string content, int daysAgo)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        File.WriteAllText(path, content, Encoding.UTF8);
        DateTime when = DateTime.UtcNow.AddDays(-daysAgo);
        File.SetCreationTimeUtc(path, when);
        File.SetLastWriteTimeUtc(path, when);
    }

    private static void CreateJunction(string linkPath, string targetPath)
    {
        string script = "$ErrorActionPreference = 'Stop'; New-Item -ItemType Junction -Path " + CommandRunner.Quote(linkPath) + " -Target " + CommandRunner.Quote(targetPath) + " | Out-Null";
        string powershell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\powershell.exe");
        using (var proc = Process.Start(new ProcessStartInfo(powershell, "-NoProfile -NonInteractive -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(script))) { UseShellExecute = false, CreateNoWindow = true }))
        {
            Assert(proc.WaitForExit(15000) && proc.ExitCode == 0, "Failed to create test junction.");
        }
    }

    private static void TestMarkersAndIdleFilter()
    {
        string ws = Folder("projects");

        // 1. Stale Node project (60 days idle)
        WriteDatedFile(Path.Combine(ws, @"old-web\package.json"), "{}", 60);
        WriteDatedFile(Path.Combine(ws, @"old-web\src\app.js"), "console.log(1);", 60);
        WriteDatedFile(Path.Combine(ws, @"old-web\node_modules\lodash\index.js"), "module.exports = {};", 60);
        WriteDatedFile(Path.Combine(ws, @"old-web\.next\cache\bundle.js"), "cached", 60);

        // 2. Stale Rust project (90 days idle)
        WriteDatedFile(Path.Combine(ws, @"old-rust\Cargo.toml"), "[package]", 90);
        WriteDatedFile(Path.Combine(ws, @"old-rust\src\main.rs"), "fn main() {}", 90);
        WriteDatedFile(Path.Combine(ws, @"old-rust\target\debug\app.exe"), "binary-bytes", 90);

        // 3. Stale .NET project (45 days idle)
        WriteDatedFile(Path.Combine(ws, @"old-dotnet\Demo.csproj"), "<Project />", 45);
        WriteDatedFile(Path.Combine(ws, @"old-dotnet\Program.cs"), "class P {}", 45);
        WriteDatedFile(Path.Combine(ws, @"old-dotnet\bin\Debug\Demo.dll"), "dll", 45);
        WriteDatedFile(Path.Combine(ws, @"old-dotnet\obj\project.assets.json"), "{}", 45);

        // 4. Stale Python project with both __pycache__ and .venv (50 days idle)
        WriteDatedFile(Path.Combine(ws, @"old-py\pyproject.toml"), "[project]", 50);
        WriteDatedFile(Path.Combine(ws, @"old-py\main.py"), "print(1)", 50);
        WriteDatedFile(Path.Combine(ws, @"old-py\__pycache__\main.pyc"), "bytecode", 50);
        WriteDatedFile(Path.Combine(ws, @"old-py\.venv\Scripts\python.exe"), "venv-python", 50);

        // 5. Active Flutter project (modified today -> excluded when minIdleDays == 30)
        WriteDatedFile(Path.Combine(ws, @"active-flutter\pubspec.yaml"), "name: app", 0);
        WriteDatedFile(Path.Combine(ws, @"active-flutter\lib\main.dart"), "void main() {}", 0);
        WriteDatedFile(Path.Combine(ws, @"active-flutter\build\app.apk"), "apk", 0);

        // 6. Plain user folders named target/bin/build WITHOUT project markers -> must NEVER be matched!
        WriteDatedFile(Path.Combine(ws, @"personal-files\target\vacation.jpg"), "photo", 120);
        WriteDatedFile(Path.Combine(ws, @"portable-tool\bin\tool.exe"), "important-binary", 120);

        var cleaner = new WorkspaceCleaner();
        var scan30 = cleaner.Scan(ws, 30, CancellationToken.None, null);
        Assert(!scan30.Canceled && scan30.Artifacts.Count == 7, "Expected 7 stale verified artifacts, got " + scan30.Artifacts.Count);
        Assert(!scan30.Artifacts.Any(a => a.ProjectName.Contains("active-flutter")), "Active project was not filtered out by 30-day idle threshold.");
        Assert(!scan30.Artifacts.Any(a => a.ProjectName.Contains("personal-files") || a.ProjectName.Contains("portable-tool")), "Folder without project marker was misclassified as build artifact!");

        var venv = scan30.Artifacts.Single(a => a.ArtifactName == ".venv");
        Assert(venv.IsVirtualEnv && !venv.Selected, ".venv must never be pre-selected automatically.");
        Assert(scan30.Artifacts.Where(a => !a.IsVirtualEnv).All(a => a.Selected), "Stale build artifacts should be pre-selected when idle filter > 0.");

        var scanAll = cleaner.Scan(ws, 0, CancellationToken.None, null);
        Assert(scanAll.Artifacts.Count == 8 && scanAll.Artifacts.Any(a => a.ProjectName.Contains("active-flutter")), "All-projects scan missed the active Flutter project.");
        Assert(scanAll.Artifacts.All(a => !a.Selected), "Scan with minIdleDays == 0 must leave selection manual.");
    }

    private static void TestRootValidation()
    {
        string[] invalidRoots = new[] {
            "",
            @"C:\",
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Path.Combine(sandbox, "does-not-exist")
        };
        foreach (string invalid in invalidRoots)
        {
            bool rejected = false;
            try { WorkspaceCleaner.ValidateWorkspaceRoot(invalid); }
            catch (Exception e) { rejected = e is ArgumentException || e is IOException; }
            Assert(rejected, "Invalid workspace root was accepted: " + invalid);
        }

        string realDir = Folder("real-ws");
        string linkedWs = Path.Combine(sandbox, "linked-ws");
        CreateJunction(linkedWs, realDir);
        bool linkedRejected = false;
        try { WorkspaceCleaner.ValidateWorkspaceRoot(linkedWs); }
        catch (IOException) { linkedRejected = true; }
        Assert(linkedRejected, "Junction workspace root was accepted.");
    }

    private static void TestJunctionSafeCleanup()
    {
        string ws = Folder("junction-clean-ws");
        string outsideShared = Folder("outside-pnpm-store-pkg");
        string preciousFile = Path.Combine(outsideShared, "precious.js");
        File.WriteAllText(preciousFile, "do not delete me!");

        string project = Path.Combine(ws, "monorepo-app");
        WriteDatedFile(Path.Combine(project, "package.json"), "{\"name\":\"app\"}", 60);
        string sourceFile = Path.Combine(project, @"src\index.ts");
        WriteDatedFile(sourceFile, "export const x = 1;", 60);

        string nodeModules = Path.Combine(project, "node_modules");
        string regularPkgFile = Path.Combine(nodeModules, @"regular\index.js");
        WriteDatedFile(regularPkgFile, "regular package", 60);
        File.SetAttributes(regularPkgFile, FileAttributes.ReadOnly);
        CreateJunction(Path.Combine(nodeModules, "linked-pkg"), outsideShared);

        var cleaner = new WorkspaceCleaner();
        var scan = cleaner.Scan(ws, 30, CancellationToken.None, null);
        Assert(scan.Artifacts.Count == 1, "Expected 1 node_modules artifact.");
        // Measurement must NOT count preciousFile through the junction!
        Assert(scan.Artifacts[0].FileCount == 1 && scan.Artifacts[0].Bytes == new FileInfo(regularPkgFile).Length,
            "Artifact size measurement traversed a junction inside node_modules.");

        var clean = cleaner.Clean(ws, scan.Artifacts, Path.Combine(sandbox, "logs-ws-clean"), CancellationToken.None, null);
        Assert(clean.Error == null && clean.DeletedFolders == 1 && !Directory.Exists(nodeModules),
            "node_modules was not cleanly removed: " + clean.Error);
        Assert(File.Exists(sourceFile) && File.Exists(Path.Combine(project, "package.json")), "Project source code was touched!");
        Assert(File.Exists(preciousFile), "CRITICAL: Cleanup traversed junction inside node_modules and deleted outside target file!");
    }

    private static void TestMarkerRecheckAndAudit()
    {
        string ws = Folder("recheck-ws");
        string pkgJson = Path.Combine(ws, @"app\package.json");
        string modFile = Path.Combine(ws, @"app\node_modules\a.js");
        WriteDatedFile(pkgJson, "{}", 45);
        WriteDatedFile(modFile, "content", 45);

        var cleaner = new WorkspaceCleaner();
        var scan = cleaner.Scan(ws, 30, CancellationToken.None, null);

        // Fail closed when log directory is a regular file
        string badLog = Path.Combine(sandbox, "ws-log-blocked");
        File.WriteAllText(badLog, "not a directory");
        var blockedResult = cleaner.Clean(ws, scan.Artifacts, badLog, CancellationToken.None, null);
        Assert(blockedResult.Error != null && File.Exists(modFile), "Workspace cleanup proceeded without audit log.");

        // Remove package.json before Clean -> marker re-verification must refuse deletion
        File.Delete(pkgJson);
        var missingMarkerResult = cleaner.Clean(ws, scan.Artifacts, Path.Combine(sandbox, "logs-missing-marker"), CancellationToken.None, null);
        Assert(missingMarkerResult.DeletedFolders == 0 && missingMarkerResult.SkippedEntries == 1 && File.Exists(modFile),
            "Workspace cleanup deleted folder after project marker disappeared.");
    }

    private static void TestLogHistory()
    {
        string logDir = Folder("history-logs");
        string oldCleanup = Path.Combine(logDir, "cleanup-20250101-000000-aaaaaaaa.tsv");
        File.WriteAllText(oldCleanup,
            "time_utc\taction\tbytes\tpath\tdetail\n2025-01-01T00:00:00.0000000Z\tEND\t1048576\t\tdeleted=10; deleted_dirs=3; skipped=1; canceled=False\n", Encoding.UTF8);
        File.SetLastWriteTimeUtc(oldCleanup, DateTime.UtcNow.AddDays(-120));

        string recentCmd = Path.Combine(logDir, "command-20261204-010000-bbbbbbbb.log");
        File.WriteAllText(recentCmd,
            "2026-12-04T01:00:00.0000000Z BEGIN npm-cache\n2026-12-04T01:00:02.0000000Z END exit=0; canceled=False\n", Encoding.UTF8);

        string recentRecycle = Path.Combine(logDir, "recycle-bin-20261204-020000-cccccccc.log");
        File.WriteAllText(recentRecycle,
            "2026-12-04T02:00:00.0000000Z BEGIN scope=all-drives; items=5; bytes=4096\n2026-12-04T02:00:03.0000000Z END deleted=4; skipped=1; remaining_items=1; remaining_bytes=1024; completed=False\n", Encoding.UTF8);

        string recentWs = Path.Combine(logDir, "workspace-20261204-030000-dddddddd.log");
        File.WriteAllText(recentWs,
            "2026-12-04T03:00:00.0000000Z BEGIN workspace=D:\\Source; planned=2\n2026-12-04T03:00:05.0000000Z END deleted_folders=2; deleted_entries=150; skipped_entries=0; bytes=2097152; canceled=False\n", Encoding.UTF8);

        string unrelated = Path.Combine(logDir, "keep-notes.txt");
        File.WriteAllText(unrelated, "do not purge");
        File.SetLastWriteTimeUtc(unrelated, DateTime.UtcNow.AddDays(-200));

        File.WriteAllText(Path.Combine(logDir, "recycle-move-20261204-040000-eeeeeeee.log"),
            "2026-12-04T04:00:00.0000000Z BEGIN target=C:\\x\\old-extension; expected_bytes=5000\n2026-12-04T04:00:01.0000000Z END moved=1; bytes=5000; refused_permanent=False\n", Encoding.UTF8);

        var summary = LogHistory.Load(logDir);
        Assert(summary.TotalRuns == 5 && summary.TotalDeletedItems == 16 && summary.TotalFreedBytes == 1048576 + 3072 + 2097152,
            "LogHistory totals wrong: runs=" + summary.TotalRuns + " items=" + summary.TotalDeletedItems + " bytes=" + summary.TotalFreedBytes);
        Assert(summary.Entries.Any(e => e.Kind == "Dọn file tạm" && e.Summary.Contains("3 thư mục rỗng")), "Cleanup dir summary missing.");
        Assert(summary.Entries.Any(e => e.Kind == "Dự án cũ" && e.Summary.Contains("2 thư mục build")), "Workspace log summary missing.");

        int purged = LogHistory.PurgeOldLogs(logDir, 90);
        Assert(purged == 1 && !File.Exists(oldCleanup) && File.Exists(recentCmd) && File.Exists(unrelated),
            "PurgeOldLogs deleted recent/unrelated files or missed old managed log.");
    }
}
