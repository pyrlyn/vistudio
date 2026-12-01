using System;

namespace Vistudio.Core.Testing
{
    /// <summary>Test framework recognized from a test's annotations, imports or spec supertype.</summary>
    public enum JvmTestFramework { JUnit5, JUnit4, KotlinTest, Kotest, TestNG }

    /// <summary>
    /// A test class or test function found in a Kotlin or Java source. <see cref="ClassName"/> is the JVM binary name
    /// Gradle reports (<c>pkg.Outer$Inner</c>), so <see cref="Filter"/> is also a Gradle test filter.
    /// </summary>
    public sealed class JvmTest
    {
        public JvmTest(string path, int line, string className, string? method, string displayName, JvmTestFramework framework, bool ignored)
        {
            Path = path; Line = line; ClassName = className; Method = method; DisplayName = displayName; Framework = framework; Ignored = ignored;
        }

        /// <summary>Full path of the source file.</summary>
        public string Path { get; }
        /// <summary>1-based line of the test's name.</summary>
        public int Line { get; }
        /// <summary>Binary class name: <c>pkg.Outer$Inner</c>.</summary>
        public string ClassName { get; }
        /// <summary>Test function (or Kotest test) name; null for a test class or Kotest spec run as a whole.</summary>
        public string? Method { get; }
        public string DisplayName { get; }
        public JvmTestFramework Framework { get; }
        /// <summary><c>@Disabled</c>, <c>@Ignore</c> or a Kotest <c>x</c>-prefixed test: listed, reported as skipped by the framework.</summary>
        public bool Ignored { get; }
        public bool IsClass => Method == null;

        /// <summary>Gradle filter: <c>pkg.Outer$Inner.method</c>, or the class name for a class.</summary>
        public string Filter => Method == null ? ClassName : ClassName + "." + Method;

        /// <summary>The class name with nested classes written with dots, as people read it: <c>pkg.Outer.Inner</c>.</summary>
        public string ReadableClassName => ClassName.Replace('$', '.');

        /// <summary>Name for Test Explorer's namespace/class/test tree: <c>pkg.Outer.Inner.method</c>.</summary>
        public string FullyQualifiedName => Method == null ? ReadableClassName : ReadableClassName + "." + Method;

        public override string ToString() => Framework + " " + Filter + " @" + Line;

        /// <summary>
        /// The method part of a test name as Gradle reports it: JUnit 5 adds a parameter list (<c>adds()</c>,
        /// <c>parse(String)</c>), Kotlin/JS and Native may add a target suffix (<c>adds[js, node]</c>).
        /// </summary>
        public static string NormalizeMethodName(string name)
        {
            name = (name ?? "").Trim();
            var suffix = TargetSuffix(name);
            if (suffix != null) name = name.Substring(0, name.Length - suffix.Length - 2);
            if (name.Length > 1 && name[name.Length - 1] == ')')
            {
                var open = name.IndexOf('(');
                if (open > 0) name = name.Substring(0, open);
            }
            return name.Trim();
        }

        /// <summary>The Kotlin/JS or Native target suffix of a reported name (<c>js, node</c> in <c>adds[js, node]</c>), or null.</summary>
        public static string? TargetSuffix(string name)
        {
            name = (name ?? "").Trim();
            if (name.Length < 3 || name[name.Length - 1] != ']') return null;
            var open = name.LastIndexOf('[');
            // A suffix follows the name directly; "[1] a, b" (a parameterized invocation) starts with its bracket.
            return open > 0 && !char.IsWhiteSpace(name[open - 1]) && name[open - 1] != ']' ? name.Substring(open + 1, name.Length - open - 2) : null;
        }
    }
}