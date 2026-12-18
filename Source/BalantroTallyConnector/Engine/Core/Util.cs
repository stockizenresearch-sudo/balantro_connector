using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Text;

namespace TallySync
{
    /// <summary>Small helpers for text, numbers and dates in Tally's formats.</summary>
    public static class Util
    {
        public static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        /// <summary>Removes control characters (Tally uses &amp;#4; as a marker) and trims.</summary>
        public static string Clean(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            bool bad = false;
            foreach (char r in s) if (r < 0x20 && r != '\t' && r != '\n' && r != '\r') { bad = true; break; }
            if (bad)
            {
                var b = new StringBuilder(s.Length);
                foreach (char r in s) if (!(r < 0x20 && r != '\t' && r != '\n' && r != '\r')) b.Append(r);
                s = b.ToString();
            }
            return s.Trim();
        }

        /// <summary>XML text escaping for requests sent to Tally.</summary>
        public static string Esc(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var b = new StringBuilder(s.Length + 16);
            foreach (char c in s)
            {
                switch (c)
                {
                    case '&': b.Append("&amp;"); break;
                    case '<': b.Append("&lt;"); break;
                    case '>': b.Append("&gt;"); break;
                    case '"': b.Append("&quot;"); break;
                    case '\'': b.Append("&apos;"); break;
                    case '\t': b.Append("&#9;"); break;
                    case '\n': b.Append("&#10;"); break;
                    case '\r': b.Append("&#13;"); break;
                    default:
                        if (c >= 0x20) b.Append(c);
                        break;
                }
            }
            return b.ToString();
        }

        public static bool EqualFold(string a, string b) { return string.Equals(a ?? "", b ?? "", StringComparison.OrdinalIgnoreCase); }

        public static string Lower(string s) { return (s ?? "").Trim().ToLowerInvariant(); }

        public static long Atoi64(string s)
        {
            long v;
            long.TryParse(Clean(s), NumberStyles.AllowLeadingSign | NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite, Inv, out v);
            return v;
        }

        public static bool Yes(string s) { return EqualFold(Clean(s), "Yes"); }

        public static string YesNo(bool b) { return b ? "Yes" : "No"; }

        public static string FirstNonEmpty(params string[] list)
        {
            foreach (var s in list) if (!string.IsNullOrEmpty(s)) return s;
            return "";
        }

        /// <summary>A string literal in Tally's formula language.</summary>
        public static string TdlQuote(string s) { return "\"" + (s ?? "").Replace("\"", "\"\"") + "\""; }

        /// <summary>
        /// Reads Tally amount text: "-5000.00", "1,23,456.50", "(-)100", "500.00 Dr",
        /// "-$100.00 @ ₹83.00/$ = -₹8300.00" (the base-currency value after '=' is used).
        /// Tally's sign convention is kept: debit is negative, credit positive.
        /// </summary>
        public static decimal ParseAmount(string s)
        {
            s = Clean(s);
            if (s == "") return 0m;
            int i = s.LastIndexOf('=');
            if (i >= 0) s = s.Substring(i + 1);
            decimal v = ParseDecimal(LeadingNumber(s));
            string t = s.TrimEnd().ToUpperInvariant();
            if (t.EndsWith(" DR", StringComparison.Ordinal) && v > 0) v = -v;
            return v;
        }

        /// <summary>The first signed decimal number in s, skipping currency symbols and thousands separators.</summary>
        public static string LeadingNumber(string s)
        {
            var b = new StringBuilder();
            bool started = false;
            bool neg = (s ?? "").TrimStart().StartsWith("(-)", StringComparison.Ordinal);
            foreach (char r in s ?? "")
            {
                if ((r >= '0' && r <= '9') || r == '.') { b.Append(r); started = true; }
                else if (r == '-' && !started) neg = true;
                else if (r == ',' && started) { }
                else if (started) break;
            }
            string o = b.ToString();
            if (o == "" || o == ".") return "0";
            return neg ? "-" + o : o;
        }

        public static decimal ParseDecimal(string s)
        {
            decimal d;
            decimal.TryParse((s ?? "").Trim(), NumberStyles.Number, Inv, out d);
            return d;
        }

        /// <summary>"10.500 Nos" -> 10.5 and unit "Nos". "2 Box of 10 Nos" -> 2 and "Box of 10 Nos".</summary>
        public static decimal ParseQty(string s, out string unit)
        {
            s = Clean(s);
            unit = "";
            if (s == "") return 0m;
            decimal q = ParseDecimal(LeadingNumber(s));
            for (int i = 0; i < s.Length; i++)
            {
                if (char.IsLetter(s[i])) { unit = s.Substring(i).Trim(); break; }
            }
            // "= 20 Nos" (alternate units): keep only the main part
            int eq = unit.IndexOf('=');
            if (eq > 0) unit = unit.Substring(0, eq).Trim();
            return q;
        }

