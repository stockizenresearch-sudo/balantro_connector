using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace BalantroConnector.Sync
{
    /// <summary>One voucher as Tally identifies it: GUID, AlterID, date (and whether VchHistory holds lines for it).</summary>
    public sealed class VoucherId
    {
        public string Guid = "";
        public long AlterId;
        public DateTime Date;
        /// <summary>true = VchHistory has rows for it (not cancelled / optional, has ledger lines)</summary>
        public bool Stored;
    }

    /// <summary>
    /// 1.3: what the connector knew about one company and year after its last complete run, so the next run can skip
    /// work whose inputs did not change. It is only a shortcut: whenever it is missing, from another computer, older than
    /// the database, or anything does not add up, the connector does the full work exactly as version 1.2 did.
    /// Kept in %LOCALAPPDATA%\BalantroConnector\State (one file per company, year and kind).
    /// </summary>
    public sealed class SyncState
    {
        public string Company = "", Year = "", Kind = "";
        public readonly Dictionary<string, string> Values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, VoucherId> Vouchers = new Dictionary<string, VoucherId>(StringComparer.OrdinalIgnoreCase);
        /// <summary>daily stock values written (date -> value)</summary>
        public readonly SortedDictionary<DateTime, decimal> Days = new SortedDictionary<DateTime, decimal>();

        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        public long Long(string k) { string v; long x; return Values.TryGetValue(k, out v) && long.TryParse(v, NumberStyles.Integer, Inv, out x) ? x : -1; }
        public void Set(string k, long v) { Values[k] = v.ToString(Inv); }
        public DateTime? Time(string k)
        {
            string v; DateTime d;
            return Values.TryGetValue(k, out v) && DateTime.TryParseExact(v, "o", Inv, DateTimeStyles.RoundtripKind, out d) ? d : (DateTime?)null;
        }
        public void SetTime(string k, DateTime d) { Values[k] = d.ToString("o", Inv); }

        static string FileName(string folder, string kind, string company, string year)
        {
            var safe = new StringBuilder();
            foreach (char c in company + "_" + year) safe.Append(char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_');
            return Path.Combine(folder, kind + "-" + safe + ".state");
        }

        public static SyncState Load(string folder, string kind, string company, string year)
        {
            if (string.IsNullOrEmpty(folder)) return null;
            string path = FileName(folder, kind, company, year);
            if (!File.Exists(path)) return null;
            try
            {
                var s = new SyncState { Kind = kind };
                string section = "";
                foreach (var line in File.ReadAllLines(path, Encoding.UTF8))
                {
                    if (line == "") continue;
                    if (line == "[values]" || line == "[vouchers]" || line == "[days]") { section = line; continue; }
                    if (line.StartsWith("BTC-STATE ", StringComparison.Ordinal)) continue;
                    var p = line.Split('\t');
                    if (section == "[values]" && p.Length == 2) s.Values[p[0]] = p[1];
                    else if (section == "[vouchers]" && p.Length == 4)
                        s.Vouchers[p[0]] = new VoucherId { Guid = p[0], AlterId = long.Parse(p[1], Inv), Date = DateTime.ParseExact(p[2], "yyyyMMdd", Inv), Stored = p[3] == "S" };
                    else if (section == "[days]" && p.Length == 2)
                        s.Days[DateTime.ParseExact(p[0], "yyyyMMdd", Inv)] = decimal.Parse(p[1], NumberStyles.Number, Inv);
                }
                string c, y, end;
                if (!s.Values.TryGetValue("company", out c) || !s.Values.TryGetValue("year", out y)) return null;
                if (!s.Values.TryGetValue("end", out end) || end != "ok") return null;          // written completely
                if (!string.Equals(c, company, StringComparison.OrdinalIgnoreCase) || y != year) return null;
                s.Company = c;
                s.Year = y;
                return s;
            }
            catch (Exception) { return null; }   // unreadable = no shortcut
        }

        public void Save(string folder)
        {
            if (string.IsNullOrEmpty(folder)) return;
            Directory.CreateDirectory(folder);
            Values["company"] = Company;
            Values["year"] = Year;
            Values["end"] = "ok";
            var b = new StringBuilder();
            b.Append("BTC-STATE 1\n[values]\n");
            foreach (var kv in Values) if (kv.Key != "end") b.Append(kv.Key).Append('\t').Append(kv.Value).Append('\n');
            b.Append("[vouchers]\n");
            foreach (var v in Vouchers.Values)
                b.Append(v.Guid).Append('\t').Append(v.AlterId.ToString(Inv)).Append('\t').Append(v.Date.ToString("yyyyMMdd", Inv)).Append('\t').Append(v.Stored ? "S" : "N").Append('\n');
            b.Append("[days]\n");
            foreach (var d in Days) b.Append(d.Key.ToString("yyyyMMdd", Inv)).Append('\t').Append(d.Value.ToString(Inv)).Append('\n');
            b.Append("[values]\nend\tok\n");
            string path = FileName(folder, Kind, Company, Year), tmp = path + ".tmp";
            File.WriteAllText(tmp, b.ToString(), new UTF8Encoding(false));
            if (File.Exists(path)) File.Delete(path);
            File.Move(tmp, path);
        }

        public static void Delete(string folder, string kind, string company, string year)
        {
            if (string.IsNullOrEmpty(folder)) return;
            try
            {
                var p = FileName(folder, kind, company, year);
                if (File.Exists(p)) File.Delete(p);
            }
            catch (Exception) { }
        }
    }
}
