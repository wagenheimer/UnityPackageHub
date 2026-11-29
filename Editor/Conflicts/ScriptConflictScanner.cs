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
        public string AssetPath;     // package files: "Packages/<name>/..." (what AssetDatabase understands)
        public string MainTypeName => System.IO.Path.GetFileNameWithoutExtension(Path);
    }

    /// <summary>A package that migrates some legacy types itself (package.json: "wagenheimer": { "migrations": [...] }).</summary>
    [Serializable]
    internal sealed class PackageMigration
    {
        public List<string> types = new List<string>();
        public string menu = "";
        public string description = "";
        [NonSerialized] public string package;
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

        /// <summary>Members of the project copy that game code uses and the package type does not have: deleting the copy breaks the build.</summary>
        public List<string> MissingMembers = new List<string>();
        /// <summary>Public fields only the project copy declares and nothing references: their serialized values are dropped.</summary>
        public List<string> DroppedFields = new List<string>();
        /// <summary>Static members of the package type (and its bases), to rewrite "T.instance.X" into "T.X" (CS0176).</summary>
        public HashSet<string> PackageStatics = new HashSet<string>();
        /// <summary>Set when a package migrates these types itself; the generic fix must not touch them.</summary>
        public PackageMigration Owner;

        public bool NeedsReview => MissingMembers.Count > 0 || Owner != null;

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
            var migrations = LoadMigrations(packages);

            var byGuid = packageFiles.Where(f => f.Guid != null).GroupBy(f => f.Guid).ToDictionary(g => g.Key, g => g.First());
            var byType = new Dictionary<string, ScriptFile>();
            // Every declaration of a package type (partial classes are split across files), by simple name.
            var declarations = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var file in packageFiles)
                foreach (var type in file.Types)
                {
                    if (!byType.ContainsKey(type.FullName)) byType[type.FullName] = file;
                    if (!declarations.TryGetValue(type.Name, out var texts)) declarations[type.Name] = texts = new List<string>();
                    texts.Add(file.Text.Substring(type.Start, type.End - type.Start));
                }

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

            foreach (var conflict in report.Conflicts)
            {
                AnalyzeApi(conflict, declarations, projectFiles);
                conflict.Owner = migrations.FirstOrDefault(m => conflict.Duplicated.Any(t => m.types.Contains(t.Name)));
                // Anything that would break the build or that a package migrates itself waits for the user.
                conflict.Selected = !conflict.NeedsReview;
            }
            return report;
        }

        // -- API compatibility -----------------------------------------------------

        static readonly Regex MemberDecl = new Regex(
            @"(?m)^[ \t]*(?:\[[^\]\r\n]*\][ \t]*)*(?<mods>(?:(?:public|internal|protected|private|static|readonly|virtual|override|new|const|abstract|sealed|extern|volatile|event)\s+)+)" +
            @"(?<type>[\w\.\?]+(?:\s*<[^>;=(){}]*>)?(?:\[\s*,*\s*\])*\??)\s+(?<name>[A-Za-z_]\w*)\s*(?<tail>=>|[;={(])");

        static readonly Regex BaseList = new Regex(@"\b(?:class|struct)\s+\w+(?:\s*<[^>]*>)?\s*:\s*(?<bases>[^{]+)\{");

        internal sealed class Member
        {
            public string Name;
            public bool IsStatic;
            public bool IsField;
            public bool IsVisible;   // public/internal/protected: other code can use it
        }

        /// <summary>Members declared directly in a type's text (top level of its body only).</summary>
        internal static List<Member> MembersOf(string typeText)
        {
            var clean = StripCommentsAndStrings(typeText);
            int open = clean.IndexOf('{');
            var result = new List<Member>();
            if (open < 0) return result;

            foreach (Match m in MemberDecl.Matches(clean, open + 1))
            {
                // Depth 1 = directly inside the type body (not inside a method or a nested type).
                int depth = 0;
                for (int i = open; i < m.Index; i++)
                {
                    if (clean[i] == '{') depth++;
                    else if (clean[i] == '}') depth--;
                }
                if (depth != 1) continue;

                string mods = m.Groups["mods"].Value, tail = m.Groups["tail"].Value;
                result.Add(new Member
                {
                    Name = m.Groups["name"].Value,
                    IsStatic = Regex.IsMatch(mods, @"\b(static|const)\b"),
                    IsField = tail == ";" || tail == "=",
                    IsVisible = Regex.IsMatch(mods, @"\b(public|internal|protected)\b")
                });
            }
            return result;
        }

        /// <summary>Members of a package type, its partial declarations and its package base classes.</summary>
        internal static List<Member> PackageMembers(string typeName, Dictionary<string, List<string>> declarations)
        {
            var result = new List<Member>();
            var seen = new HashSet<string>();
            var pending = new Queue<string>();
            pending.Enqueue(typeName);
            while (pending.Count > 0 && seen.Count < 8)
            {
                var name = pending.Dequeue();
                if (!seen.Add(name) || !declarations.TryGetValue(name, out var texts)) continue;
                foreach (var text in texts)
                {
                    result.AddRange(MembersOf(text));
                    var bases = BaseList.Match(StripCommentsAndStrings(text));
                    if (!bases.Success) continue;
                    foreach (var raw in bases.Groups["bases"].Value.Split(','))
                    {
                        var simple = Regex.Replace(raw, @"<.*", "").Trim();
                        simple = simple.Substring(simple.LastIndexOf('.') + 1);
                        if (simple.Length > 0) pending.Enqueue(simple);
                    }
                }
            }
            return result;
        }

        static void AnalyzeApi(ScriptConflict conflict, Dictionary<string, List<string>> declarations, List<ScriptFile> projectFiles)
        {
            var others = projectFiles.Where(f => f.Path != conflict.ProjectFile.Path).Select(f => StripCommentsAndStrings(f.Text)).ToList();

            foreach (var type in conflict.Duplicated.Where(t => t.Kind == "class" || t.Kind == "struct"))
            {
                var package = PackageMembers(type.Name, declarations);
                foreach (var member in package.Where(m => m.IsStatic)) conflict.PackageStatics.Add(member.Name);
                var packageNames = new HashSet<string>(package.Select(m => m.Name));

                var projectOnly = MembersOf(conflict.ProjectFile.Text.Substring(type.Start, type.End - type.Start))
                    .Where(m => m.IsVisible && !packageNames.Contains(m.Name)).ToList();
                if (projectOnly.Count == 0) continue;

                var used = UsedMembers(type.Name, others);
                foreach (var member in projectOnly)
                {
                    if (used.Contains(member.Name))
                    {
                        if (!conflict.MissingMembers.Contains(member.Name)) conflict.MissingMembers.Add(member.Name);
                    }
                    else if (member.IsField && !member.IsStatic && !conflict.DroppedFields.Contains(member.Name))
                        conflict.DroppedFields.Add(member.Name);
                }
            }
        }

        /// <summary>
        /// Member names accessed through the type: "T.X", "T.instance.X" and "v.X" where v is a variable/field
        /// declared as T in the game code (e.g. "public GameConfig Config;" → "Main.main.Config.CanViewLogs").
        /// </summary>
        internal static HashSet<string> UsedMembers(string typeName, IEnumerable<string> cleanSources)
        {
            var used = new HashSet<string>(StringComparer.Ordinal);
            var t = Regex.Escape(typeName);
            var variable = new Regex(@"\b" + t + @"\s+([A-Za-z_]\w*)\s*[;=,)]");
            var sources = cleanSources.ToList();

            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var code in sources)
                foreach (Match m in variable.Matches(code)) names.Add(m.Groups[1].Value);

            var receivers = new List<string> { @"\b" + t + @"\s*\.\s*(?:instance|Instance)", @"\b" + t };
            if (names.Count > 0) receivers.Add(@"\b(?:" + string.Join("|", names.Select(Regex.Escape)) + ")");
            var access = new Regex(@"(?:" + string.Join("|", receivers) + @")\s*\.\s*([A-Za-z_]\w*)");

            foreach (var code in sources)
                foreach (Match m in access.Matches(code)) used.Add(m.Groups[1].Value);
            return used;
        }

        static List<PackageMigration> LoadMigrations(List<(string name, string path)> packages)
        {
            var result = new List<PackageMigration>();
            foreach (var package in packages)
            {
                try
                {
                    var manifest = Path.Combine(package.path, "package.json");
                    if (!File.Exists(manifest)) continue;
                    var json = File.ReadAllText(manifest);
                    if (!json.Contains("\"migrations\"")) continue;
                    var parsed = UnityEngine.JsonUtility.FromJson<MigrationManifest>(json);
                    foreach (var migration in parsed?.wagenheimer?.migrations ?? new List<PackageMigration>())
                    {
                        if (migration?.types == null || migration.types.Count == 0) continue;
                        migration.package = package.name;
                        result.Add(migration);
                    }
                }
                catch
                {
                    // A malformed manifest only means that package declares no migration.
                }
            }
            return result;
        }

        [Serializable] sealed class MigrationManifest { public MigrationBlock wagenheimer; }
        [Serializable] sealed class MigrationBlock { public List<PackageMigration> migrations = new List<PackageMigration>(); }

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
                    file.AssetPath = "Packages/" + package.name + rel;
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
