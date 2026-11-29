// Tools ▸ Wagenheimer ▸ Check Script Conflicts…
//
// Opens by itself (ScriptConflictWatcher) when an installed Wagenheimer package collides with a copy
// of the same script left in Assets, and fixes it with one click.

using System.Linq;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEditor.PackageManager;
using UnityEngine;
using UnityEngine.UIElements;

namespace Wagenheimer.PackageHub.Editor.Conflicts
{
    public sealed class ScriptConflictWindow : EditorWindow
    {
        ConflictReport mReport;
        string mReason;
        string mStatus;
        VisualElement mList;
        Label mSummary;
        Button mFixButton;

        [MenuItem("Tools/Wagenheimer/Check Script Conflicts...", priority = 2)]
        public static void OpenFromMenu() => Open(ScriptConflictScanner.Scan(), null);

        internal static void Open(ConflictReport report, string reason)
        {
            var window = GetWindow<ScriptConflictWindow>();
            window.titleContent = new GUIContent("Script Conflicts");
            window.minSize = new Vector2(560f, 380f);
            window.mReport = report;
            window.mReason = reason;
            window.mStatus = null;
            window.Show();
            window.Rebuild();
        }

        public void CreateGUI()
        {
            var root = rootVisualElement;
            root.style.paddingLeft = root.style.paddingRight = 10;
            root.style.paddingTop = root.style.paddingBottom = 8;

            var title = new Label("Script conflicts with installed packages");
            title.style.fontSize = 15;
            title.style.unityFontStyleAndWeight = FontStyle.Bold;
            root.Add(title);

            var help = new Label(
                "A script left in Assets that also ships in a Wagenheimer package breaks the build (CS0433 \"exists in both\") " +
                "or hides the package script (\"GUID … conflicts with … immutable folder\"). The fix keeps the package version: " +
                "it moves references to the package script, remaps enum values that changed, then removes the copy. Everything is backed up.");
            help.style.whiteSpace = WhiteSpace.Normal;
            help.style.opacity = 0.8f;
            help.style.marginBottom = 6;
            root.Add(help);

            var toolbar = new VisualElement { style = { flexDirection = FlexDirection.Row, flexWrap = Wrap.Wrap, marginBottom = 6 } };
            mFixButton = new Button(FixSelected) { text = "Fix selected" };
            mFixButton.style.unityFontStyleAndWeight = FontStyle.Bold;
            toolbar.Add(mFixButton);
            toolbar.Add(new Button(() => { ScriptConflictScanner.ClearCaches(); mReport = ScriptConflictScanner.Scan(); mStatus = null; Rebuild(); }) { text = "Re-scan" });
            toolbar.Add(new Button(ScriptConflictFixer.RevealBackups) { text = "Backups" });
            toolbar.Add(new Button(() => { ScriptConflictWatcher.SnoozeForSession(); Close(); }) { text = "Not now" });
            root.Add(toolbar);

            mSummary = new Label { style = { whiteSpace = WhiteSpace.Normal, marginBottom = 4 } };
            root.Add(mSummary);

            var scroll = new ScrollView { style = { flexGrow = 1 } };
            mList = scroll.contentContainer;
            root.Add(scroll);
            Rebuild();
        }

        void Rebuild()
        {
            if (mList == null) return;
            mList.Clear();
            if (mReport == null) mReport = ScriptConflictScanner.Scan();

            mSummary.text = (string.IsNullOrEmpty(mReason) ? "" : mReason + "\n") +
                            $"{mReport.ProjectScripts} project scripts checked against {mReport.PackageScripts} scripts of the installed com.wagenheimer.* packages: " +
                            (mReport.HasIssues ? $"{mReport.Conflicts.Count} conflict(s)." : "no conflicts.") +
                            (string.IsNullOrEmpty(mStatus) ? "" : "\n" + mStatus);
            mFixButton.SetEnabled(mReport.Conflicts.Any(c => c.Selected));

            if (!mReport.HasIssues)
            {
                mList.Add(new HelpBox("Nothing to fix. Project scripts and package scripts do not overlap.", HelpBoxMessageType.Info));
                return;
            }

            foreach (var remap in mReport.EnumRemaps)
            {
                var text = $"Enum {remap.EnumName} has different numbers in the package: " +
                           string.Join(", ", remap.OldToNew.Select(p => $"{p.Key}→{p.Value}")) +
                           ". The fix rewrites them in scenes/prefabs/assets so the saved values keep their meaning.";
                if (remap.MissingInPackage.Count > 0)
                    text += $" Not in the package: {string.Join(", ", remap.MissingInPackage)}.";
                mList.Add(new HelpBox(text, HelpBoxMessageType.Warning));
            }

            foreach (var conflict in mReport.Conflicts)
                mList.Add(BuildCard(conflict));
        }

