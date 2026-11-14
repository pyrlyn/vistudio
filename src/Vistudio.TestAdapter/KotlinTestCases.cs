using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.VisualStudio.TestPlatform.ObjectModel;
using Microsoft.VisualStudio.TestPlatform.ObjectModel.Logging;
using Vistudio.Core.Projects;
using Vistudio.Core.Testing;

namespace Vistudio.TestAdapter
{
    /// <summary>Conversion between scanned tests and VSTest test cases, and the project of a container.</summary>
    internal static class KotlinTestCases
    {
        internal static readonly Uri Executor = new Uri(JvmTestAdapterContract.ExecutorUri);

        // Custom properties travel with the test case from discovery to execution (both run in the test host).
        internal static readonly TestProperty ClassNameProperty = TestProperty.Register("Vistudio.ClassName", "Class", typeof(string), typeof(TestCase));
        internal static readonly TestProperty MethodProperty = TestProperty.Register("Vistudio.Method", "Method", typeof(string), typeof(TestCase));
        internal static readonly TestProperty FrameworkProperty = TestProperty.Register("Vistudio.Framework", "Framework", typeof(string), typeof(TestCase));

        internal static string FrameworkName(JvmTestFramework framework) => framework switch
        {
            JvmTestFramework.JUnit5 => "JUnit 5",
            JvmTestFramework.JUnit4 => "JUnit 4",
            JvmTestFramework.KotlinTest => "kotlin.test",
            JvmTestFramework.Kotest => "Kotest",
            _ => "TestNG",
        };

        internal static TestCase Create(JvmTest test, string source)
        {
            var testCase = new TestCase(test.FullyQualifiedName, Executor, source)
            {
                DisplayName = test.DisplayName,
                CodeFilePath = test.Path,
                LineNumber = test.Line,
            };
            testCase.SetPropertyValue(ClassNameProperty, test.ClassName);
            testCase.SetPropertyValue(MethodProperty, test.Method ?? "");
            testCase.SetPropertyValue(FrameworkProperty, test.Framework.ToString());
            testCase.Traits.Add(new Trait("Framework", FrameworkName(test.Framework)));
            testCase.Traits.Add(new Trait("Language", test.Path.EndsWith(".java", StringComparison.OrdinalIgnoreCase) ? "Java" : "Kotlin"));
            return testCase;
        }

        /// <summary>The scanned test a test case stands for (from its properties; older cases fall back to the names).</summary>
        internal static JvmTest ToTest(TestCase testCase)
        {
            var className = testCase.GetPropertyValue(ClassNameProperty, "");
            var method = testCase.GetPropertyValue(MethodProperty, "");
            if (className.Length == 0)
            {
                var dot = testCase.FullyQualifiedName.LastIndexOf('.');
                className = dot < 0 ? testCase.FullyQualifiedName : testCase.FullyQualifiedName.Substring(0, dot);
                method = dot < 0 ? "" : testCase.FullyQualifiedName.Substring(dot + 1);
            }
            Enum.TryParse(testCase.GetPropertyValue(FrameworkProperty, "JUnit5"), out JvmTestFramework framework);
            return new JvmTest(testCase.CodeFilePath ?? "", testCase.LineNumber, className, method.Length == 0 ? null : method, testCase.DisplayName, framework, ignored: false);
        }

        /// <summary>A test case for a result Gradle reported that discovery did not list (dynamic or nested tests).</summary>
        internal static TestCase CreateDynamic(GradleTestEvent e, string source, JvmTestProject project)
        {
            var name = JvmTest.NormalizeMethodName(e.Name);
            var readable = e.ClassName.Replace('$', '.');
            var testCase = new TestCase(readable.Length == 0 ? name : readable + "." + name, Executor, source) { DisplayName = e.DisplayName.Length != 0 ? e.DisplayName : name };
            var simple = e.ClassName.Substring(e.ClassName.LastIndexOf('.') + 1);
            var outer = simple.Split('$')[0];
            var file = project.ResolveSource(e.ClassName, outer + ".kt") ?? project.ResolveSource(e.ClassName, outer + ".java");
            if (file != null) testCase.CodeFilePath = file;
            testCase.SetPropertyValue(ClassNameProperty, e.ClassName);
            testCase.SetPropertyValue(MethodProperty, name);
            return testCase;
        }

        /// <summary>The project of a container (.kotlinproj) with the effective settings from Visual Studio when present.</summary>
        internal static (JvmTestProject Project, string JavaHome) LoadProject(string source, IReadOnlyList<JvmTestProjectSettings> settings, IMessageLogger? logger)
        {
            var file = KotlinProjectFile.Load(source);
            var project = JvmTestProject.Load(file);
            var effective = settings.FirstOrDefault(s => string.Equals(Path.GetFullPath(s.ProjectFile), Path.GetFullPath(source), StringComparison.OrdinalIgnoreCase));
            var javaHome = effective?.JavaHome ?? file.JdkHome;
            if (effective != null && effective.GradleRoot.Length != 0 && !string.Equals(Path.GetFullPath(effective.GradleRoot).TrimEnd('\\'), project.GradleRoot.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                logger?.SendMessage(TestMessageLevel.Informational, "Kotlin tests: Gradle root " + effective.GradleRoot + " from Visual Studio settings differs from " + project.GradleRoot + "; using the project file's.");
            if (!project.Imported)
                logger?.SendMessage(TestMessageLevel.Informational, "Kotlin tests: " + source + " has no imported Gradle model; test folders follow the Gradle conventions (src/test, src/<name>Test). Import the Gradle model for exact source sets and Multiplatform targets.");
            return (project, javaHome ?? "");
        }
    }
}