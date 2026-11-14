using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Vistudio.Core.CodeLens;

namespace Vistudio.Core.Testing
{
    /// <summary>
    /// Finds tests in Kotlin and Java sources without a compiler: functions annotated as JUnit 5, JUnit 4,
    /// kotlin.test or TestNG tests (and the classes holding them, including JUnit 5 <c>@Nested</c> classes), and
    /// Kotest specs with their top-level <c>test("…")</c>, <c>should("…")</c> and <c>"…" { }</c> tests. It reuses
    /// <see cref="CodeDeclarationScanner"/>, so comments, strings and local declarations are skipped the same way.
    /// </summary>
    public static class JvmTestScanner
    {
        private static readonly HashSet<string> TestAnnotations = new HashSet<string>(StringComparer.Ordinal)
        { "Test", "ParameterizedTest", "RepeatedTest", "TestFactory", "TestTemplate" };

        private static readonly HashSet<string> IgnoreAnnotations = new HashSet<string>(StringComparer.Ordinal)
        { "Disabled", "Ignore", "Ignored" };

        private static readonly HashSet<string> KotestSpecs = new HashSet<string>(StringComparer.Ordinal)
        {
            "FunSpec", "StringSpec", "ShouldSpec", "DescribeSpec", "BehaviorSpec", "WordSpec", "FreeSpec",
            "FeatureSpec", "ExpectSpec", "AnnotationSpec",
        };

        private static readonly Regex Annotation = new Regex(@"@\s*(?:(?:field|get|set|param|property|receiver|file|delegate|setparam)\s*:\s*)?([\p{L}_][\p{L}\p{Nd}_]*(?:\s*\.\s*[\p{L}_][\p{L}\p{Nd}_]*)*)", RegexOptions.CultureInvariant);
        private static readonly Regex DisplayNameArgument = new Regex(@"@\s*DisplayName\s*\(\s*(?:value\s*=\s*)?""((?:[^""\\]|\\.)*)""", RegexOptions.CultureInvariant);
        private static readonly Regex Import = new Regex(@"^\s*import\s+([\p{L}_][\p{L}\p{Nd}_.*]*)", RegexOptions.Multiline | RegexOptions.CultureInvariant);
        private static readonly Regex Supertype = new Regex(@"\G\s*(?:<[^>{]*>)?\s*(?:(?:public|private|internal|protected)\s+)?(?:constructor\s*)?(?:\([^)]*\))?\s*:\s*([\p{L}_][\p{L}\p{Nd}_.]*)", RegexOptions.CultureInvariant);
        private static readonly Regex KotestCall = new Regex(@"(?<![\p{L}\p{Nd}_.])(x?)(test|should)\s*\(\s*""((?:[^""\\$]|\\.)*)""", RegexOptions.CultureInvariant);
        private static readonly Regex KotestString = new Regex(@"^[ \t]*(!?)""((?:[^""\\$]|\\.)*)""\s*(?:\.config\s*\([^)]*\)\s*)?\{", RegexOptions.Multiline | RegexOptions.CultureInvariant);
        private static readonly Regex KotestContainer = new Regex(@"(?<![\p{L}\p{Nd}_.])(context|describe|given|feature|Given|Feature|Context|Describe|When|`[^`]*`|""[^""]*""\s*-\s*\{)\s*\(", RegexOptions.CultureInvariant);

        public static bool IsSupportedFile(string path) => CodeDeclarationScanner.IsSupportedFile(path);

        /// <summary>Test classes (with <see cref="JvmTest.IsClass"/>) and tests of one source, in source order.</summary>
        public static IReadOnlyList<JvmTest> Scan(string path, string text) => Scan(path, text, CodeDeclarationScanner.Scan(path, text)).Select(t => t.Test).ToList();

        /// <summary>
        /// The tests Test Explorer lists: test functions, plus Kotest specs whose tests could not be listed (they run
        /// as a whole). Test classes are folders in the tree, not tests.
        /// </summary>
        public static IReadOnlyList<JvmTest> TestCases(IReadOnlyList<JvmTest> scanned) =>
            scanned.Where(t => !t.IsClass || (t.Framework == JvmTestFramework.Kotest && !scanned.Any(m => !m.IsClass && m.ClassName == t.ClassName))).ToList();

