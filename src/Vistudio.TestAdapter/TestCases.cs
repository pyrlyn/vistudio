using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.VisualStudio.TestPlatform.ObjectModel;
using Vistudio.Core.Testing;

namespace Vistudio.TestAdapter
{
    /// <summary>The contract shared by the discoverer, the executor and Visual Studio's container discoverer.</summary>
    public static class TestAdapterContract
    {
        public const string ExecutorUri = "executor://vistudio/languages/tests/v1";
        public static readonly Uri Executor = new Uri(ExecutorUri);
    }

    /// <summary>Conversion between <see cref="TestCaseInfo"/> and VSTest test cases (properties travel from discovery to execution).</summary>
    internal static class TestCases
    {
        private static readonly TestProperty LanguageProperty = TestProperty.Register("Vistudio.Language", "Language", typeof(string), typeof(TestCase));
        private static readonly TestProperty SuiteProperty = TestProperty.Register("Vistudio.Suite", "Suite", typeof(string), typeof(TestCase));
        private static readonly TestProperty NameProperty = TestProperty.Register("Vistudio.Name", "Name", typeof(string), typeof(TestCase));
        private static readonly TestProperty SelectorProperty = TestProperty.Register("Vistudio.Selector", "Selector", typeof(string), typeof(TestCase));
        private static readonly TestProperty TargetProperty = TestProperty.Register("Vistudio.Target", "Target", typeof(string), typeof(TestCase));
        private static readonly TestProperty FlagsProperty = TestProperty.Register("Vistudio.Flags", "Flags", typeof(string), typeof(TestCase));

        /// <summary>
        /// Test Explorer's grouping levels (container, namespace, class, test group), the property MSTest uses too:
        /// the project, then the test's file, then its suite (class, module, group), then the test.
        /// </summary>
        private static readonly TestProperty HierarchyProperty = TestProperty.Register("TestCase.Hierarchy", "Hierarchy", typeof(string[]), TestPropertyAttributes.Immutable, typeof(TestCase));

        internal static TestCase Create(TestCaseInfo test, TestProject project, string source, TestRunnerChoice? choice)
        {
            var file = test.File.Length == 0 ? "" : project.Relative(test.File).Replace('\\', '/');
            var testCase = new TestCase(project.Name + "::" + (file.Length == 0 ? "" : file + "::") + test.Id, TestAdapterContract.Executor, source)
            {
                DisplayName = test.DisplayName,
                CodeFilePath = test.File.Length == 0 ? null : test.File,
                LineNumber = test.Line,
            };
            testCase.SetPropertyValue(LanguageProperty, test.Language);
            testCase.SetPropertyValue(SuiteProperty, test.Suite);
            testCase.SetPropertyValue(NameProperty, test.Name);
            testCase.SetPropertyValue(SelectorProperty, test.Selector);
            testCase.SetPropertyValue(TargetProperty, test.Target ?? "");
            testCase.SetPropertyValue(FlagsProperty, (test.Ignored ? "i" : "") + (test.Parameterized ? "p" : ""));
            var group = test.Suite.Length != 0 ? test.Suite : file.Length != 0 ? Path.GetFileNameWithoutExtension(file) : "(runner)";
            testCase.SetPropertyValue(HierarchyProperty, new[] { null!, file.Length == 0 ? "(reported by the runner)" : file, group, test.DisplayName });
            testCase.Traits.Add(new Trait("Language", TestLanguages.DisplayName(test.Language)));
            if (choice != null)
            {
                testCase.Traits.Add(new Trait("Runner", TestLanguages.RunnerName(choice.Kind)));
                if (choice.Framework != TestFramework.Unknown) testCase.Traits.Add(new Trait("Framework", TestLanguages.FrameworkName(choice.Framework)));
            }
            if (test.Ignored) testCase.Traits.Add(new Trait("Ignored", "yes"));
            return testCase;
        }

        internal static TestCaseInfo ToInfo(TestCase testCase)
        {
            var language = testCase.GetPropertyValue(LanguageProperty, "");
            var target = testCase.GetPropertyValue(TargetProperty, "");
            var flags = testCase.GetPropertyValue(FlagsProperty, "");
            return new TestCaseInfo(language, testCase.CodeFilePath ?? "", testCase.LineNumber, testCase.GetPropertyValue(SuiteProperty, ""),
                testCase.GetPropertyValue(NameProperty, testCase.DisplayName), testCase.GetPropertyValue(SelectorProperty, testCase.DisplayName),
                target.Length == 0 ? null : target, testCase.DisplayName)
            {
                Ignored = flags.Contains("i"),
                Parameterized = flags.Contains("p"),
            };
        }

        /// <summary>Converts a result; one without a discovered test gets a test case of its own (dynamic and parameterized tests).</summary>
        internal static TestResult ToResult(TestResultInfo result, TestCase? testCase, TestProject project, string source, TestRunnerChoice choice)
        {
            testCase ??= Create(result.Test ?? new TestCaseInfo(project.Language, "", 0, result.Suite, result.Name, result.Name, null,
                result.Suite.Length == 0 || result.Name.StartsWith(result.Suite, StringComparison.Ordinal) ? result.Name : result.Suite + "." + result.Name), project, source, choice);
            var outcome = result.Outcome switch
            {
                Vistudio.Core.Testing.TestOutcome.Passed => Microsoft.VisualStudio.TestPlatform.ObjectModel.TestOutcome.Passed,
                Vistudio.Core.Testing.TestOutcome.Failed => Microsoft.VisualStudio.TestPlatform.ObjectModel.TestOutcome.Failed,
                Vistudio.Core.Testing.TestOutcome.Skipped => Microsoft.VisualStudio.TestPlatform.ObjectModel.TestOutcome.Skipped,
                Vistudio.Core.Testing.TestOutcome.NotFound => Microsoft.VisualStudio.TestPlatform.ObjectModel.TestOutcome.NotFound,
                _ => Microsoft.VisualStudio.TestPlatform.ObjectModel.TestOutcome.None,
            };
            var vs = new TestResult(testCase)
            {
                Outcome = outcome,
                Duration = result.Duration,
                ErrorMessage = result.Message.Length == 0 ? null : result.Message,
                ComputerName = Environment.MachineName,
            };
            // Test Explorer turns "at <name> in <file>:line <n>" into a link to the failing line.
            var stack = result.StackTrace;
            if (result.FailureFile.Length != 0 && result.FailureLine > 0)
                stack = "at " + (result.Test?.Selector ?? result.Name) + " in " + result.FailureFile + ":line " + result.FailureLine + (stack.Length == 0 ? "" : Environment.NewLine + stack);
            if (stack.Length != 0) vs.ErrorStackTrace = stack;
            if (result.Output.Count != 0) vs.Messages.Add(new TestResultMessage(TestResultMessage.StandardOutCategory, string.Join(Environment.NewLine, result.Output) + Environment.NewLine));
            return vs;
        }
    }
}
