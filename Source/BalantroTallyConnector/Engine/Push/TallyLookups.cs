using System;
using System.Collections.Generic;
using System.Threading;

namespace TallySync
{
    /// <summary>A ledger as it is in Tally now (used to check push rows and to fill GST details).</summary>
    public sealed class LedgerInfo
    {
        public string Name = "";
        public string GUID = "";
        public long MasterID;
        public string Parent = "";
        public string GSTIN = "";
        public string State = "";
        public string RegType = "";
        public bool BillWise;
    }

    /// <summary>What exists in Tally right now: ledgers (with aliases), groups, voucher types, stock items.</summary>
    public sealed class TallyLookups
    {
        public readonly Dictionary<string, LedgerInfo> Ledgers = new Dictionary<string, LedgerInfo>(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> Groups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        /// <summary>voucher type name -> base type</summary>
        public Dictionary<string, string> VoucherTypes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        /// <summary>1.7.0: voucher type name -> Tally's NUMBERINGMETHOD (Manual, Automatic, Automatic (Manual Override), None, Multi-user Auto)</summary>
        public Dictionary<string, string> Numbering = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> StockItems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        /// <summary>1.7.16: group name -> its parent group (Tally's PARENT), to know which ledgers are bank ledgers.</summary>
        public readonly Dictionary<string, string> GroupParents = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>1.7.16: Tally's reserved groups of bank accounts. A Bank Name must be a ledger under one of them (or a sub-group).</summary>
        public static readonly string[] BankGroups = { "Bank Accounts", "Bank OD A/c", "Bank OCC A/c" };

        /// <summary>1.7.19: the Tally company these lookups were read from (for messages and the log).</summary>
        public string Company = "";

        /// <summary>
        /// 1.7.19: every ledger name and alias of Tally under its <see cref="SpacingKey"/> (case and all spaces ignored), with the
        /// name exactly as Tally has it. Used only when the exact name (case-insensitive) is not found.
        /// </summary>
        public readonly Dictionary<string, List<KeyValuePair<string, LedgerInfo>>> LedgersBySpacing =
            new Dictionary<string, List<KeyValuePair<string, LedgerInfo>>>(StringComparer.Ordinal);

        /// <summary>1.7.19: names resolved / not found / ambiguous already written to the log in this run (once each).</summary>
        public readonly HashSet<string> Logged = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>Adds one Tally ledger name (or alias) to both lookups.</summary>
        public void AddLedgerName(string name, LedgerInfo li)
        {
            if (string.IsNullOrEmpty(name) || li == null) return;
            if (!Ledgers.ContainsKey(name)) Ledgers[name] = li;
            string k = SpacingKey(name);
            if (k == "") return;
            List<KeyValuePair<string, LedgerInfo>> list;
            if (!LedgersBySpacing.TryGetValue(k, out list)) LedgersBySpacing[k] = list = new List<KeyValuePair<string, LedgerInfo>>();
            list.Add(new KeyValuePair<string, LedgerInfo>(name, li));
        }

        /// <summary>
        /// 1.7.19: a ledger name with upper / lower case and ALL white space removed (ordinary and non-breaking spaces, tabs, line
        /// breaks, zero-width characters). "Sales 18%", "SALES  18%" and "Sales\u00A018%" give the same key. Nothing else is changed:
        /// different letters, digits, symbols or punctuation stay different.
        /// </summary>
        public static string SpacingKey(string name)
        {
            if (string.IsNullOrEmpty(name)) return "";
            var b = new System.Text.StringBuilder(name.Length);
            foreach (char c in name)
            {
                if (char.IsWhiteSpace(c) || c == '\u200B' || c == '\u200C' || c == '\u200D' || c == '\u2060' || c == '\uFEFF') continue;
                b.Append(c);
            }
            return b.ToString().ToUpperInvariant();
        }

        /// <summary>1.7.19: true when two ledger objects are the same Tally ledger (same GUID, else same master id, else same name).</summary>
        static bool SameLedger(LedgerInfo a, LedgerInfo b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a.GUID != "" && b.GUID != "") return string.Equals(a.GUID, b.GUID, StringComparison.OrdinalIgnoreCase);
            if (a.MasterID > 0 && b.MasterID > 0) return a.MasterID == b.MasterID;
            return string.Equals(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        }

        public LedgerInfo Ledger(string name)
        {
            string tallyName, problem;
            return ResolveLedger(name, out tallyName, out problem);
        }

        /// <summary>
        /// 1.7.19: finds the Tally ledger for a name sent by Balantro.
        ///  1. exactly the same name or alias (upper / lower case ignored, spaces at the ends ignored): as before 1.7.19;
        ///     <paramref name="tallyName"/> is the name as given (the voucher is sent exactly as before);
        ///  2. otherwise the ONE Tally ledger whose name or alias differs only in upper / lower case or white space (for example
        ///     "Sales 18%" and Tally's "SALES  18%" with two spaces); <paramref name="tallyName"/> is then that ledger's name exactly as
        ///     Tally has it (its primary name, also when an alias matched), which is what is sent to Tally;
        ///  3. when two or more DIFFERENT Tally ledgers match in step 2, nothing is chosen: null, and <paramref name="problem"/> says
        ///     which ledgers; no ledger is ever guessed, created or replaced by another one.
        /// Returns null (problem "") when there is no such ledger at all.
        /// </summary>
        public LedgerInfo ResolveLedger(string name, out string tallyName, out string problem)
        {
            problem = "";
            string n = (name ?? "").Trim();
            tallyName = n;
            if (n == "") return null;
            LedgerInfo l;
            if (Ledgers.TryGetValue(n, out l)) return l;
            List<KeyValuePair<string, LedgerInfo>> list;
            if (!LedgersBySpacing.TryGetValue(SpacingKey(n), out list) || list.Count == 0) return null;
            var distinct = new List<KeyValuePair<string, LedgerInfo>>();
            foreach (var kv in list)
            {
                bool seen = false;
                foreach (var d in distinct) if (SameLedger(d.Value, kv.Value)) { seen = true; break; }
                if (!seen) distinct.Add(kv);
            }
            if (distinct.Count > 1)
            {
                var names = new List<string>();
                foreach (var d in distinct) names.Add("'" + d.Value.Name + "'");
                problem = "Ledger '" + n + "' is not in Tally with exactly this name, and " + distinct.Count + " different Tally ledgers match it when " +
                          "upper / lower case and spaces are ignored: " + string.Join(", ", names.ToArray()) + ". None is chosen; correct the ledger name on the website.";
                return null;
            }
            // the ledger's own (primary) name as Tally has it - also when the match was through an alias: Tally always knows its name
            tallyName = distinct[0].Value.Name;
            return distinct[0].Value;
        }

        /// <summary>1.7.19: "SALES··18%" - the name with each space shown as a middle dot, so the log shows how many spaces there are.</summary>
        public static string ShowSpaces(string s)
        {
            if (s == null) return "";
            var b = new System.Text.StringBuilder(s.Length);
            foreach (char c in s)
            {
                if (c == ' ') b.Append('\u00B7');
                else if (char.IsWhiteSpace(c) || c == '\u200B' || c == '\u200C' || c == '\u200D' || c == '\u2060' || c == '\uFEFF') b.Append("[U+" + ((int)c).ToString("X4") + "]");
                else b.Append(c);
            }
            return b.ToString();
        }

        /// <summary>
        /// 1.7.16: null when <paramref name="name"/> is a ledger in Tally under Bank Accounts, Bank OD A/c or Bank OCC A/c (directly or
        /// through sub-groups); otherwise why it is not a valid Bank Name.
        /// </summary>
        public string BankLedgerProblem(string name)
        {
            string n = (name ?? "").Trim();
            if (n == "") return "Bank Name is empty.";
            var l = Ledger(n);
            if (l == null) return "Bank Name '" + n + "' is not a ledger in Tally.";
            string g = (l.Parent ?? "").Trim();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (g != "" && seen.Add(g) && seen.Count < 50)
            {
                foreach (var b in BankGroups) if (string.Equals(g, b, StringComparison.OrdinalIgnoreCase)) return null;
                string p;
                if (!GroupParents.TryGetValue(g, out p)) break;
                g = (p ?? "").Trim();
                if (string.Equals(g, "Primary", StringComparison.OrdinalIgnoreCase)) break;
            }
            return "Bank Name '" + n + "' is not a bank ledger in Tally (its group is '" + (l.Parent ?? "") + "', not under Bank Accounts, Bank OD A/c or Bank OCC A/c).";
        }

        /// <summary>1.7.17: Tally's cash group: with the bank groups, the only ledgers a Contra moves money between.</summary>
        public static readonly string[] CashGroups = { "Cash-in-Hand", "Cash-in-hand" };

        /// <summary>1.7.17: true when the ledger is in Tally under one of <paramref name="roots"/> (directly or through sub-groups; loop-safe).</summary>
        public bool UnderGroups(string name, string[] roots)
        {
            var l = Ledger(name);
            if (l == null) return false;
            string g = (l.Parent ?? "").Trim();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (g != "" && seen.Add(g) && seen.Count < 50)
            {
                foreach (var b in roots) if (string.Equals(g, b, StringComparison.OrdinalIgnoreCase)) return true;
                string p;
                if (!GroupParents.TryGetValue(g, out p)) break;
                g = (p ?? "").Trim();
                if (string.Equals(g, "Primary", StringComparison.OrdinalIgnoreCase)) break;
            }
            return false;
        }

        /// <summary>
        /// 1.7.17: the other ledger of a Contra must be a bank ledger (Bank Accounts, Bank OD A/c, Bank OCC A/c, sub-groups) or a cash
        /// ledger (Cash-in-Hand, sub-groups); null when it is, otherwise why not. A Contra with any other ledger is refused before it
        /// is sent (Tally would refuse it, or it would be the wrong voucher type).
        /// </summary>
        public string ContraLedgerProblem(string name)
        {
            string n = (name ?? "").Trim();
            if (n == "") return "The other ledger of the Contra is empty.";
            var l = Ledger(n);
            if (l == null) return "Ledger '" + n + "' is not a ledger in Tally.";
            if (UnderGroups(n, BankGroups) || UnderGroups(n, CashGroups)) return null;
            return "A Contra moves money between bank / cash ledgers only, but '" + n + "' is under '" + (l.Parent ?? "") + "' (not Bank Accounts, Bank OD A/c, Bank OCC A/c or Cash-in-Hand). " +
                   "Choose Payment / Receipt on the website, or a bank / cash ledger.";
        }
    }