        VisualElement BuildCard(ScriptConflict conflict)
        {
            var card = new VisualElement();
            card.style.marginBottom = 4;
            card.style.paddingLeft = card.style.paddingRight = 6;
            card.style.paddingTop = card.style.paddingBottom = 4;
            card.style.backgroundColor = new Color(0f, 0f, 0f, 0.12f);
            card.style.borderTopLeftRadius = card.style.borderTopRightRadius =
                card.style.borderBottomLeftRadius = card.style.borderBottomRightRadius = 4;

            var row = new VisualElement { style = { flexDirection = FlexDirection.Row, alignItems = Align.Center } };
            var toggle = new Toggle { value = conflict.Selected };
            toggle.RegisterValueChangedCallback(evt =>
            {
                conflict.Selected = evt.newValue;
                mFixButton.SetEnabled(mReport.Conflicts.Any(c => c.Selected));
            });
            row.Add(toggle);
            var name = new Label(conflict.ProjectFile.Path) { style = { unityFontStyleAndWeight = FontStyle.Bold, flexGrow = 1, flexShrink = 1 } };
            row.Add(name);
            row.Add(new Label(conflict.PackageName) { style = { opacity = 0.7f } });
            row.Add(new Button(() =>
            {
                var asset = AssetDatabase.LoadMainAssetAtPath(conflict.ProjectFile.Path);
                if (asset != null) EditorGUIUtility.PingObject(asset);
            }) { text = "Ping" });
            card.Add(row);

            string problem = conflict.Kind == ConflictKind.GuidClash
                ? "Same GUID as the package script: Unity ignores the package one, so the package cannot work."
                : $"Declares {string.Join(", ", conflict.Duplicated.Select(t => t.Name))}, also in the package: \"exists in both\" compile error.";
            string action = conflict.FullyCovered
                ? "Fix: delete this copy" + (conflict.RemapGuid ? " and point its references to the package script." : " (references already use the package GUID).")
                : $"Fix: remove {string.Join(", ", conflict.Duplicated.Select(t => t.Name))} from this file and keep {string.Join(", ", conflict.ProjectOnly.Select(t => t.Name))}.";
            if (conflict.NamespacesToImport.Count > 0)
                action += $" Adds using {string.Join(", ", conflict.NamespacesToImport)} where needed.";

            if (conflict.PackageStatics.Count > 0)
                action += " Rewrites \"T.instance.X\" to \"T.X\" where the package made X static.";
            if (conflict.Kind == ConflictKind.GuidClash)
                action += " Reimports the package script afterwards (Unity does not bring it back by itself).";

            card.Add(new Label(problem) { style = { whiteSpace = WhiteSpace.Normal, marginLeft = 20 } });
            card.Add(new Label(action) { style = { whiteSpace = WhiteSpace.Normal, marginLeft = 20, opacity = 0.75f } });

            if (conflict.Owner != null)
            {
                var owner = conflict.Owner;
                var box = new HelpBox($"{owner.package} migrates this script itself" +
                                      (string.IsNullOrEmpty(owner.description) ? "" : ": " + owner.description) +
                                      " The generic fix skips it.", HelpBoxMessageType.Info);
                if (!string.IsNullOrEmpty(owner.menu))
                    box.Add(new Button(() =>
                    {
                        if (!EditorApplication.ExecuteMenuItem(owner.menu))
                            EditorUtility.DisplayDialog("Script conflicts", $"Menu not found: {owner.menu}\nUpdate {owner.package} or run its migration by hand.", "OK");
                    }) { text = "Run migration" });
                card.Add(box);
            }
            else if (conflict.MissingMembers.Count > 0)
            {
                card.Add(new HelpBox(
                    $"Game code uses {string.Join(", ", conflict.MissingMembers)}, which the package version does not have. " +
                    "Deleting this copy breaks the build: add those members to the package (or move them to a game class) first. " +
                    "Not selected by default.", HelpBoxMessageType.Warning));
            }

            if (conflict.DroppedFields.Count > 0)
                card.Add(new HelpBox(
                    $"Fields only in this copy: {string.Join(", ", conflict.DroppedFields)}. Assets lose their saved values for them.",
                    HelpBoxMessageType.None));
            return card;
        }

        void FixSelected()
        {
            var selected = mReport.Conflicts.Where(c => c.Selected).ToList();
            if (selected.Count == 0) return;
            if (!EditorUtility.DisplayDialog("Fix script conflicts",
                    $"Keep the package version of {selected.Count} script(s)?\n\n" +
                    string.Join("\n", selected.Take(12).Select(c => "• " + c.ProjectFile.Path)) +
                    $"\n\nA backup goes to {ScriptConflictFixer.BackupRoot}.", "Fix", "Cancel"))
                return;

            var result = ScriptConflictFixer.Fix(mReport);
            mStatus = result.Summary + (result.BackupFolder != null ? $" Backup: {result.BackupFolder}" : "") +
                      (result.Notes.Count > 0 ? "\n" + string.Join("\n", result.Notes) : "");
            ScriptConflictScanner.ClearCaches();
            mReport = ScriptConflictScanner.Scan();
            Rebuild();
        }
    }

