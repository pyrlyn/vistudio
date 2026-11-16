using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Vistudio.Core.Dart;

namespace Vistudio.Core.Testing
{
    /// <summary>
    /// Finds test declarations in source text without a compiler or language server: Zig <c>test</c> blocks, Rust
    /// <c>#[test]</c> functions, Dart <c>test()</c> calls, JUnit methods in Kotlin and Java, Check <c>START_TEST</c>,
    /// CMocka <c>cmocka_unit_test</c>, GoogleTest <c>TEST*</c> and Catch2 <c>TEST_CASE</c>/<c>SCENARIO</c>.
    /// </summary>
    public static class TestSourceScanner
    {
        private static readonly RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.Multiline;

        /// <summary>The tests of one file.</summary>
        /// <param name="context">Where the file sits in its project (module path, build target); null scans the text alone.</param>
        public static IReadOnlyList<TestCaseInfo> Scan(string language, string file, string text, TestFramework framework = TestFramework.Unknown, TestFileContext? context = null)
        {
            context ??= new TestFileContext();
            switch (language)
            {
                case TestLanguages.Zig: return Zig(file, text, context);
                case TestLanguages.Rust: return Rust(file, text, context);
                case TestLanguages.Dart: return Dart(file, text);
                case TestLanguages.Kotlin: return Jvm(file, text, context);
                case TestLanguages.C:
                case TestLanguages.Cpp: return Native(language, file, text, framework);
                default: return Array.Empty<TestCaseInfo>();
            }
        }

        // ---------------------------------------------------------------- Zig

        private static readonly Regex ZigTest = new Regex(@"^[ \t]*test\s+(?:(?<quote>"")|(?<id>@""|[A-Za-z_][A-Za-z0-9_]*))", Options);

        private static IReadOnlyList<TestCaseInfo> Zig(string file, string text, TestFileContext context)
        {
            var masked = SourceMask.Mask(text, TestLanguages.Zig);
            var lines = new SourceMask.Lines(text);
            var module = Path.GetFileNameWithoutExtension(file);
            var result = new List<TestCaseInfo>();
            foreach (Match match in ZigTest.Matches(masked))
            {
                string? name;
                if (match.Groups["quote"].Success) name = SourceMask.ReadString(text, match.Groups["quote"].Index);
                else if (match.Groups["id"].Value == "@\"") name = SourceMask.ReadString(text, match.Groups["id"].Index + 1);
                else name = match.Groups["id"].Value;
                if (string.IsNullOrEmpty(name)) continue;
                var brace = masked.IndexOf('{', match.Index + match.Length);
                var semicolon = masked.IndexOf(';', match.Index + match.Length);
                if (brace < 0 || (semicolon >= 0 && semicolon < brace)) continue;
                result.Add(new TestCaseInfo(TestLanguages.Zig, file, lines.LineOf(match.Index + match.Value.Length - match.Value.TrimStart().Length), module, name!, name!, context.RelativePath));
            }
            return result;
        }

        /// <summary>
        /// Splits a Zig test runner name (<c>main.test.add numbers</c>, <c>root.decltest.foo</c>) into the module and the
        /// test name.
        /// </summary>
        public static (string Module, string Name) SplitZigName(string runnerName)
        {
            foreach (var marker in new[] { ".test.", ".decltest." })
            {
                var index = runnerName.IndexOf(marker, StringComparison.Ordinal);
                if (index >= 0) return (runnerName.Substring(0, index), runnerName.Substring(index + marker.Length));
            }
            if (runnerName.StartsWith("test.", StringComparison.Ordinal)) return ("", runnerName.Substring(5));
            if (runnerName.StartsWith("decltest.", StringComparison.Ordinal)) return ("", runnerName.Substring(9));
            return ("", runnerName);
        }

        // ---------------------------------------------------------------- Rust

        private static readonly Regex RustTestAttribute = new Regex(@"#\[\s*(?:(?:[A-Za-z_]\w*::)*test\b(?:\s*\([^\]]*\))?|rstest(?:\s*\([^\]]*\))?|test_case\s*\([^\]]*\))\s*\]", Options);
        private static readonly Regex RustModule = new Regex(@"\bmod\s+(?:r#)?(?<name>[A-Za-z_]\w*)\s*\{", Options);
        private static readonly Regex RustFunction = new Regex(@"\G(?:\s*#\[[^\]]*\])*\s*(?:pub(?:\s*\([^)]*\))?\s+)?(?:(?:async|unsafe|const|extern(?:\s+""[^""]*"")?)\s+)*fn\s+(?:r#)?(?<name>[A-Za-z_]\w*)", RegexOptions.CultureInvariant);