    public sealed partial class TallySyncService
    {
        const string LookupLedgerFetch = "Name, LanguageName, Parent, GUID, MasterID, PartyGSTIN, LedStateName, GSTRegistrationType, IsBillWiseOn, LedGSTRegDetails, LedMailingDetails";
        const string LookupLedgerBasic = "Name, Parent, GUID, MasterID, PartyGSTIN, LedStateName, IsBillWiseOn";

        /// <summary>Reads a collection with the full field list, or with the basic list if Tally refuses the full one.</summary>
        List<Node> ReadWithFallback(CancellationToken ct, string company, string type, string fetch, string basic, string filter, DateTime? from, DateTime? to)
        {
            var list = new List<Node>();
            try
            {
                Tally.Stream(ct, TallyClient.CollectionRequest(company, type, fetch, filter, from, to), list.Add);
                return list;
            }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested || ex is TallyOfflineException || ex is OperationCanceledException || basic == null) throw;
            }
            list.Clear();
            Tally.Stream(ct, TallyClient.CollectionRequest(company, type, basic, filter, from, to), list.Add);
            return list;
        }

        internal static LedgerInfo LedgerInfoFrom(Node n)
        {
            var li = new LedgerInfo
            {
                Name = TallyClient.ObjName(n), GUID = n.Val("GUID"), MasterID = Util.Atoi64(n.Val("MASTERID")), Parent = n.Val("PARENT"),
                GSTIN = n.Val("PARTYGSTIN"), State = n.Val("LEDSTATENAME"), RegType = n.Val("GSTREGISTRATIONTYPE"), BillWise = Util.Yes(n.Val("ISBILLWISEON")),
            };
            var gd = Latest(n.List("LEDGSTREGDETAILS"));
            if (gd != null)
            {
                li.GSTIN = Util.FirstNonEmpty(gd.Val("GSTIN"), li.GSTIN);
                li.RegType = Util.FirstNonEmpty(gd.Val("GSTREGISTRATIONTYPE"), li.RegType);
            }
            var md = Latest(n.List("LEDMAILINGDETAILS"));
            if (md != null) li.State = Util.FirstNonEmpty(md.Val("STATE"), li.State);
            li.GSTIN = li.GSTIN.Trim().ToUpperInvariant();
            if (li.State == "") li.State = GstStates.FromGSTIN(li.GSTIN);
            return li;
        }