        /// <summary>"500.00/Nos" -> 500 and "Nos".</summary>
        public static decimal ParseRate(string s, out string unit)
        {
            s = Clean(s);
            unit = "";
            if (s == "") return 0m;
            int i = s.LastIndexOf('=');
            if (i >= 0) s = s.Substring(i + 1);
            int slash = s.IndexOf('/');
            if (slash >= 0) { unit = s.Substring(slash + 1).Trim(); s = s.Substring(0, slash); }
            return ParseDecimal(LeadingNumber(s));
        }

        static readonly string[] DateFormats = { "yyyyMMdd", "d-MMM-yyyy", "d-MMM-yy", "yyyy-MM-dd", "dd-MM-yyyy", "dd/MM/yyyy", "d-M-yyyy" };

        /// <summary>"20240401" or "1-Apr-2024" -> a date, or null.</summary>
        public static DateTime? ParseDate(string s)
        {
            s = Clean(s);
            if (s == "") return null;
            DateTime t;
            foreach (var f in DateFormats)
                if (DateTime.TryParseExact(s, f, Inv, DateTimeStyles.None, out t)) return t.Date;
            return null;
        }

        /// <summary>Date in the yyyyMMdd form Tally expects in requests.</summary>
        public static string TallyDate(DateTime d) { return d.ToString("yyyyMMdd", Inv); }

        /// <summary>Amount text Tally accepts on import (sign kept: debit negative).</summary>
        public static string AmountText(decimal d) { return d.ToString("0.00", Inv); }

        public static string NumText(decimal d) { return d.ToString("0.#####", Inv); }

        // ------------------------------------------------------------ reading DataRow values of any type

        public static string Str(DataRow r, string col)
        {
            if (r == null || !r.Table.Columns.Contains(col)) return "";
            object v = r[col];
            if (v == null || v == DBNull.Value) return "";
            if (v is DateTime) return ((DateTime)v).ToString("yyyy-MM-dd", Inv);
            if (v is bool) return (bool)v ? "Yes" : "No";
            if (v is IFormattable) return ((IFormattable)v).ToString(null, Inv).Trim();
            return v.ToString().Trim();
        }

        public static decimal Dec(DataRow r, string col)
        {
            if (r == null || !r.Table.Columns.Contains(col)) return 0m;
            object v = r[col];
            if (v == null || v == DBNull.Value) return 0m;
            if (v is decimal) return (decimal)v;
            if (v is double) return (decimal)(double)v;
            if (v is float) return (decimal)(float)v;
            if (v is int) return (int)v;
            if (v is long) return (long)v;
            return ParseAmount(v.ToString());
        }

        public static long Long(DataRow r, string col)
        {
            if (r == null || !r.Table.Columns.Contains(col)) return 0;
            object v = r[col];
            if (v == null || v == DBNull.Value) return 0;
            try { return Convert.ToInt64(v, Inv); } catch { return Atoi64(v.ToString()); }
        }

        /// <summary>true / "Yes" / 1 -> true; empty -> null (not given).</summary>
        public static bool? Bool(DataRow r, string col)
        {
            if (r == null || !r.Table.Columns.Contains(col)) return null;
            object v = r[col];
            if (v == null || v == DBNull.Value) return null;
            if (v is bool) return (bool)v;
            string s = v.ToString().Trim();
            if (s == "") return null;
            if (EqualFold(s, "yes") || EqualFold(s, "true") || s == "1" || EqualFold(s, "y")) return true;
            return false;
        }

        public static DateTime? Date(DataRow r, string col)
        {
            if (r == null || !r.Table.Columns.Contains(col)) return null;
            object v = r[col];
            if (v == null || v == DBNull.Value) return null;
            if (v is DateTime) return ((DateTime)v).Date;
            return ParseDate(v.ToString());
        }

        /// <summary>Sets a column if the table has it (push tables supplied by the caller may lack result columns).</summary>
        public static void Set(DataRow r, string col, object value)
        {
            if (!r.Table.Columns.Contains(col)) return;
            r[col] = value ?? DBNull.Value;
        }

        public static object DbDate(DateTime? d) { return d.HasValue ? (object)d.Value : DBNull.Value; }
    }

    /// <summary>TallyPrime is not running or its HTTP port is not reachable.</summary>
    public class TallyOfflineException : Exception
    {
        public TallyOfflineException(string msg) : base(msg) { }
    }

    /// <summary>A problem the user can fix (shown as it is, without a stack trace).</summary>
    public class TallySyncException : Exception
    {
        public TallySyncException(string msg) : base(msg) { }
    }
}