        private static IReadOnlyList<TestCaseInfo> Rust(string file, string text, TestFileContext context)
        {
            var masked = SourceMask.Mask(text, TestLanguages.Rust);
            var lines = new SourceMask.Lines(text);
            // Inline modules: (name, depth of its body, end of its body).
            var modules = new List<(string Name, int Start, int End)>();
            foreach (Match match in RustModule.Matches(masked))
            {
                var open = match.Index + match.Length - 1;
                modules.Add((match.Groups["name"].Value, open, MatchingBrace(masked, open)));
            }
            var result = new List<TestCaseInfo>();
            var seen = new HashSet<int>();
            foreach (Match attribute in RustTestAttribute.Matches(masked))
            {
                var function = RustFunction.Match(masked, attribute.Index + attribute.Length);
                if (!function.Success || !seen.Add(function.Index)) continue;
                var name = function.Groups["name"].Value;
                var path = modules.Where(m => m.Start < attribute.Index && attribute.Index < m.End).OrderBy(m => m.Start).Select(m => m.Name).ToList();
                if (context.ModulePath.Length != 0) path.Insert(0, context.ModulePath);
                var suite = string.Join("::", path);
                var selector = suite.Length == 0 ? name : suite + "::" + name;
                var between = masked.Substring(attribute.Index, function.Groups["name"].Index - attribute.Index);
                var test = new TestCaseInfo(TestLanguages.Rust, file, lines.LineOf(function.Groups["name"].Index), suite, name, selector, context.Target)
                {
                    Ignored = Regex.IsMatch(between, @"#\[\s*ignore\b"),
                    Parameterized = attribute.Value.Contains("rstest") || attribute.Value.Contains("test_case"),
                };
                result.Add(test);
            }
            return result;
        }

        private static int MatchingBrace(string masked, int open)
        {
            var depth = 0;
            for (var i = open; i < masked.Length; i++)
            {
                if (masked[i] == '{') depth++;
                else if (masked[i] == '}' && --depth == 0) return i;
            }
            return masked.Length;
        }

        // ---------------------------------------------------------------- Dart

        private static IReadOnlyList<TestCaseInfo> Dart(string file, string text)
        {
            var lines = new SourceMask.Lines(text);
            var result = new List<TestCaseInfo>();
            foreach (var declaration in DartSourceScanner.Scan(text))
            {
                if (declaration.Kind != DartDeclarationKind.Test || declaration.IsDynamicName) continue;
                var qualified = declaration.QualifiedName;
                var suite = qualified.Length > declaration.Name.Length && qualified.EndsWith(declaration.Name, StringComparison.Ordinal)
                    ? qualified.Substring(0, qualified.Length - declaration.Name.Length).TrimEnd() : "";
                result.Add(new TestCaseInfo(TestLanguages.Dart, file, lines.LineOf(declaration.StartOffset), suite, declaration.Name, qualified, null, qualified));
            }
            return result;
        }

        // ---------------------------------------------------------------- Kotlin and Java (JUnit 5, JUnit 4, kotlin.test)

        private static readonly Regex JvmPackage = new Regex(@"^\s*package\s+(?<name>[A-Za-z_][\w.]*)", Options);
        private static readonly Regex JvmClass = new Regex(@"\b(?:class|object|interface)\s+(?<name>[A-Za-z_]\w*|`[^`\n]+`)", Options);
        private static readonly Regex JvmTestAnnotation = new Regex(@"@(?:org\.junit\.jupiter\.api\.|org\.junit\.|kotlin\.test\.|org\.junit\.jupiter\.params\.)?(?:Test|ParameterizedTest|RepeatedTest|TestFactory|TestTemplate)\b(?:\s*\([^)]*\))?", Options);
        private static readonly Regex JvmMethod = new Regex(
            @"\G(?:\s*@[\w.]+(?:\s*\([^)]*\))?)*\s*(?:(?:public|private|protected|internal|open|override|suspend|final|static|abstract|synchronized)\s+)*" +
            @"(?:fun\s+(?:<[^>]*>\s*)?(?<name>[A-Za-z_]\w*|`[^`\n]+`)\s*\(|(?:[\w<>\[\],.?]+\s+)(?<name>[A-Za-z_]\w*)\s*\()", RegexOptions.CultureInvariant);