        /// <summary>Reads ledgers, groups, voucher types and (optionally) stock items from Tally.</summary>
        public TallyLookups LoadLookups(CancellationToken ct, TallyCompany co, bool withItems)
        {
            Step("Reading ledgers and voucher types from Tally", 0, 0);
            var lk = new TallyLookups();
            lk.Company = co.Name;
            DateTime from = AllFrom(co), to = AllTo();
            foreach (var n in ReadWithFallback(ct, co.Name, "Ledger", LookupLedgerFetch, LookupLedgerBasic, "", from, to))
            {
                var li = LedgerInfoFrom(n);
                if (li.Name == "") continue;
                foreach (var nm in TallyClient.AllNames(n)) lk.AddLedgerName(nm, li);   // 1.7.19: also by name without case / spaces
            }
            Tally.Stream(ct, TallyClient.CollectionRequest(co.Name, "Group", "Name, Parent", "", from, to), n =>
            {
                string nm = TallyClient.ObjName(n);
                if (nm != "") { lk.Groups.Add(nm); lk.GroupParents[nm] = n.Val("PARENT"); }
            });
            lk.Groups.Add("Primary");
            lk.VoucherTypes = VoucherBaseTypes(ct, co.Name, co, lk.Numbering);
            if (withItems)
            {
                foreach (var n in ReadWithFallback(ct, co.Name, "StockItem", "Name, LanguageName", "Name", "", from, to))
                    foreach (var nm in TallyClient.AllNames(n)) lk.StockItems.Add(nm);
            }
            return lk;
        }

