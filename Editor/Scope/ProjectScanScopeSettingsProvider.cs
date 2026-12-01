using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace Wagenheimer.PackageHub.Editor
{
    /// <summary><c>Project Settings → Wagenheimer → Scan Scope</c>: edits <see cref="ProjectScanScope"/>.</summary>
    internal sealed class ProjectScanScopeSettingsProvider : SettingsProvider
    {
        private Vector2 _scroll;

        private ProjectScanScopeSettingsProvider()
            : base(ProjectScanScope.SettingsMenuPath, SettingsScope.Project,
                new[] { "scan", "scope", "checker", "audit", "owned", "exclude", "folder", "wagenheimer" })
        {
        }

        [SettingsProvider]
        public static SettingsProvider Create() => new ProjectScanScopeSettingsProvider();

        public override void OnGUI(string searchContext)
        {
            _scroll = EditorGUILayout.BeginScrollView(_scroll);
            EditorGUILayout.Space(4);

            EditorGUILayout.HelpBox(
                "Folders the Wagenheimer checkers treat as your own work. Checks that read your code or content " +
                "(scripts, prefabs, scenes you wrote) only look inside these folders, so third-party assets never " +
                "raise warnings. Project-wide checks (build settings, player settings, scenes in build, package " +
                "versions) always look at the whole project.",
                MessageType.Info);

            if (!ProjectScanScope.HasProjectSettings)
            {
                EditorGUILayout.HelpBox(
                    "Using the defaults. Any change below saves " + ProjectScanScope.SettingsFile + " (commit it with the project).",
                    MessageType.None);
            }

            EditorGUILayout.Space(8);
            DrawFolderList("Owned folders", "Checks only report files inside these folders.",
                ProjectScanScope.OwnedRoots, ProjectScanScope.AddOwnedRoot, ProjectScanScope.RemoveOwnedRoot);

            EditorGUILayout.Space(12);
            DrawFolderList("Excluded folders", "Skipped even when they sit inside an owned folder.",
                ProjectScanScope.ExcludedFolders, ProjectScanScope.ExcludeFolder, ProjectScanScope.RemoveExcludedFolder);

            EditorGUILayout.Space(12);
            using (new EditorGUI.DisabledScope(!ProjectScanScope.HasProjectSettings))
            {
                if (GUILayout.Button("Reset to Defaults", GUILayout.Width(160)) &&
                    EditorUtility.DisplayDialog("Reset Scan Scope",
                        "Delete " + ProjectScanScope.SettingsFile + " and go back to the default folders?", "Reset", "Cancel"))
                {
                    ProjectScanScope.ResetToDefaults();
                }
            }

            EditorGUILayout.EndScrollView();
        }

        private static void DrawFolderList(string title, string hint, IReadOnlyList<string> folders,
            System.Action<string> add, System.Action<string> remove)
        {
            EditorGUILayout.LabelField(title, EditorStyles.boldLabel);
            EditorGUILayout.LabelField(hint, EditorStyles.miniLabel);

            string toRemove = null;
            if (folders.Count == 0)
                EditorGUILayout.LabelField("(none)", EditorStyles.miniLabel);

            foreach (string folder in folders)
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    bool exists = AssetDatabase.IsValidFolder(folder);
                    var content = new GUIContent(folder, exists ? "" : "This folder does not exist in the project.");
                    var style = exists ? EditorStyles.label : EditorStyles.miniBoldLabel;
                    EditorGUILayout.LabelField(content, style);

                    using (new EditorGUI.DisabledScope(!exists))
                    {
                        if (GUILayout.Button("Ping", GUILayout.Width(50)))
                            EditorGUIUtility.PingObject(AssetDatabase.LoadAssetAtPath<Object>(folder));
                    }

                    if (GUILayout.Button("Remove", GUILayout.Width(70)))
                        toRemove = folder;
                }
            }

            if (GUILayout.Button("Add Folder…", GUILayout.Width(120)))
            {
                string picked = EditorUtility.OpenFolderPanel(title, Application.dataPath, "");
                string assetPath = ProjectScanScope.NormalizeAssetPath(picked);
                if (assetPath.Length > 0)
                    add(assetPath);
                else if (!string.IsNullOrEmpty(picked))
                    EditorUtility.DisplayDialog("Scan Scope", "Pick a folder inside this project.", "OK");
            }

            // Remove after the loop: the list is rebuilt when the scope changes.
            if (toRemove != null) remove(toRemove);
        }
    }
}
