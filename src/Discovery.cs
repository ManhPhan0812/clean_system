using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace CleanSystem
{
    // Hybrid discovery for the Other / developer list.
    //
    // Roots are resolved, in order, from the tool itself (queried in parallel),
    // then from the tool's documented environment variable, then from the default
    // location. Extra rows found on this machine are added as InspectOnly rows only.
    //
    // Safety invariant: discovery can add a row to be *measured*, never promoted
    // to deletable or runnable (EffectiveAction == None).
    internal static class SystemDiscovery
    {
        // Query a tool and return its first non-empty output line, or null.
        // Replaceable in tests so discovery never depends on the real machine.
        internal static Func<string, string, string> QueryToolOutput = DefaultQueryToolOutput;

        private const int QueryTimeoutMilliseconds = 3000;

        private struct ToolQuerySpec
        {
            public string Key;
            public string Tool;
            public string Arguments;
            public bool NugetFormat;
            public ToolQuerySpec(string key, string tool, string arguments, bool nugetFormat = false)
            {
                Key = key; Tool = tool; Arguments = arguments; NugetFormat = nugetFormat;
            }
        }

        private static readonly ToolQuerySpec[] KnownToolSpecs = new[]
        {
            new ToolQuerySpec("go-modcache", "go", "env GOMODCACHE"),
            new ToolQuerySpec("go-cache", "go", "env GOCACHE"),
            new ToolQuerySpec("npm-cache", "npm", "config get cache"),
            new ToolQuerySpec("pnpm-store", "pnpm", "store path"),
            new ToolQuerySpec("yarn-cache", "yarn", "cache dir"),
            new ToolQuerySpec("bun-cache", "bun", "pm cache"),
            new ToolQuerySpec("pip-cache", "pip", "cache dir"),
            new ToolQuerySpec("uv-cache", "uv", "cache dir"),
            new ToolQuerySpec("poetry-cache", "poetry", "config cache-dir"),
            new ToolQuerySpec("composer-cache", "composer", "config cache-dir --global"),
            new ToolQuerySpec("nuget-packages", "dotnet", "nuget locals global-packages --list", true),
            new ToolQuerySpec("nuget-http-cache", "dotnet", "nuget locals http-cache --list", true)
        };

        // Run all CLI cache probes concurrently instead of sequentially so cold discovery
        // takes at most one tool timeout rather than N * 3s.
        internal static Dictionary<string, string> QueryKnownToolsParallel()
        {
            var results = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
            Parallel.ForEach(KnownToolSpecs, spec =>
            {
                string path;
                if (spec.NugetFormat)
                    path = QueryDotnetLocal(spec.Key == "nuget-http-cache" ? "http-cache" : "global-packages");
                else
                    path = QueryCachePath(spec.Tool, spec.Arguments);
                if (!String.IsNullOrWhiteSpace(path)) results[spec.Key] = path;
            });
            return new Dictionary<string, string>(results, StringComparer.Ordinal);
        }

        internal static string ResolveToolCache(string tool, string arguments, string fallback, string environmentVariable)
        {
            return ResolveToolCache(tool, arguments, fallback, new[] { environmentVariable });
        }

        internal static string ResolveToolCache(string tool, string arguments, string fallback, params string[] environmentVariables)
        {
            string queried = QueryCachePath(tool, arguments);
            if (queried != null) return queried;
            return RootResolution.Resolve(fallback, environmentVariables);
        }

        // Fast filesystem-only discovery for instant UI launch (zero child processes).
        internal static List<CleanupGroup> DiscoverHomeGroups(string userProfile, IEnumerable<string> knownRoots)
        {
            var discovered = new List<CleanupGroup>();
            var seen = BuildSeenSet(knownRoots);
            AppendHomeCacheDirectories(userProfile, seen, discovered);
            return discovered;
        }

        // Full discovery including CLI probes (deduplicating anything already covered by reviewed groups).
        internal static List<CleanupGroup> DiscoverExtraGroups(string userProfile, IEnumerable<string> knownRoots)
        {
            var discovered = new List<CleanupGroup>();
            var seen = BuildSeenSet(knownRoots);
            Action<CleanupGroup> add = delegate(CleanupGroup group)
            {
                TryAddDiscovered(group, userProfile, seen, discovered);
            };

            string npmCache = null, pipCache = null, nugetCache = null;
            Parallel.Invoke(
                () => { npmCache = QueryCachePath("npm", "config get cache"); },
                () => { pipCache = QueryCachePath("pip", "cache dir"); },
                () => { nugetCache = QueryDotnetGlobalPackages(); }
            );

            if (npmCache != null) add(new CleanupGroup("discovered-npm-cache", "npm · cache", "Phát hiện từ npm trên máy này · chỉ thống kê, chưa có lệnh dọn được review", npmCache, true, CleanupRule.InspectOnly,
                "Mục phát hiện từ hệ thống, chỉ đo dung lượng. Ứng dụng không tự dọn mục này; dùng lệnh của chính công cụ nếu cần, sau khi kiểm tra dữ liệu cần giữ.", "", "https://docs.npmjs.com/cli/v11/commands/npm-cache", null, null, "tool:npm config get cache"));
            if (pipCache != null) add(new CleanupGroup("discovered-pip-cache", "pip · cache", "Phát hiện từ pip trên máy này · chỉ thống kê, chưa có lệnh dọn được review", pipCache, true, CleanupRule.InspectOnly,
                "Mục phát hiện từ hệ thống, chỉ đo dung lượng. Ứng dụng không tự dọn mục này; dùng lệnh của chính công cụ nếu cần, sau khi kiểm tra dữ liệu cần giữ.", "", "https://pip.pypa.io/en/stable/cli/pip_cache/", null, null, "tool:pip cache dir"));
            if (nugetCache != null) add(new CleanupGroup("discovered-nuget-packages", "NuGet · global packages", "Phát hiện từ dotnet trên máy này · chỉ thống kê, chưa có lệnh dọn được review", nugetCache, true, CleanupRule.InspectOnly,
                "Mục phát hiện từ hệ thống, chỉ đo dung lượng. Ứng dụng không tự dọn mục này; dùng lệnh của chính công cụ nếu cần, sau khi kiểm tra dữ liệu cần giữ.", "", "https://learn.microsoft.com/en-us/nuget/consume-packages/managing-the-global-packages-and-cache-folders", null, null, "tool:dotnet nuget locals"));

            AppendHomeCacheDirectories(userProfile, seen, discovered);
            return discovered;
        }

        private static HashSet<string> BuildSeenSet(IEnumerable<string> knownRoots)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (knownRoots != null)
            {
                foreach (string known in knownRoots)
                {
                    try { seen.Add(PathPolicy.Normalize(known)); } catch (Exception) { }
                }
            }
            return seen;
        }

        private static void TryAddDiscovered(CleanupGroup group, string userProfile, HashSet<string> seen, List<CleanupGroup> discovered)
        {
            if (group == null) return;
            try
            {
                string root = PathPolicy.Normalize(group.Root);
                if (!Path.IsPathRooted(root)) return;
                if (!String.IsNullOrEmpty(userProfile) && String.Equals(root, PathPolicy.Normalize(userProfile), StringComparison.OrdinalIgnoreCase)) return;
                if (seen.Contains(root)) return;
                seen.Add(root);
                discovered.Add(group);
            }
            catch (Exception) { }
        }

        private static void AppendHomeCacheDirectories(string userProfile, HashSet<string> seen, List<CleanupGroup> discovered)
        {
            if (String.IsNullOrWhiteSpace(userProfile)) return;
            string[] directories = null;
            try { directories = Directory.GetDirectories(userProfile); } catch (Exception) { directories = null; }
            if (directories == null) return;
            foreach (string directory in directories)
            {
                string name = Path.GetFileName(directory);
                if (String.IsNullOrEmpty(name) || !name.StartsWith(".", StringComparison.Ordinal)) continue;
                if (!IsCacheLikeDirectory(name)) continue;
                string id = "discovered-" + name.TrimStart('.').ToLowerInvariant().Replace(".", "-").Replace("_", "-");
                var group = new CleanupGroup(id, name + " · phát hiện trên máy", "Phát hiện từ thư mục home trên máy này · chỉ thống kê, chưa có lệnh dọn được review", directory, true, CleanupRule.InspectOnly,
                    "Mục phát hiện từ hệ thống, chỉ đo dung lượng. Ứng dụng không tự dọn mục này vì chưa có chính sách dọn được review cho nó; kiểm tra bằng chính công cụ tạo ra thư mục trước khi xóa thủ công.", "", "", null, null, "home-scan");
                TryAddDiscovered(group, userProfile, seen, discovered);
            }
        }

        private static bool IsCacheLikeDirectory(string name)
        {
            string lower = name.ToLowerInvariant();
            if (lower.Contains("cache")) return true;
            return lower == ".npm" || lower == ".pnpm-store";
        }

        internal static string QueryCachePath(string tool, string arguments)
        {
            try
            {
                string output = QueryToolOutput == null ? null : QueryToolOutput(tool, arguments);
                if (String.IsNullOrWhiteSpace(output)) return null;
                foreach (string line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string candidate = line.Trim().Trim('"');
                    if (Path.IsPathRooted(candidate)) return PathPolicy.Normalize(candidate);
                }
            }
            catch (Exception) { }
            return null;
        }

        internal static string QueryDotnetGlobalPackages()
        {
            return QueryDotnetLocal("global-packages");
        }

        internal static string QueryDotnetLocal(string bucket)
        {
            try
            {
                string output = QueryToolOutput == null ? null : QueryToolOutput("dotnet", "nuget locals " + bucket + " --list");
                if (String.IsNullOrWhiteSpace(output)) return null;
                foreach (string line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string trimmed = line.Trim();
                    string prefix = bucket + ":";
                    if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        string candidate = trimmed.Substring(prefix.Length).Trim().Trim('"');
                        if (Path.IsPathRooted(candidate)) return PathPolicy.Normalize(candidate);
                        continue;
                    }
                    if (Path.IsPathRooted(trimmed)) return PathPolicy.Normalize(trimmed);
                }
            }
            catch (Exception) { }
            return null;
        }

        private static string DefaultQueryToolOutput(string tool, string arguments)
        {
            string executable = CommandRunner.ResolveTool(tool);
            if (String.IsNullOrEmpty(executable)) return null;
            bool script = executable.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || executable.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);
            var info = new ProcessStartInfo
            {
                FileName = script ? "cmd.exe" : executable,
                Arguments = script ? "/c \"" + executable + "\" " + arguments : arguments,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardErrorEncoding = new UTF8Encoding(false)
            };
            using (var process = new Process { StartInfo = info })
            {
                try { process.Start(); }
                catch (Exception) { return null; }
                // Drain output asynchronously before WaitForExit to avoid stdout/stderr pipe deadlocks.
                Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
                Task<string> stderrTask = process.StandardError.ReadToEndAsync();
                bool exited = process.WaitForExit(QueryTimeoutMilliseconds);
                if (!exited)
                {
                    try { process.Kill(); } catch (Exception) { }
                    try { process.WaitForExit(500); } catch (Exception) { }
                    return null;
                }
                string output;
                try { Task.WaitAll(new Task[] { stdoutTask, stderrTask }, 500); output = stdoutTask.Status == TaskStatus.RanToCompletion ? stdoutTask.Result : null; }
                catch (Exception) { return null; }
                if (process.ExitCode != 0 || String.IsNullOrWhiteSpace(output)) return null;
                foreach (string line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string candidate = line.Trim();
                    if (!String.IsNullOrEmpty(candidate)) return candidate;
                }
                return null;
            }
        }
    }
}
