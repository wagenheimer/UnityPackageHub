// Finds project scripts that collide with scripts shipped by Wagenheimer packages, the usual
// leftover after moving in-house code into a package:
//
//   GuidClash     Assets/.../X.cs has the same GUID as the package's X.cs. Unity keeps the project
//                 file and ignores the package one ("GUID ... conflicts with ... immutable folder").
//   DuplicateType the same type (namespace + name) is declared in Assets and in the package:
//                 CS0433 "The type 'X' exists in both 'Assembly-CSharp' and '<package>'".
//   EnumValues    an enum present in both has different numeric values for the same member. Unity
//                 serializes enums as numbers, so swapping the script would silently change data
//                 (e.g. Korean 12 -> Chinese 12). The fixer rewrites those values in the assets.
//
// It only reads text and the package folders, so it works while the project does not compile.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Wagenheimer.PackageHub.Editor.Conflicts
{
    internal enum ConflictKind { GuidClash, DuplicateType }

    internal sealed class TypeDecl
    {
        public string Namespace;
        public string Name;
        public string Kind;          // class, struct, enum, interface, record
        public int Start;            // span in the original text (attributes/modifiers included)
        public int End;              // exclusive
        public string FullName => string.IsNullOrEmpty(Namespace) ? Name : Namespace + "." + Name;
    }

    internal sealed class ScriptFile
    {
        public string Path;          // project-relative (Assets/...) or absolute for package files
        public string Guid;
        public string Text;
        public List<TypeDecl> Types = new List<TypeDecl>();
        public string PackageName;   // set for package files
        public string MainTypeName => System.IO.Path.GetFileNameWithoutExtension(Path);
    }

    internal sealed class EnumRemap
    {
        public string EnumName;
        public Dictionary<long, long> OldToNew = new Dictionary<long, long>();
        public List<string> MissingInPackage = new List<string>();
        public HashSet<string> FieldNames = new HashSet<string>();
        public HashSet<string> ScriptGuids = new HashSet<string>();
    }

    internal sealed class ScriptConflict
    {
        public ConflictKind Kind;
        public ScriptFile ProjectFile;
        public ScriptFile PackageFile;              // GuidClash: the shadowed file; DuplicateType: file holding the main type
        public List<TypeDecl> Duplicated = new List<TypeDecl>();
        public List<TypeDecl> ProjectOnly = new List<TypeDecl>();
        public List<string> NamespacesToImport = new List<string>();
        public string PackageName;
        public bool Selected = true;

        /// <summary>Every top-level type of the project file also exists in the package.</summary>
        public bool FullyCovered => ProjectOnly.Count == 0;
        public bool RemapGuid => Kind == ConflictKind.DuplicateType && PackageFile != null &&
                                 ProjectFile.Guid != PackageFile.Guid &&
                                 Duplicated.Any(t => t.Name == ProjectFile.MainTypeName);
    }

    internal sealed class ConflictReport
    {
        public readonly List<ScriptConflict> Conflicts = new List<ScriptConflict>();
        public readonly List<EnumRemap> EnumRemaps = new List<EnumRemap>();
        public int ProjectScripts;
        public int PackageScripts;
        public bool HasIssues => Conflicts.Count > 0;
    }

    internal static class ScriptConflictScanner
    {
        public const string PackagePrefix = "com.wagenheimer.";

        static readonly Regex GuidLine = new Regex(@"^guid:\s*([0-9a-f]{32})", RegexOptions.Multiline);

        public static ConflictReport Scan() => Scan(InstalledPackages());

        /// <summary>Installed com.wagenheimer.* packages (name, folder on disk), as the Package Manager resolved them.</summary>
        public static List<(string name, string path)> InstalledPackages()
        {
            try
            {
                return UnityEditor.PackageManager.PackageInfo.GetAllRegisteredPackages()
                    .Where(p => p.name.StartsWith(PackagePrefix, StringComparison.Ordinal) && !string.IsNullOrEmpty(p.resolvedPath))
                    .Select(p => (p.name, p.resolvedPath)).ToList();
            }
            catch
            {
                return new List<(string, string)>();
            }
        }

        internal static ConflictReport Scan(List<(string name, string path)> packages)
        {
            var report = new ConflictReport();
            var packageFiles = LoadPackageScripts(packages);
            report.PackageScripts = packageFiles.Count;
            var projectFiles = LoadProjectScripts();
            report.ProjectScripts = projectFiles.Count;

            var byGuid = packageFiles.Where(f => f.Guid != null).GroupBy(f => f.Guid).ToDictionary(g => g.Key, g => g.First());
            var byType = new Dictionary<string, ScriptFile>();
            foreach (var file in packageFiles)
                foreach (var type in file.Types)
                    if (!byType.ContainsKey(type.FullName)) byType[type.FullName] = file;

            foreach (var file in projectFiles)
            {
                if (file.Guid != null && byGuid.TryGetValue(file.Guid, out var shadowed))
                {
                    var clash = new ScriptConflict { Kind = ConflictKind.GuidClash, ProjectFile = file, PackageFile = shadowed, PackageName = shadowed.PackageName };
                    Classify(clash, byType);
                    report.Conflicts.Add(clash);
                    continue;
                }

                if (InsideAsmdef(file.Path)) continue;   // separate assemblies only collide when they reference each other
                var duplicated = file.Types.Where(t => byType.ContainsKey(t.FullName)).ToList();
                if (duplicated.Count == 0) continue;

                var main = duplicated.FirstOrDefault(t => t.Name == file.MainTypeName) ?? duplicated[0];
                var conflict = new ScriptConflict
                {
                    Kind = ConflictKind.DuplicateType, ProjectFile = file,
                    PackageFile = byType[main.FullName], PackageName = byType[main.FullName].PackageName
                };
                Classify(conflict, byType);
                report.Conflicts.Add(conflict);
            }

            BuildEnumRemaps(report, projectFiles, packageFiles, byType);
            return report;
        }

        static void Classify(ScriptConflict conflict, Dictionary<string, ScriptFile> byType)
        {
            foreach (var type in conflict.ProjectFile.Types)
            {
                if (byType.ContainsKey(type.FullName)) conflict.Duplicated.Add(type);
                else conflict.ProjectOnly.Add(type);
            }
            // Same simple name in a namespace (package) while the project used the global one: code needs a using.
            foreach (var type in conflict.ProjectFile.Types.Where(t => string.IsNullOrEmpty(t.Namespace)))
            {
                var namespaced = byType.Keys.FirstOrDefault(k => k.EndsWith("." + type.Name, StringComparison.Ordinal));
                if (namespaced != null && !byType.ContainsKey(type.Name))
                {
                    var ns = namespaced.Substring(0, namespaced.Length - type.Name.Length - 1);
                    if (!conflict.NamespacesToImport.Contains(ns)) conflict.NamespacesToImport.Add(ns);
                }
            }
        }

        // -- Enum data safety ----------------------------------------------------

        static void BuildEnumRemaps(ConflictReport report, List<ScriptFile> projectFiles, List<ScriptFile> packageFiles,
                                    Dictionary<string, ScriptFile> byType)
        {
            foreach (var conflict in report.Conflicts)
            {
                foreach (var type in conflict.Duplicated.Where(t => t.Kind == "enum"))
                {
                    var packageFile = byType[type.FullName];
                    var packageEnum = packageFile.Types.First(t => t.FullName == type.FullName);
                    var oldValues = EnumMembers(conflict.ProjectFile.Text.Substring(type.Start, type.End - type.Start));
                    var newValues = EnumMembers(packageFile.Text.Substring(packageEnum.Start, packageEnum.End - packageEnum.Start));

                    var remap = new EnumRemap { EnumName = type.Name };
                    foreach (var pair in oldValues)
                    {
                        if (!newValues.TryGetValue(pair.Key, out var value)) remap.MissingInPackage.Add(pair.Key);
                        else if (value != pair.Value) remap.OldToNew[pair.Value] = value;
                    }
                    if (remap.OldToNew.Count == 0 && remap.MissingInPackage.Count == 0) continue;

                    // Serialized fields of this enum type, in project and package scripts.
                    var field = new Regex(@"\b(?:List\s*<\s*)?" + Regex.Escape(type.Name) + @"(?:\s*>|\s*\[\s*\])?\s+(\w+)\s*(?:=|;)");
                    foreach (var file in projectFiles.Concat(packageFiles))
                    {
                        bool any = false;
                        foreach (Match m in field.Matches(StripCommentsAndStrings(file.Text)))
                        {
                            remap.FieldNames.Add(m.Groups[1].Value);
                            any = true;
                        }
                        if (any && file.Guid != null) remap.ScriptGuids.Add(file.Guid);
                    }
                    report.EnumRemaps.Add(remap);
                }
            }
        }

        static Dictionary<string, long> EnumMembers(string enumText)
        {
            var result = new Dictionary<string, long>(StringComparer.Ordinal);
            int open = enumText.IndexOf('{'), close = enumText.LastIndexOf('}');
            if (open < 0 || close < open) return result;
            var body = StripCommentsAndStrings(enumText.Substring(open + 1, close - open - 1));
            body = Regex.Replace(body, @"\[[^\]]*\]", " ");
            long next = 0;
            foreach (var raw in body.Split(','))
            {
                var part = raw.Trim();
                if (part.Length == 0) continue;
                var eq = part.IndexOf('=');
                string name = (eq >= 0 ? part.Substring(0, eq) : part).Trim();
                if (eq >= 0)
                {
                    var expr = part.Substring(eq + 1).Trim();
                    if (long.TryParse(expr, out var v)) next = v;
                    else if (expr.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
                             long.TryParse(expr.Substring(2), System.Globalization.NumberStyles.HexNumber, null, out var hex)) next = hex;
                    else if (result.TryGetValue(expr, out var alias)) next = alias;
                    else continue;   // expression we cannot evaluate: skip the member
                }
                if (Regex.IsMatch(name, @"^\w+$")) result[name] = next;
                next++;
            }
            return result;
        }

        // -- Loading -------------------------------------------------------------

        static List<ScriptFile> LoadPackageScripts(List<(string name, string path)> packages)
        {
            var list = new List<ScriptFile>();
            foreach (var package in packages)
            {
                if (!Directory.Exists(package.path)) continue;
                foreach (var path in Directory.EnumerateFiles(package.path, "*.cs", SearchOption.AllDirectories))
                {
                    var rel = path.Substring(package.path.Length).Replace('\\', '/');
                    if (rel.Split('/').Any(seg => seg.EndsWith("~", StringComparison.Ordinal) || seg == "Tests")) continue;
                    var file = Load(path, path.Replace('\\', '/'));
                    if (file == null) continue;
                    file.PackageName = package.name;
                    list.Add(file);
                }
            }
            return list;
        }

        static List<ScriptFile> LoadProjectScripts()
        {
            var list = new List<ScriptFile>();
            if (!Directory.Exists("Assets")) return list;
            foreach (var path in Directory.EnumerateFiles("Assets", "*.cs", SearchOption.AllDirectories))
            {
                var file = Load(path, path.Replace('\\', '/'));
                if (file != null) list.Add(file);
            }
            return list;
        }

        static ScriptFile Load(string fullPath, string displayPath)
        {
            try
            {
                var text = File.ReadAllText(fullPath);
                string guid = null;
                var meta = fullPath + ".meta";
                if (File.Exists(meta))
                {
                    var m = GuidLine.Match(File.ReadAllText(meta));
                    if (m.Success) guid = m.Groups[1].Value;
                }
                return new ScriptFile { Path = displayPath, Guid = guid, Text = text, Types = ParseTypes(text) };
            }
            catch
            {
                return null;
            }
        }

        static readonly Dictionary<string, bool> sAsmdefCache = new Dictionary<string, bool>();

        static bool InsideAsmdef(string assetPath)
        {
            var dir = Path.GetDirectoryName(assetPath)?.Replace('\\', '/');
            var visited = new List<string>();
            bool found = false;
            while (!string.IsNullOrEmpty(dir) && dir.StartsWith("Assets", StringComparison.Ordinal))
            {
                if (sAsmdefCache.TryGetValue(dir, out found)) break;
                visited.Add(dir);
                if (Directory.EnumerateFiles(dir, "*.asmdef").Any() || Directory.EnumerateFiles(dir, "*.asmref").Any())
                {
                    found = true;
                    break;
                }
                dir = Path.GetDirectoryName(dir)?.Replace('\\', '/');
            }
            foreach (var v in visited) sAsmdefCache[v] = found;
            return found;
        }

        public static void ClearCaches() => sAsmdefCache.Clear();

        // -- Minimal C# structure parser -------------------------------------------

        static readonly Regex Keyword = new Regex(@"\b(namespace|class|struct|enum|interface|record)\b\s+([A-Za-z_][\w.]*)");

        /// <summary>Top-level type declarations (nested types are ignored) with their namespaces and spans.</summary>
        internal static List<TypeDecl> ParseTypes(string text)
        {
            var clean = StripCommentsAndStrings(text);
            var result = new List<TypeDecl>();
            var nsStack = new List<(string name, int depth)>();
            string fileNamespace = null;
            int depth = 0;
            int typeDepth = int.MaxValue;   // depth inside a top-level type: ignore everything until it closes
            int i = 0;

            while (i < clean.Length)
            {
                char c = clean[i];
                if (c == '{') { depth++; i++; continue; }
                if (c == '}')
                {
                    depth--;
                    if (nsStack.Count > 0 && nsStack[nsStack.Count - 1].depth == depth + 1 && depth < typeDepth)
                        nsStack.RemoveAt(nsStack.Count - 1);
                    if (depth < typeDepth) typeDepth = int.MaxValue;
                    i++;
                    continue;
                }

                if ((char.IsLetter(c) || c == '_') && (i == 0 || !(char.IsLetterOrDigit(clean[i - 1]) || clean[i - 1] == '_' || clean[i - 1] == '.')) && depth < typeDepth)
                {
                    var m = Keyword.Match(clean, i);
                    if (m.Success && m.Index == i)
                    {
                        string kw = m.Groups[1].Value, name = m.Groups[2].Value;
                        if (kw == "namespace")
                        {
                            int after = SkipSpaces(clean, m.Index + m.Length);
                            if (after < clean.Length && clean[after] == ';') fileNamespace = name;   // file-scoped
                            else nsStack.Add((name, depth + 1));
                            i = m.Index + m.Length;
                            continue;
                        }

                        // "record class X", "enum class" do not exist; "record struct X" -> keep record.
                        if (kw == "record" && (name == "class" || name == "struct"))
                        {
                            var again = Keyword.Match(clean, m.Groups[2].Index);
                            if (again.Success) name = again.Groups[2].Value;
                        }
                        // generic arity is not part of the simple name we compare
                        int lt = name.IndexOf('<');
                        if (lt > 0) name = name.Substring(0, lt);

                        int bodyOpen = FindBodyOpen(clean, m.Index + m.Length);
                        int start = DeclarationStart(clean, m.Index);
                        int end = bodyOpen >= 0 ? MatchBrace(clean, bodyOpen) : clean.IndexOf(';', m.Index);
                        if (end < 0) end = clean.Length - 1;
                        end++;
                        if (end < clean.Length && clean[SkipSpaces(clean, end) < clean.Length ? SkipSpaces(clean, end) : end] == ';')
                            end = SkipSpaces(clean, end) + 1;

                        string ns = string.Join(".", nsStack.Select(n => n.name));
                        if (string.IsNullOrEmpty(ns)) ns = fileNamespace;
                        result.Add(new TypeDecl { Namespace = ns, Name = name, Kind = kw, Start = start, End = Math.Min(end, text.Length) });

                        if (bodyOpen >= 0)
                        {
                            typeDepth = depth + 1;
                            depth++;
                            i = bodyOpen + 1;
                        }
                        else i = end;
                        continue;
                    }
                }
                i++;
            }
            return result;
        }

        static int SkipSpaces(string s, int i)
        {
            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
            return i;
        }

        /// <summary>The '{' opening the type body, or -1 for declarations without a body (records with ';').</summary>
        static int FindBodyOpen(string s, int from)
        {
            int paren = 0;
            for (int i = from; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '(') paren++;
                else if (c == ')') paren--;
                else if (c == '{' && paren == 0) return i;
                else if (c == ';' && paren == 0) return -1;
            }
            return -1;
        }

        static int MatchBrace(string s, int open)
        {
            int depth = 0;
            for (int i = open; i < s.Length; i++)
            {
                if (s[i] == '{') depth++;
                else if (s[i] == '}' && --depth == 0) return i;
            }
            return s.Length - 1;
        }

        /// <summary>Start of the declaration: just after the previous ';', '{' or '}' (keeps attributes and modifiers).</summary>
        static int DeclarationStart(string s, int keywordIndex)
        {
            int i = keywordIndex - 1;
            int bracket = 0;
            while (i >= 0)
            {
                char c = s[i];
                if (c == ']') bracket++;
                else if (c == '[') bracket--;
                else if (bracket == 0 && (c == ';' || c == '{' || c == '}')) break;
                i--;
            }
            // using directives end with ';' too, so this lands after them.
            return SkipSpaces(s, i + 1);
        }

        /// <summary>Replaces comments and string/char literals with spaces, keeping every index in place.</summary>
        internal static string StripCommentsAndStrings(string text)
        {
            var sb = new StringBuilder(text);
            int i = 0;
            while (i < text.Length)
            {
                char c = text[i];
                char n = i + 1 < text.Length ? text[i + 1] : '\0';
                if (c == '/' && n == '/')
                {
                    while (i < text.Length && text[i] != '\n') sb[i++] = ' ';
                }
                else if (c == '/' && n == '*')
                {
                    while (i < text.Length && !(text[i] == '*' && i + 1 < text.Length && text[i + 1] == '/'))
                    {
                        if (text[i] != '\n') sb[i] = ' ';
                        i++;
                    }
                    if (i < text.Length) { sb[i] = ' '; if (i + 1 < text.Length) sb[i + 1] = ' '; i += 2; }
                }
                else if (c == '"' || c == '\'')
                {
                    bool verbatim = c == '"' && i > 0 && (text[i - 1] == '@' || (i > 1 && text[i - 2] == '@' && text[i - 1] == '$'));
                    char quote = c;
                    i++;
                    while (i < text.Length)
                    {
                        if (!verbatim && text[i] == '\\') { sb[i] = ' '; if (i + 1 < text.Length) sb[i + 1] = ' '; i += 2; continue; }
                        if (text[i] == quote)
                        {
                            if (verbatim && i + 1 < text.Length && text[i + 1] == '"') { sb[i] = ' '; sb[i + 1] = ' '; i += 2; continue; }
                            break;
                        }
                        if (text[i] == '\n' && !verbatim) break;
                        if (text[i] != '\n') sb[i] = ' ';
                        i++;
                    }
                    i++;
                }
                else if (c == '#' && (i == 0 || text[i - 1] == '\n' || char.IsWhiteSpace(text[i - 1])) && IsLineStart(text, i))
                {
                    // Preprocessor lines (#if/#region...) carry no braces we care about.
                    while (i < text.Length && text[i] != '\n') sb[i++] = ' ';
                }
                else i++;
            }
            return sb.ToString();
        }

        static bool IsLineStart(string text, int i)
        {
            for (int j = i - 1; j >= 0 && text[j] != '\n'; j--)
                if (!char.IsWhiteSpace(text[j])) return false;
            return true;
        }
    }
}
