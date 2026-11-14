using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Vistudio.Core.CodeLens;
using Vistudio.Core.Projects;

namespace Vistudio.Core.Testing
{
    /// <summary>A Gradle test task that runs a source file's tests.</summary>
    public sealed class JvmTestTask
    {
        public JvmTestTask(string path, bool jvm) { Path = path; IsJvm = jvm; }
        /// <summary>Qualified task path: <c>:test</c>, <c>:app:test</c>, <c>:jvmTest</c>, <c>:mingwX64Test</c>.</summary>
        public string Path { get; }
        /// <summary>JVM test tasks can be debugged; Kotlin/JS, Wasm and Native test tasks only run.</summary>
        public bool IsJvm { get; }
        public override string ToString() => Path;
    }

    /// <summary>
    /// The test side of a Kotlin project: which folders hold tests, which Gradle test tasks run a file's tests, and where
    /// a stack frame's source is. Built from the imported <c>.kotlinproj</c> model (source roots, Multiplatform targets
    /// and source sets); without an import it falls back to the Gradle conventions (<c>src/test</c>, <c>src/&lt;set&gt;Test</c>).
    /// </summary>
    public sealed class JvmTestProject
    {
        private readonly List<(string Directory, string Module, string SourceSet)> roots = new List<(string, string, string)>();
        private readonly Dictionary<string, string> modules = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly IReadOnlyList<KotlinTarget> targets;
        private readonly Dictionary<string, string[]> sourceSetTargets = new Dictionary<string, string[]>(StringComparer.Ordinal);

        private JvmTestProject(string gradleRoot, string? projectFile, IReadOnlyList<KotlinTarget> targets)
        { GradleRoot = gradleRoot; ProjectFile = projectFile; this.targets = targets; }

        public string GradleRoot { get; }
        public string? ProjectFile { get; }
        /// <summary>True when the roots come from an imported Gradle model, false for the convention fallback.</summary>
        public bool Imported { get; private set; }

        public static JvmTestProject Load(KotlinProjectFile project)
        {
            var result = new JvmTestProject(project.GradleRoot, project.FilePath, KotlinTarget.All(project));
            foreach (var module in project.Items("Module", "GradleImport"))
            {
                var path = (string?)module.Attribute("Include") ?? "";
                var directory = (string?)module.Element("Path") ?? "";
                if (path.Length != 0 && directory.Length != 0) result.modules[path] = Path.GetFullPath(directory);
            }
            foreach (var root in project.Items("SourceRoot", "GradleImport"))
            {
                var directory = (string?)root.Attribute("Include") ?? "";
                var module = (string?)root.Element("Module") ?? "";
                var set = (string?)root.Element("SourceSet") ?? "";
                if (directory.Length == 0 || module.Length == 0 || set.Length == 0 || (string?)root.Element("Kind") == "Resources") continue;
                result.roots.Add((Path.GetFullPath(directory).TrimEnd('\\', '/'), module, set));
            }
            foreach (var set in project.Items("KotlinSourceSet", "GradleImport"))
            {
                var name = (string?)set.Attribute("Include") ?? "";
                var module = (string?)set.Element("Module") ?? "";
                result.sourceSetTargets[module + "\t" + name] = ((string?)set.Element("Targets") ?? "").Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            }
            result.Imported = result.roots.Count != 0;
            if (!result.Imported) result.AddConventionRoots();
            return result;
        }

        /// <summary>A Gradle build without a <c>.kotlinproj</c>: convention roots of the root project only.</summary>
        public static JvmTestProject ForGradleRoot(string gradleRoot)
        {
            var result = new JvmTestProject(Path.GetFullPath(gradleRoot), null, Array.Empty<KotlinTarget>());
            result.AddConventionRoots();
            return result;
        }