    /// <summary>
    /// Runs the conflict check without being asked: after a com.wagenheimer.* package is added or updated,
    /// when compilation fails with "exists in both"/"already contains a definition", when Unity logs the
    /// "GUID conflicts with … immutable folder" warning, and once after the installed package set changes.
    /// </summary>
    [InitializeOnLoad]
    internal static class ScriptConflictWatcher
    {
        const string SnoozeKey = "Wagenheimer.PackageHub.ConflictSnooze";
        static string SignatureKey => "Wagenheimer.PackageHub.ConflictSignature." + Application.dataPath.GetHashCode();
        static bool sScheduled;
        static string sReason;

        static ScriptConflictWatcher()
        {
            if (Application.isBatchMode) return;
            Events.registeredPackages += OnPackagesChanged;
            CompilationPipeline.assemblyCompilationFinished += OnAssemblyCompiled;
            Application.logMessageReceived += OnLog;
            EditorApplication.delayCall += CheckIfPackagesChanged;
        }

        public static void SnoozeForSession() => SessionState.SetBool(SnoozeKey, true);

        static void OnPackagesChanged(PackageRegistrationEventArgs args)
        {
            var changed = args.added.Concat(args.changedTo).Where(p => p.name.StartsWith(ScriptConflictScanner.PackagePrefix)).ToList();
            if (changed.Count == 0) return;
            SessionState.SetBool(SnoozeKey, false);
            Schedule("Checked after installing/updating " + string.Join(", ", changed.Select(p => p.displayName ?? p.name)) + ".");
        }

        static void OnAssemblyCompiled(string assembly, CompilerMessage[] messages)
        {
            if (messages.Any(m => m.type == CompilerMessageType.Error &&
                                  (m.message.Contains("CS0433") || m.message.Contains("CS0101") || m.message.Contains("CS0436"))))
                Schedule("Compilation failed with a duplicate type error.");

            // A type that should come from a package is missing: maybe its script is still shadowed by a deleted
            // Assets copy. This runs in the domain loaded before the error, so it works while the project is broken.
            if (!sHealScheduled && messages.Any(m => m.type == CompilerMessageType.Error &&
                                                     (m.message.Contains("CS0103") || m.message.Contains("CS0246"))))
            {
                sHealScheduled = true;
                EditorApplication.delayCall += () =>
                {
                    sHealScheduled = false;
                    if (!EditorApplication.isPlayingOrWillChangePlaymode)
                        ScriptConflictFixer.HealShadowedPackageScripts();
                };
            }
        }

        static bool sHealScheduled;

        static void OnLog(string condition, string stackTrace, LogType type)
        {
            if (condition != null && condition.Contains("conflicts with") && condition.Contains("immutable folder"))
                Schedule("Unity reported a script GUID used both in Assets and in a package.");
        }

        static void CheckIfPackagesChanged()
        {
            var signature = string.Join("|", UnityEditor.PackageManager.PackageInfo.GetAllRegisteredPackages()
                .Where(p => p.name.StartsWith(ScriptConflictScanner.PackagePrefix))
                .OrderBy(p => p.name).Select(p => p.name + "@" + (p.git?.hash ?? p.version)));
            ScriptConflictFixer.HealShadowedPackageScripts();
            if (EditorPrefs.GetString(SignatureKey, null) == signature) return;
            EditorPrefs.SetString(SignatureKey, signature);
            Schedule("Checked because the installed Wagenheimer packages changed.");
        }

        static void Schedule(string reason)
        {
            sReason ??= reason;
            if (sScheduled) return;
            sScheduled = true;
            EditorApplication.delayCall += Run;
        }

        static void Run()
        {
            sScheduled = false;
            var reason = sReason;
            sReason = null;
            if (EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isUpdating)
            {
                Schedule(reason);
                return;
            }

            ScriptConflictScanner.ClearCaches();
            var report = ScriptConflictScanner.Scan();
            if (!report.HasIssues) return;
            Debug.LogWarning($"[PackageHub] {report.Conflicts.Count} script(s) in Assets conflict with installed packages: " +
                             string.Join(", ", report.Conflicts.Select(c => c.ProjectFile.Path)) +
                             ". Tools ▸ Wagenheimer ▸ Check Script Conflicts... fixes them.");
            if (SessionState.GetBool(SnoozeKey, false)) return;
            ScriptConflictWindow.Open(report, reason);
        }
    }
}
