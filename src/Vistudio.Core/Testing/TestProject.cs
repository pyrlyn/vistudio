using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Vistudio.Core.Languages;
using Vistudio.Core.Projects;

namespace Vistudio.Core.Testing
{
    /// <summary>
    /// A project whose tests run: a language project file (<c>.zigproj</c>, <c>.rustproj</c>, <c>.dartproj</c>,
    /// <c>.cproj</c>, <c>.cppproj</c>), a <c>.kotlinproj</c>, or a folder recognized by its build files (build.zig,
    /// Cargo.toml, pubspec.yaml, build.gradle(.kts), CMakeLists.txt or a Makefile) when no project file exists.
    /// </summary>
    public sealed class TestProject
    {
        private static readonly string[] SkippedFolders =
        {
            ".git", ".vs", ".idea", ".vscode", ".zig-cache", "zig-cache", "zig-out", "target", ".dart_tool", "node_modules", ".gradle",
            "build", "out", "bin", "obj", ".cxx", ".kotlin",
        };

        private TestProject(string language, string directory, string name, string? projectFile)
        {
            Language = language;
            Directory = Path.GetFullPath(directory).TrimEnd('\\', '/');
            Name = name;
            ProjectFile = projectFile;
        }

        public string Language { get; }
        public string Directory { get; }
        public string Name { get; }
        /// <summary>The project file (the Test Explorer container); null for a folder found by its build files.</summary>
        public string? ProjectFile { get; }
        public LanguageProjectFile? LanguageProject { get; private set; }
        public KotlinProjectFile? KotlinProject { get; private set; }

        /// <summary>Kotlin: the folder with the Gradle wrapper or settings script (the project folder otherwise).</summary>
        public string GradleRoot => KotlinProject?.GradleRoot ?? FindGradleRoot(Directory);

        /// <summary>The project file extensions the test adapter accepts.</summary>
        public static IReadOnlyList<string> ProjectExtensions { get; } = new[] { ".zigproj", ".rustproj", ".dartproj", ".kotlinproj", ".cproj", ".cppproj" };

        public static TestProject Load(string projectFile)
        {
            projectFile = Path.GetFullPath(projectFile);
            if (string.Equals(Path.GetExtension(projectFile), ".kotlinproj", StringComparison.OrdinalIgnoreCase))
            {
                var kotlin = KotlinProjectFile.Load(projectFile);
                var name = kotlin.Name.Length != 0 ? kotlin.Name : Path.GetFileName(kotlin.DirectoryPath);
                return new TestProject(TestLanguages.Kotlin, kotlin.DirectoryPath, name, projectFile) { KotlinProject = kotlin };
            }
            var file = LanguageProjectFile.Load(projectFile);
            var language = file.Language.Id;
            if (!TestLanguages.All.Contains(language)) throw new InvalidDataException(file.Language.DisplayName + " projects have no test support.");
            return new TestProject(language, file.DirectoryPath, file.Name, projectFile) { LanguageProject = file };
        }

        /// <summary>A project rooted at <paramref name="directory"/> without a project file (Open Folder, tests).</summary>
        public static TestProject ForDirectory(string language, string directory, string? name = null) =>
            new TestProject(language, directory, name ?? Path.GetFileName(Path.GetFullPath(directory).TrimEnd('\\', '/')), null);

        /// <summary>
        /// The project of a source file: the nearest folder upward with a project file of the file's language, else
        /// the nearest folder with the language's build files. Null for files of other languages or outside any project.
        /// </summary>
        public static TestProject? ForFile(string sourceFile)
        {
            var language = TestLanguages.ForFile(sourceFile);
            if (language == null) return null;
            var directory = Path.GetDirectoryName(Path.GetFullPath(sourceFile));
            string? marker = null;
            for (var folder = directory; folder != null; folder = Path.GetDirectoryName(folder))
            {
                foreach (var project in ProjectFilesIn(folder))
                {
                    var ext = Path.GetExtension(project).ToLowerInvariant();
                    if (ext == ".kotlinproj" ? language == TestLanguages.Kotlin : LanguageCatalog.ForProjectFile(project)?.Id == language || (language == TestLanguages.C && ext == ".cppproj") || (language == TestLanguages.Cpp && ext == ".cproj"))
                    {
                        try { return Load(project); }
                        catch (Exception e) when (e is IOException || e is InvalidDataException || e is System.Xml.XmlException || e is UnauthorizedAccessException) { }
                    }
                }
                if (marker == null && HasMarker(language, folder)) marker = folder;
                // Kotlin: the build root (settings script) wins over a module's build script.
                if (language == TestLanguages.Kotlin && (File.Exists(Path.Combine(folder, "settings.gradle.kts")) || File.Exists(Path.Combine(folder, "settings.gradle")))) marker = folder;
            }
            return marker == null ? null : ForDirectory(language, marker);
        }