        private void AddConventionRoots()
        {
            if (modules.Count == 0) modules[":"] = GradleRoot;
            foreach (var module in modules)
            {
                var src = Path.Combine(module.Value, "src");
                if (!Directory.Exists(src)) continue;
                foreach (var set in Directory.GetDirectories(src))
                    foreach (var language in new[] { "kotlin", "java" })
                    {
                        var directory = Path.Combine(set, language);
                        if (Directory.Exists(directory)) roots.Add((directory, module.Key, Path.GetFileName(set)));
                    }
            }
        }

        /// <summary>Test source sets: <c>test</c>, Multiplatform <c>&lt;target&gt;Test</c>, and test suites such as <c>integrationTest</c>; never <c>testFixtures</c>.</summary>
        public static bool IsTestSourceSet(string name) =>
            name == "test" || (name.EndsWith("Test", StringComparison.Ordinal) && name.Length > 4) ||
            (name.StartsWith("test", StringComparison.Ordinal) && name.Length > 4 && char.IsUpper(name[4]) && !name.StartsWith("testFixtures", StringComparison.Ordinal));

        /// <summary>Existing source folders of test source sets.</summary>
        public IReadOnlyList<string> TestRoots() => roots.Where(r => IsTestSourceSet(r.SourceSet) && Directory.Exists(r.Directory))
            .Select(r => r.Directory).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(d => d, StringComparer.OrdinalIgnoreCase).ToList();

        /// <summary>Tests and test classes of every Kotlin and Java file under the test roots.</summary>
        public IReadOnlyList<JvmTest> Discover(Action<string>? warn = null)
        {
            var tests = new List<JvmTest>();
            foreach (var root in TestRoots())
                foreach (var file in EnumerateSources(root))
                {
                    string text;
                    try { text = File.ReadAllText(file); }
                    catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { warn?.Invoke("Cannot read " + file + ": " + e.Message); continue; }
                    if (text.IndexOf("Test", StringComparison.Ordinal) < 0 && text.IndexOf("Spec", StringComparison.Ordinal) < 0) continue;
                    tests.AddRange(JvmTestScanner.Scan(file, text));
                }
            return tests;
        }

        private static IEnumerable<string> EnumerateSources(string root)
        {
            var pending = new Stack<string>();
            pending.Push(root);
            while (pending.Count != 0)
            {
                var directory = pending.Pop();
                string[] files, directories;
                try { files = Directory.GetFiles(directory); directories = Directory.GetDirectories(directory); }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { continue; }
                foreach (var file in files.OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                    if (JvmTestScanner.IsSupportedFile(file)) yield return file;
                foreach (var child in directories.OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase))
                {
                    var name = Path.GetFileName(child);
                    if (name == "build" || name.StartsWith(".", StringComparison.Ordinal)) continue;
                    pending.Push(child);
                }
            }
        }