        /// <summary>
        /// The declarations of a source with <see cref="CodeDeclarationTraits.Test"/> added to test classes and test
        /// functions (for the editor's Run | Debug lenses). Other declarations are returned unchanged.
        /// </summary>
        public static IReadOnlyList<CodeDeclaration> MarkTests(string path, string text, IReadOnlyList<CodeDeclaration> declarations)
        {
            var tests = new HashSet<CodeDeclaration>(Scan(path, text, declarations).Where(t => t.Declaration != null).Select(t => t.Declaration!));
            if (tests.Count == 0) return declarations;
            return declarations.Select(d => !tests.Contains(d) ? d : new CodeDeclaration(d.Name, d.Kind, d.Container, d.StartOffset, d.NameOffset, d.NameLength,
                d.NameLine, d.NameColumn, d.CanBeImplemented, d.IsMain, d.Traits | CodeDeclarationTraits.Test)).ToList();
        }

        /// <summary>The binary class name of a declaration: package, enclosing types joined with <c>$</c>, then the type itself.</summary>
        public static string ClassNameOf(string package, CodeDeclaration declaration)
        {
            var chain = declaration.Container == null ? new List<string>() : declaration.Container.Split('.').ToList();
            if (declaration.IsType) chain.Add(declaration.Name);
            var name = string.Join("$", chain);
            return package.Length == 0 ? name : package + "." + name;
        }

        private readonly struct Found
        {
            public Found(JvmTest test, CodeDeclaration? declaration) { Test = test; Declaration = declaration; }
            public JvmTest Test { get; }
            public CodeDeclaration? Declaration { get; }
        }

        private static List<Found> Scan(string path, string text, IReadOnlyList<CodeDeclaration> declarations)
        {
            var result = new List<Found>();
            var java = path.EndsWith(".java", StringComparison.OrdinalIgnoreCase);
            var package = CodeDeclarationScanner.PackageOf(path, text);
            var fileFramework = FrameworkFromImports(text);
            var lines = LineStarts(text);
            // Test functions and the classes that hold them; JUnit 5 @Nested classes count as test classes too.
            var testClasses = new Dictionary<string, (CodeDeclaration Declaration, JvmTestFramework Framework)>(StringComparer.Ordinal);
            var functions = new List<Found>();
            var kotestSpecs = new List<(CodeDeclaration Declaration, int Index)>();
            for (var i = 0; i < declarations.Count; i++)
            {
                var declaration = declarations[i];
                var header = Header(text, declaration);
                var annotations = Annotations(header);
                if (declaration.IsType)
                {
                    if (!java && declaration.Kind == CodeDeclarationKind.Class && IsKotestSpec(text, declaration)) kotestSpecs.Add((declaration, i));
                    else if (annotations.Contains("Nested")) testClasses[ClassNameOf(package, declaration)] = (declaration, JvmTestFramework.JUnit5);
                    continue;
                }
                if (declaration.Kind != CodeDeclarationKind.Function || declaration.Container == null) continue;
                var testAnnotation = annotations.FirstOrDefault(a => TestAnnotations.Contains(Simple(a)));
                if (testAnnotation == null) continue;
                var className = ClassNameOf(package, declaration);
                var framework = FrameworkOf(testAnnotation, fileFramework);
                var display = DisplayNameArgument.Match(header) is var m && m.Success ? Regex.Unescape(m.Groups[1].Value) : declaration.Name;
                var ignored = annotations.Any(a => IgnoreAnnotations.Contains(Simple(a)));
                functions.Add(new Found(new JvmTest(path, declaration.NameLine + 1, className, declaration.Name, display, framework, ignored), declaration));
                if (!testClasses.ContainsKey(className)) testClasses[className] = (FindType(declarations, declaration), framework);
            }
            // Outer classes of nested test classes are test classes as well (running them runs the nested tests).
            foreach (var name in testClasses.Keys.ToList())
                for (var dollar = name.LastIndexOf('$'); dollar > 0; dollar = name.LastIndexOf('$', dollar - 1))
                {
                    var outer = name.Substring(0, dollar);
                    if (testClasses.ContainsKey(outer)) continue;
                    var type = declarations.FirstOrDefault(d => d.IsType && ClassNameOf(package, d) == outer);
                    if (type != null) testClasses[outer] = (type, testClasses[name].Framework);
                }
            foreach (var entry in testClasses)
            {
                var declaration = entry.Value.Declaration;
                if (declaration == null || !declaration.IsType) continue;
                var ignored = Annotations(Header(text, declaration)).Any(a => IgnoreAnnotations.Contains(Simple(a)));
                result.Add(new Found(new JvmTest(path, declaration.NameLine + 1, entry.Key, null, declaration.Name, entry.Value.Framework, ignored), declaration));
            }
            result.AddRange(functions);
            foreach (var (spec, index) in kotestSpecs)
            {
                var className = ClassNameOf(package, spec);
                result.Add(new Found(new JvmTest(path, spec.NameLine + 1, className, null, spec.Name, JvmTestFramework.Kotest, false), spec));
                var end = text.Length;
                for (var j = index + 1; j < declarations.Count; j++)
                    if (declarations[j].IsType && declarations[j].Container == spec.Container) { end = declarations[j].StartOffset; break; }
                foreach (var test in KotestTests(path, text, lines, spec.EndOffset, end, className)) result.Add(new Found(test, null));
            }
            result.Sort((a, b) => a.Test.Line != b.Test.Line ? a.Test.Line.CompareTo(b.Test.Line) : (a.Test.IsClass ? 0 : 1).CompareTo(b.Test.IsClass ? 0 : 1));
            return result;
        }

