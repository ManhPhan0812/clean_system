using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace CleanSystem
{
    internal sealed class DynamicOtherRoots
    {
        public string UserProfile;
        public string LocalAppData;
        public string LocalLowAppData;
        public string RoamingAppData;
        public string ProgramData;
        public string WindowsDir;
        public string DriveCRoot;
        public IDictionary<string, string> ToolAnswers;
        public IDictionary<string, string> EnvironmentVariables;

        public static DynamicOtherRoots CaptureMachine(bool queryCliTools)
        {
            string user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string localLow = String.IsNullOrEmpty(user) ? "" : Path.Combine(user, @"AppData\LocalLow");
            string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            string driveC = Path.GetPathRoot(String.IsNullOrEmpty(windows) ? @"C:\" : windows);

            var envMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
                {
                    string k = entry.Key as string;
                    string v = entry.Value as string;
                    if (!String.IsNullOrWhiteSpace(k) && !String.IsNullOrWhiteSpace(v)) envMap[k] = v;
                }
            }
            catch (Exception) { }

            return new DynamicOtherRoots
            {
                UserProfile = user,
                LocalAppData = local,
                LocalLowAppData = localLow,
                RoamingAppData = roaming,
                ProgramData = programData,
                WindowsDir = windows,
                DriveCRoot = driveC,
                ToolAnswers = queryCliTools ? SystemDiscovery.QueryKnownToolsParallel() : new Dictionary<string, string>(StringComparer.Ordinal),
                EnvironmentVariables = envMap
            };
        }
    }

    internal sealed class OtherSubfolderEntry
    {
        public string Name { get; internal set; }
        public string FullPath { get; internal set; }
        public string Category { get; internal set; }
        public long Bytes { get; internal set; }
        public int FileCount { get; internal set; }
        public bool Partial { get; internal set; }
        public bool IsDirectory { get; internal set; }
        public bool Protected { get; internal set; }
        public string SizeText { get { return (Partial ? "≥ " : "") + Format.Bytes(Bytes); } }
    }

    internal sealed class OtherRecycleOutcome
    {
        public bool Moved;
        public bool RefusedPermanentFallback;
        public string Error;
        public string LogPath;
    }

    internal interface IOtherRecycleBackend
    {
        OtherRecycleOutcome MoveToRecycleBin(string targetPath, IntPtr owner);
    }

    internal static class DynamicOtherDiscovery
    {
        private const int SubfolderMeasureLimit = 250000;

        private static readonly HashSet<string> SkippedUserFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "AppData", "Application Data", "Contacts", "Cookies", "Desktop", "Documents", "Downloads",
            "Favorites", "Links", "Local Settings", "Music", "My Documents", "NetHood", "OneDrive",
            "Pictures", "PrintHood", "Recent", "Saved Games", "Searches", "SendTo", "Start Menu",
            "Templates", "Videos", "3D Objects", "IntelGraphicsProfiles"
        };

        private static readonly HashSet<string> SensitiveUserFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".ssh", ".gnupg", ".aws", ".azure", ".kube", ".pki", ".password-store"
        };

        private static readonly HashSet<string> SkippedLocalAppData = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Temp", "D3DSCache", "CrashDumps", "CleanSystem", "Application Data", "History",
            "Temporary Internet Files", "ConnectedDevicesPlatform", "Comms", "Publishers",
            "PlaceholderTileLogoFolder", "ToastNotificationManagerCompat", "VirtualStore",
            "PeerDistRepub", "Backup"
        };

        private static readonly HashSet<string> SkippedProgramData = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Microsoft", "Application Data", "Desktop", "Documents", "Start Menu", "Templates",
            "ssh", "USOPrivate", "USOShared", "Packages", "SoftwareDistribution", "Whesvc",
            "Windows App Certification Kit"
        };

        private static readonly HashSet<string> SkippedDriveCRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Windows", "Program Files", "Program Files (x86)", "ProgramData", "Users",
            "Documents and Settings", "$Recycle.Bin", "System Volume Information", "Recovery",
            "PerfLogs", "Config.Msi", "MSOCache"
        };

        public static List<CleanupGroup> DiscoverMachineGroups(bool queryCliTools)
        {
            return DiscoverFromRoots(DynamicOtherRoots.CaptureMachine(queryCliTools), true);
        }

        internal static List<CleanupGroup> DiscoverFromRoots(DynamicOtherRoots roots, bool requireCDrive)
        {
            var groups = new List<CleanupGroup>();
            var seenRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            Action<CleanupGroup> addGroup = delegate(CleanupGroup g)
            {
                if (g == null) return;
                string norm = PathPolicy.Normalize(g.Root);
                if (!seenRoots.Add(norm)) return;
                string uniqueId = g.Id;
                int suffix = 2;
                while (!seenIds.Add(uniqueId))
                {
                    uniqueId = g.Id + "-" + suffix;
                    suffix++;
                }
                if (!String.Equals(uniqueId, g.Id, StringComparison.Ordinal))
                {
                    g = new CleanupGroup(uniqueId, g.Name, g.Description, g.Root, g.IsDeveloper, g.Rule, g.Guidance, g.Commands, g.DocumentationUrl, g.ActionOverride, g.RequiredToolOverride, g.Source, g.OwnerGuard, g.ProtectedFromRecycle);
                }
                groups.Add(g);
            };

            // 0. Windows Update Download (always surfaced on Windows C: so admin protection/prompt stays consistent)
            if (!String.IsNullOrWhiteSpace(roots.WindowsDir))
            {
                string wuRoot = PathPolicy.Normalize(Path.Combine(roots.WindowsDir, @"SoftwareDistribution\Download"));
                if (!requireCDrive || PathPolicy.IsOnC(wuRoot))
                    addGroup(OtherRecipeCatalog.CreateWindowsUpdateGroup(wuRoot));
            }

            // 1. Resolve tool-reported caches and explicit cache environment variables.
            //    Added ONLY if the directory actually exists on this machine, OR if an explicit
            //    env variable points outside C: (kept visible as blocked explanation).
            DiscoverFromToolsAndEnv(roots, requireCDrive, addGroup);

            // 2. Dynamically scan actual folders present on this machine.
            ScanUserProfile(roots, addGroup);
            ScanLocalAppData(roots, addGroup);
            ScanLocalLowAppData(roots, addGroup);
            ScanRoamingAppData(roots, addGroup);
            ScanProgramData(roots, addGroup);
            ScanDriveCRoot(roots, addGroup);

            return groups;
        }

        private static string ResolveEnv(DynamicOtherRoots roots, params string[] names)
        {
            if (roots.EnvironmentVariables == null || names == null) return null;
            foreach (string name in names)
            {
                string raw;
                if (String.IsNullOrWhiteSpace(name) || !roots.EnvironmentVariables.TryGetValue(name, out raw)) continue;
                if (String.IsNullOrWhiteSpace(raw)) continue;
                try
                {
                    string expanded = Environment.ExpandEnvironmentVariables(raw.Trim().Trim('"'));
                    if (Path.IsPathRooted(expanded)) return PathPolicy.Normalize(expanded);
                }
                catch (Exception) { }
            }
            return null;
        }

        private static string ResolveToolOrEnv(DynamicOtherRoots roots, string toolKey, params string[] envVars)
        {
            string toolVal = null;
            if (roots.ToolAnswers != null && toolKey != null && roots.ToolAnswers.TryGetValue(toolKey, out toolVal))
            {
                if (!String.IsNullOrWhiteSpace(toolVal))
                {
                    try { return PathPolicy.Normalize(toolVal); }
                    catch (Exception) { }
                }
            }
            return ResolveEnv(roots, envVars);
        }

        private static void DiscoverFromToolsAndEnv(DynamicOtherRoots roots, bool requireCDrive, Action<CleanupGroup> add)
        {
            Action<string, string, string[]> consider = delegate(string recipeId, string toolKey, string[] envVars)
            {
                string path = ResolveToolOrEnv(roots, toolKey, envVars);
                if (String.IsNullOrWhiteSpace(path)) return;
                bool exists = Directory.Exists(path);
                bool offC = requireCDrive && !PathPolicy.IsOnC(path);
                bool fromExplicitEnv = ResolveEnv(roots, envVars) != null;
                if (exists || (fromExplicitEnv && offC))
                    add(OtherRecipeCatalog.BuildById(recipeId, path, "env/cli"));
            };

            string gradleHome = ResolveEnv(roots, "GRADLE_USER_HOME");
            if (!String.IsNullOrWhiteSpace(gradleHome))
            {
                foreach (var sub in new[] {
                    new { Id = "gradle-caches", Rel = "caches" },
                    new { Id = "gradle-daemon", Rel = "daemon" },
                    new { Id = "gradle-wrapper-dists", Rel = @"wrapper\dists" },
                    new { Id = "gradle-config-cache", Rel = "configuration-cache" },
                    new { Id = "gradle-native", Rel = "native" }
                })
                {
                    string subPath = PathPolicy.Normalize(Path.Combine(gradleHome, sub.Rel));
                    if (Directory.Exists(subPath) || (requireCDrive && !PathPolicy.IsOnC(subPath)))
                        add(OtherRecipeCatalog.BuildById(sub.Id, subPath, "env:GRADLE_USER_HOME"));
                }
            }

            consider("go-modules", "go-modcache", new[] { "GOMODCACHE" });
            consider("go-build", "go-cache", new[] { "GOCACHE" });
            consider("npm-cache", "npm-cache", new[] { "npm_config_cache", "NPM_CONFIG_CACHE" });
            consider("pnpm-store", "pnpm-store", new[] { "NPM_CONFIG_STORE_DIR", "PNPM_STORE_PATH" });
            consider("yarn-cache", "yarn-cache", new[] { "YARN_CACHE_FOLDER" });
            consider("bun-cache", "bun-cache", new[] { "BUN_INSTALL_CACHE_DIR" });
            consider("deno-cache", null, new[] { "DENO_DIR" });
            consider("pip-cache", "pip-cache", new[] { "PIP_CACHE_DIR" });
            consider("uv-cache", "uv-cache", new[] { "UV_CACHE_DIR" });
            consider("poetry-cache", "poetry-cache", new[] { "POETRY_CACHE_DIR" });
            consider("conda-pkgs", null, new[] { "CONDA_PKGS_DIRS" });
            consider("composer-cache", "composer-cache", new[] { "COMPOSER_CACHE_DIR" });
            consider("nuget-http-cache", "nuget-http-cache", new[] { "NUGET_HTTP_CACHE_PATH" });
            consider("nuget-global-packages", "nuget-packages", new[] { "NUGET_PACKAGES" });
            consider("pub-cache", null, new[] { "PUB_CACHE" });
            consider("fvm-sdks", null, new[] { "FVM_CACHE_PATH" });
            consider("playwright-browsers", null, new[] { "PLAYWRIGHT_BROWSERS_PATH" });
            consider("cypress-cache", null, new[] { "CYPRESS_CACHE_FOLDER" });
            consider("puppeteer-cache", null, new[] { "PUPPETEER_CACHE_DIR" });
            consider("huggingface-cache", null, new[] { "HF_HOME" });
            consider("ollama-models", null, new[] { "OLLAMA_MODELS" });
            consider("codex-data", null, new[] { "CODEX_HOME" });
            consider("android-sdk", null, new[] { "ANDROID_HOME", "ANDROID_SDK_ROOT" });
            consider("android-avd", null, new[] { "ANDROID_AVD_HOME" });
            consider("vcpkg-cache", null, new[] { "VCPKG_DEFAULT_BINARY_CACHE" });

            string cargoHome = ResolveEnv(roots, "CARGO_HOME");
            if (!String.IsNullOrWhiteSpace(cargoHome))
            {
                AddIfExistsOrOffC(Path.Combine(cargoHome, @"registry\cache"), "cargo-registry-cache", requireCDrive, add);
                AddIfExistsOrOffC(Path.Combine(cargoHome, @"registry\src"), "cargo-registry-src", requireCDrive, add);
                AddIfExistsOrOffC(Path.Combine(cargoHome, @"git\checkouts"), "cargo-git-checkouts", requireCDrive, add);
                AddIfExistsOrOffC(Path.Combine(cargoHome, @"git\db"), "cargo-git-db", requireCDrive, add);
            }

            // Generic cache environment variables not explicitly listed above
            if (roots.EnvironmentVariables != null)
            {
                foreach (var kv in roots.EnvironmentVariables)
                {
                    if (!Regex.IsMatch(kv.Key, @"(?:_CACHE|_CACHE_DIR|_CACHE_PATH|_STORE_DIR)$", RegexOptions.IgnoreCase)) continue;
                    string path = ResolveEnv(roots, kv.Key);
                    if (String.IsNullOrWhiteSpace(path)) continue;
                    if (!Directory.Exists(path) && !(requireCDrive && !PathPolicy.IsOnC(path))) continue;
                    add(OtherRecipeCatalog.BuildDynamic(path, "Home", Path.GetFileName(path) + " · biến môi trường " + kv.Key, "env:" + kv.Key));
                }
            }
        }

        private static void AddIfExistsOrOffC(string rawPath, string recipeId, bool requireCDrive, Action<CleanupGroup> add)
        {
            string norm = PathPolicy.Normalize(rawPath);
            if (Directory.Exists(norm) || (requireCDrive && !PathPolicy.IsOnC(norm)))
                add(OtherRecipeCatalog.BuildById(recipeId, norm, "env"));
        }

        private static IEnumerable<string> SafeChildDirectories(string parent)
        {
            if (String.IsNullOrWhiteSpace(parent) || !Directory.Exists(parent)) yield break;
            IEnumerable<NativeFiles.DirectoryEntry> entries;
            try { entries = NativeFiles.EnumerateEntries(parent).ToList(); }
            catch (Exception) { yield break; }
            foreach (var entry in entries)
            {
                if ((entry.Attributes & FileAttributes.Directory) == 0) continue;
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                yield return entry.FullPath;
            }
        }

        private static void ScanUserProfile(DynamicOtherRoots roots, Action<CleanupGroup> add)
        {
            foreach (string dir in SafeChildDirectories(roots.UserProfile))
            {
                string name = Path.GetFileName(dir);
                if (SkippedUserFolders.Contains(name) || SensitiveUserFolders.Contains(name)) continue;
                string lower = name.ToLowerInvariant();

                if (lower == ".gradle")
                {
                    AddChildIfExists(dir, "caches", "gradle-caches", add);
                    AddChildIfExists(dir, "daemon", "gradle-daemon", add);
                    AddChildIfExists(dir, @"wrapper\dists", "gradle-wrapper-dists", add);
                    AddChildIfExists(dir, "configuration-cache", "gradle-config-cache", add);
                    AddChildIfExists(dir, "native", "gradle-native", add);
                    continue;
                }
                if (lower == ".cargo")
                {
                    AddChildIfExists(dir, @"registry\cache", "cargo-registry-cache", add);
                    AddChildIfExists(dir, @"registry\src", "cargo-registry-src", add);
                    AddChildIfExists(dir, @"git\checkouts", "cargo-git-checkouts", add);
                    AddChildIfExists(dir, @"git\db", "cargo-git-db", add);
                    continue;
                }
                if (lower == ".rustup")
                {
                    AddChildIfExists(dir, "downloads", "rustup-downloads", add);
                    AddChildIfExists(dir, "tmp", "rustup-tmp", add);
                    add(OtherRecipeCatalog.BuildById("rustup-toolchains", dir, "home-scan"));
                    continue;
                }
                if (lower == ".m2")
                {
                    if (!AddChildIfExists(dir, "repository", "maven-repository", add))
                        add(OtherRecipeCatalog.BuildDynamic(dir, "Home", null, "home-scan"));
                    continue;
                }
                if (lower == ".nuget")
                {
                    AddChildIfExists(dir, "packages", "nuget-global-packages", add);
                    continue;
                }
                if (lower == ".bun")
                {
                    if (!AddChildIfExists(dir, @"install\cache", "bun-cache", add))
                        add(OtherRecipeCatalog.BuildDynamic(dir, "Home", null, "home-scan"));
                    continue;
                }
                if (lower == ".yarn")
                {
                    if (!AddChildIfExists(dir, @"berry\cache", "yarn-berry-cache", add))
                        add(OtherRecipeCatalog.BuildDynamic(dir, "Home", null, "home-scan"));
                    continue;
                }
                if (lower == ".android")
                {
                    AddChildIfExists(dir, "cache", "android-cache", add);
                    AddChildIfExists(dir, "build-cache", "android-build-cache", add);
                    AddChildIfExists(dir, "avd", "android-avd", add);
                    continue;
                }
                if (lower == "go")
                {
                    AddChildIfExists(dir, @"pkg\mod", "go-modules", add);
                    continue;
                }
                if (lower == ".vscode")
                {
                    AddChildIfExists(dir, "extensions", "vscode-extensions", add);
                    continue;
                }
                if (lower == ".cursor")
                {
                    AddChildIfExists(dir, "extensions", "cursor-extensions", add);
                    continue;
                }
                if (lower == "scoop")
                {
                    AddChildIfExists(dir, "cache", "scoop-cache", add);
                    continue;
                }
                if (lower == "miniconda3" || lower == "anaconda3" || lower == "miniforge3" || lower == "mambaforge")
                {
                    AddChildIfExists(dir, "pkgs", "conda-pkgs", add);
                    continue;
                }
                if (lower == ".codex")
                {
                    add(OtherRecipeCatalog.BuildById("codex-data", dir, "home-scan"));
                    continue;
                }
                if (lower == ".gemini")
                {
                    add(OtherRecipeCatalog.BuildById("gemini-data", dir, "home-scan"));
                    continue;
                }
                if (lower == ".gitnexus")
                {
                    add(OtherRecipeCatalog.BuildById("gitnexus-data", dir, "home-scan"));
                    continue;
                }
                if (lower == "fvm")
                {
                    add(OtherRecipeCatalog.BuildById("fvm-sdks", dir, "home-scan"));
                    continue;
                }
                if (lower == ".ollama")
                {
                    if (!AddChildIfExists(dir, "models", "ollama-models", add))
                        add(OtherRecipeCatalog.BuildDynamic(dir, "Home", null, "home-scan"));
                    continue;
                }
                if (lower == ".npm")
                {
                    add(OtherRecipeCatalog.BuildById("npm-cache", dir, "home-scan"));
                    continue;
                }
                if (lower == ".pnpm-store")
                {
                    add(OtherRecipeCatalog.BuildById("pnpm-store", dir, "home-scan"));
                    continue;
                }
                if (lower == ".cache")
                {
                    AddChildIfExists(dir, "huggingface", "huggingface-cache", add);
                    AddChildIfExists(dir, "puppeteer", "puppeteer-cache", add);
                    AddChildIfExists(dir, "ms-playwright", "playwright-browsers", add);
                    AddChildIfExists(dir, "pip", "pip-cache", add);
                    AddChildIfExists(dir, "uv", "uv-cache", add);
                    AddChildIfExists(dir, "go-build", "go-build", add);
                    add(OtherRecipeCatalog.BuildById("generic-cache", dir, "home-scan"));
                    continue;
                }

                add(OtherRecipeCatalog.BuildDynamic(dir, "Home", null, "home-scan"));
            }
        }

        private static void ScanLocalAppData(DynamicOtherRoots roots, Action<CleanupGroup> add)
        {
            foreach (string dir in SafeChildDirectories(roots.LocalAppData))
            {
                string name = Path.GetFileName(dir);
                if (SkippedLocalAppData.Contains(name)) continue;
                string lower = name.ToLowerInvariant();

                if (lower == "nvidia" || lower == "amd")
                {
                    // DXCache, GLCache, DxCache live in the Temp tab; surface any non-shader subfolders only.
                    foreach (string sub in SafeChildDirectories(dir))
                    {
                        string subName = Path.GetFileName(sub).ToLowerInvariant();
                        if (subName == "dxcache" || subName == "glcache") continue;
                        add(OtherRecipeCatalog.BuildDynamic(sub, @"AppData\Local", name + @"\" + Path.GetFileName(sub) + @" · AppData\Local", "local-scan"));
                    }
                    continue;
                }
                if (lower == "microsoft")
                {
                    AddChildIfExists(dir, @"VisualStudio\Packages", "vs-packages", add);
                    AddChildIfExists(dir, @"Edge\User Data", "edge-user-data", add);
                    AddChildIfExists(dir, "Teams", "teams-cache", add);
                    AddChildIfExists(dir, "Playwright", "playwright-browsers", add);
                    AddChildIfExists(dir, @"WinGet\Packages", "winget-packages", add);
                    continue;
                }
                if (lower == "google")
                {
                    AddChildIfExists(dir, @"Chrome\User Data", "chrome-user-data", add);
                    AddChildIfExists(dir, "DriveFS", "google-drivefs", add);
                    foreach (string sub in SafeChildDirectories(dir))
                    {
                        if (Path.GetFileName(sub).StartsWith("AndroidStudio", StringComparison.OrdinalIgnoreCase))
                            add(OtherRecipeCatalog.BuildDynamic(sub, @"AppData\Local", null, "local-scan"));
                    }
                    continue;
                }
                if (lower == "bravesoftware")
                {
                    AddChildIfExists(dir, @"Brave-Browser\User Data", "brave-user-data", add);
                    continue;
                }
                if (lower == "packages")
                {
                    add(OtherRecipeCatalog.BuildStoreAppCache(dir));
                    AddChildIfExists(dir, @"MSTeams_8wekyb3d8bbwe\LocalCache\Microsoft\MSTeams", "new-msteams-cache", add);
                    foreach (string sub in SafeChildDirectories(dir))
                    {
                        string uvCache = Path.Combine(sub, @"LocalCache\Local\uv\cache");
                        if (Directory.Exists(uvCache))
                            add(OtherRecipeCatalog.BuildStoreUvCache(uvCache, Path.GetFileName(sub)));
                        if (Path.GetFileName(sub).StartsWith("CanonicalGroupLimited", StringComparison.OrdinalIgnoreCase))
                            add(OtherRecipeCatalog.BuildById("wsl-ubuntu-distro", sub, "local-scan"));
                    }
                    continue;
                }
                if (lower == "nuget")
                {
                    AddChildIfExists(dir, "v3-cache", "nuget-http-cache", add);
                    AddChildIfExists(dir, "http-cache", "nuget-http-cache", add);
                    AddChildIfExists(dir, "plugins-cache", "nuget-plugins-cache", add);
                    AddChildIfExists(dir, "cache", "nuget-http-cache", add);
                    continue;
                }
                if (lower == "pip")
                {
                    if (!AddChildIfExists(dir, "Cache", "pip-cache", add))
                        add(OtherRecipeCatalog.BuildDynamic(dir, @"AppData\Local", null, "local-scan"));
                    continue;
                }
                if (lower == "uv")
                {
                    if (!AddChildIfExists(dir, "cache", "uv-cache", add))
                        add(OtherRecipeCatalog.BuildDynamic(dir, @"AppData\Local", null, "local-scan"));
                    continue;
                }
                if (lower == "pnpm")
                {
                    bool any = AddChildIfExists(dir, "store", "pnpm-store", add);
                    any |= AddChildIfExists(dir, "cache", "pnpm-cache", add);
                    if (!any) add(OtherRecipeCatalog.BuildDynamic(dir, @"AppData\Local", null, "local-scan"));
                    continue;
                }
                if (lower == "yarn")
                {
                    if (!AddChildIfExists(dir, "Cache", "yarn-cache", add))
                        add(OtherRecipeCatalog.BuildDynamic(dir, @"AppData\Local", null, "local-scan"));
                    continue;
                }
                if (lower == "pub")
                {
                    AddChildIfExists(dir, "Cache", "pub-cache", add);
                    continue;
                }
                if (lower == "cypress")
                {
                    AddChildIfExists(dir, "Cache", "cypress-cache", add);
                    continue;
                }
                if (lower == "docker")
                {
                    if (!AddChildIfExists(dir, "wsl", "docker-wsl-data", add))
                        add(OtherRecipeCatalog.BuildDynamic(dir, @"AppData\Local", null, "local-scan"));
                    continue;
                }
                if (lower == "android")
                {
                    if (!AddChildIfExists(dir, "Sdk", "android-sdk", add))
                        add(OtherRecipeCatalog.BuildDynamic(dir, @"AppData\Local", null, "local-scan"));
                    continue;
                }
                if (lower == "npm-cache") { add(OtherRecipeCatalog.BuildById("npm-cache", dir, "local-scan")); continue; }
                if (lower == "go-build") { add(OtherRecipeCatalog.BuildById("go-build", dir, "local-scan")); continue; }
                if (lower == "deno") { add(OtherRecipeCatalog.BuildById("deno-cache", dir, "local-scan")); continue; }
                if (lower == "composer") { add(OtherRecipeCatalog.BuildById("composer-cache", dir, "local-scan")); continue; }
                if (lower == "vcpkg") { add(OtherRecipeCatalog.BuildById("vcpkg-cache", dir, "local-scan")); continue; }
                if (lower == "ms-playwright") { add(OtherRecipeCatalog.BuildById("playwright-browsers", dir, "local-scan")); continue; }
                if (lower == ".dartserver") { add(OtherRecipeCatalog.BuildById("dart-server-cache", dir, "local-scan")); continue; }

                add(OtherRecipeCatalog.BuildDynamic(dir, @"AppData\Local", null, "local-scan"));
            }
        }

        private static void ScanLocalLowAppData(DynamicOtherRoots roots, Action<CleanupGroup> add)
        {
            foreach (string dir in SafeChildDirectories(roots.LocalLowAppData))
            {
                string name = Path.GetFileName(dir);
                if (name.Equals("Microsoft", StringComparison.OrdinalIgnoreCase) || name.Equals("Temp", StringComparison.OrdinalIgnoreCase)) continue;
                add(OtherRecipeCatalog.BuildDynamic(dir, @"AppData\LocalLow", null, "locallow-scan"));
            }
        }

        private static void ScanRoamingAppData(DynamicOtherRoots roots, Action<CleanupGroup> add)
        {
            foreach (string dir in SafeChildDirectories(roots.RoamingAppData))
            {
                string name = Path.GetFileName(dir);
                string lower = name.ToLowerInvariant();
                if (lower == "microsoft")
                {
                    AddChildIfExists(dir, "Teams", "teams-cache", add);
                    continue;
                }
                if (lower == "pypoetry")
                {
                    if (!AddChildIfExists(dir, "Cache", "poetry-cache", add))
                        add(OtherRecipeCatalog.BuildDynamic(dir, @"AppData\Roaming", null, "roaming-scan"));
                    continue;
                }
                add(OtherRecipeCatalog.BuildDynamic(dir, @"AppData\Roaming", null, "roaming-scan"));
            }
        }

        private static void ScanProgramData(DynamicOtherRoots roots, Action<CleanupGroup> add)
        {
            foreach (string dir in SafeChildDirectories(roots.ProgramData))
            {
                string name = Path.GetFileName(dir);
                if (SkippedProgramData.Contains(name)) continue;
                if (name.StartsWith("regid.", StringComparison.OrdinalIgnoreCase)) continue;
                string lower = name.ToLowerInvariant();
                if (lower == "chocolatey")
                {
                    if (!AddChildIfExists(dir, "cache", "chocolatey-cache", add))
                        add(OtherRecipeCatalog.BuildDynamic(dir, "ProgramData", null, "programdata-scan"));
                    continue;
                }
                add(OtherRecipeCatalog.BuildDynamic(dir, "ProgramData", null, "programdata-scan"));
            }
        }

        private static void ScanDriveCRoot(DynamicOtherRoots roots, Action<CleanupGroup> add)
        {
            foreach (string dir in SafeChildDirectories(roots.DriveCRoot))
            {
                string name = Path.GetFileName(dir);
                if (SkippedDriveCRoots.Contains(name)) continue;
                string lower = name.ToLowerInvariant();
                if (lower == "nvidia")
                {
                    if (AddChildIfExists(dir, "DisplayDriver", "nvidia-displaydriver", add)) continue;
                }
                add(OtherRecipeCatalog.BuildDriveRoot(dir));
            }
        }

        private static bool AddChildIfExists(string parentDir, string relativeChild, string recipeId, Action<CleanupGroup> add)
        {
            string full = PathPolicy.Normalize(Path.Combine(parentDir, relativeChild));
            if (!Directory.Exists(full)) return false;
            add(OtherRecipeCatalog.BuildById(recipeId, full, "fs-scan"));
            return true;
        }

        public static List<OtherSubfolderEntry> InspectSubfolders(string groupId, string root, CancellationToken token)
        {
            var list = new List<OtherSubfolderEntry>();
            if (String.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return list;
            if (PathPolicy.HasLinkedAncestor(root)) return list;

            long rootFileBytes = 0;
            int rootFileCount = 0;

            foreach (NativeFiles.DirectoryEntry entry in NativeFiles.EnumerateEntries(root))
            {
                if (token.IsCancellationRequested) break;
                if ((entry.Attributes & FileAttributes.Directory) == 0)
                {
                    rootFileBytes += entry.Length;
                    rootFileCount++;
                    continue;
                }

                bool isLink = (entry.Attributes & FileAttributes.ReparsePoint) != 0;
                long bytes = 0; int count = 0; bool partial = false;
                if (!isLink)
                {
                    MeasureSubtree(entry.FullPath, token, out bytes, out count, out partial);
                }
                bool isProtected = isLink || OtherRecipeCatalog.IsProtectedSubfolderName(groupId, root, entry.Name);
                bool isCache = !isProtected && OtherRecipeCatalog.IsSafeCacheSubfolderName(groupId, root, entry.Name);
                string category = isLink ? "Liên kết (ReparsePoint · bỏ qua)" :
                    isProtected ? "Dữ liệu bảo vệ (cấu hình / dự án / hồ sơ)" :
                    isCache ? "Cache an toàn" :
                    "Thư mục dữ liệu";

                list.Add(new OtherSubfolderEntry
                {
                    Name = entry.Name,
                    FullPath = PathPolicy.Normalize(entry.FullPath),
                    Category = category,
                    Bytes = bytes,
                    FileCount = count,
                    Partial = partial,
                    IsDirectory = true,
                    Protected = isProtected
                });
            }

            if (rootFileCount > 0)
            {
                list.Add(new OtherSubfolderEntry
                {
                    Name = "[Tệp trực tiếp tại thư mục gốc]",
                    FullPath = PathPolicy.Normalize(root),
                    Category = "Tệp gốc",
                    Bytes = rootFileBytes,
                    FileCount = rootFileCount,
                    IsDirectory = false,
                    Protected = true
                });
            }

            return list.OrderByDescending(e => e.Bytes).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        internal static void MeasureSubtree(string directory, CancellationToken token, out long bytes, out int count, out bool partial)
        {
            bytes = 0; count = 0; partial = false;
            var stack = new Stack<string>();
            stack.Push(directory);
            int inspected = 0;
            while (stack.Count > 0 && !token.IsCancellationRequested)
            {
                string current = stack.Pop();
                try
                {
                    foreach (NativeFiles.DirectoryEntry entry in NativeFiles.EnumerateEntries(current))
                    {
                        if (token.IsCancellationRequested) return;
                        inspected++;
                        if (inspected > SubfolderMeasureLimit) { partial = true; return; }
                        if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                        if ((entry.Attributes & FileAttributes.Directory) != 0) stack.Push(entry.FullPath);
                        else { bytes += entry.Length; count++; }
                    }
                }
                catch (Exception) { partial = true; }
            }
        }
    }

    internal static class OtherRecipeCatalog
    {
        private static readonly HashSet<string> ProtectedSubfolderNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "User", "users", "Local Storage", "Session Storage", "IndexedDB", "databases", "Network",
            "Cookies", "tdata", "Projects", "project", "extensions", "workspaces", "worktrees",
            "skills", "plugins", "keybindings", "snippets", "presets", "profiles", "accounts",
            "config", "settings", "localHistory", "backups", "saved", "models", "blobs",
            "manifests", "wsl", "avd", "system-images", "platforms", "build-tools", "ndk",
            "Service Worker", "File System", "WebStorage", "Sync Data"
        };

        private static readonly HashSet<string> SafeCacheSegmentNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Cache", "Caches", "Code Cache", "GPUCache", "DawnCache", "DawnGraphiteCache",
            "DawnWebGPUCache", "ShaderCache", "GrShaderCache", "GraphiteDawnCache",
            "CachedData", "CachedExtensionVSIXs", "_cacache", "cache2", "startupCache",
            "jumplistCache", "Media Cache", "Media Cache Files", "Transient"
        };

        private static readonly HashSet<string> BrowserSafeTopDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "ShaderCache", "GrShaderCache", "GraphiteDawnCache"
        };

        private static readonly HashSet<string> BrowserSafeProfileCaches = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Code Cache", "GPUCache", "DawnCache", "DawnGraphiteCache", "DawnWebGPUCache", "ShaderCache"
        };

        public static bool IsProtectedSubfolderName(string groupId, string root, string folderName)
        {
            if (String.IsNullOrEmpty(folderName)) return true;
            if (ProtectedSubfolderNames.Contains(folderName)) return true;
            if (String.Equals(groupId, "gradle-caches", StringComparison.OrdinalIgnoreCase))
                return folderName.Equals("modules-2", StringComparison.OrdinalIgnoreCase);
            if (String.Equals(groupId, "gradle-daemon", StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        public static bool IsSafeCacheSubfolderName(string groupId, string root, string folderName)
        {
            if (String.IsNullOrEmpty(folderName) || ProtectedSubfolderNames.Contains(folderName)) return false;
            if (SafeCacheSegmentNames.Contains(folderName) || BrowserSafeTopDirs.Contains(folderName)) return true;
            string leaf = Path.GetFileName(root);
            if (leaf.Equals("Spotify", StringComparison.OrdinalIgnoreCase) &&
                (folderName.Equals("Data", StringComparison.OrdinalIgnoreCase) || folderName.Equals("Storage", StringComparison.OrdinalIgnoreCase)))
                return true;
            if (String.Equals(groupId, "android-sdk", StringComparison.OrdinalIgnoreCase) &&
                (folderName.Equals(".temp", StringComparison.OrdinalIgnoreCase) || folderName.Equals(".downloadIntermediates", StringComparison.OrdinalIgnoreCase)))
                return true;
            return false;
        }

        public static bool MatchesBrowserSubcache(string root, string path)
        {
            if (!PathPolicy.IsWithin(path, root) || Cleaner.IsLockOrTagFile(path)) return false;
            string relative = PathPolicy.Normalize(path).Substring(PathPolicy.Normalize(root).Length + 1);
            string[] parts = relative.Split('\\');
            if (parts.Length < 2) return false;
            string first = parts[0];
            if (BrowserSafeTopDirs.Contains(first)) return true;
            if (first.Equals("Crashpad", StringComparison.OrdinalIgnoreCase) && parts.Length >= 3)
                return parts[1].Equals("completed", StringComparison.OrdinalIgnoreCase) || parts[1].Equals("reports", StringComparison.OrdinalIgnoreCase);
            bool isProfile = first.Equals("Default", StringComparison.OrdinalIgnoreCase) ||
                first.StartsWith("Profile ", StringComparison.OrdinalIgnoreCase) ||
                first.Equals("Guest Profile", StringComparison.OrdinalIgnoreCase) ||
                first.Equals("System Profile", StringComparison.OrdinalIgnoreCase);
            if (!isProfile || parts.Length < 3) return false;
            string second = parts[1];
            if (BrowserSafeProfileCaches.Contains(second)) return true;
            if (second.Equals("Cache", StringComparison.OrdinalIgnoreCase) && parts.Length >= 4 &&
                parts[2].Equals("Cache_Data", StringComparison.OrdinalIgnoreCase))
                return true;
            return false;
        }

        public static bool MatchesSafeSubcache(string groupId, string root, string path)
        {
            if (!PathPolicy.IsWithin(path, root) || Cleaner.IsLockOrTagFile(path)) return false;
            string normRoot = PathPolicy.Normalize(root);
            string relative = PathPolicy.Normalize(path).Substring(normRoot.Length + 1);
            string[] parts = relative.Split('\\');
            if (parts.Length < 2) return false;

            for (int i = 0; i < parts.Length - 1; i++)
            {
                if (ProtectedSubfolderNames.Contains(parts[i])) return false;
            }

            string rootLeaf = Path.GetFileName(normRoot);
            if (rootLeaf.Equals("Spotify", StringComparison.OrdinalIgnoreCase))
            {
                if (parts[0].Equals("Data", StringComparison.OrdinalIgnoreCase) || parts[0].Equals("Storage", StringComparison.OrdinalIgnoreCase))
                    return true;
                if (parts[0].Equals("Browser", StringComparison.OrdinalIgnoreCase) && parts.Length >= 3 &&
                    parts[1].Equals("Cache", StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            if (rootLeaf.Equals("Adobe", StringComparison.OrdinalIgnoreCase))
            {
                if (parts[0].Equals("Common", StringComparison.OrdinalIgnoreCase) && parts.Length >= 3 &&
                    (parts[1].Equals("Media Cache", StringComparison.OrdinalIgnoreCase) ||
                     parts[1].Equals("Media Cache Files", StringComparison.OrdinalIgnoreCase) ||
                     parts[1].Equals("Caches", StringComparison.OrdinalIgnoreCase)))
                    return true;
            }

            if (String.Equals(groupId, "android-sdk", StringComparison.OrdinalIgnoreCase))
            {
                if (parts[0].Equals(".temp", StringComparison.OrdinalIgnoreCase) ||
                    parts[0].Equals(".downloadIntermediates", StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            for (int i = 0; i < parts.Length - 1; i++)
            {
                if (SafeCacheSegmentNames.Contains(parts[i])) return true;
                if (parts[i].Equals("Crashpad", StringComparison.OrdinalIgnoreCase) && i + 1 < parts.Length - 1 &&
                    (parts[i + 1].Equals("completed", StringComparison.OrdinalIgnoreCase) || parts[i + 1].Equals("reports", StringComparison.OrdinalIgnoreCase)))
                    return true;
            }
            return false;
        }

        // root is %LOCALAPPDATA%\Packages, so paths are <package>\<area>\...
        // LocalState and the rest of LocalCache hold real app data; only temporary and cache folders match.
        public static bool MatchesStoreAppCache(string root, string path)
        {
            if (!PathPolicy.IsWithin(path, root) || Cleaner.IsLockOrTagFile(path)) return false;
            string[] parts = PathPolicy.Normalize(path).Substring(PathPolicy.Normalize(root).Length + 1).Split('\\');
            if (parts.Length < 3) return false;
            string area = parts[1];
            if (area.Equals("TempState", StringComparison.OrdinalIgnoreCase)) return true;
            if (area.Equals("AC", StringComparison.OrdinalIgnoreCase))
                return parts.Length >= 4 && (parts[2].Equals("INetCache", StringComparison.OrdinalIgnoreCase) || parts[2].Equals("Temp", StringComparison.OrdinalIgnoreCase));
            if (!area.Equals("LocalCache", StringComparison.OrdinalIgnoreCase)) return false;
            // New Teams already has its own row; matching it twice would double the reported size.
            if (parts.Length > 4 && parts[0].StartsWith("MSTeams_", StringComparison.OrdinalIgnoreCase) &&
                parts[2].Equals("Microsoft", StringComparison.OrdinalIgnoreCase) && parts[3].Equals("MSTeams", StringComparison.OrdinalIgnoreCase)) return false;
            if (parts.Length > 4 && parts[2].Equals("Local", StringComparison.OrdinalIgnoreCase))
            {
                // uv documents that its cache must not be edited file by file; it gets a whole-folder row instead.
                if (parts[3].Equals("uv", StringComparison.OrdinalIgnoreCase)) return false;
                if (parts[3].Equals("go-build", StringComparison.OrdinalIgnoreCase)) return true;
            }
            bool cache = false;
            for (int i = 2; i < parts.Length - 1; i++)
            {
                // Poetry keeps live virtual environments below its "Cache" folder.
                if (ProtectedSubfolderNames.Contains(parts[i]) || parts[i].Equals("virtualenvs", StringComparison.OrdinalIgnoreCase) ||
                    parts[i].Equals("envs", StringComparison.OrdinalIgnoreCase)) return false;
                if (SafeCacheSegmentNames.Contains(parts[i])) cache = true;
            }
            return cache;
        }

        public static CleanupGroup BuildStoreAppCache(string root)
        {
            return new CleanupGroup("store-app-cache", "Cache app Microsoft Store · Packages", "Chỉ dọn cache và file tạm của app Store · giữ dữ liệu & đăng nhập", root, true, CleanupRule.StoreAppCache,
                "Đóng các app Store đang mở trước khi dọn. Chỉ xóa TempState, AC\\INetCache, AC\\Temp và các thư mục cache bên trong LocalCache. LocalState, cấu hình, phiên đăng nhập và virtualenv được giữ nguyên. Cache uv có dòng riêng.",
                "", "https://learn.microsoft.com/en-us/windows/apps/design/app-settings/store-and-retrieve-app-data", null, null, "local-scan", null, true);
        }

        public static CleanupGroup BuildStoreUvCache(string root, string packageName)
        {
            string app = packageName.Split('_')[0];
            return new CleanupGroup("store-uv-" + app.ToLowerInvariant(), "uv · cache trong app " + app, "Xóa trọn cache gói Python mà app Store này tải về · tải lại khi cần", root, true, CleanupRule.InspectOnly,
                "Xóa toàn bộ nội dung cache uv nằm riêng trong app " + app + " (tương đương uv cache clean), giữ thư mục gốc. Đóng hẳn app trước khi chạy; lần sau uv sẽ tải lại gói.",
                "", "https://docs.astral.sh/uv/concepts/cache/", CommandAction.ClearContents, null, "local-scan",
                "package:" + packageName, true);
        }

        public static CleanupGroup CreateWindowsUpdateGroup(string root)
        {
            return new CleanupGroup(WindowsUpdateCache.GroupId, "Windows Update · Download", "Cache cập nhật đã tải · cần quyền quản trị", root, true, CleanupRule.InspectOnly,
                WindowsUpdateCache.Guidance, WindowsUpdateCache.DisplayCommand(root), "https://learn.microsoft.com/en-us/troubleshoot/windows-client/installing-updates-features-roles/additional-resources-for-windows-update",
                null, null, "system", null, true);
        }

        public static CleanupGroup BuildById(string id, string root, string source)
        {
            string norm = PathPolicy.Normalize(root);
            const string gradleDoc = "https://docs.gradle.org/current/userguide/directory_layout.html";
            switch (id)
            {
                case "gradle-caches":
                    return new CleanupGroup(id, "Gradle · caches", "Dọn cache sinh lại được; giữ modules-2 và lock", norm, true, CleanupRule.GradleDerived,
                        "Đóng Android Studio/IDE, dừng build và Gradle daemon trước khi dọn. Nút Dọn mục đã chọn chỉ xóa file đủ tuổi trong build-cache-N, jars-N, transforms-N; giữ modules-2, metadata và lock. Nút Chạy lệnh xóa toàn bộ thư mục caches.",
                        "# PowerShell: dừng daemon trước khi xóa\n# .\\gradlew.bat --stop\n" + Cleaner.FolderResetCommand(norm), gradleDoc, null, null, source, "java", false);
                case "gradle-daemon":
                    return new CleanupGroup(id, "Gradle · daemon logs", "Chỉ dọn daemon-*.out.log; giữ registry.bin", norm, true, CleanupRule.GradleLogs,
                        "Dừng Gradle daemon và đóng IDE trước khi dọn. Nút Dọn chỉ xóa log daemon-*.out.log, giữ registry.bin và lock. Nút Chạy lệnh xóa toàn bộ thư mục daemon.",
                        "# PowerShell: dừng daemon trước khi xóa\n# .\\gradlew.bat --stop\n" + Cleaner.FolderResetCommand(norm), gradleDoc, null, null, source, "java", false);
                case "gradle-wrapper-dists":
                    return new CleanupGroup(id, "Gradle · wrapper distributions", "Các bản Gradle ZIP/đã giải nén tải về cho từng dự án · tự tải lại khi build", norm, true, CleanupRule.SafeCacheFolder,
                        "Chứa các phiên bản Gradle wrapper đã tải về. Đóng IDE và dừng daemon trước khi dọn; các dự án sẽ tự tải lại đúng phiên bản Gradle khi chạy gradlew.",
                        "gradle --stop\n" + Cleaner.FolderResetCommand(norm), gradleDoc, null, null, source, "java", false);
                case "gradle-config-cache":
                    return new CleanupGroup(id, "Gradle · configuration cache", "Cache cấu hình build Gradle · tự tạo lại khi chạy build", norm, true, CleanupRule.SafeCacheFolder,
                        "Cache trạng thái configuration của Gradle. Đóng IDE và dừng daemon trước khi dọn.",
                        "gradle --stop\n" + Cleaner.FolderResetCommand(norm), gradleDoc, null, null, source, "java", false);
                case "gradle-native":
                    return new CleanupGroup(id, "Gradle · native", "Thư viện native của Gradle · tự giải nén lại khi chạy", norm, true, CleanupRule.SafeCacheFolder,
                        "Thư viện native JNA/file-events do Gradle giải nén. Đóng IDE và dừng daemon trước khi dọn.",
                        "gradle --stop\n" + Cleaner.FolderResetCommand(norm), gradleDoc, null, null, source, "java", false);
                case "go-modules":
                    return new CleanupGroup(id, "Go · module cache", "Dùng go clean -modcache · không gồm mã nguồn go/src", norm, true, CleanupRule.InspectOnly,
                        "Đây là module cache của Go (thường chỉ đọc). Đóng build Go trước khi chạy lệnh go clean -modcache; không xóa go/src hoặc go/bin.",
                        "go env GOMODCACHE\ngo clean -modcache", "https://go.dev/ref/mod#module-cache", null, null, source);
                case "go-build":
                    return new CleanupGroup(id, "Go · build cache", "Cache biên dịch Go · dùng go clean -cache hoặc dọn trực tiếp", norm, true, CleanupRule.SafeCacheFolder,
                        "Cache biên dịch tăng tốc của Go. Có thể dọn qua go clean -cache hoặc dọn file đủ điều kiện; lần build tiếp theo sẽ biên dịch lại.",
                        "go env GOCACHE\ngo clean -cache", "https://go.dev/cmd/go/", null, null, source);
                case "npm-cache":
                    return new CleanupGroup(id, "npm · cache", "Dùng npm cache clean --force hoặc dọn trực tiếp _cacache", norm, true, CleanupRule.SafeCacheFolder,
                        "Cache tải gói của npm. Đóng các tiến trình npm đang chạy trước khi dọn. Không ảnh hưởng node_modules của dự án.",
                        "npm config get cache\nnpm cache clean --force", "https://docs.npmjs.com/cli/v11/commands/npm-cache", null, null, source);
                case "pnpm-store":
                    return new CleanupGroup(id, "pnpm · store", "Dùng pnpm store prune · chỉ xóa gói mồ côi không còn liên kết", norm, true, CleanupRule.InspectOnly,
                        "Kho lưu hard-link dùng chung của pnpm. Luôn dùng pnpm store prune để chỉ gỡ package không còn dự án nào liên kết; không xóa trực tiếp thư mục store.",
                        "pnpm store path\npnpm store prune", "https://pnpm.io/cli/store#prune", null, null, source);
                case "pnpm-cache":
                    return new CleanupGroup(id, "pnpm · metadata cache", "Cache metadata của pnpm · an toàn để xóa", norm, true, CleanupRule.SafeCacheFolder,
                        "Cache metadata và danh mục gói của pnpm (khác với pnpm store). An toàn để dọn khi không có lệnh pnpm đang chạy.",
                        "pnpm cache delete", "https://pnpm.io/cli/cache-delete", null, null, source);
                case "yarn-cache":
                    return new CleanupGroup(id, "Yarn · cache", "Dùng yarn cache clean · dọn archive gói đã tải", norm, true, CleanupRule.SafeCacheFolder,
                        "Cache gói của Yarn. Đóng tiến trình cài gói Yarn trước khi chạy.",
                        "yarn cache dir\nyarn cache clean", "https://classic.yarnpkg.com/en/docs/cli/cache", null, null, source);
                case "yarn-berry-cache":
                    return new CleanupGroup(id, "Yarn Berry · global cache", "Cache Yarn v2+ · an toàn để dọn", norm, true, CleanupRule.SafeCacheFolder,
                        "Global cache của Yarn Berry (v2+). Có thể dọn qua yarn cache clean --all hoặc dọn trực tiếp.",
                        "yarn cache clean --all", "https://yarnpkg.com/cli/cache/clean", null, null, source);
                case "bun-cache":
                    return new CleanupGroup(id, "Bun · package cache", "Dùng bun pm cache rm · cache tải gói của Bun", norm, true, CleanupRule.SafeCacheFolder,
                        "Cache gói đã tải của Bun. Có thể chạy bun pm cache rm hoặc dọn trực tiếp khi không có tiến trình bun đang cài gói.",
                        "bun pm cache\nbun pm cache rm", "https://bun.sh/docs/cli/pm#cache", null, null, source);
                case "deno-cache":
                    return new CleanupGroup(id, "Deno · cache & compiled modules", "Dùng deno clean · cache tải từ xa và biên dịch", norm, true, CleanupRule.SafeCacheFolder,
                        "Thư mục DENO_DIR chứa module tải về và mã biên dịch. Chạy deno clean để dọn an toàn.",
                        "deno info\ndeno clean", "https://docs.deno.com/runtime/reference/cli/clean/", null, null, source);
                case "cargo-registry-cache":
                    return new CleanupGroup(id, "Rust / Cargo · registry cache", "Các file nén .crate đã tải · tải lại khi build", norm, true, CleanupRule.SafeCacheFolder,
                        "Chứa file nén .crate của Cargo. Không xóa khi cargo đang build. An toàn để dọn toàn bộ vì Cargo sẽ tải lại crate dự án cần.",
                        Cleaner.FolderResetCommand(norm), "https://doc.rust-lang.org/cargo/guide/cargo-home.html", null, null, source);
                case "cargo-registry-src":
                    return new CleanupGroup(id, "Rust / Cargo · registry src", "Mã nguồn crate đã giải nén từ registry", norm, true, CleanupRule.SafeCacheFolder,
                        "Mã nguồn giải nén của các crate bên ngoài. Đóng IDE/rust-analyzer và dừng cargo build trước khi dọn.",
                        Cleaner.FolderResetCommand(norm), "https://doc.rust-lang.org/cargo/guide/cargo-home.html", null, null, source);
                case "cargo-git-checkouts":
                case "cargo-git-db":
                    return new CleanupGroup(id, "Rust / Cargo · git cache (" + Path.GetFileName(norm) + ")", "Cache dependency Git của Cargo · tải lại khi build", norm, true, CleanupRule.SafeCacheFolder,
                        "Bản sao git dependency của Cargo. Đóng IDE/rust-analyzer trước khi dọn.",
                        Cleaner.FolderResetCommand(norm), "https://doc.rust-lang.org/cargo/guide/cargo-home.html", null, null, source);
                case "rustup-downloads":
                case "rustup-tmp":
                    return new CleanupGroup(id, "Rustup · " + Path.GetFileName(norm), "Tệp cài đặt toolchain tạm của Rustup · an toàn để dọn", norm, true, CleanupRule.SafeCacheFolder,
                        "File tải tạm trong quá trình cài/cập nhật toolchain Rustup. Không ảnh hưởng toolchain đã cài trong .rustup\\toolchains.",
                        Cleaner.FolderResetCommand(norm), "https://rust-lang.github.io/rustup/", null, null, source);
                case "rustup-toolchains":
                    return new CleanupGroup(id, "Rustup · toolchains & dữ liệu (.rustup)", "Chỉ thống kê · dùng rustup toolchain uninstall để gỡ bản cũ", norm, true, CleanupRule.InspectOnly,
                        "Chứa các trình biên dịch Rust đã cài. Không xóa cả thư mục; dùng rustup toolchain list và rustup toolchain uninstall <tên> để gỡ bản không còn dùng.",
                        "rustup toolchain list\nrustup toolchain uninstall <toolchain>", "https://rust-lang.github.io/rustup/", null, null, source, null, true);
                case "pip-cache":
                    return new CleanupGroup(id, "pip · Python cache", "Dùng pip cache purge · xóa wheel và gói tải về", norm, true, CleanupRule.SafeCacheFolder,
                        "Cache wheel/HTTP của pip. Không ảnh hưởng môi trường ảo (.venv) hay gói đã cài.",
                        "pip cache dir\npip cache purge", "https://pip.pypa.io/en/stable/cli/pip_cache/", null, null, source);
                case "uv-cache":
                    return new CleanupGroup(id, "uv · Python cache", "Dùng uv cache clean · xóa cache gói Python của uv", norm, true, CleanupRule.SafeCacheFolder,
                        "Cache gói Python của uv. Đóng các tiến trình uv đang chạy trước khi dọn.",
                        "uv cache dir\nuv cache clean", "https://docs.astral.sh/uv/concepts/cache/", null, null, source);
                case "poetry-cache":
                    return new CleanupGroup(id, "Poetry · Python cache", "Cache gói và virtualenv archive của Poetry", norm, true, CleanupRule.SafeCacheFolder,
                        "Cache tải gói của Poetry. An toàn để dọn khi không chạy poetry install.",
                        "poetry cache list\npoetry cache clear --all .", "https://python-poetry.org/docs/cli/#cache-clear", null, null, source);
                case "conda-pkgs":
                    return new CleanupGroup(id, "Conda · package cache (pkgs)", "Dùng conda clean --all --yes · xóa tarball và gói thừa", norm, true, CleanupRule.InspectOnly,
                        "Kho lưu tarball và gói giải nén của Conda/Miniconda. Dùng conda clean --all để xóa gói không còn dùng trong môi trường.",
                        "conda clean --all --yes", "https://docs.conda.io/projects/conda/en/latest/commands/clean.html", null, null, source);
                case "composer-cache":
                    return new CleanupGroup(id, "Composer · PHP cache", "Dùng composer clear-cache · xóa gói PHP đã tải", norm, true, CleanupRule.SafeCacheFolder,
                        "Cache gói PHP của Composer. Không ảnh hưởng thư mục vendor của các dự án.",
                        "composer clear-cache", "https://getcomposer.org/doc/03-cli.md#clear-cache-clearcache", null, null, source);
                case "nuget-http-cache":
                case "nuget-plugins-cache":
                    return new CleanupGroup(id, "NuGet · " + Path.GetFileName(norm), "Cache tải gói NuGet · rất an toàn để dọn", norm, true, CleanupRule.SafeCacheFolder,
                        "Cache HTTP/plugin của NuGet. Đóng Visual Studio, Rider và dừng dotnet build trước khi dọn.",
                        "dotnet nuget locals http-cache --list\ndotnet nuget locals http-cache --clear", "https://learn.microsoft.com/en-us/nuget/consume-packages/managing-the-global-packages-and-cache-folders", null, null, source, "dotnet", false);
                case "nuget-global-packages":
                    return new CleanupGroup(id, "NuGet · global packages", "Dùng dotnet nuget locals global-packages --clear", norm, true, CleanupRule.InspectOnly,
                        "Thư mục chứa các gói NuGet đã giải nén dùng chung cho các dự án .NET. Đóng Visual Studio/Rider và dừng build trước khi chạy; các dự án sẽ cần dotnet restore lại.",
                        "dotnet nuget locals global-packages --list\ndotnet nuget locals global-packages --clear", "https://learn.microsoft.com/en-us/nuget/consume-packages/managing-the-global-packages-and-cache-folders", null, null, source, "dotnet", false);
                case "maven-repository":
                    return new CleanupGroup(id, "Maven · repository", "Có thể chứa artifact nội bộ chỉ lưu tại máy", norm, true, CleanupRule.InspectOnly,
                        "Không coi toàn bộ repository là dữ liệu có thể tải lại: mvn install có thể lưu artifact nội bộ chưa publish. Sao lưu artifact nội bộ trước khi reset; giữ .m2\\settings.xml ở bên ngoài.",
                        "mvn dependency:purge-local-repository -DreResolve=false", "https://maven.apache.org/plugins/maven-dependency-plugin/examples/purging-local-repository.html", null, null, source);
                case "pub-cache":
                    return new CleanupGroup(id, "Flutter / Dart · Pub cache", "Dọn bằng flutter pub cache clean · có thể ảnh hưởng tool global", norm, true, CleanupRule.InspectOnly,
                        "Đóng Flutter/Dart và IDE trước khi chạy. Sau khi dọn cần flutter pub get lại trong từng dự án và kích hoạt lại tool global như FVM.",
                        "flutter pub cache clean", "https://dart.dev/tools/pub/cmd/pub-cache", null, null, source);
                case "dart-server-cache":
                    return new CleanupGroup(id, "Dart · Analysis Server cache (.dartServer)", "Cache phân tích mã Dart · tự tạo lại khi mở IDE", norm, true, CleanupRule.SafeCacheFolder,
                        "Cache index và phân tích của Dart Analysis Server. Đóng VS Code / Android Studio trước khi dọn.",
                        Cleaner.FolderResetCommand(norm), "https://dart.dev/tools", null, null, source);
                case "fvm-sdks":
                    return new CleanupGroup(id, "FVM · Flutter SDK", "SDK đã cài · chọn phiên bản khi gỡ", norm, true, CleanupRule.InspectOnly,
                        "SDK không phải rác. Bấm Chọn SDK / chạy để chọn đúng một phiên bản trong fvm\\versions cần gỡ; kiểm tra .fvmrc của các dự án trước khi gỡ.",
                        "fvm list\nfvm remove <version>", "https://fvm.app/documentation/guides/basic-commands", null, null, source, null, true);
                case "android-cache":
                case "android-build-cache":
                    return new CleanupGroup(id, "Android · " + Path.GetFileName(norm), "Cache build/emulator trong .android · an toàn để dọn", norm, true, CleanupRule.SafeCacheFolder,
                        "Cache build cũ của Android tools. Đóng Android Studio và emulator trước khi dọn.",
                        Cleaner.FolderResetCommand(norm), "https://developer.android.com/studio/build/build-cache", null, null, source, "java", false);
                case "android-avd":
                    return new CleanupGroup(id, "Android · máy ảo Emulator (.android\\avd)", "Chỉ thống kê · xóa máy ảo không dùng trong Device Manager hoặc chuyển ổ D", norm, true, CleanupRule.InspectOnly,
                        "Chứa ổ đĩa ảo (.img/.qcow2) của Android Emulator, thường chiếm 10–40 GB. Nên xóa máy ảo không dùng trong Android Studio → Device Manager, hoặc đặt biến môi trường ANDROID_AVD_HOME trỏ sang ổ D.",
                        "setx ANDROID_AVD_HOME \"D:\\Android\\avd\"", "https://developer.android.com/studio/run/managing-avds", null, null, source, null, true);
                case "android-sdk":
                    return new CleanupGroup(id, "Android · SDK (platforms & system-images)", "Chỉ dọn phần tải tạm .temp · gỡ API cũ trong SDK Manager", norm, true, CleanupRule.SafeSubcaches,
                        "Chứa SDK platform, build-tools và system images. Nút Dọn chỉ xóa thư mục tải tạm (.temp/.downloadIntermediates); để thu hồi nhiều GB, mở Android Studio → SDK Manager gỡ các bản API/system-images cũ hoặc chuyển thư mục Sdk sang ổ D và đặt ANDROID_HOME.",
                        "setx ANDROID_HOME \"D:\\Android\\Sdk\"", "https://developer.android.com/studio/intro/update#sdk-manager", null, null, source, null, true);
                case "playwright-browsers":
                    return new CleanupGroup(id, "Playwright · browsers", "Các bản Chromium/Firefox/WebKit kiểm thử · cần cài lại khi chạy test", norm, true, CleanupRule.SafeCacheFolder,
                        "Binary trình duyệt kiểm thử của Playwright, thường chiếm vài GB qua nhiều phiên bản. Cần chạy lại npx playwright install khi chạy test.",
                        "npx playwright uninstall --all", "https://playwright.dev/docs/browsers#managing-browser-binaries", null, null, source);
                case "cypress-cache":
                    return new CleanupGroup(id, "Cypress · cache", "Binary các phiên bản Cypress đã tải · cần tải lại khi chạy", norm, true, CleanupRule.SafeCacheFolder,
                        "Binary các phiên bản Cypress đã tải. Cần chạy npx cypress install cho phiên bản đang dùng sau khi dọn.",
                        "npx cypress cache clear", "https://docs.cypress.io/app/references/command-line#cypress-cache", null, null, source);
                case "puppeteer-cache":
                    return new CleanupGroup(id, "Puppeteer · browsers", "Trình duyệt tải về cho Puppeteer · cần tải lại khi dùng", norm, true, CleanupRule.SafeCacheFolder,
                        "Binary Chrome/Chromium tải về bởi Puppeteer.",
                        "npx puppeteer browsers clear", "https://pptr.dev/guides/configuration", null, null, source);
                case "huggingface-cache":
                    return new CleanupGroup(id, "Hugging Face · models & datasets", "Chỉ thống kê · dùng CLI của Hugging Face để chọn model cần xóa", norm, true, CleanupRule.InspectOnly,
                        "Chứa trọng số mô hình AI và dataset tải về từ Hugging Face Hub. Dùng huggingface-cli delete-cache để xóa chọn lọc tránh tải lại hàng chục GB.",
                        "pip install -U \"huggingface_hub[cli]\"\nhuggingface-cli scan-cache\nhuggingface-cli delete-cache", "https://huggingface.co/docs/huggingface_hub/guides/manage-cache", null, null, source);
                case "ollama-models":
                    return new CleanupGroup(id, "Ollama · local LLM models", "Chỉ thống kê · gỡ từng model qua ollama rm", norm, true, CleanupRule.InspectOnly,
                        "Lưu các mô hình LLM cục bộ. Không xóa trực tiếp blob để tránh hỏng manifest; dùng ollama list và ollama rm để gỡ từng model.",
                        "ollama list\nollama rm <ten-model>", "https://github.com/ollama/ollama/blob/main/docs/faq.md", null, null, source, null, true);
                case "docker-wsl-data":
                    return new CleanupGroup(id, "Docker Desktop / WSL2 · đĩa ảo (.vhdx)", "Chỉ thống kê · dọn bằng docker system prune rồi nén compact vdisk", norm, true, CleanupRule.InspectOnly,
                        "Đĩa ảo WSL2 (docker_data.vhdx / ext4.vhdx) tự phình to và không tự thu nhỏ sau khi xóa container. KHÔNG xóa trực tiếp file .vhdx nếu còn dữ liệu! Chạy docker system prune -a, thoát Docker Desktop, tắt WSL (wsl --shutdown) rồi nén bằng diskpart.",
                        "docker system df\ndocker system prune -a --volumes\nwsl --shutdown\n# Trong PowerShell Admin chạy diskpart:\n# select vdisk file=\"" + norm + "\\data\\ext4.vhdx\"\n# compact vdisk", "https://docs.docker.com/desktop/troubleshoot-and-support/troubleshoot/topics/#virtual-disk-limit", null, null, source, null, true);
                case "wsl-ubuntu-distro":
                    return new CleanupGroup(id, "WSL2 · hệ điều hành Linux (" + Path.GetFileName(norm) + ")", "Chỉ thống kê · đĩa ảo ext4.vhdx của bản phân phối WSL", norm, true, CleanupRule.InspectOnly,
                        "Chứa toàn bộ hệ thống tệp Linux trong WSL2. Không xóa trực tiếp để tránh mất dữ liệu! Để thu hồi dung lượng trống: dọn bên trong Linux (apt clean, docker prune), sau đó wsl --shutdown và dùng diskpart compact vdisk hoặc wsl --export sang ổ D.",
                        "wsl --list -v\nwsl --shutdown", "https://learn.microsoft.com/en-us/windows/wsl/disk-space", null, null, source, null, true);
                case "vcpkg-cache":
                    return new CleanupGroup(id, "vcpkg · binary & download cache", "Cache biên dịch/tải gói C/C++ của vcpkg", norm, true, CleanupRule.SafeCacheFolder,
                        "Cache nhị phân và gói tải về của vcpkg. An toàn để dọn khi không có tiến trình vcpkg/CMake đang build.",
                        Cleaner.FolderResetCommand(norm), "https://learn.microsoft.com/en-us/vcpkg/users/binarycaching", null, null, source);
                case "chocolatey-cache":
                    return new CleanupGroup(id, "Chocolatey · download cache", "File cài đặt .nupkg/.exe đã tải về bởi Chocolatey", norm, true, CleanupRule.SafeCacheFolder,
                        "Cache gói cài đặt tạm của Chocolatey trong ProgramData. Cần quyền Admin nếu một số mục bị giới hạn ghi.",
                        Cleaner.FolderResetCommand(norm), "https://docs.chocolatey.org/en-us/choco/commands/cache", null, null, source);
                case "scoop-cache":
                    return new CleanupGroup(id, "Scoop · download cache", "Các bộ cài đặt đã tải về bởi Scoop · rất an toàn để xóa", norm, true, CleanupRule.SafeCacheFolder,
                        "Bộ cài nén đã tải về khi cài ứng dụng qua Scoop. Có thể chạy scoop cache rm * hoặc dọn trực tiếp.",
                        "scoop cache rm *", "https://scoop.sh/", null, null, source);
                case "vs-packages":
                    return new CleanupGroup(id, "Visual Studio · Packages cache", "Chỉ thống kê · gói cài đặt của Visual Studio Installer", norm, true, CleanupRule.InspectOnly,
                        "Lưu các gói tải về cho Visual Studio Installer. Không nên xóa tay toàn bộ để tránh lỗi Modify/Repair/Uninstall; nếu thiếu ổ C có thể cấu hình Cache Path sang ổ D trong Visual Studio Installer.",
                        "\"C:\\Program Files (x86)\\Microsoft Visual Studio\\Installer\\setup.exe\"", "https://learn.microsoft.com/en-us/visualstudio/install/change-installation-locations", null, null, source, null, true);
                case "winget-packages":
                    return new CleanupGroup(id, "WinGet · Packages (ứng dụng đã cài)", "Chỉ thống kê · thư mục ứng dụng cài qua winget", norm, true, CleanupRule.InspectOnly,
                        "Chứa các gói portable/ứng dụng đã cài qua Windows Package Manager (winget). Gỡ ứng dụng không dùng bằng lệnh winget uninstall.",
                        "winget list\nwinget uninstall <tên-gói>", "https://learn.microsoft.com/en-us/windows/package-manager/winget/", null, null, source, null, true);
                case "edge-user-data":
                    return new CleanupGroup(id, "Microsoft Edge · dữ liệu & cache trình duyệt", "Chỉ dọn Cache/Code Cache/GPUCache · giữ Cookies, lịch sử & mật khẩu", norm, true, CleanupRule.BrowserSubcaches,
                        "Đóng hoàn toàn Microsoft Edge trước khi dọn. Ứng dụng CHỈ xóa Cache_Data, Code Cache, GPUCache, DawnCache, ShaderCache và Crashpad; tuyệt đối giữ nguyên Cookies, Login Data, History, Bookmarks và Extension.",
                        "", "https://support.microsoft.com/en-us/microsoft-edge/view-and-delete-browser-history-in-microsoft-edge-00cf7943-a9e1-975a-a33d-ac10ce454ca4", null, null, source, null, true);
                case "chrome-user-data":
                    return new CleanupGroup(id, "Google Chrome · dữ liệu & cache trình duyệt", "Chỉ dọn Cache/Code Cache/GPUCache · giữ Cookies, lịch sử & mật khẩu", norm, true, CleanupRule.BrowserSubcaches,
                        "Đóng hoàn toàn Google Chrome trước khi dọn. Ứng dụng CHỈ xóa Cache_Data, Code Cache, GPUCache, DawnCache, ShaderCache và Crashpad; tuyệt đối giữ nguyên Cookies, Login Data, History, Bookmarks và Extension.",
                        "", "https://support.google.com/accounts/answer/32050", null, null, source, null, true);
                case "brave-user-data":
                    return new CleanupGroup(id, "Brave Browser · dữ liệu & cache trình duyệt", "Chỉ dọn Cache/Code Cache/GPUCache · giữ Cookies, lịch sử & ví", norm, true, CleanupRule.BrowserSubcaches,
                        "Đóng hoàn toàn Brave trước khi dọn. Ứng dụng CHỈ xóa Cache_Data, Code Cache, GPUCache, DawnCache, ShaderCache và Crashpad; tuyệt đối giữ nguyên Cookies, Login Data và dữ liệu hồ sơ.",
                        "", "", null, null, source, null, true);
                case "google-drivefs":
                    return new CleanupGroup(id, "Google Drive · cache đồng bộ (DriveFS)", "Chỉ thống kê · đóng Google Drive hoặc chỉnh vị trí cache trong app", norm, true, CleanupRule.InspectOnly,
                        "Chứa cache tệp ngoại tuyến của Google Drive for Desktop. Không xóa khi đang đồng bộ; hãy vào Google Drive Preferences để chuyển thư mục cache sang ổ D hoặc xóa bớt file offline.",
                        "", "https://support.google.com/drive/answer/10838124", null, null, source, null, true);
                case "teams-cache":
                    return new CleanupGroup(id, "Microsoft Teams (Classic) · cache", "Dọn cache & blob hiển thị của Teams Classic · giữ đăng nhập", norm, true, CleanupRule.SafeSubcaches,
                        "Đóng hoàn toàn Microsoft Teams từ khay hệ thống trước khi dọn. Ứng dụng chỉ xóa các thư mục con cache/GPUCache/Code Cache.",
                        "", "https://learn.microsoft.com/en-us/microsoftteams/troubleshoot/teams-administration/clear-teams-cache", null, null, source);
                case "new-msteams-cache":
                    return new CleanupGroup(id, "Microsoft Teams (New) · LocalCache", "Cache ứng dụng New Teams · thoát Teams trước khi dọn", norm, true, CleanupRule.SafeCacheFolder,
                        "Theo tài liệu Microsoft, xóa nội dung thư mục MSTeams khi đã thoát hẳn Teams sẽ giúp dọn cache sạch mà không mất lịch sử chat trên cloud.",
                        Cleaner.FolderResetCommand(norm), "https://learn.microsoft.com/en-us/microsoftteams/troubleshoot/teams-administration/clear-teams-cache", null, null, source);
                case "generic-cache":
                    return new CleanupGroup(id, ".cache · dữ liệu nhiều công cụ (Home)", "Chỉ dọn thư mục con cache an toàn hoặc bấm Chi tiết/Chạy lệnh để reset", norm, true, CleanupRule.SafeSubcaches,
                        "Chứa cache của nhiều công cụ CLI/AI. Nút Dọn mục đã chọn chỉ dọn các thư mục con mang tên cache; nút Chạy lệnh xóa toàn bộ nội dung .cache (cẩn thận nếu có mô hình AI bên trong).",
                        Cleaner.FolderResetCommand(norm), "", null, null, source);
                case "codex-data":
                    return new CleanupGroup(id, ".codex · dữ liệu ứng dụng (Home)", "Reset dữ liệu · có thể mất cấu hình và lịch sử", norm, true, CleanupRule.InspectOnly,
                        "Nút Chạy lệnh xóa toàn bộ nội dung .codex, giữ thư mục gốc. Có thể mất cấu hình, đăng nhập, lịch sử, skills, plugins và worktrees. Đóng Codex/ChatGPT trước khi reset.",
                        "", "https://learn.chatgpt.com/docs/config-file/config-basic", null, null, source, "codex", false);
                case "gemini-data":
                    return new CleanupGroup(id, ".gemini · dữ liệu ứng dụng (Home)", "Reset dữ liệu · có thể mất cấu hình và phiên làm việc", norm, true, CleanupRule.InspectOnly,
                        "Nút Chạy lệnh xóa toàn bộ nội dung .gemini, giữ thư mục gốc. Có thể mất cấu hình, xác thực và phiên làm việc. Đóng Gemini trước khi reset.",
                        "", "", null, null, source);
                case "gitnexus-data":
                    return new CleanupGroup(id, ".gitnexus · dữ liệu công cụ (Home)", "Xóa toàn bộ qua PowerShell · xem Chi tiết", norm, true, CleanupRule.InspectOnly,
                        "Thống kê .gitnexus trong thư mục tài khoản. Dừng GitNexus server/MCP trước khi chạy lệnh xóa.",
                        Cleaner.FolderResetCommand(norm), "https://github.com/abhigyanpatwari/GitNexus/blob/main/gitnexus/src/cli/clean.ts", null, null, source);
                case "vscode-extensions":
                    return new CleanupGroup(id, "VS Code · extensions (.vscode)", "Tiện ích đã cài · gỡ trong Extensions (Ctrl+Shift+X)", norm, true, CleanupRule.InspectOnly,
                        "Mở VS Code, vào Extensions (Ctrl+Shift+X), chọn tiện ích không dùng rồi Uninstall. Không xóa hàng loạt thư mục extensions; bản cũ còn sót thì dọn ở mục Extension cũ.",
                        "", "", null, null, source, null, true);
                case "cursor-extensions":
                    return new CleanupGroup(id, "Cursor · extensions (.cursor)", "Tiện ích đã cài · gỡ trong Extensions (Ctrl+Shift+X)", norm, true, CleanupRule.InspectOnly,
                        "Mở Cursor, vào Extensions (Ctrl+Shift+X), chọn tiện ích không dùng rồi Uninstall. Không xóa hàng loạt thư mục extensions; bản cũ còn sót thì dọn ở mục Extension cũ.",
                        "", "", null, null, source, null, true);
                case "nvidia-displaydriver":
                    return new CleanupGroup(id, @"NVIDIA · bộ cài driver đã giải nén (C:\NVIDIA\DisplayDriver)", "Bộ cài cũ sau khi cập nhật card đồ họa · rất an toàn để xóa", norm, true, CleanupRule.SafeCacheFolder,
                        "NVIDIA giải nén file cài đặt driver vào đây rồi giữ lại mãi sau khi cài xong. Hoàn toàn an toàn để xóa nhằm lấy lại hàng trăm MB–vài GB.",
                        Cleaner.FolderResetCommand(norm), "", CommandAction.ClearContents, null, source);
                default:
                    return BuildDynamic(norm, "Home", null, source);
            }
        }

        public static CleanupGroup BuildDriveRoot(string root)
        {
            string norm = PathPolicy.Normalize(root);
            string name = Path.GetFileName(norm);
            string lower = name.ToLowerInvariant();
            if (lower == "amd")
            {
                return new CleanupGroup("drive-c-amd", @"AMD · bộ cài driver đã giải nén (C:\AMD)", "Bộ cài GPU AMD cũ sau khi cài đặt · an toàn để xóa", norm, true, CleanupRule.SafeCacheFolder,
                    "AMD giải nén trình cài đặt driver vào C:\\AMD và không tự xóa sau khi cài xong. Nếu đã cài xong driver, có thể dọn an toàn.",
                    Cleaner.FolderResetCommand(norm), "", CommandAction.ClearContents, null, "drive-c");
            }
            if (lower == "temp" || lower == "tmp" || lower == "onedrivetemp")
            {
                return new CleanupGroup(DeterministicId("drive-c", norm), name + @" · thư mục tạm trên C:\", "Thư mục tạm cấp ổ đĩa · bỏ qua file đang dùng", norm, true, CleanupRule.SafeCacheFolder,
                    "Thư mục tạm ở gốc ổ C. Đóng các trình cài đặt đang chạy rồi dọn file không còn sử dụng.",
                    "", "", null, null, "drive-c");
            }
            return new CleanupGroup(DeterministicId("drive-c", norm), name + @" · thư mục trên C:\", "Chỉ thống kê · thư mục cấp gốc ổ C (được bảo vệ khỏi xóa nhầm)", norm, true, CleanupRule.InspectOnly,
                "Thư mục nằm trực tiếp tại gốc ổ C (có thể chứa mã nguồn, máy chủ web hoặc dữ liệu riêng). Ứng dụng chỉ đo dung lượng và khóa nút đưa cả thư mục vào Thùng rác để tránh xóa nhầm.",
                "", "", null, null, "drive-c", null, true);
        }

        public static CleanupGroup BuildDynamic(string root, string containerLabel, string customName, string source)
        {
            string norm = PathPolicy.Normalize(root);
            string name = Path.GetFileName(norm);
            string lower = name.ToLowerInvariant();

            // Exact known names across standard locations
            if (lower == "squirreltemp" || lower.EndsWith("-updater", StringComparison.OrdinalIgnoreCase) ||
                lower.EndsWith("update_temp", StringComparison.OrdinalIgnoreCase) || lower == "zalo-updater")
            {
                return new CleanupGroup(DeterministicId("updater", norm), (customName ?? name) + " · " + containerLabel + " (bộ cài cập nhật tạm)",
                    "Tệp gói cập nhật .nupkg/tạm của Electron/Squirrel · an toàn để xóa", norm, true, CleanupRule.SafeCacheFolder,
                    "Thư mục tạm do cơ chế tự cập nhật (Squirrel / electron-updater) tạo ra sau khi tải bản cập nhật. Khi ứng dụng không đang cập nhật, toàn bộ tệp bên trong đều có thể xóa an toàn.",
                    Cleaner.FolderResetCommand(norm), "", CommandAction.ClearContents, null, source);
            }

            if (lower == "zalocallcrashdumps")
            {
                return new CleanupGroup(DeterministicId("crash", norm), name + " · " + containerLabel, "File dump lỗi cuộc gọi Zalo · an toàn để xóa", norm, true, CleanupRule.SafeCacheFolder,
                    "Lưu file chẩn đoán sự cố cuộc gọi Zalo. Có thể xóa an toàn nếu không cần gửi báo cáo lỗi.",
                    "", "", CommandAction.ClearContents, null, source);
            }

            if (lower == "package cache" && containerLabel == "ProgramData")
            {
                return new CleanupGroup("package-cache", "Package Cache · ProgramData", "Chỉ thống kê · bộ nhớ đệm bộ cài MSI/Visual Studio", norm, true, CleanupRule.InspectOnly,
                    "Cảnh báo: Không tự ý xóa nội dung C:\\ProgramData\\Package Cache vì có thể làm hỏng thao tác Repair/Modify/Uninstall của Visual Studio và các phần mềm dùng Windows Installer/Burn. Nếu quá lớn, hãy chạy Disk Cleanup (cleanmgr.exe) hoặc di chuyển sang ổ D rồi liên kết lại bằng mklink /j.",
                    "cleanmgr.exe\n# Di chuyển sang ổ D (PowerShell/CMD Admin sau khi copy xong):\n# mklink /J \"C:\\ProgramData\\Package Cache\" \"D:\\PackageCache\"", "https://learn.microsoft.com/en-us/visualstudio/install/change-installation-locations", null, null, source, null, true);
            }

            if (lower == "programs" && containerLabel == @"AppData\Local")
            {
                return new CleanupGroup("local-programs", @"Programs · AppData\Local (ứng dụng đã cài)", "Chỉ thống kê · nơi cài đặt các app như VS Code, Python, Discord…", norm, true, CleanupRule.InspectOnly,
                    "Chứa file chạy của các phần mềm cài cho riêng tài khoản người dùng. Gỡ bỏ qua Windows Settings → Installed apps nếu không còn dùng.",
                    "", "", null, null, source, null, true);
            }

            if (lower == "code" && containerLabel == @"AppData\Roaming")
            {
                return new CleanupGroup(DeterministicId("vscode-roaming", norm), @"VS Code · cache & cấu hình (AppData\Roaming)", "Chỉ dọn Cache/Code Cache/GPUCache/CachedData · giữ User/settings", norm, true, CleanupRule.SafeSubcaches,
                    "Đóng VS Code trước khi dọn. Ứng dụng CHỈ xóa Cache, Code Cache, GPUCache, DawnCache, CachedData và CachedExtensionVSIXs; giữ nguyên toàn bộ thư mục User (settings.json, keybindings, snippets).",
                    "", "", null, null, source);
            }

            if (lower == "cursor" && containerLabel == @"AppData\Roaming")
            {
                return new CleanupGroup(DeterministicId("cursor-roaming", norm), @"Cursor · cache & cấu hình (AppData\Roaming)", "Chỉ dọn Cache/Code Cache/GPUCache/CachedData · giữ User/settings", norm, true, CleanupRule.SafeSubcaches,
                    "Đóng Cursor trước khi dọn. Ứng dụng CHỈ xóa các thư mục con cache; giữ nguyên cấu hình người dùng trong User.",
                    "", "", null, null, source);
            }

            if (lower == "cursor-compile-cache" || lower == "main.kts.compiled.cache" || lower == "node-addon-native-custom-loader" ||
                lower == "fontconfig" || lower == "cache" || lower == "dmcache")
            {
                return new CleanupGroup(DeterministicId("cache", norm), (customName ?? name) + " · " + containerLabel,
                    "Thư mục cache công cụ · tự tạo lại khi chạy ứng dụng", norm, true, CleanupRule.SafeCacheFolder,
                    "Thư mục cache phát hiện trên máy. Đóng ứng dụng liên quan trước khi dọn.",
                    "", "", null, null, source);
            }

            if (lower == "jetbrains")
            {
                return new CleanupGroup(DeterministicId("jetbrains", norm), "JetBrains · " + containerLabel + " (index & phiên bản IDE cũ)",
                    "Dọn caches bên trong · xem Chi tiết để đưa thư mục IDE phiên bản cũ vào Thùng rác", norm, true, CleanupRule.SafeSubcaches,
                    "Đóng tất cả IDE JetBrains (IntelliJ, PyCharm, WebStorm…) trước khi dọn. Nút Dọn chỉ xóa các thư mục con caches/Transient; trong hộp thoại Chi tiết bạn có thể chọn riêng thư mục của phiên bản IDE cũ đã gỡ để đưa vào Thùng rác.",
                    "", "https://www.jetbrains.com/help/idea/directories-used-by-the-ide-to-store-settings-caches-plugins-and-logs.html", null, null, source);
            }

            if (lower == "spotify")
            {
                return new CleanupGroup(DeterministicId("spotify", norm), "Spotify · " + containerLabel,
                    "Dọn Data/Storage/Browser Cache · giữ đăng nhập & playlist", norm, true, CleanupRule.SafeSubcaches,
                    "Đóng hoàn toàn Spotify trước khi dọn. Ứng dụng chỉ xóa các tệp stream/ảnh trong Data, Storage và Browser\\Cache; tài khoản vẫn giữ nguyên (nhạc tải offline sẽ cần tải lại).",
                    "", "", null, null, source);
            }

            if (lower == "adobe")
            {
                return new CleanupGroup(DeterministicId("adobe", norm), "Adobe · " + containerLabel,
                    "Dọn Media Cache & Media Cache Files · giữ preset & cấu hình", norm, true, CleanupRule.SafeSubcaches,
                    "Đóng Premiere, After Effects, Photoshop trước khi dọn. Ứng dụng chỉ dọn Media Cache, Media Cache Files và các thư mục con Cache.",
                    "", "https://helpx.adobe.com/premiere-pro/kb/clear-media-cache-files.html", null, null, source);
            }

            if (lower == "bytedance" || lower == "capcut")
            {
                return new CleanupGroup(DeterministicId("bytedance", norm), name + " · " + containerLabel,
                    "Chỉ dọn phần Cache · giữ Projects đang dựng", norm, true, CleanupRule.SafeSubcaches,
                    "Đóng CapCut/Bytedance trước khi dọn. Ứng dụng chỉ dọn các thư mục con Cache/GPUCache, bảo vệ thư mục Projects để không mất project dựng video.",
                    "", "", null, null, source);
            }

            if (lower == "zalodata" || lower == "zalopc")
            {
                return new CleanupGroup(DeterministicId("zalo", norm), name + " · " + containerLabel,
                    "Chỉ dọn Cache/GPUCache · dùng Quản lý dữ liệu trong Zalo để giữ file trò chuyện", norm, true, CleanupRule.SafeSubcaches,
                    "Dữ liệu Zalo thường phình to do ảnh/video/tệp tin nhắn. Nút Dọn chỉ xóa Cache/GPUCache của Electron để không mất dữ liệu cục bộ chưa đồng bộ. Nên mở Zalo → Cài đặt → Quản lý dữ liệu để dọn chọn lọc, hoặc chuyển thư mục sang ổ D bằng mklink /j.",
                    "", "", null, null, source);
            }

            if (lower == "telegram desktop")
            {
                return new CleanupGroup(DeterministicId("telegram", norm), @"Telegram Desktop · " + containerLabel,
                    "Chỉ thống kê · bảo vệ tdata tránh đăng xuất (dọn trong Settings của Telegram)", norm, true, CleanupRule.InspectOnly,
                    "Thư mục tdata chứa phiên đăng nhập Telegram. Không xóa toàn bộ thư mục này để tránh bị đăng xuất! Hãy mở Telegram → Settings → Advanced → Data and Storage → Local Storage → Clear cache.",
                    "", "", null, null, source);
            }

            if (lower == "claude" || lower == "claude-3p" || lower == "claude-data" || lower == "claude-cli-nodejs" ||
                lower == ".claude" || lower == ".cline" || lower == "openai" || lower == "antigravity" || lower == "antigravity ide" ||
                lower == ".antigravity-ide" || lower == ".antigravity_cockpit" || lower == ".antigravity-bridge" ||
                lower == "postman" || lower == ".postman" || lower == "lark" || lower == "larkinternational" ||
                lower == "slack" || lower == "discord" || lower == "notion" || lower == "figma" || lower == "obs-studio" ||
                lower == "qoder" || lower == ".qoder" || lower == "minimax agent" || lower == ".minimax")
            {
                return new CleanupGroup(DeterministicId("app", norm), (customName ?? name) + " · " + containerLabel,
                    "Chỉ dọn Cache/GPUCache/Code Cache · giữ dữ liệu & cấu hình ứng dụng", norm, true, CleanupRule.SafeSubcaches,
                    "Đóng ứng dụng " + name + " trước khi dọn. Ứng dụng chỉ dọn các thư mục con cache nội bộ (Cache, Code Cache, GPUCache, DawnCache, CachedData, _cacache), giữ nguyên cấu hình, phiên đăng nhập và lịch sử làm việc.",
                    "", "", null, null, source);
            }

            if (lower == "ms-playwright-go")
            {
                return new CleanupGroup(DeterministicId("pwgo", norm), name + " · " + containerLabel,
                    "Trình duyệt tải bởi Playwright Go · an toàn để xóa khi không chạy test", norm, true, CleanupRule.SafeCacheFolder,
                    "Binary trình duyệt do playwright-go tải về. Cần tải lại khi chạy kiểm thử.",
                    "", "", CommandAction.ClearContents, null, source);
            }

            if (lower == "nvm" || lower == ".jdks" || lower == "wsl" || lower == "docker-secrets-engine" || lower == "tailscale")
            {
                return new CleanupGroup(DeterministicId("protected", norm), name + " · " + containerLabel,
                    "Chỉ thống kê · công cụ/hệ thống đang quản lý phiên bản hoặc dịch vụ", norm, true, CleanupRule.InspectOnly,
                    "Thư mục này chứa runtime/dịch vụ hệ thống. Hãy quản lý hoặc gỡ trực tiếp bằng công cụ tương ứng (nvm uninstall, wsl --unregister, Windows Settings).",
                    "", "", null, null, source, null, true);
            }

            // Generic dynamically discovered directory on this machine
            if (lower.Contains("cache") || lower == ".npm" || lower == ".pnpm-store")
            {
                return new CleanupGroup(DeterministicId("dyn-cache", norm), (customName ?? name) + " · " + containerLabel,
                    "Thư mục cache phát hiện trên máy · kiểm tra trước khi dọn", norm, true, CleanupRule.SafeCacheFolder,
                    "Thư mục có tên cache được phát hiện tự động trên máy. Đóng ứng dụng liên quan rồi xem Chi tiết hoặc Dọn cache.",
                    "", "", null, null, source);
            }

            return new CleanupGroup(DeterministicId("dyn", norm), (customName ?? name) + " · " + containerLabel,
                "Phát hiện trên máy · chỉ dọn Cache/GPUCache bên trong (nếu có) hoặc xem Chi tiết", norm, true, CleanupRule.SafeSubcaches,
                "Thư mục ứng dụng/công cụ phát hiện tự động trên máy này. Khi bấm Dọn mục đã chọn, ứng dụng CHỈ dọn các thư mục con mang tên Cache/Code Cache/GPUCache/CachedData bên trong (nếu có); mở Chi tiết để kiểm tra từng thư mục con hoặc đưa vào Thùng rác.",
                "", "", null, null, source);
        }

        private static string DeterministicId(string prefix, string normalizedPath)
        {
            string leaf = Path.GetFileName(normalizedPath).ToLowerInvariant();
            var sb = new StringBuilder();
            for (int i = 0; i < leaf.Length; i++)
            {
                char ch = leaf[i];
                if ((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9')) sb.Append(ch);
                else if (sb.Length > 0 && sb[sb.Length - 1] != '-') sb.Append('-');
            }
            string slug = sb.ToString().Trim('-');
            if (slug.Length > 24) slug = slug.Substring(0, 24).TrimEnd('-');
            if (slug.Length == 0) slug = "dir";

            uint hash = 2166136261u;
            string lower = normalizedPath.ToLowerInvariant();
            for (int i = 0; i < lower.Length; i++)
            {
                hash ^= lower[i];
                hash *= 16777619u;
            }
            return prefix + "-" + slug + "-" + hash.ToString("x8");
        }
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    internal sealed class ShellRecycleSink : IFileOperationProgressSink
    {
        // TSF_DELETE_RECYCLE_IF_POSSIBLE from ShObjIdl_core.h; if absent, Windows would permanently delete.
        public const uint TsfDeleteRecycleIfPossible = 0x0080u;
        public const int CopyEngineEUserCancelled = unchecked((int)0x80270000);

        internal bool SawRecycle, RefusedPermanent, NeedsPermission, UserSkipped;
        internal int LastProblem;

        public int StartOperations() { return 0; }
        public int FinishOperations(int hr) { return 0; }
        public int PreRenameItem(uint f, IShellItem i, string n) { return 0; }
        public int PostRenameItem(uint f, IShellItem i, string n, int hr, IShellItem c) { if (c != null) Marshal.ReleaseComObject(c); return 0; }
        public int PreMoveItem(uint f, IShellItem i, IShellItem d, string n) { return 0; }
        public int PostMoveItem(uint f, IShellItem i, IShellItem d, string n, int hr, IShellItem c) { if (c != null) Marshal.ReleaseComObject(c); return 0; }
        public int PreCopyItem(uint f, IShellItem i, IShellItem d, string n) { return 0; }
        public int PostCopyItem(uint f, IShellItem i, IShellItem d, string n, int hr, IShellItem c) { if (c != null) Marshal.ReleaseComObject(c); return 0; }

        public int PreDeleteItem(uint flags, IShellItem item)
        {
            if ((flags & TsfDeleteRecycleIfPossible) == 0)
            {
                RefusedPermanent = true;
                LastProblem = CopyEngineEUserCancelled;
                return CopyEngineEUserCancelled;
            }
            return 0;
        }

        public int PostDeleteItem(uint flags, IShellItem item, int hr, IShellItem created)
        {
            if (created != null) Marshal.ReleaseComObject(created);
            if (hr == 0 || hr == 0x00270008) SawRecycle = true;
            else if (hr < 0 || hr == 0x00270005)
            {
                LastProblem = hr;
                NeedsPermission |= NativeShellDelete.RequiresPermission(hr);
                UserSkipped |= hr == 0x00270005;
            }
            return 0;
        }

        public int PreNewItem(uint f, IShellItem d, string n) { return 0; }
        public int PostNewItem(uint f, IShellItem d, string n, string t, uint a, int hr, IShellItem c) { if (c != null) Marshal.ReleaseComObject(c); return 0; }
        public int UpdateProgress(uint t, uint d) { return 0; }
        public int ResetTimer() { return 0; }
        public int PauseTimer() { return 0; }
        public int ResumeTimer() { return 0; }
    }

    internal sealed class ShellOtherRecycleBackend : IOtherRecycleBackend
    {
        public OtherRecycleOutcome MoveToRecycleBin(string targetPath, IntPtr owner)
        {
            IShellItem item = null;
            IFileOperation operation = null;
            try
            {
                item = NativeShellDelete.OpenItem(targetPath);
                operation = (IFileOperation)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("3ad05575-8857-4850-9277-11b85bdb8e09")));
                // FOF_SILENT (0x0004) | FOF_NOCONFIRMATION (0x0010) | FOF_ALLOWUNDO (0x0040) | FOF_NOERRORUI (0x0400) | FOFX_RECYCLEONDELETE (0x00080000)
                uint flags = 0x0004u | 0x0010u | 0x0040u | 0x0400u | 0x00080000u;
                Marshal.ThrowExceptionForHR(operation.SetOperationFlags(flags));
                if (owner != IntPtr.Zero) Marshal.ThrowExceptionForHR(operation.SetOwnerWindow(owner));
                var sink = new ShellRecycleSink();
                Marshal.ThrowExceptionForHR(operation.DeleteItem(item, sink));
                int hr = operation.PerformOperations();
                bool aborted;
                Marshal.ThrowExceptionForHR(operation.GetAnyOperationsAborted(out aborted));

                if (sink.RefusedPermanent)
                {
                    return new OtherRecycleOutcome
                    {
                        Moved = false,
                        RefusedPermanentFallback = true,
                        Error = "Windows không thể đưa mục này vào Thùng rác (quá dung lượng Thùng rác hoặc Thùng rác đang tắt); đã hủy để tránh xóa vĩnh viễn."
                    };
                }

                bool moved = hr >= 0 && !aborted && sink.SawRecycle && !sink.UserSkipped;
                return new OtherRecycleOutcome
                {
                    Moved = moved,
                    Error = moved ? null : "Không thể chuyển vào Thùng rác (HRESULT 0x" + (sink.LastProblem != 0 ? sink.LastProblem : hr).ToString("X8") + "). Hãy đóng ứng dụng đang sử dụng thư mục này."
                };
            }
            catch (COMException e)
            {
                return new OtherRecycleOutcome { Moved = false, Error = "Lỗi Shell khi chuyển vào Thùng rác (HRESULT 0x" + e.ErrorCode.ToString("X8") + "): " + e.Message };
            }
            catch (Exception e)
            {
                return new OtherRecycleOutcome { Moved = false, Error = e.Message };
            }
            finally
            {
                if (operation != null) Marshal.ReleaseComObject(operation);
                if (item != null) Marshal.ReleaseComObject(item);
            }
        }
    }

    internal sealed class OtherRecycleService
    {
        private readonly IOtherRecycleBackend backend;
        private readonly Func<bool> javaActive;
        private readonly Func<bool> dotnetActive;
        private readonly Func<bool> codexActive;

        public OtherRecycleService() : this(new ShellOtherRecycleBackend(), Cleaner.JavaMayBeActive, Cleaner.DotnetMayBeActive, () => Cleaner.AnyProcessActive("Codex", "OpenAI.Codex", "ChatGPT")) { }

        internal OtherRecycleService(IOtherRecycleBackend recycleBackend, Func<bool> javaProbe = null, Func<bool> dotnetProbe = null, Func<bool> codexProbe = null)
        {
            backend = recycleBackend ?? new ShellOtherRecycleBackend();
            javaActive = javaProbe ?? (() => false);
            dotnetActive = dotnetProbe ?? (() => false);
            codexActive = codexProbe ?? (() => false);
        }

        public Task<OtherRecycleOutcome> MoveAsync(string targetPath, CleanupGroup ownerGroup, long expectedBytes, string logDirectory, IntPtr owner)
        {
            return RecycleBinService.OnSta(() => MoveCore(targetPath, ownerGroup, expectedBytes, logDirectory, owner));
        }

        internal OtherRecycleOutcome MoveCore(string targetPath, CleanupGroup ownerGroup, long expectedBytes, string logDirectory, IntPtr owner)
        {
            var outcome = new OtherRecycleOutcome();
            try
            {
                if (String.IsNullOrWhiteSpace(targetPath)) throw new ArgumentException("Đường dẫn trống.");
                string norm = PathPolicy.Normalize(targetPath);
                if (!Path.IsPathRooted(norm)) throw new ArgumentException("Đường dẫn phải là đường dẫn tuyệt đối.");
                string driveRoot = PathPolicy.Normalize(Path.GetPathRoot(norm));
                if (String.Equals(norm, driveRoot, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Không đưa gốc ổ đĩa vào Thùng rác.");

                if (ownerGroup != null)
                {
                    if (!ownerGroup.IsDeveloper) throw new IOException("Chỉ thao tác này cho phép trên mục Other.");
                    if (ownerGroup.ProtectedFromRecycle || ownerGroup.Id == WindowsUpdateCache.GroupId)
                        throw new IOException("Thư mục này được bảo vệ khỏi thao tác chuyển vào Thùng rác.");
                    if (!String.Equals(norm, ownerGroup.Root, StringComparison.OrdinalIgnoreCase) && !PathPolicy.IsWithin(norm, ownerGroup.Root))
                        throw new IOException("Đường dẫn đích nằm ngoài phạm vi mục đang chọn.");
                    if (String.Equals(ownerGroup.OwnerGuard, "java", StringComparison.OrdinalIgnoreCase) && javaActive())
                        throw new IOException("Java/Gradle đang chạy. Đóng IDE và dừng daemon trước khi đưa vào Thùng rác.");
                    if (String.Equals(ownerGroup.OwnerGuard, "dotnet", StringComparison.OrdinalIgnoreCase) && dotnetActive())
                        throw new IOException("Visual Studio / MSBuild / dotnet đang chạy. Đóng IDE trước khi đưa vào Thùng rác.");
                    if ((String.Equals(ownerGroup.OwnerGuard, "codex", StringComparison.OrdinalIgnoreCase) || ownerGroup.Id == "codex-data") && codexActive())
                        throw new IOException("Codex/ChatGPT đang chạy. Đóng ứng dụng trước khi đưa vào Thùng rác.");
                }

                if (!Directory.Exists(PathPolicy.IOPath(norm)) && !File.Exists(PathPolicy.IOPath(norm)))
                    throw new IOException("Đường dẫn không còn tồn tại.");
                if (PathPolicy.HasLinkedAncestor(norm))
                    throw new IOException("Từ chối thao tác qua đường dẫn liên kết (symlink/junction).");

                string[] protectedRoots = new[] {
                    Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
                };
                foreach (string sys in protectedRoots)
                {
                    if (String.IsNullOrWhiteSpace(sys)) continue;
                    if (String.Equals(norm, PathPolicy.Normalize(sys), StringComparison.OrdinalIgnoreCase))
                        throw new IOException("Không được phép đưa thư mục gốc hệ thống hoặc người dùng vào Thùng rác.");
                }

                Directory.CreateDirectory(logDirectory);
                string logPath = Path.Combine(logDirectory, "recycle-move-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".log");
                outcome.LogPath = logPath;

                // Fail closed: flush durable log before invoking Shell recycle.
                using (var stream = new FileStream(logPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 4096, FileOptions.WriteThrough))
                using (var writer = new StreamWriter(stream, new UTF8Encoding(true)))
                {
                    writer.AutoFlush = true;
                    writer.WriteLine(DateTime.UtcNow.ToString("o") + " BEGIN target=" + norm + "; expected_bytes=" + expectedBytes);
                    writer.WriteLine(DateTime.UtcNow.ToString("o") + " ATTEMPT " + norm);
                    stream.Flush(true);

                    OtherRecycleOutcome inner = backend.MoveToRecycleBin(norm, owner);
                    outcome.Moved = inner.Moved;
                    outcome.RefusedPermanentFallback = inner.RefusedPermanentFallback;
                    outcome.Error = inner.Error;

                    writer.WriteLine(DateTime.UtcNow.ToString("o") + (outcome.Moved ? " MOVED " : " SKIPPED ") + norm + "; bytes=" + (outcome.Moved ? expectedBytes : 0) + (String.IsNullOrEmpty(outcome.Error) ? "" : "; " + outcome.Error));
                    writer.WriteLine(DateTime.UtcNow.ToString("o") + " END moved=" + (outcome.Moved ? 1 : 0) + "; bytes=" + (outcome.Moved ? expectedBytes : 0) + "; refused_permanent=" + outcome.RefusedPermanentFallback);
                    stream.Flush(true);
                }
            }
            catch (Exception e)
            {
                outcome.Moved = false;
                outcome.Error = e.Message;
            }
            return outcome;
        }
    }
}
