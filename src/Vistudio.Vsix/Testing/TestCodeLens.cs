using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.Editor;
using Microsoft.VisualStudio.Shell;
using Vistudio.Core.CodeLens;
using Vistudio.Core.Testing;

namespace Vistudio.Testing
{
    /// <summary>
    /// Marks test declarations of Zig, Rust, Kotlin, Java, C and C++ files as CodeLens code elements (identity
    /// <c>vistudiotest|&lt;test id&gt;</c>) for the Run Test / Debug Test lenses. Dart files keep their own Run test /
    /// Debug test lenses (DartCodeLens). Tests are found in the current text, so lenses follow unsaved edits.
    /// </summary>
    [VisualStudioContribution]
    internal sealed class TestCodeLensTaggerProvider : ExtensionPart, ITextViewTaggerProvider<CodeLensTag>, ITextViewChangedListener
    {
        private readonly object gate = new object();
        private readonly Dictionary<Uri, List<TestCodeLensTagger>> taggers = new Dictionary<Uri, List<TestCodeLensTagger>>();

        // Matched by file name in code like the other taggers: content types differ per language (and C/C++ is Visual Studio's).
        public TextViewExtensionConfiguration TextViewExtensionConfiguration => new() { AppliesTo = new[] { DocumentFilter.FromDocumentType("text") } };

        public Task<TextViewTaggerBase<CodeLensTag>> CreateTaggerAsync(ITextViewSnapshot textView, CancellationToken cancellationToken)
        {
            var tagger = new TestCodeLensTagger(this, textView.Document.Uri);
            lock (gate)
            {
                if (!taggers.TryGetValue(tagger.Uri, out var list)) taggers[tagger.Uri] = list = new List<TestCodeLensTagger>();
                list.Add(tagger);
            }
            return Task.FromResult<TextViewTaggerBase<CodeLensTag>>(tagger);
        }

        internal void Remove(TestCodeLensTagger tagger)
        {
            lock (gate)
            {
                if (!taggers.TryGetValue(tagger.Uri, out var list)) return;
                list.Remove(tagger);
                if (list.Count == 0) taggers.Remove(tagger.Uri);
            }
        }

        public async Task TextViewChangedAsync(TextViewChangedArgs args, CancellationToken cancellationToken)
        {
            if (args.Edits.Count == 0) return;
            var uri = args.AfterTextView.Document.Uri;
            if (!TestCodeElement.Applies(uri)) return;
            TestCodeLensTagger[] current;
            lock (gate) current = taggers.TryGetValue(uri, out var list) ? list.ToArray() : Array.Empty<TestCodeLensTagger>();
            foreach (var tagger in current) await tagger.DocumentChangedAsync(args.AfterTextView.Document, cancellationToken);
        }
    }

    internal sealed class TestCodeLensTagger : TextViewTagger<CodeLensTag>
    {
        private readonly TestCodeLensTaggerProvider provider;

        public TestCodeLensTagger(TestCodeLensTaggerProvider provider, Uri uri)
        {
            this.provider = provider;
            Uri = uri;
            Initialize(provider, uri);
        }

        internal Uri Uri { get; }

        protected override Task OnRequestTagsAsync(NormalizedTextRangeCollection requestedRanges, bool recalculateAll, CancellationToken cancellationToken) =>
            requestedRanges.Count == 0 ? Task.CompletedTask : UpdateAllAsync(requestedRanges.First().Document, cancellationToken);

        protected override Task OnTextViewChangedAsync(TextViewChangedArgs args, CancellationToken cancellationToken) => Task.CompletedTask;

        internal Task DocumentChangedAsync(ITextDocumentSnapshot document, CancellationToken cancellationToken) => UpdateAllAsync(document, cancellationToken);

        private async Task UpdateAllAsync(ITextDocumentSnapshot document, CancellationToken cancellationToken)
        {
            if (!TestCodeElement.Applies(document.Uri)) return;
            var path = TestCodeElement.PathOf(document.Uri);
            if (!TestService.IsEnabled(path, lens: true)) return;
            var text = document.Text.CopyToString();
            var tests = await Task.Run(() => TestCodeElement.Scan(path, text), cancellationToken);
            var lines = LineStarts(text);
            var tags = new List<TaggedTrackingTextRange<CodeLensTag>>();
            var identifiers = CodeLensElement.WithOrdinals(tests.Select(t => TestCodeElement.Prefix + t.Id));
            for (var i = 0; i < tests.Count; i++)
            {
                var test = tests[i];
                if (test.Line < 1 || test.Line > lines.Count) continue;
                var start = lines[test.Line - 1];
                var end = test.Line < lines.Count ? lines[test.Line] - 1 : text.Length;
                // The lens sits above the line that declares the test; the range covers that line's text.
                var first = start;
                while (first < end && char.IsWhiteSpace(text[first])) first++;
                var length = Math.Max(1, end - first);
                var tag = new CodeLensTag(CodeElementKind.KnownValues.Method) { Description = test.DisplayName, UniqueIdentifier = identifiers[i] };
                tags.Add(new TaggedTrackingTextRange<CodeLensTag>(new TextRange(document, first, Math.Min(length, document.Length - first)), TextRangeTrackingMode.ExtendForwardAndBackward, tag));
            }
            await UpdateTagsAsync(new[] { new TextRange(document, 0, document.Length) }, tags, cancellationToken);
        }

        private static List<int> LineStarts(string text)
        {
            var starts = new List<int> { 0 };
            for (var i = 0; i < text.Length; i++) if (text[i] == '\n') starts.Add(i + 1);
            return starts;
        }

        public override void Dispose()
        {
            provider.Remove(this);
            base.Dispose();
        }
    }