        /// <summary>The enclosing type declaration of a member (the last type before it whose qualified name is the member's container).</summary>
        private static CodeDeclaration FindType(IReadOnlyList<CodeDeclaration> declarations, CodeDeclaration member)
        {
            CodeDeclaration? found = null;
            foreach (var declaration in declarations)
            {
                if (declaration.StartOffset > member.StartOffset) break;
                if (declaration.IsType && declaration.QualifiedName == member.Container) found = declaration;
            }
            return found ?? member;
        }

        /// <summary>Annotations and modifiers before the name, without comments.</summary>
        private static string Header(string text, CodeDeclaration declaration)
        {
            var start = Math.Max(0, Math.Min(declaration.StartOffset, text.Length));
            var end = Math.Max(start, Math.Min(declaration.NameOffset, text.Length));
            return StripComments(text.Substring(start, end - start));
        }

        private static List<string> Annotations(string header)
        {
            var withoutStrings = Regex.Replace(header, @"""(?:[^""\\]|\\.)*""", "\"\"");
            return Annotation.Matches(withoutStrings).Cast<Match>().Select(m => Regex.Replace(m.Groups[1].Value, @"\s+", "")).ToList();
        }

        private static string Simple(string annotation) => annotation.Substring(annotation.LastIndexOf('.') + 1);

        private static JvmTestFramework FrameworkOf(string annotation, JvmTestFramework? fileFramework)
        {
            if (annotation.StartsWith("org.junit.jupiter.", StringComparison.Ordinal)) return JvmTestFramework.JUnit5;
            if (annotation.StartsWith("org.junit.", StringComparison.Ordinal)) return JvmTestFramework.JUnit4;
            if (annotation.StartsWith("kotlin.test.", StringComparison.Ordinal)) return JvmTestFramework.KotlinTest;
            if (annotation.StartsWith("org.testng.", StringComparison.Ordinal)) return JvmTestFramework.TestNG;
            if (annotation.StartsWith("io.kotest.", StringComparison.Ordinal)) return JvmTestFramework.Kotest;
            if (Simple(annotation) != "Test") return JvmTestFramework.JUnit5; // ParameterizedTest, RepeatedTest, ...
            return fileFramework ?? JvmTestFramework.JUnit5;
        }

        /// <summary>The framework the file's imports select for a plain <c>@Test</c>; null when the imports do not say.</summary>
        internal static JvmTestFramework? FrameworkFromImports(string text)
        {
            JvmTestFramework? framework = null;
            foreach (Match import in Import.Matches(text))
            {
                var name = import.Groups[1].Value;
                if (name.StartsWith("org.junit.jupiter.", StringComparison.Ordinal)) return JvmTestFramework.JUnit5;
                if (name == "org.junit.Test" || name == "org.junit.*") framework = JvmTestFramework.JUnit4;
                else if ((name == "kotlin.test.Test" || name == "kotlin.test.*") && framework == null) framework = JvmTestFramework.KotlinTest;
                else if (name.StartsWith("org.testng.", StringComparison.Ordinal) && framework == null) framework = JvmTestFramework.TestNG;
                else if (name.StartsWith("io.kotest.core.spec.style.AnnotationSpec", StringComparison.Ordinal)) framework = JvmTestFramework.Kotest;
            }
            return framework;
        }

