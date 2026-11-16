using System;
using System.Collections.Generic;
using System.Text;

namespace Vistudio.Core.Testing
{
    /// <summary>
    /// Blanks comments and the contents of string and character literals of C-family sources (Zig, Rust, Kotlin, Java,
    /// C, C++) with spaces, keeping every offset and line break, so structure (braces, keywords, attributes) can be
    /// searched with regular expressions. Quote characters stay in place: names inside literals are read from the
    /// original text at the same offsets.
    /// </summary>
    public static class SourceMask
    {
        public static string Mask(string text, string language)
        {
            var nested = language == TestLanguages.Rust || language == TestLanguages.Kotlin;
            var result = new StringBuilder(text);
            var i = 0;
            while (i < text.Length)
            {
                var c = text[i];
                var next = i + 1 < text.Length ? text[i + 1] : '\0';
                if (c == '/' && next == '/')
                {
                    var end = LineEnd(text, i);
                    Blank(result, i, end);
                    i = end;
                }
                else if (c == '/' && next == '*' && language != TestLanguages.Zig)
                {
                    var depth = 0;
                    var j = i;
                    while (j < text.Length)
                    {
                        if (text[j] == '/' && j + 1 < text.Length && text[j + 1] == '*' && (depth == 0 || nested)) { depth++; j += 2; continue; }
                        if (text[j] == '*' && j + 1 < text.Length && text[j + 1] == '/') { depth--; j += 2; if (depth == 0) break; continue; }
                        j++;
                    }
                    Blank(result, i, Math.Min(j, text.Length));
                    i = j;
                }
                else if (language == TestLanguages.Zig && c == '\\' && next == '\\')
                {
                    // Zig multiline string line: \\ to the end of the line.
                    var end = LineEnd(text, i);
                    Blank(result, i + 2, end);
                    i = end;
                }
                else if ((language == TestLanguages.Kotlin) && c == '"' && Starts(text, i, "\"\"\""))
                {
                    var end = text.IndexOf("\"\"\"", i + 3, StringComparison.Ordinal);
                    end = end < 0 ? text.Length : end;
                    Blank(result, i + 3, end);
                    i = Math.Min(text.Length, end + 3);
                }
                else if (language == TestLanguages.Rust && (c == 'r' || c == 'b' && next == 'r') && RawRustString(text, i, out var contentStart, out var contentEnd, out var after))
                {
                    Blank(result, contentStart, contentEnd);
                    i = after;
                }
                else if (language == TestLanguages.Cpp && c == 'R' && next == '"' && RawCppString(text, i, out var cppStart, out var cppEnd, out var cppAfter))
                {
                    Blank(result, cppStart, cppEnd);
                    i = cppAfter;
                }
                else if (c == '"')
                {
                    var end = QuotedEnd(text, i, '"');
                    Blank(result, i + 1, Math.Max(i + 1, end - 1));
                    i = end;
                }
                else if (c == '\'' && CharLiteral(text, i, out var charEnd))
                {
                    Blank(result, i + 1, charEnd - 1);
                    i = charEnd;
                }
                else i++;
            }
            return result.ToString();
        }

        /// <summary>The string literal starting at <paramref name="quote"/> (a <c>"</c>), unescaped; null when there is none.</summary>
        public static string? ReadString(string text, int quote)
        {
            if (quote < 0 || quote >= text.Length || text[quote] != '"') return null;
            var builder = new StringBuilder();
            for (var i = quote + 1; i < text.Length; i++)
            {
                var c = text[i];
                if (c == '"') return builder.ToString();
                if (c == '\n') return null;
                if (c == '\\' && i + 1 < text.Length)
                {
                    var e = text[++i];
                    builder.Append(e switch { 'n' => '\n', 't' => '\t', 'r' => '\r', '0' => '\0', _ => e });
                    continue;
                }
                builder.Append(c);
            }
            return null;
        }

