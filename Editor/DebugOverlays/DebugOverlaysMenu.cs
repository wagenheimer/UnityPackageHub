using UnityEditor;
using UnityEditor.Build;
using UnityEngine;

namespace Wagenheimer.PackageHub.Editor
{
    /// <summary>
    /// One place to turn off every Wagenheimer debug overlay (POOLS, console, RATE, SOCIAL, TRACK,
    /// ADS, BUILD, IAP) at once, for screenshots, trailers and store captures.
    /// <para>
    /// Packages do not reference Package Hub for this: each carries a small <c>DebugOverlayGate</c>
    /// that reads the same PlayerPrefs key and scripting define written here. Each package's own
    /// overlay setting keeps working; this is an extra "off" on top of all of them.
    /// </para>
    /// </summary>
    public static class DebugOverlaysMenu
    {
        /// <summary>PlayerPrefs key every package's DebugOverlayGate reads. 1 hides the overlays.</summary>
        public const string PrefsKey = "Wagenheimer.DebugOverlays.Hidden";

        /// <summary>Scripting define that keeps every Wagenheimer debug overlay from being created.</summary>
        public const string StripDefine = "WAGENHEIMER_NO_DEBUG_OVERLAYS";

        private const string HidePath = "Tools/Wagenheimer/Debug Overlays/Hide All Debug Overlays";
        private const string StripPath = "Tools/Wagenheimer/Debug Overlays/Strip From Builds (current platform)";

        // Right under Package Hub / Package Updates Progress / Check Script Conflicts (0-2).
        private const int HidePriority = 3;
        private const int StripPriority = 4;

        /// <summary>True when the overlays are hidden in Play Mode in this project.</summary>
        public static bool IsHidden => PlayerPrefs.GetInt(PrefsKey, 0) == 1;

        /// <summary>Hides or shows every Wagenheimer debug overlay. Open overlays follow within half a second.</summary>
        public static void SetHidden(bool hidden)
        {
            if (hidden)
                PlayerPrefs.SetInt(PrefsKey, 1);
            else
                PlayerPrefs.DeleteKey(PrefsKey);

            PlayerPrefs.Save();
        }

        [MenuItem(HidePath, priority = HidePriority)]
        private static void ToggleHidden()
        {
            bool hidden = !IsHidden;
            SetHidden(hidden);
            Debug.Log(hidden
                ? "[Package Hub] Every Wagenheimer debug overlay is now hidden in Play Mode. For builds use Strip From Builds, or call DebugOverlayGate.SetHidden(true) from game code."
                : "[Package Hub] Wagenheimer debug overlays are visible again (each package's own setting still applies).");
        }

        [MenuItem(HidePath, true)]
        private static bool ToggleHiddenValidate()
        {
            Menu.SetChecked(HidePath, IsHidden);
            return true;
        }

        /// <summary>The build target whose scripting defines the strip toggle edits.</summary>
        public static NamedBuildTarget CurrentTarget =>
            NamedBuildTarget.FromBuildTargetGroup(EditorUserBuildSettings.selectedBuildTargetGroup);

        /// <summary>True when <see cref="StripDefine"/> is set for the current platform.</summary>
        public static bool IsStripped(NamedBuildTarget target) =>
            HasDefine(PlayerSettings.GetScriptingDefineSymbols(target), StripDefine);

        /// <summary>Adds or removes <see cref="StripDefine"/> for <paramref name="target"/>. Triggers a recompile.</summary>
        public static void SetStripped(NamedBuildTarget target, bool stripped)
        {
            string current = PlayerSettings.GetScriptingDefineSymbols(target);
            string updated = stripped ? AddDefine(current, StripDefine) : RemoveDefine(current, StripDefine);
            if (updated != current)
                PlayerSettings.SetScriptingDefineSymbols(target, updated);
        }

        [MenuItem(StripPath, priority = StripPriority)]
        private static void ToggleStripped()
        {
            var target = CurrentTarget;
            bool strip = !IsStripped(target);
            SetStripped(target, strip);
            Debug.Log(strip
                ? $"[Package Hub] {StripDefine} added for {target.TargetName}: no Wagenheimer debug overlay is created, in the Editor or in builds. Scripts will recompile."
                : $"[Package Hub] {StripDefine} removed for {target.TargetName}: debug overlays follow each package's own setting again. Scripts will recompile.");
        }

        [MenuItem(StripPath, true)]
        private static bool ToggleStrippedValidate()
        {
            Menu.SetChecked(StripPath, IsStripped(CurrentTarget));
            // Changing defines recompiles scripts, which would interrupt Play Mode.
            return !EditorApplication.isPlayingOrWillChangePlaymode && !EditorApplication.isCompiling;
        }

        internal static bool HasDefine(string defines, string define)
        {
            foreach (string part in Split(defines))
                if (part == define)
                    return true;
            return false;
        }

        internal static string AddDefine(string defines, string define)
        {
            if (HasDefine(defines, define))
                return defines;
            return string.IsNullOrWhiteSpace(defines) ? define : defines.TrimEnd(';', ' ') + ";" + define;
        }

        internal static string RemoveDefine(string defines, string define)
        {
            if (!HasDefine(defines, define))
                return defines;
            var kept = new System.Collections.Generic.List<string>();
            foreach (string part in Split(defines))
                if (part != define)
                    kept.Add(part);
            return string.Join(";", kept);
        }

        private static string[] Split(string defines) =>
            (defines ?? string.Empty).Split(new[] { ';', ',', ' ' }, System.StringSplitOptions.RemoveEmptyEntries);
    }
}