        private static bool IsKotestSpec(string text, CodeDeclaration declaration)
        {
            var match = Supertype.Match(StripComments(text.Substring(0, Math.Min(text.Length, declaration.EndOffset + 400))), declaration.EndOffset);
            return match.Success && KotestSpecs.Contains(Simple(match.Groups[1].Value));
        }

        /// <summary>
        /// Top-level tests of a Kotest spec between <paramref name="start"/> and <paramref name="end"/>. Specs with
        /// nested containers (context, describe, given, ...) list none: their tests run with the spec.
        /// </summary>
        private static IEnumerable<JvmTest> KotestTests(string path, string text, int[] lines, int start, int end, string className)
        {
            var body = StripComments(text.Substring(start, end - start));
            if (KotestContainer.IsMatch(body)) yield break;
            var found = new List<(int Offset, string Name, bool Ignored)>();
            foreach (Match match in KotestCall.Matches(body)) found.Add((match.Index, Regex.Unescape(match.Groups[3].Value), match.Groups[1].Value == "x"));
            foreach (Match match in KotestString.Matches(body)) found.Add((match.Index + match.Value.IndexOf('"'), Regex.Unescape(match.Groups[2].Value), match.Groups[1].Value == "!"));
            foreach (var (offset, name, ignored) in found.OrderBy(f => f.Offset))
            {
                if (name.Length == 0) continue;
                yield return new JvmTest(path, LineOf(lines, start + offset) + 1, className, name, name, JvmTestFramework.Kotest, ignored);
            }
        }

        /// <summary>Replaces comments with spaces (offsets and line breaks are kept), leaving strings intact.</summary>
        internal static string StripComments(string text)
        {
            var result = new StringBuilder(text);
            for (var i = 0; i < text.Length; i++)
            {
                var c = text[i];
                if (c == '"')
                {
                    var triple = i + 2 < text.Length && text[i + 1] == '"' && text[i + 2] == '"';
                    if (triple)
                    {
                        var close = text.IndexOf("\"\"\"", i + 3, StringComparison.Ordinal);
                        i = close < 0 ? text.Length : close + 2;
                        continue;
                    }
                    for (i++; i < text.Length && text[i] != '"' && text[i] != '\n'; i++) if (text[i] == '\\') i++;
                    continue;
                }
                if (c == '\'' )
                {
                    for (i++; i < text.Length && text[i] != '\'' && text[i] != '\n'; i++) if (text[i] == '\\') i++;
                    continue;
                }
                if (c == '/' && i + 1 < text.Length && text[i + 1] == '/')
                {
                    for (; i < text.Length && text[i] != '\n'; i++) result[i] = ' ';
                    continue;
                }
                if (c == '/' && i + 1 < text.Length && text[i + 1] == '*')
                {
                    var depth = 0;
                    for (; i < text.Length; i++)
                    {
                        if (i + 1 < text.Length && text[i] == '/' && text[i + 1] == '*') { depth++; result[i] = ' '; result[i + 1] = ' '; i++; continue; }
                        if (i + 1 < text.Length && text[i] == '*' && text[i + 1] == '/') { depth--; result[i] = ' '; result[i + 1] = ' '; i++; if (depth == 0) break; continue; }
                        if (text[i] != '\n') result[i] = ' ';
                    }
                }
            }
            return result.ToString();
        }

        private static int[] LineStarts(string text)
        {
            var starts = new List<int> { 0 };
            for (var i = 0; i < text.Length; i++) if (text[i] == '\n') starts.Add(i + 1);
            return starts.ToArray();
        }

        private static int LineOf(int[] starts, int offset)
        {
            var index = Array.BinarySearch(starts, offset);
            return index >= 0 ? index : ~index - 1;
        }
    }
}