        /// <summary>
        /// 1.7.0 (decision P2a): a voucher sent WITH a number into a voucher type whose numbering is Automatic (or Multi-user Auto)
        /// gets Tally's own next number instead, so the Balantro number would not be the Tally number. Such entries are not sent
        /// while this is true (config BlockNumberedPushIntoAutomatic, default true). Manual and Automatic (Manual Override) are fine.
        /// </summary>
        public bool BlockNumberedIntoAutomatic = true;

        public static bool IsAutomaticNumbering(string method)
        {
            string m = (method ?? "").Trim().ToLowerInvariant();
            if (m == "" || m.Contains("manual")) return false;
            return m == "automatic" || (m.Contains("auto") && m.Contains("multi"));
        }

        static void Code(System.Data.DataRow r, string outcome, string match)
        {
            if (outcome != null && r.Table.Columns.Contains("OutcomeCode")) Util.Set(r, "OutcomeCode", outcome == "" ? (object)DBNull.Value : outcome);
            if (match != null && r.Table.Columns.Contains("MatchMethod")) Util.Set(r, "MatchMethod", match == "" ? (object)DBNull.Value : match);
        }

        static void Result(System.Data.DataRow r, string status, string error, long masterId, string guid)
        {
            Util.Set(r, "Status", status);
            Util.Set(r, "ErrorMessage", string.IsNullOrEmpty(error) ? (object)DBNull.Value : error);
            Util.Set(r, "TallyMasterID", masterId > 0 ? (object)masterId : DBNull.Value);
            Util.Set(r, "TallyGUID", string.IsNullOrEmpty(guid) ? (object)DBNull.Value : guid);
            Util.Set(r, "PushedOn", DateTime.Now);
        }

        /// <summary>Done and Duplicate rows are never sent again; Pending, Failed and empty ones are.</summary>
        static bool ToSend(System.Data.DataRow r)
        {
            string s = Util.Str(r, "Status");
            return !Util.EqualFold(s, TallySchema.StatusDone) && !Util.EqualFold(s, TallySchema.StatusDuplicate);
        }

        /// <summary>Rewords Tally's terse messages.</summary>
        static string Friendly(string msg)
        {
            string l = Util.Lower(msg);
            if (l.Contains("does not exist")) return msg + " (create it in Tally, then push again)";
            if (l.Contains("out of range") || l.Contains("books beginning")) return msg + " (the date is outside the books of this company)";
            if (l.Contains("totals do not match")) return msg + " (debit and credit amounts differ)";
            return msg;
        }
    }
}