        /// <summary>Module path and source set of a source file, from the innermost source root that contains it.</summary>
        public (string Module, string SourceSet)? Locate(string file)
        {
            var full = Path.GetFullPath(file);
            var best = roots.Where(r => full.StartsWith(r.Directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(r => r.Directory.Length).Select(r => ((string, string)?)(r.Module, r.SourceSet)).FirstOrDefault();
            if (best != null) return best;
            var set = KotlinSourceSets.SourceSetOf(full);
            if (set == null) return null;
            var module = modules.Where(m => full.StartsWith(m.Value.TrimEnd('\\', '/') + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(m => m.Value.Length).Select(m => m.Key).FirstOrDefault() ?? ":";
            return (module, set);
        }

        /// <summary>
        /// Gradle test tasks that run the tests of <paramref name="file"/>. A JVM module's <c>test</c> source set runs with
        /// <c>&lt;module&gt;:test</c> and a suite with its own task; a Multiplatform source set runs with the test task of
        /// every target that compiles it (<c>commonTest</c>: all targets, <c>jvmTest</c>: <c>jvmTest</c>).
        /// </summary>
        public IReadOnlyList<JvmTestTask> TasksFor(string file)
        {
            var located = Locate(file);
            if (located == null) return Array.Empty<JvmTestTask>();
            var (module, set) = located.Value;
            var moduleTargets = targets.Where(t => t.Module == module).ToList();
            if (moduleTargets.Count != 0)
            {
                IEnumerable<KotlinTarget> owners;
                if (sourceSetTargets.TryGetValue(module + "\t" + set, out var names) && names.Length != 0)
                    owners = moduleTargets.Where(t => names.Contains(t.Name));
                else
                {
                    // Without imported source-set owners: <target>Test belongs to that target, common*/shared sets to all.
                    var name = KotlinSourceSets.TargetName(set);
                    var own = moduleTargets.Where(t => t.Name == name).ToList();
                    owners = own.Count != 0 ? own : moduleTargets;
                }
                return owners.SelectMany(t => t.TestTasks.Select(task => new JvmTestTask(task, t.IsJvm)))
                    .GroupBy(t => t.Path).Select(g => g.First()).ToList();
            }
            if (!IsTestSourceSet(set)) return Array.Empty<JvmTestTask>();
            return new[] { new JvmTestTask(KotlinTarget.Qualify(module, set), jvm: true) };
        }

        private static readonly Regex Frame = new Regex(@"^(\s*at\s+)(?:[^\s/()]*/)*((?:[\p{L}_$][\p{L}\p{Nd}_$]*\.)*[\p{L}_$][\p{L}\p{Nd}_$]*)\.([^\s(]+)\(([^():]+\.(?:kt|java|kts)):(\d+)\)\s*$", RegexOptions.CultureInvariant);

        /// <summary>
        /// A JVM stack trace in Visual Studio's clickable form: frames whose source is in this project become
        /// <c>at pkg.Class.method() in C:\…\File.kt:line 12</c> (the JDK 9+ class loader or module prefix such as <c>app//</c>
        /// is dropped); other frames stay as they are.
        /// </summary>
        public string ToVisualStudioStackTrace(string stackTrace)
        {
            if (string.IsNullOrEmpty(stackTrace)) return "";
            var lines = stackTrace.Replace("\r\n", "\n").Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                var match = Frame.Match(lines[i]);
                if (!match.Success) continue;
                var source = ResolveSource(match.Groups[2].Value, match.Groups[4].Value);
                if (source != null) lines[i] = match.Groups[1].Value + match.Groups[2].Value + "." + match.Groups[3].Value + "() in " + source + ":line " + match.Groups[5].Value;
            }
            return string.Join(Environment.NewLine, lines);
        }

        /// <summary>The first frame of a stack trace whose source is in this project (where a failure happened in the user's code).</summary>
        public (string Path, int Line)? FirstSourceFrame(string stackTrace)
        {
            foreach (var line in (stackTrace ?? "").Replace("\r\n", "\n").Split('\n'))
            {
                var match = Frame.Match(line);
                if (!match.Success) continue;
                var source = ResolveSource(match.Groups[2].Value, match.Groups[4].Value);
                if (source != null) return (source, int.Parse(match.Groups[5].Value, System.Globalization.CultureInfo.InvariantCulture));
            }
            return null;
        }

        /// <summary>The source file of a frame: <c>pkg/File.kt</c> under any source root (Kotlin files may sit outside their package folder, so the package folder is tried first, then the root).</summary>
        public string? ResolveSource(string className, string fileName)
        {
            var dot = className.LastIndexOf('.');
            var packagePath = dot < 0 ? "" : className.Substring(0, dot).Replace('.', Path.DirectorySeparatorChar);
            foreach (var root in roots.Select(r => r.Directory).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var candidate = Path.Combine(root, packagePath, fileName);
                if (File.Exists(candidate)) return candidate;
                candidate = Path.Combine(root, fileName);
                if (File.Exists(candidate)) return candidate;
            }
            return null;
        }
    }
}