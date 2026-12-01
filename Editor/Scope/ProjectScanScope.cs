using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace Wagenheimer.PackageHub.Editor
{
    /// <summary>What part of the project a check looks at.</summary>
    public enum ScanScopeKind
    {
        /// <summary>The team's own code and content: honours <see cref="ProjectScanScope"/>.</summary>
        Owned,

        /// <summary>Project-wide state (build settings, player settings, scenes in build, packages): ignores the scope.</summary>
        ProjectWide
    }

    /// <summary>
    /// One project-level answer to "which folders are ours?", shared by every Wagenheimer checker so a warning
    /// about third-party code (Asset Store packs, plugins, samples) never shows up. Owned checks (scripts,
    /// prefabs, scenes the team wrote) filter through <see cref="IsOwned(string)"/>; project-wide checks
    /// (build/player settings, scenes in build, package versions) keep looking at everything.
    /// <para>
    /// Stored in <c>ProjectSettings/WagenheimerScanScope.json</c> so it is versioned with the project and
    /// never imported as an asset. Edit it in <c>Project Settings → Wagenheimer → Scan Scope</c>.
    /// </para>
    /// </summary>
    public static class ProjectScanScope
    {
        public const string SettingsFile = "ProjectSettings/WagenheimerScanScope.json";
        public const string SettingsMenuPath = "Project/Wagenheimer/Scan Scope";

        /// <summary>The conventional root of a game's own work; owned by default when it exists.</summary>
        public const string ConventionalGameRoot = "Assets/_Game";

        /// <summary>Third-party locations skipped by default when the owned root is the whole <c>Assets</c> folder.</summary>
        public static readonly string[] DefaultExcludedFolders =
        {
            "Assets/Plugins",
            "Assets/ThirdParty",
            "Assets/Third Party",
            "Assets/AssetStore",
            "Assets/Asset Store",
            "Assets/AssetStoreTools",
            "Assets/Samples",
            "Assets/TextMesh Pro"
        };

        /// <summary>Raised after the scope changes (edited in Project Settings or through this API).</summary>
        public static event Action Changed;

        [Serializable]
        private sealed class ScopeData
        {
            public int version = 1;
            public List<string> ownedRoots = new List<string>();
            public List<string> excludedFolders = new List<string>();
        }

        private static ScopeData _cached;
        private static DateTime _cachedStamp;

        /// <summary>Folders treated as the team's own work (asset paths such as <c>Assets/_Game</c>).</summary>
        public static IReadOnlyList<string> OwnedRoots => Load().ownedRoots;

        /// <summary>Folders inside the owned roots that are still skipped.</summary>
        public static IReadOnlyList<string> ExcludedFolders => Load().excludedFolders;

        /// <summary>True once the project has saved its own scope (otherwise the defaults are in use).</summary>
        public static bool HasProjectSettings => File.Exists(AbsoluteSettingsPath);

        /// <summary>True when <paramref name="assetPath"/> is inside an owned root and outside every excluded folder.</summary>
        public static bool IsOwned(string assetPath)
        {
            var data = Load();
            return IsOwned(assetPath, data.ownedRoots, data.excludedFolders);
        }

        /// <summary>Pure rule behind <see cref="IsOwned(string)"/>; paths are compared case-insensitively.</summary>
        public static bool IsOwned(string assetPath, IEnumerable<string> ownedRoots, IEnumerable<string> excludedFolders)
        {
            string path = NormalizeAssetPath(assetPath);
            if (path.Length == 0) return false;

            bool inRoot = ownedRoots != null && ownedRoots.Any(root => IsUnder(path, root));
            if (!inRoot) return false;

            return excludedFolders == null || !excludedFolders.Any(folder => IsUnder(path, folder));
        }

        /// <summary>True when <paramref name="path"/> equals <paramref name="folder"/> or sits below it.</summary>
        public static bool IsUnder(string path, string folder)
        {
            string p = NormalizeAssetPath(path);
            string f = NormalizeAssetPath(folder);
            if (p.Length == 0 || f.Length == 0) return false;

            return p.Equals(f, StringComparison.OrdinalIgnoreCase) ||
                   p.StartsWith(f + "/", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Every owned C# script (asset paths), for checks that read source code.</summary>
        public static List<string> FindOwnedScripts()
        {
            return FindOwnedAssets("t:MonoScript")
                .Where(p => p.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        /// <summary>
        /// <see cref="AssetDatabase.FindAssets(string, string[])"/> limited to the owned roots, minus excluded folders.
        /// Returns de-duplicated asset paths.
        /// </summary>
        public static List<string> FindOwnedAssets(string filter)
        {
            var data = Load();
            var folders = data.ownedRoots.Where(AssetDatabase.IsValidFolder).ToArray();
            if (folders.Length == 0) return new List<string>();

            return AssetDatabase.FindAssets(filter, folders)
                .Select(AssetDatabase.GUIDToAssetPath)
                .Where(p => !string.IsNullOrEmpty(p))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(p => IsOwned(p, data.ownedRoots, data.excludedFolders))
                .ToList();
        }

        /// <summary>One-line summary for check headers, e.g. <c>Assets/_Game (1 folder excluded)</c>.</summary>
        public static string Describe()
        {
            var data = Load();
            string roots = data.ownedRoots.Count == 0 ? "(no folder)" : string.Join(", ", data.ownedRoots);
            int excluded = data.excludedFolders.Count;
            return excluded == 0 ? roots : $"{roots} ({excluded} folder{(excluded == 1 ? "" : "s")} excluded)";
        }

        /// <summary>The folder that holds <paramref name="assetPath"/> (the path itself when it is a folder).</summary>
        public static string FolderOf(string assetPath)
        {
            string path = NormalizeAssetPath(assetPath);
            if (path.Length == 0 || AssetDatabase.IsValidFolder(path)) return path;

            int slash = path.LastIndexOf('/');
            return slash > 0 ? path.Substring(0, slash) : path;
        }

        /// <summary>Skips <paramref name="folder"/> in every owned check from now on (used by "Ignore this folder").</summary>
        public static void ExcludeFolder(string folder)
        {
            string clean = NormalizeAssetPath(folder);
            if (clean.Length == 0) return;

            Update(data =>
            {
                if (!data.excludedFolders.Any(f => f.Equals(clean, StringComparison.OrdinalIgnoreCase)))
                    data.excludedFolders.Add(clean);
            });
        }

        public static void RemoveExcludedFolder(string folder) =>
            Update(data => data.excludedFolders.RemoveAll(f => IsSame(f, folder)));

        public static void AddOwnedRoot(string folder)
        {
            string clean = NormalizeAssetPath(folder);
            if (clean.Length == 0) return;

            Update(data =>
            {
                if (!data.ownedRoots.Any(r => IsSame(r, clean)))
                    data.ownedRoots.Add(clean);
            });
        }

        public static void RemoveOwnedRoot(string folder) =>
            Update(data => data.ownedRoots.RemoveAll(r => IsSame(r, folder)));

        /// <summary>Deletes the project file so the defaults apply again.</summary>
        public static void ResetToDefaults()
        {
            try
            {
                if (File.Exists(AbsoluteSettingsPath)) File.Delete(AbsoluteSettingsPath);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[PackageHub] Could not reset the scan scope: {e.Message}");
            }

            _cached = null;
            Changed?.Invoke();
        }

        /// <summary>Opens <c>Project Settings → Wagenheimer → Scan Scope</c>.</summary>
        public static void OpenSettings() => SettingsService.OpenProjectSettings(SettingsMenuPath);

        /// <summary>
        /// Asset path (<c>Assets/...</c> / <c>Packages/...</c>) with forward slashes and no trailing slash.
        /// Absolute paths inside the project are converted; anything else comes back empty.
        /// </summary>
        public static string NormalizeAssetPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return string.Empty;

            string p = path.Trim().Replace('\\', '/').TrimEnd('/');

            string projectRoot = ProjectRoot;
            if (Path.IsPathRooted(p) && projectRoot.Length > 0)
            {
                if (!p.StartsWith(projectRoot + "/", StringComparison.OrdinalIgnoreCase)) return string.Empty;
                p = p.Substring(projectRoot.Length + 1);
            }

            return p;
        }

        // ---------------------------------------------------------------------------------------------

        private static bool IsSame(string a, string b) =>
            NormalizeAssetPath(a).Equals(NormalizeAssetPath(b), StringComparison.OrdinalIgnoreCase);

        private static string ProjectRoot
        {
            get
            {
                string root = Directory.GetParent(Application.dataPath)?.FullName;
                return string.IsNullOrEmpty(root) ? string.Empty : root.Replace('\\', '/').TrimEnd('/');
            }
        }

        private static string AbsoluteSettingsPath => Path.Combine(ProjectRoot, SettingsFile);

        private static ScopeData Load()
        {
            string file = AbsoluteSettingsPath;
            DateTime stamp = File.Exists(file) ? File.GetLastWriteTimeUtc(file) : DateTime.MinValue;
            if (_cached != null && stamp == _cachedStamp) return _cached;

            _cached = stamp == DateTime.MinValue ? CreateDefaults() : ReadFile(file) ?? CreateDefaults();
            _cachedStamp = stamp;
            return _cached;
        }

        private static ScopeData ReadFile(string file)
        {
            try
            {
                var data = JsonUtility.FromJson<ScopeData>(File.ReadAllText(file));
                if (data == null) return null;

                data.ownedRoots = Clean(data.ownedRoots);
                data.excludedFolders = Clean(data.excludedFolders);
                return data;
            }
            catch (Exception e)
            {
                // A half-saved or hand-broken file must never break a checker: fall back to the defaults.
                Debug.LogWarning($"[PackageHub] {SettingsFile} could not be read ({e.Message}); using the default scan scope.");
                return null;
            }
        }

        private static List<string> Clean(List<string> folders) =>
            (folders ?? new List<string>())
            .Select(NormalizeAssetPath)
            .Where(f => f.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        private static ScopeData CreateDefaults()
        {
            bool hasGameRoot = AssetDatabase.IsValidFolder(ConventionalGameRoot);
            return new ScopeData
            {
                ownedRoots = new List<string> { hasGameRoot ? ConventionalGameRoot : "Assets" },
                excludedFolders = hasGameRoot ? new List<string>() : DefaultExcludedFolders.ToList()
            };
        }

        private static void Update(Action<ScopeData> change)
        {
            var current = Load();
            var copy = new ScopeData
            {
                ownedRoots = new List<string>(current.ownedRoots),
                excludedFolders = new List<string>(current.excludedFolders)
            };

            change(copy);
            copy.ownedRoots = Clean(copy.ownedRoots);
            copy.excludedFolders = Clean(copy.excludedFolders);

            try
            {
                File.WriteAllText(AbsoluteSettingsPath, JsonUtility.ToJson(copy, true));
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[PackageHub] Could not save the scan scope: {e.Message}");
                return;
            }

            _cached = null;
            Changed?.Invoke();
        }
    }
}
