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
        public int Deleted, Trimmed, AssetsChanged, EnumValuesChanged, UsingsAdded, StaticAccessesFixed, Reimported;
        public readonly List<string> Notes = new List<string>();
        public string BackupFolder;

        public string Summary =>
            $"{Deleted} script(s) removed, {Trimmed} trimmed, {AssetsChanged} asset(s) updated" +
            (EnumValuesChanged > 0 ? $", {EnumValuesChanged} enum value(s) remapped" : "") +
            (UsingsAdded > 0 ? $", {UsingsAdded} using(s) added" : "") +
            (StaticAccessesFixed > 0 ? $", {StaticAccessesFixed} static access(es) fixed" : "") +
            (Reimported > 0 ? $", {Reimported} package script(s) reimported" : "") + ".";
    }

    internal static class ScriptConflictFixer
    {
        static readonly string[] SerializedExtensions = { ".unity", ".prefab", ".asset", ".controller", ".overrideController", ".playable", ".mat" };
        static readonly Regex ScriptRef = new Regex(@"m_Script:\s*\{fileID:\s*-?\d+,\s*guid:\s*([0-9a-f]{32})");

        public static string BackupRoot => Path.Combine("Library", "PackageHub", "ConflictBackup");

        public static ConflictFixResult Fix(ConflictReport report)
        {
            var result = new ConflictFixResult();
            // A package that migrates these types itself (e.g. the Build Pipeline GameConfig wizard) keeps them:
            // deleting the copy here would drop the game's extra fields and break the code that uses them.
            foreach (var owned in report.Conflicts.Where(c => c.Selected && c.Owner != null))
                result.Notes.Add($"{owned.ProjectFile.Path}: skipped, {owned.Owner.package} migrates it ({owned.Owner.menu}).");
            var selected = report.Conflicts.Where(c => c.Selected && c.Owner == null).ToList();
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
                FixStaticAccess(selected, Backup, result);
            }
            finally
            {
                AssetDatabase.StopAssetEditing();
            }

            AssetDatabase.Refresh(ImportAssetOptions.ForceUpdate);

            // Unity drops a package script whose GUID clashed with a file in Assets and does not bring it back
            // by itself once that file is gone: the type stays missing (CS0103) until the script is reimported.
            foreach (var clash in selected.Where(c => c.Kind == ConflictKind.GuidClash && c.FullyCovered && !string.IsNullOrEmpty(c.PackageFile?.AssetPath)))
            {
                AssetDatabase.ImportAsset(clash.PackageFile.AssetPath, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
                result.Reimported++;
            }
            if (result.Reimported > 0)
                UnityEditor.Compilation.CompilationPipeline.RequestScriptCompilation();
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

        /// <summary>
        /// "T.instance.X" → "T.X" where X is static in the package type: the legacy copy had it as an instance
        /// member, the package made it static, and C# rejects static access through an instance (CS0176).
        /// </summary>
        static void FixStaticAccess(List<ScriptConflict> selected, Action<string> backup, ConflictFixResult result)
        {
            var rules = new List<(Regex pattern, string replacement)>();
            foreach (var conflict in selected.Where(c => c.PackageStatics.Count > 0))
                foreach (var type in conflict.Duplicated.Where(t => t.Kind == "class" || t.Kind == "struct"))
                {
                    var statics = string.Join("|", conflict.PackageStatics.Where(s => s != "instance" && s != "Instance").Select(Regex.Escape));
                    if (statics.Length == 0) continue;
                    var t = Regex.Escape(type.Name);
                    rules.Add((new Regex(@"\b" + t + @"\s*\.\s*(?:instance|Instance)\s*\.\s*(" + statics + @")\b"), type.Name + ".$1"));
                }
            if (rules.Count == 0) return;

            var removed = new HashSet<string>(selected.Where(c => c.FullyCovered).Select(c => c.ProjectFile.Path), StringComparer.OrdinalIgnoreCase);
            foreach (var path in Directory.EnumerateFiles("Assets", "*.cs", SearchOption.AllDirectories))
            {
                if (removed.Contains(path.Replace('\\', '/')) || !File.Exists(path)) continue;
                var text = File.ReadAllText(path);
                var updated = text;
                int count = 0;
                foreach (var (pattern, replacement) in rules)
                    updated = pattern.Replace(updated, m => { count++; return pattern.Replace(m.Value, replacement); });
                if (count == 0) continue;
                backup(path);
                File.WriteAllText(path, updated, new UTF8Encoding(false));
                result.StaticAccessesFixed += count;
            }
        }

        /// <summary>
        /// Package scripts whose GUID still points to a file that no longer exists (the Assets copy that shadowed
        /// them was deleted, by this fixer or by hand). Unity keeps the stale mapping and never compiles the
        /// package script, so its type stays missing. Reimporting it restores the mapping. Returns how many.
        /// </summary>
        public static int HealShadowedPackageScripts()
        {
            int healed = 0;
            foreach (var package in ScriptConflictScanner.InstalledPackages())
            {
                if (!Directory.Exists(package.path)) continue;
                foreach (var meta in Directory.EnumerateFiles(package.path, "*.cs.meta", SearchOption.AllDirectories))
                {
                    string guid;
                    try
                    {
                        var m = Regex.Match(File.ReadAllText(meta), @"^guid:\s*([0-9a-f]{32})", RegexOptions.Multiline);
                        if (!m.Success) continue;
                        guid = m.Groups[1].Value;
                    }
                    catch { continue; }

                    var script = meta.Substring(0, meta.Length - ".meta".Length);
                    var rel = script.Substring(package.path.Length).Replace('\\', '/');
                    // Unity never imports "Foo~" or ".hidden" folders: those scripts have no mapping on purpose.
                    if (rel.Split('/').Any(seg => seg.EndsWith("~", StringComparison.Ordinal) || seg.StartsWith(".", StringComparison.Ordinal))) continue;
                    if (!File.Exists(script)) continue;
                    var assetPath = "Packages/" + package.name + rel;
                    var mapped = AssetDatabase.GUIDToAssetPath(guid);
                    if (string.Equals(mapped, assetPath, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!string.IsNullOrEmpty(mapped) && File.Exists(mapped)) continue;   // live clash: the scanner reports it

                    AssetDatabase.ImportAsset(assetPath, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
                    Debug.Log($"[PackageHub] Reimported {assetPath}: its GUID still pointed to '{(string.IsNullOrEmpty(mapped) ? "nothing" : mapped)}'.");
                    healed++;
                }
            }

            if (healed > 0)
                UnityEditor.Compilation.CompilationPipeline.RequestScriptCompilation();
            return healed;
        }

        public static void RevealBackups()
        {
            Directory.CreateDirectory(BackupRoot);
            EditorUtility.RevealInFinder(BackupRoot);
        }
    }
}