        private static IEnumerable<string> ProjectFilesIn(string folder)
        {
            try { return ProjectExtensions.SelectMany(e => System.IO.Directory.EnumerateFiles(folder, "*" + e)).ToList(); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { return Array.Empty<string>(); }
        }

        private static bool HasMarker(string language, string folder)
        {
            bool Has(string name) => File.Exists(Path.Combine(folder, name));
            return language switch
            {
                TestLanguages.Zig => Has("build.zig"),
                TestLanguages.Rust => Has("Cargo.toml"),
                TestLanguages.Dart => Has("pubspec.yaml"),
                TestLanguages.Kotlin => Has("build.gradle.kts") || Has("build.gradle"),
                _ => Has("CMakeLists.txt") || Has("Makefile") || Has("meson.build"),
            };
        }

        internal static string FindGradleRoot(string directory)
        {
            string? root = null;
            for (var folder = Path.GetFullPath(directory); folder != null; folder = Path.GetDirectoryName(folder))
            {
                if (File.Exists(Path.Combine(folder, "gradlew.bat")) || File.Exists(Path.Combine(folder, "settings.gradle.kts")) || File.Exists(Path.Combine(folder, "settings.gradle")))
                    root = folder;
                if (root != null && File.Exists(Path.Combine(folder, "gradlew.bat"))) break;
            }
            return root ?? Path.GetFullPath(directory);
        }

        /// <summary>The source files that may hold tests, by the language's conventions; build output folders are skipped.</summary>
        public IReadOnlyList<string> CandidateFiles()
        {
            var files = new List<string>();
            switch (Language)
            {
                case TestLanguages.Zig: Collect(Directory, f => f.EndsWith(".zig", StringComparison.OrdinalIgnoreCase), files); break;
                case TestLanguages.Rust: Collect(Directory, f => f.EndsWith(".rs", StringComparison.OrdinalIgnoreCase), files); break;
                case TestLanguages.Dart:
                    var test = Path.Combine(Directory, "test");
                    if (System.IO.Directory.Exists(test)) Collect(test, f => f.EndsWith("_test.dart", StringComparison.OrdinalIgnoreCase), files, skipBuild: false);
                    break;
                case TestLanguages.Kotlin:
                    Collect(Directory, f => (f.EndsWith(".kt", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".java", StringComparison.OrdinalIgnoreCase)) && IsJvmTestSource(f), files);
                    break;
                default:
                    var extensions = new[] { ".c", ".cpp", ".cc", ".cxx", ".c++" };
                    Collect(Directory, f => extensions.Contains(Path.GetExtension(f).ToLowerInvariant()), files);
                    break;
            }
            return files;
        }

        /// <summary>A Kotlin/Java file under a test source set (<c>src/test</c>, <c>src/jvmTest</c>, <c>src/commonTest</c>, <c>src/integrationTest</c>).</summary>
        public static bool IsJvmTestSource(string file)
        {
            var parts = file.Replace('/', '\\').Split('\\');
            for (var i = 0; i + 1 < parts.Length; i++)
                if (string.Equals(parts[i], "src", StringComparison.OrdinalIgnoreCase) && parts[i + 1].IndexOf("test", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        private void Collect(string folder, Func<string, bool> accept, List<string> files, bool skipBuild = true, int depth = 0)
        {
            if (depth > 12) return;
            try
            {
                foreach (var file in System.IO.Directory.EnumerateFiles(folder))
                    if (accept(file)) files.Add(file);
                foreach (var child in System.IO.Directory.EnumerateDirectories(folder))
                {
                    var name = Path.GetFileName(child);
                    if (name.StartsWith(".", StringComparison.Ordinal) && name != ".") continue;
                    if (skipBuild && (SkippedFolders.Contains(name, StringComparer.OrdinalIgnoreCase) || name.StartsWith("bazel-", StringComparison.OrdinalIgnoreCase) || name.StartsWith("cmake-build-", StringComparison.OrdinalIgnoreCase))) continue;
                    Collect(child, accept, files, skipBuild, depth + 1);
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
        }

        public string Relative(string file)
        {
            var full = Path.GetFullPath(file);
            return full.StartsWith(Directory + "\\", StringComparison.OrdinalIgnoreCase) ? full.Substring(Directory.Length + 1) : full;
        }

        /// <summary>The identity parts a file's location decides (Rust module and target, Kotlin Gradle project, Zig file).</summary>
        public TestFileContext ContextFor(string file)
        {
            var context = new TestFileContext { RelativePath = Relative(file).Replace('\\', '/') };
            if (Language == TestLanguages.Rust) RustContext(file, context);
            else if (Language == TestLanguages.Kotlin) context.Target = GradleProjectPath(file);
            return context;
        }

        /// <summary>The Gradle project path of a source file (<c>:</c> for the root project, <c>:app</c>, <c>:libs:core</c>).</summary>
        public string GradleProjectPath(string file)
        {
            var root = GradleRoot.TrimEnd('\\');
            for (var folder = Path.GetDirectoryName(Path.GetFullPath(file)); folder != null && folder.Length >= root.Length; folder = Path.GetDirectoryName(folder))
            {
                if (File.Exists(Path.Combine(folder, "build.gradle.kts")) || File.Exists(Path.Combine(folder, "build.gradle")))
                {
                    if (string.Equals(folder.TrimEnd('\\'), root, StringComparison.OrdinalIgnoreCase)) return ":";
                    return ":" + folder.Substring(root.Length + 1).Replace('\\', ':');
                }
            }
            return ":";
        }

        // ---------------------------------------------------------------- Rust crates

        /// <summary>The Cargo package of a file: its folder, package name and whether the project root is a workspace.</summary>
        public static (string Folder, string Package)? RustCrate(string file)
        {
            for (var folder = Path.GetDirectoryName(Path.GetFullPath(file)); folder != null; folder = Path.GetDirectoryName(folder))
            {
                var manifest = Path.Combine(folder, "Cargo.toml");
                if (!File.Exists(manifest)) continue;
                string text;
                try { text = File.ReadAllText(manifest); }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { continue; }
                var package = CargoPackageName(text);
                if (package != null) return (folder, package);
            }
            return null;
        }

        /// <summary>The <c>name</c> of the <c>[package]</c> table; null for a virtual workspace manifest.</summary>
        public static string? CargoPackageName(string manifest)
        {
            var inPackage = false;
            foreach (var raw in manifest.Split('\n'))
            {
                var line = raw.Trim();
                if (line.StartsWith("[", StringComparison.Ordinal)) { inPackage = line == "[package]"; continue; }
                if (!inPackage) continue;
                var match = Regex.Match(line, @"^name\s*=\s*[""'](?<name>[^""']+)[""']");
                if (match.Success) return match.Groups["name"].Value;
            }
            return null;
        }

        private static void RustContext(string file, TestFileContext context)
        {
            var crate = RustCrate(file);
            if (crate == null) return;
            var (folder, package) = crate.Value;
            var relative = Path.GetFullPath(file).Substring(folder.Length + 1).Replace('/', '\\');
            var parts = relative.Split('\\');
            var hasLib = File.Exists(Path.Combine(folder, "src", "lib.rs"));
            string target;
            var module = new List<string>();
            if (parts[0] == "src")
            {
                if (parts.Length >= 3 && parts[1] == "bin")
                {
                    target = "bin:" + Path.GetFileNameWithoutExtension(parts[2]);
                    if (parts.Length > 3) { target = "bin:" + parts[2]; module.AddRange(ModuleParts(parts.Skip(3))); }
                }
                else if (parts.Length == 2 && parts[1] == "main.rs") target = "bin:" + package;
                else
                {
                    target = hasLib ? "lib" : "bin:" + package;
                    module.AddRange(ModuleParts(parts.Skip(1)));
                }
            }
            else if (parts[0] == "tests" && parts.Length >= 2)
            {
                target = "test:" + Path.GetFileNameWithoutExtension(parts[1]);
                if (parts.Length > 2)
                {
                    if (!File.Exists(Path.Combine(folder, "tests", parts[1], "main.rs"))) return; // a shared module, not a test target
                    target = "test:" + parts[1];
                    module.AddRange(ModuleParts(parts.Skip(2)));
                }
            }
            else return;
            context.Target = package + "@" + target;
            context.ModulePath = string.Join("::", module);
        }

        private static IEnumerable<string> ModuleParts(IEnumerable<string> parts)
        {
            var list = parts.ToList();
            var last = list[list.Count - 1];
            list[list.Count - 1] = Path.GetFileNameWithoutExtension(last);
            if (list[list.Count - 1] == "mod" || list[list.Count - 1] == "lib" || list[list.Count - 1] == "main") list.RemoveAt(list.Count - 1);
            return list;
        }

        /// <summary>Discovers every test of the project by scanning its candidate files.</summary>
        public IReadOnlyList<TestCaseInfo> Discover(TestFramework framework, Action<string>? warning = null)
        {
            var result = new List<TestCaseInfo>();
            foreach (var file in CandidateFiles())
            {
                string text;
                try { text = File.ReadAllText(file); }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { warning?.Invoke("Cannot read " + file + ": " + e.Message); continue; }
                if ((Language == TestLanguages.C || Language == TestLanguages.Cpp) && !TestSourceScanner.MayContainNativeTests(text)) continue;
                result.AddRange(TestSourceScanner.Scan(Language, file, text, framework, ContextFor(file)));
            }
            return result;
        }

        /// <summary>The tests of one file (CodeLens, Run Tests on a file).</summary>
        public IReadOnlyList<TestCaseInfo> DiscoverFile(string file, string text, TestFramework framework) =>
            TestSourceScanner.Scan(Language, Path.GetFullPath(file), text, framework, ContextFor(file));
    }
}
