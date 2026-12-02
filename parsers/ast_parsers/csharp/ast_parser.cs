using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace ArchLens.Parser
{
    /// <summary>
    /// ArchLens parser for C# source files.
    ///
    ///   csharp-parser &lt;file&gt; [-r DIR | --root DIR]
    ///
    /// Output: {"package": "...", "dependencies": [{"package": "...", "file": "..."}, ...]}
    ///
    /// The file is parsed with Roslyn (syntax only, no compilation), so every
    /// using directive comes from a real syntax tree, wherever it appears
    /// (global usings and usings inside namespaces included).
    ///
    /// A package is the directory containing a source file, as a path relative
    /// to the root with "/" separators ("." for the root). Names always come
    /// from the resolved path, never from the namespace text.
    ///
    /// Namespaces are matched to directories. An import resolves like this:
    ///  * the longest name wins: "A.B.C" is tried before "A.B" and "A"
    ///    (a namespace declared inside a directory falls back to that directory);
    ///  * the root namespace is not part of the path. It is found from the file
    ///    itself: if the file's directory ends with the last k segments of its
    ///    namespace, the directory k levels up is a source root and the leading
    ///    segments of the namespace are the root namespace, which is dropped
    ///    from an import before looking it up ("Company.App.Domain" becomes
    ///    "Domain"). This source root may be above the project root; only what
    ///    is inside the root is ever reported. If the directories don't match,
    ///    the first segment of the file's own namespace is treated as the root
    ///    namespace. Segments of other namespaces (System, Microsoft, ...) are
    ///    never dropped, so they can't match a local directory by accident;
    ///  * the file's directory and every ancestor up to the project root are
    ///    searched as well.
    ///
    /// The "file" of a dependency is the file the import resolves to, as a path
    /// relative to the root with "/" separators:
    ///   using static A.B.C;   -> A/B/C.cs if it exists
    ///   using X = A.B.C;      -> A/B/C.cs if it exists
    /// A namespace has no single file, so "file" is the package path, the same
    /// string as "package":
    ///   using A.B;            -> directory A/B (file = "A/B")
    ///
    /// Dependencies are unique by (package, file), listed in the order first
    /// found, and a dependency on the file's own package is omitted. Paths are
    /// resolved through symlinks before the "inside the root" check.
    ///
    /// Directories named bin, obj, packages, node_modules, vendor, .git and .vs
    /// inside the root count as third-party and are never reported.
    /// </summary>
    public sealed class ParserException : Exception
    {
        public ParserException(string message) : base(message) { }
    }

    public static class AstParser
    {
        private static readonly HashSet<string> ThirdParty = new(StringComparer.OrdinalIgnoreCase)
        {
            "bin", "obj", "packages", "node_modules", "vendor", ".git", ".vs"
        };

        /// <summary>An internal dependency: the package it is in and the file imported (the package path if unknown).</summary>
        public record Dep(string Package, string File);

        public record ImportInfo(bool IsStatic, bool IsAlias, List<string> Segments);

        public record ParsedFile(List<string> Namespace, List<ImportInfo> Imports);

        /// <summary>A directory where a namespace path starts, and the root namespace that may be left out of it.</summary>
        private record SearchRoot(string Dir, List<string> Prefix);

        public static void Main(string[] args)
        {
            try
            {
                string output = Run(args);
                using var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false));
                stdout.Write(output);
            }
            catch (ParserException ex)
            {
                Console.Error.WriteLine($"csharpparser: {ex.Message}");
                Environment.Exit(1);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"csharpparser: {ex.Message}");
                Environment.Exit(1);
            }
        }

        public static string Run(string[] args)
        {
            string? fileArg = null;
            string rootArg = ".";

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a == "-r" || a == "--root")
                {
                    if (i + 1 >= args.Length) throw new ParserException($"{a} requires a directory");
                    rootArg = args[++i];
                }
                else if (a.StartsWith("--root="))
                {
                    rootArg = a.Substring("--root=".Length);
                }
                else if (a.StartsWith("-r="))
                {
                    rootArg = a.Substring("-r=".Length);
                }
                else if (a.StartsWith("-") && a.Length > 1)
                {
                    throw new ParserException($"unknown option '{a}'");
                }
                else if (fileArg != null)
                {
                    throw new ParserException("expected exactly one file");
                }
                else
                {
                    fileArg = a;
                }
            }

            if (fileArg == null) throw new ParserException("usage: csharpparser <file> [-r DIR | --root DIR]");
            if (string.IsNullOrEmpty(rootArg)) throw new ParserException("root must not be empty");

            // Root: absolute, symlink-free, a directory.
            string root;
            try
            {
                root = RealPath(rootArg);
            }
            catch (Exception e)
            {
                throw new ParserException($"root '{rootArg}' is not usable: {e.Message}");
            }
            if (!Directory.Exists(root)) throw new ParserException($"root '{rootArg}' is not a directory");

            // File: resolved against the working directory, symlink-free, inside the root.
            string file;
            try
            {
                file = RealPath(fileArg);
            }
            catch (Exception e)
            {
                throw new ParserException($"cannot read '{fileArg}': {e.Message}");
            }
            if (!File.Exists(file)) throw new ParserException($"'{fileArg}' is not a readable file");

            var fileDir = Path.GetDirectoryName(file)!;
            if (!IsWithin(root, fileDir))
            {
                throw new ParserException($"file '{fileArg}' is outside the root '{rootArg}'");
            }
            if (!file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            {
                throw new ParserException($"'{fileArg}' is not a .cs file");
            }

            var parsed = ParseFile(file);

            var resolver = new Resolver(root, GetSearchRoots(root, fileDir, parsed.Namespace));
            string ownPackage = SlashPath(root, fileDir);

            var deps = new List<Dep>();
            var seen = new HashSet<Dep>();
            foreach (var imp in parsed.Imports)
            {
                // `using static A.B.C;` and `using X = A.B.C;` can name a type, which has a file
                var dep = resolver.Resolve(imp.Segments, imp.IsStatic || imp.IsAlias);
                if (dep != null && dep.Package != ownPackage && seen.Add(dep))
                {
                    deps.Add(dep);
                }
            }

            return ToJson(ownPackage, deps);
        }

        // ------------------------------------------------------------- Parsing

        private static ParsedFile ParseFile(string filePath)
        {
            string code;
            try
            {
                code = File.ReadAllText(filePath);
            }
            catch (IOException e)
            {
                throw new ParserException($"cannot read '{filePath}': {e.Message}");
            }

            SyntaxTree tree = CSharpSyntaxTree.ParseText(code, path: filePath);
            var diagnostics = tree.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
            if (diagnostics.Count > 0)
            {
                var d = diagnostics[0];
                var lineSpan = d.Location.GetLineSpan();
                throw new ParserException($"{filePath}:{lineSpan.StartLinePosition.Line + 1}: syntax error: {d.GetMessage()}");
            }

            var rootNode = tree.GetRoot();

            // The first namespace declaration (block or file-scoped) gives the file's own namespace.
            var nsDecl = rootNode.DescendantNodes().OfType<BaseNamespaceDeclarationSyntax>().FirstOrDefault();
            var ns = nsDecl == null ? new List<string>() : GetSegments(nsDecl.Name);

            // All using directives (including global usings, which have the GlobalKeyword set)
            var imports = new List<ImportInfo>();
            foreach (var usingDirective in rootNode.DescendantNodes().OfType<UsingDirectiveSyntax>())
            {
                if (usingDirective.Name == null) continue;
                var segs = GetSegments(usingDirective.Name);
                if (segs.Count == 0) continue;
                bool isStatic = usingDirective.StaticKeyword.IsKind(SyntaxKind.StaticKeyword);
                bool isAlias = usingDirective.Alias != null;
                imports.Add(new ImportInfo(isStatic, isAlias, segs));
            }

            return new ParsedFile(ns, imports);
        }

        private static List<string> GetSegments(NameSyntax nameSyntax)
        {
            var segments = new List<string>();
            FlattenName(nameSyntax, segments);
            return segments;
        }

        private static void FlattenName(SyntaxNode syntax, List<string> segments)
        {
            if (syntax is IdentifierNameSyntax id)
            {
                segments.Add(id.Identifier.Text);
            }
            else if (syntax is GenericNameSyntax generic)
            {
                segments.Add(generic.Identifier.Text); // List<int> -> List
            }
            else if (syntax is QualifiedNameSyntax qual)
            {
                FlattenName(qual.Left, segments);
                FlattenName(qual.Right, segments);
            }
            else if (syntax is AliasQualifiedNameSyntax alias)
            {
                if (alias.Alias.Identifier.Text != "global") segments.Add(alias.Alias.Identifier.Text);
                FlattenName(alias.Name, segments);
            }
        }

        // ------------------------------------------------------------ Resolving

        /// <summary>Resolves symlinks in every part of the path, not only the last one.</summary>
        private static string RealPath(string path, int depth = 0)
        {
            var full = Path.GetFullPath(path);
            var current = Path.GetPathRoot(full) ?? "";
            var parts = full.Substring(current.Length)
                .Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);

            foreach (var part in parts)
            {
                current = Path.Combine(current, part);
                FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
                if (info.LinkTarget == null) continue;

                var target = info.ResolveLinkTarget(true);
                if (target == null) continue;
                if (depth > 32) throw new IOException($"too many levels of symbolic links: {path}");
                current = RealPath(target.FullName, depth + 1);
            }
            return current;
        }

        /// <summary>True if path is root or below it. Works on path segments, so /a/proj2 is not inside /a/proj.</summary>
        private static bool IsWithin(string root, string path)
        {
            var rel = Path.GetRelativePath(root, path);
            return rel != ".."
                && !rel.StartsWith(".." + Path.DirectorySeparatorChar)
                && !rel.StartsWith(".." + Path.AltDirectorySeparatorChar)
                && !Path.IsPathRooted(rel);
        }

        /// <summary>A path inside the root as "/"-separated text; "." for the root itself.</summary>
        private static string SlashPath(string root, string path)
        {
            var rel = Path.GetRelativePath(root, path);
            if (rel == "." || string.IsNullOrEmpty(rel)) return ".";
            return rel.Replace('\\', '/');
        }

        private static List<SearchRoot> GetSearchRoots(string root, string fileDir, List<string> ns)
        {
            var roots = new List<SearchRoot>();
            var seen = new HashSet<string>();
            void Add(string dir, List<string> prefix)
            {
                if (seen.Add(dir + "|" + string.Join(".", prefix))) roots.Add(new SearchRoot(dir, prefix));
            }

            // 1. The source root implied by the file's namespace: the file's directory and
            //    its parents are matched against the end of the namespace. May lie above the
            //    project root; Resolver.InternalPackage keeps only what is inside the root.
            if (ns.Count > 0)
            {
                var chain = new List<(string Name, string Parent)>();
                var cur = fileDir;
                while (true)
                {
                    var name = Path.GetFileName(cur);
                    var parent = Path.GetDirectoryName(cur);
                    if (string.IsNullOrEmpty(name) || parent == null) break;
                    chain.Add((name, parent));
                    cur = parent;
                }

                for (int k = Math.Min(ns.Count, chain.Count); k >= 1; k--)
                {
                    bool match = true;
                    for (int i = 0; i < k && match; i++)
                    {
                        match = string.Equals(chain[i].Name, ns[ns.Count - 1 - i], StringComparison.OrdinalIgnoreCase);
                    }
                    if (!match) continue;
                    Add(chain[k - 1].Parent, ns.Take(ns.Count - k).ToList());
                    break;
                }
            }

            // 2. The file's directory and every ancestor up to the project root. The first
            //    segment of the file's own namespace is taken as the root namespace.
            var firstSegment = ns.Count > 0 ? new List<string> { ns[0] } : new List<string>();
            var dir = fileDir;
            while (!string.IsNullOrEmpty(dir))
            {
                Add(dir, firstSegment);
                if (string.Equals(dir, root, StringComparison.Ordinal)) break;
                dir = Path.GetDirectoryName(dir);
            }
            return roots;
        }

        private sealed class Resolver
        {
            private readonly string root;
            private readonly List<SearchRoot> searchRoots;

            public Resolver(string root, List<SearchRoot> searchRoots)
            {
                this.root = root;
                this.searchRoots = searchRoots;
            }

            /// <summary>Package name of dir if it is inside the root (after symlinks) and not third-party.</summary>
            private string? InternalPackage(string dir)
            {
                try
                {
                    var real = RealPath(dir);
                    if (!IsWithin(root, real)) return null;

                    var rel = Path.GetRelativePath(root, real);
                    if (rel != ".")
                    {
                        foreach (var part in rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
                        {
                            if (ThirdParty.Contains(part)) return null;
                        }
                    }
                    return SlashPath(root, real);
                }
                catch
                {
                    return null;
                }
            }

            /// <summary>
            /// The longest name wins: the full dotted name is tried in every search root before
            /// the last segment is dropped. A name that is a type (static using, alias) can
            /// resolve to its .cs file; anything else resolves to a directory, and the file
            /// is then the package path.
            /// </summary>
            public Dep? Resolve(List<string> segs, bool typeAllowed)
            {
                for (int n = segs.Count; n >= 1; n--)
                {
                    var name = segs.Take(n).ToList();
                    foreach (var sr in searchRoots)
                    {
                        foreach (var parts in Variants(name, sr.Prefix))
                        {
                            var hit = Probe(sr.Dir, parts, typeAllowed && n == segs.Count);
                            if (hit != null) return hit;
                        }
                    }
                }
                return null;
            }

            /// <summary>The name as written, then without the root namespace if it starts with it.</summary>
            private static IEnumerable<List<string>> Variants(List<string> name, List<string> prefix)
            {
                yield return name;
                if (prefix.Count > 0 && name.Count > prefix.Count
                    && prefix.Select((p, i) => string.Equals(p, name[i], StringComparison.Ordinal)).All(b => b))
                {
                    yield return name.Skip(prefix.Count).ToList();
                }
            }

            private Dep? Probe(string dir, List<string> parts, bool tryFile)
            {
                var path = Path.Combine(new[] { dir }.Concat(parts).ToArray());

                if (tryFile)
                {
                    var csFile = path + ".cs";
                    if (File.Exists(csFile))
                    {
                        try
                        {
                            var real = RealPath(csFile);
                            var pkg = InternalPackage(Path.GetDirectoryName(real)!);
                            if (pkg != null) return new Dep(pkg, SlashPath(root, real));
                        }
                        catch (IOException)
                        {
                            // unreadable candidate: keep searching
                        }
                    }
                }

                if (Directory.Exists(path))
                {
                    var pkg = InternalPackage(path);
                    if (pkg != null) return new Dep(pkg, pkg); // a namespace has no single file
                }
                return null;
            }
        }

        // ----------------------------------------------------------------- JSON

        private static string ToJson(string pkg, List<Dep> deps)
        {
            var sb = new StringBuilder("{\"package\":");
            Quote(sb, pkg);
            sb.Append(",\"dependencies\":[");
            bool first = true;
            foreach (var d in deps)
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append("{\"package\":");
                Quote(sb, d.Package);
                sb.Append(",\"file\":");
                Quote(sb, d.File);
                sb.Append('}');
            }
            return sb.Append("]}\n").ToString();
        }

        private static void Quote(StringBuilder sb, string s)
        {
            sb.Append('"');
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append($"\\u{(int)c:x4}");
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }
    }
}