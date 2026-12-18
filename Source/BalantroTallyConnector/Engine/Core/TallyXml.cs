using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace TallySync
{
    /// <summary>A generic XML element: Tally objects are parsed into these, then normalised.</summary>
    public sealed class Node
    {
        public string Name = "";
        public Dictionary<string, string> Attrs;
        public string Text = "";
        public List<Node> Kids = new List<Node>();

        /// <summary>First child with this tag (case-insensitive).</summary>
        public Node Child(string name)
        {
            foreach (var k in Kids) if (Util.EqualFold(k.Name, name)) return k;
            return null;
        }

        /// <summary>Cleaned text of a child ("" if absent).</summary>
        public string Val(string name)
        {
            var c = Child(name);
            return c != null ? Util.Clean(c.Text) : "";
        }

        /// <summary>All children named name or name + ".LIST".</summary>
        public List<Node> List(string name)
        {
            var o = new List<Node>();
            foreach (var k in Kids)
                if (Util.EqualFold(k.Name, name) || Util.EqualFold(k.Name, name + ".LIST")) o.Add(k);
            return o;
        }

        public string Attr(string name)
        {
            if (Attrs == null) return "";
            foreach (var kv in Attrs) if (Util.EqualFold(kv.Key, name)) return Util.Clean(kv.Value);
            return "";
        }

        /// <summary>Every leaf field (TAG -> text) of the object, for "all fields" views.</summary>
        public Dictionary<string, string> Leaves()
        {
            var m = new Dictionary<string, string>();
            foreach (var k in Kids)
            {
                if (k.Kids.Count == 0)
                {
                    var v = Util.Clean(k.Text);
                    if (v != "") m[k.Name] = v;
                }
                else if (k.Name.EndsWith(".LIST", StringComparison.Ordinal) && AllLeaves(k))
                {
                    var vals = new List<string>();
                    foreach (var x in k.Kids)
                    {
                        var v = Util.Clean(x.Text);
                        if (v != "") vals.Add(v);
                    }
                    if (vals.Count > 0) m[k.Name.Substring(0, k.Name.Length - 5)] = string.Join(", ", vals);
                }
            }
            return m;
        }

        static bool AllLeaves(Node n)
        {
            foreach (var k in n.Kids) if (k.Kids.Count > 0) return false;
            return true;
        }
    }

    /// <summary>
    /// A forgiving, streaming XML reader for Tally's answers. It accepts UTF-16 or UTF-8, drops the
    /// control characters Tally emits (such as &amp;#4;), knows common HTML entities and never
    /// fails on mismatched end tags.
    /// </summary>
    public static class TallyXml
    {
        /// <summary>Calls fn for every direct child of the first &lt;container&gt; element, one at a time.</summary>
        public static void StreamObjects(Stream s, string container, Action<Node> fn)
        {
            var t = new Tokenizer(OpenText(s));
            int depth = 0, inside = -1;
            Tok tok;
            while (t.Next(out tok))
            {
                if (tok.Kind == TokKind.Start)
                {
                    depth++;
                    if (inside < 0 && Util.EqualFold(tok.Name, container))
                    {
                        if (tok.SelfClosing) { depth--; continue; }
                        inside = depth;
                        continue;
                    }
                    if (inside >= 0 && depth == inside + 1)
                    {
                        var n = ReadNode(t, tok);
                        depth--;
                        fn(n);
                        continue;
                    }
                    if (tok.SelfClosing) depth--;
                }
                else if (tok.Kind == TokKind.End)
                {
                    if (inside >= 0 && depth == inside) inside = -1;
                    depth--;
                }
            }
        }

        /// <summary>Parses a whole (small) answer into one tree.</summary>
        public static Node ParseDocument(Stream s)
        {
            var t = new Tokenizer(OpenText(s));
            Tok tok;
            while (t.Next(out tok))
                if (tok.Kind == TokKind.Start) return ReadNode(t, tok);
            throw new FormatException("empty answer");
        }

        static Node ReadNode(Tokenizer t, Tok start)
        {
            var n = new Node { Name = start.Name, Attrs = start.Attrs };
            if (start.SelfClosing) return n;
            var text = new StringBuilder();
            Tok tok;
            while (t.Next(out tok))
            {
                switch (tok.Kind)
                {
                    case TokKind.Start:
                        n.Kids.Add(ReadNode(t, tok));
                        break;
                    case TokKind.Text:
                        text.Append(tok.Text);
                        break;
                    case TokKind.End:
                        n.Text = text.ToString();
                        return n;
                }
            }
            throw new FormatException("Tally's answer ended unexpectedly");
        }

        /// <summary>Detects UTF-16 (with or without byte order mark) or UTF-8.</summary>
        public static TextReader OpenText(Stream s)
        {
            var bs = s as BufferedStream ?? new BufferedStream(s, 1 << 16);
            var head = new byte[4];
            int n = 0;
            // BufferedStream cannot peek: read the head, then put it back with a small wrapper stream.
            while (n < 4)
            {
                int r = bs.Read(head, n, 4 - n);
                if (r <= 0) break;
                n += r;
            }
            Encoding enc = new UTF8Encoding(false);
            int skip = 0;
            if (n >= 2 && head[0] == 0xFF && head[1] == 0xFE) { enc = new UnicodeEncoding(false, false); skip = 2; }
            else if (n >= 2 && head[0] == '<' && head[1] == 0) enc = new UnicodeEncoding(false, false);
            else if (n >= 2 && head[0] == 0xFE && head[1] == 0xFF) { enc = new UnicodeEncoding(true, false); skip = 2; }
            else if (n >= 2 && head[0] == 0 && head[1] == '<') enc = new UnicodeEncoding(true, false);
            else if (n >= 3 && head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF) skip = 3;
            var rest = new byte[n - skip];
            Array.Copy(head, skip, rest, 0, n - skip);
            return new StreamReader(new PrefixStream(rest, bs), enc, false, 1 << 16);
        }

        sealed class PrefixStream : Stream
        {
            readonly byte[] prefix;
            int pos;
            readonly Stream inner;
            public PrefixStream(byte[] prefix, Stream inner) { this.prefix = prefix; this.inner = inner; }
            public override int Read(byte[] buffer, int offset, int count)
            {
                if (pos < prefix.Length)
                {
                    int c = Math.Min(count, prefix.Length - pos);
                    Array.Copy(prefix, pos, buffer, offset, c);
                    pos += c;
                    return c;
                }
                return inner.Read(buffer, offset, count);
            }
            public override bool CanRead { get { return true; } }
            public override bool CanSeek { get { return false; } }
            public override bool CanWrite { get { return false; } }
            public override long Length { get { throw new NotSupportedException(); } }
            public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
            public override void SetLength(long value) { throw new NotSupportedException(); }
            public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }
        }

        // ------------------------------------------------------------ tokenizer

        enum TokKind { Start, End, Text }

        struct Tok
        {
            public TokKind Kind;
            public string Name;
            public string Text;
            public bool SelfClosing;
            public Dictionary<string, string> Attrs;
        }

        sealed class Tokenizer
        {
            readonly TextReader r;
            readonly char[] buf = new char[1 << 16];
            int pos, len;
            readonly StringBuilder sb = new StringBuilder();

            public Tokenizer(TextReader r) { this.r = r; }

            int Peek()
            {
                if (pos >= len)
                {
                    len = r.Read(buf, 0, buf.Length);
                    pos = 0;
                    if (len <= 0) { len = 0; return -1; }
                }
                return buf[pos];
            }

            int Read()
            {
                int c = Peek();
                if (c >= 0) pos++;
                return c;
            }

            static bool IsSpace(int c) { return c == ' ' || c == '\t' || c == '\n' || c == '\r'; }

            public bool Next(out Tok tok)
            {
                tok = new Tok();
                while (true)
                {
                    int c = Peek();
                    if (c < 0) return false;
                    if (c != '<')
                    {
                        tok.Kind = TokKind.Text;
                        tok.Text = ReadText();
                        return true;
                    }
                    Read(); // '<'
                    int d = Peek();
                    if (d == '?') { SkipUntil("?>"); continue; }
                    if (d == '!')
                    {
                        Read();
                        if (TryConsume("--")) { SkipUntil("-->"); continue; }
                        if (TryConsume("[CDATA["))
                        {
                            tok.Kind = TokKind.Text;
                            tok.Text = ReadUntil("]]>");
                            return true;
                        }
                        SkipUntil(">");
                        continue;
                    }
                    if (d == '/')
                    {
                        Read();
                        string name = ReadName();
                        SkipUntil(">");
                        tok.Kind = TokKind.End;
                        tok.Name = name;
                        return true;
                    }
                    tok.Kind = TokKind.Start;
                    tok.Name = ReadName();
                    ReadAttrs(ref tok);
                    return true;
                }
            }

            bool TryConsume(string s)
            {
                // only used right after "<!" where the next characters are short and known
                for (int k = 0; k < s.Length; k++)
                {
                    if (Peek() != s[k])
                    {
                        // put back what matched so far is not needed: callers fall back to SkipUntil(">")
                        return false;
                    }
                    Read();
                }
                return true;
            }

            void SkipUntil(string end) { ReadUntil(end); }

            string ReadUntil(string end)
            {
                sb.Clear();
                while (true)
                {
                    int c = Read();
                    if (c < 0) return sb.ToString();
                    sb.Append((char)c);
                    if (sb.Length >= end.Length && (char)c == end[end.Length - 1])
                    {
                        bool match = true;
                        for (int k = 0; k < end.Length; k++)
                            if (sb[sb.Length - end.Length + k] != end[k]) { match = false; break; }
                        if (match)
                        {
                            sb.Length -= end.Length;
                            return sb.ToString();
                        }
                    }
                }
            }

            string ReadName()
            {
                sb.Clear();
                while (true)
                {
                    int c = Peek();
                    if (c < 0 || IsSpace(c) || c == '>' || c == '/' || c == '=') break;
                    sb.Append((char)Read());
                }
                string name = sb.ToString();
                int colon = name.IndexOf(':');
                // keep the local part, like Go's xml.Name.Local (UDF:XYZ -> XYZ)
                return colon >= 0 && colon < name.Length - 1 ? name.Substring(colon + 1) : name;
            }

            void ReadAttrs(ref Tok tok)
            {
                while (true)
                {
                    int c = Peek();
                    while (IsSpace(c)) { Read(); c = Peek(); }
                    if (c < 0) return;
                    if (c == '>') { Read(); return; }
                    if (c == '/')
                    {
                        Read();
                        if (Peek() == '>') Read();
                        tok.SelfClosing = true;
                        return;
                    }
                    string an = ReadName();
                    if (an == "") { Read(); continue; }
                    c = Peek();
                    while (IsSpace(c)) { Read(); c = Peek(); }
                    string val = "";
                    if (c == '=')
                    {
                        Read();
                        c = Peek();
                        while (IsSpace(c)) { Read(); c = Peek(); }
                        if (c == '"' || c == '\'')
                        {
                            char q = (char)Read();
                            val = Decode(ReadUntil(q.ToString()));
                        }
                        else
                        {
                            sb.Clear();
                            while (true)
                            {
                                c = Peek();
                                if (c < 0 || IsSpace(c) || c == '>') break;
                                sb.Append((char)Read());
                            }
                            val = Decode(sb.ToString());
                        }
                    }
                    if (tok.Attrs == null) tok.Attrs = new Dictionary<string, string>();
                    tok.Attrs[an] = val;
                }
            }

            string ReadText()
            {
                var t = new StringBuilder();
                while (true)
                {
                    int c = Peek();
                    if (c < 0 || c == '<') break;
                    t.Append((char)Read());
                }
                return Decode(t.ToString());
            }
        }

        static readonly Dictionary<string, string> Entities = new Dictionary<string, string>
        {
            { "amp", "&" }, { "lt", "<" }, { "gt", ">" }, { "quot", "\"" }, { "apos", "'" },
            { "nbsp", " " }, { "copy", "©" }, { "reg", "®" }, { "deg", "°" },
            { "ndash", "–" }, { "mdash", "—" }, { "lsquo", "‘" }, { "rsquo", "’" },
            { "ldquo", "“" }, { "rdquo", "”" }, { "hellip", "…" }, { "bull", "•" },
            { "euro", "€" }, { "pound", "£" }, { "times", "×" }, { "divide", "÷" },
        };

        /// <summary>Decodes entity references and drops illegal control characters.</summary>
        static string Decode(string s)
        {
            if (s.IndexOf('&') < 0)
            {
                bool bad = false;
                foreach (char ch in s) if (ch < 0x20 && ch != '\t' && ch != '\n' && ch != '\r') { bad = true; break; }
                if (!bad) return s;
            }
            var b = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c < 0x20 && c != '\t' && c != '\n' && c != '\r') continue;
                if (c != '&') { b.Append(c); continue; }
                int semi = s.IndexOf(';', i + 1);
                if (semi < 0 || semi - i > 12) { b.Append(c); continue; }
                string name = s.Substring(i + 1, semi - i - 1);
                if (name.StartsWith("#", StringComparison.Ordinal))
                {
                    int code;
                    bool okk = name.Length > 1 && (name[1] == 'x' || name[1] == 'X')
                        ? int.TryParse(name.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out code)
                        : int.TryParse(name.Substring(1), NumberStyles.None, CultureInfo.InvariantCulture, out code);
                    if (okk)
                    {
                        if (!(code < 0x20 && code != 9 && code != 10 && code != 13))
                        {
                            if (code > 0xFFFF && code <= 0x10FFFF) b.Append(char.ConvertFromUtf32(code));
                            else if (code <= 0xFFFF && !(code >= 0xD800 && code <= 0xDFFF)) b.Append((char)code);
                        }
                        i = semi;
                        continue;
                    }
                }
                string rep;
                if (Entities.TryGetValue(name, out rep)) { b.Append(rep); i = semi; continue; }
                b.Append(c);
            }
            return b.ToString();
        }
    }
}