    internal static class TestCodeElement
    {
        internal const string Prefix = "vistudiotest|";

        /// <summary>Languages whose lenses this tagger adds (Dart has its own).</summary>
        internal static bool Applies(Uri uri)
        {
            var language = TestLanguages.ForFile(PathOf(uri));
            return language != null && language != TestLanguages.Dart;
        }

        internal static string PathOf(Uri uri) => uri.IsFile ? uri.LocalPath : uri.ToString();

        /// <summary>The tests of the current text; files outside a recognized project are scanned without project context.</summary>
        internal static IReadOnlyList<TestCaseInfo> Scan(string path, string text)
        {
            var project = ProjectOf(path);
            if (project != null)
            {
                if (project.Language == TestLanguages.Kotlin && !TestProject.IsJvmTestSource(path)) return Array.Empty<TestCaseInfo>();
                return project.DiscoverFile(path, text, TestFramework.Unknown);
            }
            var language = TestLanguages.ForFile(path);
            return language == null ? Array.Empty<TestCaseInfo>() : TestSourceScanner.Scan(language, path, text);
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime Time, TestProject? Project)> projects =
            new System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime, TestProject?)>(StringComparer.OrdinalIgnoreCase);

        /// <summary>The file's project, remembered for 30 seconds: lenses rescan on every edit, the project lookup walks folders.</summary>
        private static TestProject? ProjectOf(string path)
        {
            var key = (System.IO.Path.GetDirectoryName(path) ?? "") + "|" + TestLanguages.ForFile(path);
            if (projects.TryGetValue(key, out var cached) && DateTime.UtcNow - cached.Time < TimeSpan.FromSeconds(30)) return cached.Project;
            var project = TestProject.ForFile(path);
            projects[key] = (DateTime.UtcNow, project);
            return project;
        }

        /// <summary>The test id of a code element (ordinal suffix removed); null for elements of other taggers.</summary>
        internal static string? TestId(CodeElement element)
        {
            var id = element.UniqueIdentifier;
            if (id == null || !id.StartsWith(Prefix, StringComparison.Ordinal)) return null;
            id = id.Substring(Prefix.Length);
            var hash = id.LastIndexOf('#');
            return hash > 0 && id.Substring(hash + 1).All(char.IsDigit) ? id.Substring(0, hash) : id;
        }
    }

    internal enum TestLensAction { Run, Debug }

    [VisualStudioContribution]
    internal sealed class RunTestCodeLensProvider : ExtensionPart, ICodeLensProvider
    {
        public TextViewExtensionConfiguration TextViewExtensionConfiguration => new() { AppliesTo = new[] { DocumentFilter.FromDocumentType("text") } };
        public CodeLensProviderConfiguration CodeLensProviderConfiguration => new("Run Test") { Priority = 90 };

        public Task<CodeLens?> TryCreateCodeLensAsync(CodeElement codeElement, CodeElementContext codeElementContext, CancellationToken token) =>
            Task.FromResult<CodeLens?>(TestCodeElement.TestId(codeElement) is string id ? new TestActionCodeLens(TestLensAction.Run, id) : null);
    }

    [VisualStudioContribution]
    internal sealed class DebugTestCodeLensProvider : ExtensionPart, ICodeLensProvider
    {
        public TextViewExtensionConfiguration TextViewExtensionConfiguration => new() { AppliesTo = new[] { DocumentFilter.FromDocumentType("text") } };
        public CodeLensProviderConfiguration CodeLensProviderConfiguration => new("Debug Test") { Priority = 91 };

        public Task<CodeLens?> TryCreateCodeLensAsync(CodeElement codeElement, CodeElementContext codeElementContext, CancellationToken token) =>
            Task.FromResult<CodeLens?>(TestCodeElement.TestId(codeElement) is string id ? new TestActionCodeLens(TestLensAction.Debug, id) : null);
    }

    internal sealed class TestActionCodeLens : InvokableCodeLens
    {
        private readonly TestLensAction action;
        private readonly string testId;

        internal TestActionCodeLens(TestLensAction action, string testId)
        {
            this.action = action;
            this.testId = testId;
        }

        public override void Dispose() { }

        public override Task<CodeLensLabel> GetLabelAsync(CodeElementContext codeElementContext, CancellationToken token)
        {
            var path = TestCodeElement.PathOf(codeElementContext.Range.Document.Uri);
            var language = TestLanguages.ForFile(path) ?? "";
            var native = TestDebugPlanner.SupportsNativeDebugging(language);
            var selector = testId.Substring(testId.IndexOf('|') + 1);
            var tooltip = action == TestLensAction.Run
                ? "Run " + selector + " with the project's test runner; results in the Vistudio Tests pane and failures in the Error List."
                : native ? "Build the test program and debug " + selector + " in the Visual Studio native debugger."
                : "Run " + selector + " with Gradle --debug-jvm: the test JVM waits for a JVM debugger on port 5005.";
            return Task.FromResult(new CodeLensLabel { Text = action == TestLensAction.Run ? "Run Test" : "Debug Test", Tooltip = tooltip });
        }

        public override async Task ExecuteAsync(CodeElementContext codeElementContext, IClientContext clientContext, CancellationToken cancelToken)
        {
            var path = TestCodeElement.PathOf(codeElementContext.Range.Document.Uri);
            var model = await AsyncServiceProvider.GlobalProvider.GetServiceAsync<SComponentModel, IComponentModel>();
            var service = model.GetService<TestService>();
            try
            {
                if (action == TestLensAction.Run) await service.RunTestAsync(path, testId);
                else await service.DebugTestAsync(path, testId);
            }
            catch (Exception e) when (!(e is OutOfMemoryException))
            {
                service.Log("Tests: " + e.Message);
            }
        }
    }
}