        /// <summary>1-based line numbers of offsets.</summary>
        public sealed class Lines
        {
            private readonly List<int> starts = new List<int> { 0 };

            public Lines(string text)
            {
                for (var i = 0; i < text.Length; i++) if (text[i] == '\n') starts.Add(i + 1);
            }

            public int LineOf(int offset)
            {
                var index = starts.BinarySearch(offset);
                return (index >= 0 ? index : ~index - 1) + 1;
            }
        }

        private static bool Starts(string text, int index, string value) =>
            index + value.Length <= text.Length && string.CompareOrdinal(text, index, value, 0, value.Length) == 0;

        private static int LineEnd(string text, int index)
        {
            var end = text.IndexOf('\n', index);
            return end < 0 ? text.Length : end;
        }

        private static void Blank(StringBuilder builder, int start, int end)
        {
            for (var i = start; i < end && i < builder.Length; i++)
                if (builder[i] != '\n' && builder[i] != '\r') builder[i] = ' ';
        }

        /// <summary>The index after the closing quote (escapes honored; an unterminated literal ends at the line end).</summary>
        private static int QuotedEnd(string text, int start, char quote)
        {
            for (var i = start + 1; i < text.Length; i++)
            {
                if (text[i] == '\\') { i++; continue; }
                if (text[i] == quote) return i + 1;
                if (text[i] == '\n') return i;
            }
            return text.Length;
        }

        /// <summary>
        /// A character literal (<c>'x'</c>, <c>'\n'</c>, <c>'\u{1F600}'</c>); a Rust lifetime or label (<c>'a</c>) is
        /// not one and stays as it is.
        /// </summary>
        private static bool CharLiteral(string text, int start, out int end)
        {
            end = start + 1;
            if (start + 2 >= text.Length) return false;
            if (text[start + 1] == '\\')
            {
                var close = text.IndexOf('\'', start + 2);
                var line = text.IndexOf('\n', start + 2);
                if (close < 0 || (line >= 0 && line < close) || close - start > 12) return false;
                end = close + 1;
                return true;
            }
            // A surrogate pair counts as one character.
            var width = char.IsHighSurrogate(text[start + 1]) ? 2 : 1;
            if (start + 1 + width < text.Length && text[start + 1 + width] == '\'') { end = start + 2 + width; return true; }
            return false;
        }

        private static bool RawRustString(string text, int start, out int contentStart, out int contentEnd, out int after)
        {
            contentStart = contentEnd = after = start;
            if (start > 0 && (char.IsLetterOrDigit(text[start - 1]) || text[start - 1] == '_')) return false;
            var i = start + (text[start] == 'b' ? 2 : 1);
            var hashes = 0;
            while (i < text.Length && text[i] == '#') { hashes++; i++; }
            if (i >= text.Length || text[i] != '"') return false;
            var terminator = "\"" + new string('#', hashes);
            var close = text.IndexOf(terminator, i + 1, StringComparison.Ordinal);
            contentStart = i + 1;
            contentEnd = close < 0 ? text.Length : close;
            after = close < 0 ? text.Length : close + terminator.Length;
            return true;
        }

        private static bool RawCppString(string text, int start, out int contentStart, out int contentEnd, out int after)
        {
            contentStart = contentEnd = after = start;
            if (start > 0 && (char.IsLetterOrDigit(text[start - 1]) && text[start - 1] != 'u' && text[start - 1] != 'U' && text[start - 1] != 'L' && text[start - 1] != '8' || text[start - 1] == '_')) return false;
            var open = text.IndexOf('(', start + 2);
            if (open < 0 || open - start > 18) return false;
            var delimiter = text.Substring(start + 2, open - start - 2);
            var terminator = ")" + delimiter + "\"";
            var close = text.IndexOf(terminator, open + 1, StringComparison.Ordinal);
            contentStart = open + 1;
            contentEnd = close < 0 ? text.Length : close;
            after = close < 0 ? text.Length : close + terminator.Length;
            return true;
        }
    }
}