        private static IReadOnlyList<TestCaseInfo> Jvm(string file, string text, TestFileContext context)
        {
            var masked = SourceMask.Mask(text, TestLanguages.Kotlin);
            var lines = new SourceMask.Lines(text);
            var package = JvmPackage.Match(masked) is var p && p.Success ? p.Groups["name"].Value : "";
            var classes = new List<(string Name, int Start, int End)>();
            foreach (Match match in JvmClass.Matches(masked))
            {
                // The body is the first '{' after the header (constructor parameters and supertypes in between).
                var open = -1;
                var parens = 0;
                for (var i = match.Index + match.Length; i < masked.Length; i++)
                {
                    var c = masked[i];
                    if (c == '(') parens++;
                    else if (c == ')') parens--;
                    else if (parens == 0 && c == '{') { open = i; break; }
                    else if (parens == 0 && (c == ';' || c == '}' || c == '=')) break;
                    else if (parens == 0 && c == '\n' && NextKeyword(masked, i + 1)) break;
                }
                if (open < 0) continue;
                classes.Add((match.Groups["name"].Value.Trim('`'), open, MatchingBrace(masked, open)));
            }
            var result = new List<TestCaseInfo>();
            var seen = new HashSet<int>();
            foreach (Match annotation in JvmTestAnnotation.Matches(masked))
            {
                var method = JvmMethod.Match(masked, annotation.Index + annotation.Length);
                if (!method.Success || !seen.Add(method.Groups["name"].Index)) continue;
                var name = method.Groups["name"].Value.Trim('`');
                var owners = classes.Where(c => c.Start < annotation.Index && annotation.Index < c.End).OrderBy(c => c.Start).Select(c => c.Name).ToList();
                if (owners.Count == 0) continue; // top-level functions are not JUnit tests
                var binaryClass = (package.Length == 0 ? "" : package + ".") + string.Join("$", owners);
                var readable = (package.Length == 0 ? "" : package + ".") + string.Join(".", owners);
                // Annotations before and after @Test, back to the end of the previous member.
                var boundary = masked.LastIndexOfAny(new[] { '{', '}', ';' }, Math.Max(0, annotation.Index - 1)) + 1;
                var after = masked.Substring(boundary, method.Groups["name"].Index - boundary);
                var test = new TestCaseInfo(TestLanguages.Kotlin, file, lines.LineOf(method.Groups["name"].Index), readable, name, binaryClass + "." + name, context.Target, name)
                {
                    Ignored = Regex.IsMatch(after, @"@(?:\w+\.)*(?:Disabled|Ignore)\b"),
                    Parameterized = annotation.Value.Contains("Parameterized") || annotation.Value.Contains("Repeated") || annotation.Value.Contains("Factory") || annotation.Value.Contains("Template"),
                };
                result.Add(test);
            }
            return result;
        }

        private static bool NextKeyword(string masked, int start)
        {
            var match = Regex.Match(masked.Substring(start, Math.Min(40, masked.Length - start)), @"^\s*(?:fun|val|var|class|object|interface|@|public|private|internal|protected|import)\b");
            return match.Success;
        }

        // ---------------------------------------------------------------- C and C++

        private static readonly Regex GoogleTestMacro = new Regex(@"^[ \t]*(?<macro>TEST|TEST_F|TEST_P|TYPED_TEST|TYPED_TEST_P)\s*\(\s*(?<suite>[A-Za-z_]\w*)\s*,\s*(?<name>[A-Za-z_]\w*)\s*\)", Options);
        private static readonly Regex CatchMacro = new Regex(@"^[ \t]*(?<macro>TEST_CASE|SCENARIO|TEST_CASE_METHOD|TEMPLATE_TEST_CASE|TEMPLATE_PRODUCT_TEST_CASE|TEMPLATE_LIST_TEST_CASE)\s*\(", Options);
        private static readonly Regex CheckMacro = new Regex(@"^[ \t]*START_TEST\s*\(\s*(?<name>[A-Za-z_]\w*)\s*\)", Options);
        private static readonly Regex CMockaMacro = new Regex(@"\bcmocka_unit_test(?:_setup|_teardown|_setup_teardown|_prestate|_prestate_setup_teardown)?\s*\(\s*(?<name>[A-Za-z_]\w*)", Options);
        private static readonly Regex CMockaGroup = new Regex(@"\bcmocka_run_group_tests(?:_name)?\s*\(\s*(?:""(?<label>[^""]*)""\s*,\s*)?(?<array>[A-Za-z_]\w*)", Options);

