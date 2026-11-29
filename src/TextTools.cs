using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace ClipVault
{
    /// <summary>One "paste as..." conversion in the Aa button's right-click menu.</summary>
    public class TextTool
    {
        public string Label, Glyph;
        public Func<string, string> Apply;
        public bool GroupStart; // a separator goes above it
    }

    /// <summary>Instant offline conversions for the Aa (plain text) menu. Only the ones that apply to the text are offered.</summary>
    public static class TextTools
    {
        public static List<TextTool> For(string text)
        {
            var list = new List<TextTool>();
            string t = text ?? "";
            if (t.Trim().Length == 0) return list;
            var lines = SplitLines(t);
            bool multi = lines.Count(l => l.Trim().Length > 0) > 1;

            // Cleanup
            bool group = true;
            Action<string, string, Func<string, string>> add = (label, glyph, f) =>
            {
                list.Add(new TextTool { Label = label, Glyph = glyph, Apply = f, GroupStart = group && list.Count > 0 });
                group = false;
            };
            if (OneLine(t) != t) add("Paste as one line", "\uE8E4", OneLine);
            if (multi && RemoveBreaks(t) != OneLine(t)) add("Remove line breaks", "\uEA37", RemoveBreaks);
            if (Tidy(t) != t) add("Trim extra spaces and blank lines", "\uE75C", Tidy);

            // Structure
            group = true;
            string pretty, minified;
            if (TryJson(t, out pretty, out minified))
            {
                if (pretty != t) add("Format JSON", "\uE943", s => pretty);
                if (minified != t.Trim()) add("Minify JSON", "\uE73F", s => minified);
            }
            string table = MarkdownTable(lines);
            if (table != null) add("Markdown table", "\uE80A", s => table);
            string decoded = DecodeBase64(t);
            if (decoded == null && IsIdentifierList(lines))
            {
                foreach (var c in new[] { "camelCase", "PascalCase", "snake_case", "kebab-case" })
                {
                    string style = c, converted = PerLine(t, l => ConvertCase(l, style));
                    if (converted != t) add(style, "\uE8D2", s => converted);
                }
            }
            bool isPath = LooksLikePath(lines);
            if (isPath)
            {
                if (t.IndexOf('\\') >= 0) add("Use forward slashes  /", "\uE8AB", s => s.Replace('\\', '/'));
                if (t.IndexOf('/') >= 0) add("Use backslashes  \\", "\uE8AB", s => s.Replace('/', '\\'));
            }

            // Encode / decode / escape
            group = true;
            if (decoded != null) add("Decode Base64", "\uE8AC", s => decoded);
            if (Regex.IsMatch(t, "%[0-9A-Fa-f]{2}"))
            {
                string url = SafeUnescape(t);
                if (url != null && url != t) add("Decode URL", "\uE8AC", s => url);
            }
            if (!isPath && Regex.IsMatch(t, @"\\[nrt""\\/'u]")) // C:\new\test is a path, not escapes
            {
                string un = Unescape(t);
                if (un != t) add("Unescape  \\n \\\"", "\uE8AC", s => un);
            }
            if (Escape(t) != t) add("Escape for a string  \\n \\\"", "\uE943", Escape);
            if (EncodeUrl(t) != t) add("Encode URL", "\uE8AB", EncodeUrl);
            add("Encode Base64", "\uE8AB", s => Convert.ToBase64String(Encoding.UTF8.GetBytes(s)));
            return list;
        }

        static List<string> SplitLines(string t) { return t.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').ToList(); }

        static string PerLine(string t, Func<string, string> f)
        {
            return string.Join("\r\n", SplitLines(t).Select(l => l.Trim().Length == 0 ? l : f(l)));
        }

        // ---------- cleanup ----------

        static string OneLine(string t) { return Regex.Replace(t, @"\s+", " ").Trim(); }

        static string RemoveBreaks(string t) { return string.Join(" ", SplitLines(t).Select(l => l.Trim()).Where(l => l.Length > 0)); }

        /// <summary>Trailing spaces off every line, runs of spaces inside a line collapsed (indent kept), at most one blank line in a row.</summary>
        static string Tidy(string t)
        {
            var sb = new StringBuilder();
            bool blank = false;
            foreach (var raw in SplitLines(t))
            {
                string line = raw.TrimEnd();
                int indent = line.Length - line.TrimStart().Length;
                line = line.Substring(0, indent) + Regex.Replace(line.Substring(indent), "[ \t]{2,}", " ");
                if (line.Length == 0) { if (sb.Length > 0) blank = true; continue; }
                if (sb.Length > 0) sb.Append(blank ? "\r\n\r\n" : "\r\n");
                sb.Append(line);
                blank = false;
            }
            string result = sb.ToString();
            // Differences in line endings or a final line break alone don't count: the option isn't offered for those.
            return result == string.Join("\r\n", SplitLines(t)).TrimEnd('\r', '\n') ? t : result;
        }

        // ---------- JSON ----------

        static bool TryJson(string t, out string pretty, out string minified)
        {
            pretty = minified = null;
            string s = t.Trim();
            if (s.Length < 2 || !((s[0] == '{' && s[s.Length - 1] == '}') || (s[0] == '[' && s[s.Length - 1] == ']'))) return false;
            try
            {
                var js = new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 1000 };
                js.DeserializeObject(s);
                minified = Reflow(s, false);
                js.DeserializeObject(minified); // the reflow must still be valid JSON (guards against non-standard input)
                pretty = Reflow(s, true);
                return true;
            }
            catch { return false; }
        }

        /// <summary>Re-lays out JSON text: 2-space indent, or no whitespace at all. Strings are copied untouched.</summary>
        static string Reflow(string s, bool indent)
        {
            var sb = new StringBuilder(s.Length + 64);
            int depth = 0;
            bool inStr = false, esc = false;
            Action newline = () => { sb.Append("\r\n"); sb.Append(' ', depth * 2); };
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (inStr)
                {
                    sb.Append(c);
                    if (esc) esc = false;
                    else if (c == '\\') esc = true;
                    else if (c == '"') inStr = false;
                    continue;
                }
                switch (c)
                {
                    case '"': inStr = true; sb.Append(c); break;
                    case '{':
                    case '[':
                        sb.Append(c);
                        int j = i + 1;
                        while (j < s.Length && char.IsWhiteSpace(s[j])) j++;
                        if (j < s.Length && (s[j] == '}' || s[j] == ']')) { sb.Append(s[j]); i = j; break; } // {} and [] stay on one line
                        depth++;
                        if (indent) newline();
                        break;
                    case '}':
                    case ']':
                        depth--;
                        if (indent) newline();
                        sb.Append(c);
                        break;
                    case ',': sb.Append(c); if (indent) newline(); break;
                    case ':': sb.Append(indent ? ": " : ":"); break;
                    default: if (!char.IsWhiteSpace(c)) sb.Append(c); break;
                }
            }
            return sb.ToString();
        }

        // ---------- Markdown table ----------

        /// <summary>Tab-separated (copied cells) or CSV with at least 2 rows and 2 columns, every row the same width; else null.</summary>
        static string MarkdownTable(List<string> lines)
        {
            var rows = lines.Where(l => l.Trim().Length > 0).ToList();
            if (rows.Count < 2) return null;
            List<List<string>> cells;
            if (rows[0].IndexOf('\t') >= 0) cells = rows.Select(r => r.Split('\t').ToList()).ToList();
            else if (rows[0].IndexOf(',') >= 0) cells = rows.Select(ParseCsvLine).ToList();
            else return null;
            int cols = cells[0].Count;
            if (cols < 2 || cells.Any(r => r == null || r.Count != cols)) return null;
            Func<List<string>, string> row = r => "| " + string.Join(" | ", r.Select(c => c.Trim().Replace("|", "\\|"))) + " |";
            var sb = new StringBuilder();
            sb.Append(row(cells[0])).Append("\r\n");
            sb.Append("|" + string.Concat(Enumerable.Repeat(" --- |", cols)));
            foreach (var r in cells.Skip(1)) sb.Append("\r\n").Append(row(r));
            return sb.ToString();
        }

        static List<string> ParseCsvLine(string line)
        {
            var result = new List<string>();
            var cur = new StringBuilder();
            bool quoted = false;
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (quoted)
                {
                    if (c == '"' && i + 1 < line.Length && line[i + 1] == '"') { cur.Append('"'); i++; }
                    else if (c == '"') quoted = false;
                    else cur.Append(c);
                }
                else if (c == '"' && cur.ToString().Trim().Length == 0) { cur.Clear(); quoted = true; }
                else if (c == ',') { result.Add(cur.ToString()); cur.Clear(); }
                else cur.Append(c);
            }
            if (quoted) return null; // a quoted cell running over a line break: not handled
            result.Add(cur.ToString());
            return result;
        }

        // ---------- case ----------

        static readonly Regex Words = new Regex("[A-Z]+(?![a-z])|[A-Z]?[a-z]+|[0-9]+");

        /// <summary>Short lines made of names (letters, digits, _ - . and spaces, up to 6 words, not ending like a sentence),
        /// at least one with two or more words.</summary>
        static bool IsIdentifierList(List<string> lines)
        {
            var used = lines.Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
            if (used.Count == 0 || used.Count > 500) return false;
            if (!used.All(l => l.Length <= 80 && !l.EndsWith(".") && Regex.IsMatch(l, @"^[A-Za-z0-9_\-\. ]+$") && Words.Matches(l).Count <= 6)) return false;
            return used.Any(l => Words.Matches(l).Count >= 2);
        }

        static string ConvertCase(string line, string style)
        {
            string lead = line.Substring(0, line.Length - line.TrimStart().Length);
            var words = Words.Matches(line).Cast<Match>().Select(m => m.Value.ToLowerInvariant()).ToList();
            if (words.Count == 0) return line;
            Func<string, string> cap = w => char.ToUpperInvariant(w[0]) + w.Substring(1);
            string body;
            switch (style)
            {
                case "camelCase": body = words[0] + string.Concat(words.Skip(1).Select(cap)); break;
                case "PascalCase": body = string.Concat(words.Select(cap)); break;
                case "snake_case": body = string.Join("_", words); break;
                default: body = string.Join("-", words); break;
            }
            return lead + body;
        }

        // ---------- paths ----------

        static bool LooksLikePath(List<string> lines)
        {
            var used = lines.Select(l => l.Trim().Trim('"')).Where(l => l.Length > 0).ToList();
            if (used.Count == 0 || used.Count > 200) return false;
            return used.All(l => l.IndexOf("://", StringComparison.Ordinal) < 0 && l.IndexOfAny(new[] { '<', '>', '|', '*', '?' }) < 0
                && l.IndexOf('"') < 0
                && (Regex.IsMatch(l, @"^([A-Za-z]:[\\/]|\\\\[^\\]|\.{1,2}[\\/]|~[\\/]|/[^/\s])")       // C:\  \\server  .\  ~/  /usr
                    || Regex.IsMatch(l, @"^[\w.\-]+([\\/][\w.\- ]+)+[\\/]?$")));                       // src\Theme.cs, docs/a b/c
        }

        // ---------- encode / decode ----------

        static string DecodeBase64(string t)
        {
            string s = Regex.Replace(t, @"\s+", "");
            if (s.Length < 8 || !Regex.IsMatch(s, "^[A-Za-z0-9+/_-]+={0,2}$")) return null;
            if (Regex.IsMatch(s, "^[A-Za-z]+$") || Regex.IsMatch(s, "^[0-9]+$")) return null; // a plain word or number, not Base64
            s = s.Replace('-', '+').Replace('_', '/').TrimEnd('=');
            s = s.PadRight(s.Length + (4 - s.Length % 4) % 4, '=');
            try
            {
                string text = new UTF8Encoding(false, true).GetString(Convert.FromBase64String(s));
                if (text.Length == 0 || text.Any(c => char.IsControl(c) && c != '\r' && c != '\n' && c != '\t')) return null;
                return text;
            }
            catch { return null; }
        }

        static string SafeUnescape(string t)
        {
            try { return Uri.UnescapeDataString(t); } catch { return null; }
        }

        static string EncodeUrl(string t)
        {
            // EscapeDataString has a length limit on .NET Framework, so encode in chunks.
            var sb = new StringBuilder();
            int i = 0;
            while (i < t.Length)
            {
                int n = Math.Min(30000, t.Length - i);
                if (i + n < t.Length && char.IsHighSurrogate(t[i + n - 1])) n--; // don't split an emoji
                sb.Append(Uri.EscapeDataString(t.Substring(i, n)));
                i += n;
            }
            return sb.ToString();
        }

        static string Escape(string t)
        {
            var sb = new StringBuilder(t.Length + 16);
            foreach (char c in t)
            {
                switch (c)
                {
                    case '\\': sb.Append("\\\\"); break;
                    case '"': sb.Append("\\\""); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default: sb.Append(c); break;
                }
            }
            return sb.ToString();
        }

        static string Unescape(string t)
        {
            var sb = new StringBuilder(t.Length);
            for (int i = 0; i < t.Length; i++)
            {
                char c = t[i];
                if (c != '\\' || i + 1 >= t.Length) { sb.Append(c); continue; }
                char n = t[++i];
                switch (n)
                {
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case '"': case '\\': case '/': case '\'': sb.Append(n); break;
                    case 'u':
                        int code;
                        if (i + 4 < t.Length && int.TryParse(t.Substring(i + 1, 4), System.Globalization.NumberStyles.HexNumber, null, out code))
                        { sb.Append((char)code); i += 4; }
                        else sb.Append("\\u");
                        break;
                    default: sb.Append('\\').Append(n); break;
                }
            }
            return sb.ToString();
        }
    }
}
