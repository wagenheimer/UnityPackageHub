// Applies the fixes found by ScriptConflictScanner, with a backup of every file it touches:
//
//   1. Enum values: serialized numbers of enums whose values changed in the package are rewritten
//      in scenes/prefabs/assets (only in objects whose script declares a field of that enum).
//   2. Script GUID: references to the project script are moved to the package script, so components
//      and ScriptableObjects keep working (GuidClash needs nothing: the GUID is already the same).
//   3. Project copy: deleted when every type in it exists in the package, otherwise only the
//      duplicated types are cut out of the file.
//   4. Missing usings: added where the package moved a global type into a namespace.
//
// Everything is text based, so it works while the project does not compile.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace Wagenheimer.PackageHub.Editor.Conflicts
{
    internal sealed class ConflictFixResult
    {
        public int Deleted, Trimmed, AssetsChanged, EnumValuesChanged, UsingsAdded;
        public readonly List<string> Notes = new List<string>();
        public string BackupFolder;

        public string Summary =>
            $"{Deleted} script(s) removed, {Trimmed} trimmed, {AssetsChanged} asset(s) updated" +
            (EnumValuesChanged > 0 ? $", {EnumValuesChanged} enum value(s) remapped" : "") +
            (UsingsAdded > 0 ? $", {UsingsAdded} using(s) added" : "") + ".";
    }

    internal static class ScriptConflictFixer
    {
        static readonly string[] SerializedExtensions = { ".unity", ".prefab", ".asset", ".controller", ".overrideController", ".playable", ".mat" };
        static readonly Regex ScriptRef = new Regex(@"m_Script:\s*\{fileID:\s*-?\d+,\s*guid:\s*([0-9a-f]{32})");

        public static string BackupRoot => Path.Combine("Library", "PackageHub", "ConflictBackup");

        public static ConflictFixResult Fix(ConflictReport report)
        {
            var selected = report.Conflicts.Where(c => c.Selected).ToList();
            var result = new ConflictFixResult();
            if (selected.Count == 0) return result;

            if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo())
            {
                result.Notes.Add("Cancelled: open scenes have unsaved changes.");
                return result;
            }

            result.BackupFolder = Path.Combine(BackupRoot, DateTime.Now.ToString("yyyyMMdd-HHmmss"));
            var backedUp = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void Backup(string path)
            {
                if (!backedUp.Add(path) || !File.Exists(path)) return;
                var target = Path.Combine(result.BackupFolder, path);
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                File.Copy(path, target, true);
            }

            try
            {
                AssetDatabase.StartAssetEditing();
                var guidMap = selected.Where(c => c.RemapGuid).ToDictionary(c => c.ProjectFile.Guid, c => c.PackageFile.Guid);
                var remaps = report.EnumRemaps.Where(r => selected.Any(c => c.Duplicated.Any(t => t.Kind == "enum" && t.Name == r.EnumName))).ToList();
                foreach (var r in remaps)
                    if (r.MissingInPackage.Count > 0)
                        result.Notes.Add($"{r.EnumName}: {string.Join(", ", r.MissingInPackage)} no longer exist in the package; assets keep their number.");

                RewriteAssets(guidMap, remaps, Backup, result);

                foreach (var conflict in selected)
                {
                    var path = conflict.ProjectFile.Path;
                    Backup(path);
                    Backup(path + ".meta");
                    if (conflict.FullyCovered)
                    {
                        File.Delete(path);
                        if (File.Exists(path + ".meta")) File.Delete(path + ".meta");
                        result.Deleted++;
                    }
                    else
                    {
                        var text = conflict.ProjectFile.Text;
                        foreach (var type in conflict.Duplicated.OrderByDescending(t => t.Start))
                            text = text.Remove(type.Start, type.End - type.Start);
                        File.WriteAllText(path, text, new UTF8Encoding(false));
                        result.Trimmed++;
                        result.Notes.Add($"{path}: kept {string.Join(", ", conflict.ProjectOnly.Select(t => t.Name))}, removed {string.Join(", ", conflict.Duplicated.Select(t => t.Name))}.");
                    }
                }

                AddMissingUsings(selected, Backup, result);
            }
            finally
            {
                AssetDatabase.StopAssetEditing();
            }

            AssetDatabase.Refresh(ImportAssetOptions.ForceUpdate);
            Debug.Log($"[PackageHub] Script conflicts fixed: {result.Summary} Backup: {result.BackupFolder}" +
                      (result.Notes.Count > 0 ? "\n" + string.Join("\n", result.Notes) : ""));
            return result;
        }

        static void RewriteAssets(Dictionary<string, string> guidMap, List<EnumRemap> remaps, Action<string> backup, ConflictFixResult result)
        {
            if (guidMap.Count == 0 && remaps.Count == 0) return;
            var enumGuids = new HashSet<string>(remaps.SelectMany(r => r.ScriptGuids));
            var guidPattern = guidMap.Count > 0 ? new Regex(@"guid:\s*(" + string.Join("|", guidMap.Keys) + ")") : null;

            foreach (var path in Directory.EnumerateFiles("Assets", "*.*", SearchOption.AllDirectories))
            {
                if (!SerializedExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)) continue;
                string text;
                try { text = File.ReadAllText(path); }
                catch { continue; }
                if (!text.StartsWith("%YAML", StringComparison.Ordinal)) continue;   // binary serialization

                var updated = text;
                int enumChanges = 0;
                if (remaps.Count > 0 && enumGuids.Any(g => updated.Contains(g)))
                    updated = RemapEnums(updated, remaps, enumGuids, ref enumChanges);
                if (guidPattern != null)
                    updated = guidPattern.Replace(updated, m => "guid: " + guidMap[m.Groups[1].Value]);

                if (updated == text) continue;
                backup(path);
                File.WriteAllText(path, updated, new UTF8Encoding(false));
                result.AssetsChanged++;
                result.EnumValuesChanged += enumChanges;
            }
        }

        static readonly Regex DocumentStart = new Regex(@"^--- !u!", RegexOptions.Multiline);
        static readonly Regex Scalar = new Regex(@"^(\s*)(\w+):[ \t]*(-?\d+)[ \t]*$");
        static readonly Regex ListHead = new Regex(@"^(\s*)(\w+):[ \t]*$");
        static readonly Regex ListItem = new Regex(@"^(\s*)-[ \t]*(-?\d+)[ \t]*$");

        /// <summary>Rewrites `field: n` and `field:\n  - n` inside objects whose m_Script uses one of the guids.</summary>
        static string RemapEnums(string text, List<EnumRemap> remaps, HashSet<string> guids, ref int changes)
        {
            var starts = DocumentStart.Matches(text).Cast<Match>().Select(m => m.Index).ToList();
            if (starts.Count == 0) return text;
            starts.Add(text.Length);
            var sb = new StringBuilder(text.Substring(0, starts[0]));

            for (int d = 0; d < starts.Count - 1; d++)
            {
                var doc = text.Substring(starts[d], starts[d + 1] - starts[d]);
                var script = ScriptRef.Match(doc);
                if (!script.Success || !guids.Contains(script.Groups[1].Value))
                {
                    sb.Append(doc);
                    continue;
                }

                var lines = doc.Split('\n');
                EnumRemap listOwner = null;
                for (int i = 0; i < lines.Length; i++)
                {
                    var line = lines[i].TrimEnd('\r');
                    var cr = lines[i].EndsWith("\r") ? "\r" : "";
                    Match m;
                    if (listOwner != null && (m = ListItem.Match(line)).Success)
                    {
                        if (listOwner.OldToNew.TryGetValue(long.Parse(m.Groups[2].Value), out var v))
                        {
                            lines[i] = $"{m.Groups[1].Value}- {v}{cr}";
                            changes++;
                        }
                        continue;
                    }
                    listOwner = null;
                    if ((m = Scalar.Match(line)).Success)
                    {
                        var remap = remaps.FirstOrDefault(r => r.FieldNames.Contains(m.Groups[2].Value));
                        if (remap != null && remap.OldToNew.TryGetValue(long.Parse(m.Groups[3].Value), out var v))
                        {
                            lines[i] = $"{m.Groups[1].Value}{m.Groups[2].Value}: {v}{cr}";
                            changes++;
                        }
                    }
                    else if ((m = ListHead.Match(line)).Success)
                        listOwner = remaps.FirstOrDefault(r => r.FieldNames.Contains(m.Groups[2].Value));
                }
                sb.Append(string.Join("\n", lines));
            }
            return sb.ToString();
        }

        static void AddMissingUsings(List<ScriptConflict> selected, Action<string> backup, ConflictFixResult result)
        {
            var needed = new Dictionary<string, HashSet<string>>();   // namespace -> type names
            foreach (var c in selected)
                foreach (var ns in c.NamespacesToImport)
                {
                    if (!needed.TryGetValue(ns, out var set)) needed[ns] = set = new HashSet<string>();
                    foreach (var t in c.Duplicated.Where(t => string.IsNullOrEmpty(t.Namespace))) set.Add(t.Name);
                }
            if (needed.Count == 0) return;

            foreach (var path in Directory.EnumerateFiles("Assets", "*.cs", SearchOption.AllDirectories))
            {
                if (!File.Exists(path)) continue;
                var text = File.ReadAllText(path);
                var code = ScriptConflictScanner.StripCommentsAndStrings(text);
                var add = needed.Where(n => !Regex.IsMatch(text, @"^\s*using\s+" + Regex.Escape(n.Key) + @"\s*;", RegexOptions.Multiline) &&
                                            n.Value.Any(t => Regex.IsMatch(code, @"\b" + Regex.Escape(t) + @"\b")))
                                .Select(n => n.Key).ToList();
                if (add.Count == 0) continue;
                backup(path);
                File.WriteAllText(path, string.Concat(add.Select(ns => $"using {ns};\n")) + text, new UTF8Encoding(false));
                result.UsingsAdded += add.Count;
            }
        }

        public static void RevealBackups()
        {
            Directory.CreateDirectory(BackupRoot);
            EditorUtility.RevealInFinder(BackupRoot);
        }
    }
}