        private static IReadOnlyList<TestCaseInfo> Native(string language, string file, string text, TestFramework framework)
        {
            var masked = SourceMask.Mask(text, language);
            var lines = new SourceMask.Lines(text);
            var result = new List<TestCaseInfo>();
            var any = framework == TestFramework.Unknown;
            if (any || framework == TestFramework.GoogleTest)
            {
                foreach (Match match in GoogleTestMacro.Matches(masked))
                {
                    var macro = match.Groups["macro"].Value;
                    string suite = match.Groups["suite"].Value, name = match.Groups["name"].Value;
                    var parameterized = macro == "TEST_P" || macro.StartsWith("TYPED_TEST", StringComparison.Ordinal);
                    var selector = macro == "TEST_P" ? "*/" + suite + "." + name + "/*" : macro.StartsWith("TYPED_TEST", StringComparison.Ordinal) ? suite + "/*." + name : suite + "." + name;
                    result.Add(new TestCaseInfo(language, file, lines.LineOf(match.Groups["macro"].Index), suite, name, selector, null, suite + "." + name) { Parameterized = parameterized });
                }
                if (result.Count != 0 || framework == TestFramework.GoogleTest) return result;
            }
            if (any || framework == TestFramework.Catch2)
            {
                foreach (Match match in CatchMacro.Matches(masked))
                {
                    var macro = match.Groups["macro"].Value;
                    var quote = masked.IndexOf('"', match.Index + match.Length);
                    var close = masked.IndexOf(')', match.Index + match.Length);
                    if (quote < 0 || (close >= 0 && close < quote && macro != "TEST_CASE_METHOD")) continue;
                    var name = SourceMask.ReadString(text, quote);
                    if (string.IsNullOrEmpty(name)) continue;
                    if (macro == "SCENARIO") name = "Scenario: " + name;
                    result.Add(new TestCaseInfo(language, file, lines.LineOf(match.Groups["macro"].Index), "", name!, EscapeCatch2(name!))
                    { Parameterized = macro.StartsWith("TEMPLATE", StringComparison.Ordinal) });
                }
                if (result.Count != 0 || framework == TestFramework.Catch2) return result;
            }
            if (any || framework == TestFramework.Check)
            {
                foreach (Match match in CheckMacro.Matches(masked))
                {
                    var name = match.Groups["name"].Value;
                    result.Add(new TestCaseInfo(language, file, lines.LineOf(match.Index + match.Value.Length - match.Value.TrimStart().Length), "", name, name));
                }
                if (result.Count != 0 || framework == TestFramework.Check) return result;
            }
            if (any || framework == TestFramework.CMocka)
            {
                var group = CMockaGroup.Match(masked) is var g && g.Success ? (g.Groups["label"].Success ? text.Substring(g.Groups["label"].Index, g.Groups["label"].Length) : g.Groups["array"].Value) : "";
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (Match match in CMockaMacro.Matches(masked))
                {
                    var name = match.Groups["name"].Value;
                    if (!seen.Add(name)) continue;
                    var definition = new Regex(@"\b(?:static\s+)?void\s+" + Regex.Escape(name) + @"\s*\(\s*void\s*\*\*", RegexOptions.CultureInvariant).Match(masked);
                    var line = lines.LineOf(definition.Success ? definition.Index : match.Index);
                    result.Add(new TestCaseInfo(language, file, line, group, name, name));
                }
            }
            return result;
        }

        /// <summary>A Catch2 test name as a test spec: backslash before the characters the spec parser treats specially.</summary>
        public static string EscapeCatch2(string name)
        {
            var builder = new System.Text.StringBuilder();
            for (var i = 0; i < name.Length; i++)
            {
                var c = name[i];
                if (c == '\\' || c == ',' || c == '[' || c == ']' || c == '*' || c == '"' || (c == '~' && i == 0)) builder.Append('\\');
                builder.Append(c);
            }
            return builder.ToString();
        }

        /// <summary>Quick check before scanning a C/C++ file: does it mention any supported framework's test macros?</summary>
        public static bool MayContainNativeTests(string text) =>
            text.IndexOf("TEST", StringComparison.Ordinal) >= 0 || text.IndexOf("SCENARIO", StringComparison.Ordinal) >= 0 ||
            text.IndexOf("cmocka_unit_test", StringComparison.Ordinal) >= 0;
    }

    /// <summary>Where a source file sits in its project, for the parts of a test's identity that the path decides.</summary>
    public sealed class TestFileContext
    {
        /// <summary>Rust: the module path of the file inside its crate (<c>parser::lexer</c>); empty for crate roots.</summary>
        public string ModulePath { get; set; } = "";
        /// <summary>Rust build target (<c>lib</c>, <c>bin:x</c>, <c>test:x</c>), Kotlin Gradle project path, Zig relative file.</summary>
        public string? Target { get; set; }
        /// <summary>The file relative to the project folder.</summary>
        public string? RelativePath { get; set; }
    }
}
