using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using BalantroConnector.Store;

namespace BalantroConnector.Sync
{
    /// <summary>
    /// 1.7.13 (Report B, R3): vouchers that do not change ledger balances in Tally (orders, delivery / receipt notes,
    /// rejections, memorandum, stock journal, physical stock, post-dated) but were stored in VchHistory like any other voucher,
    /// so a ledger's "opening + lines" differs from Tally's closing balance.
    ///
    /// Classified by the BASE voucher type (the type a user-defined voucher type derives from in Tally), never by the name the
    /// client gave it, so "Challan" derived from Delivery Note is found and "Sales Order Advance" derived from Receipt is not.
    ///
    /// Mode (.config NonAccountingVouchers):
    ///   Report  (default)  nothing changes; every Pull Vouchers counts what WOULD be left out, per type, with the stored lines
    ///                      and amounts, so the operator sees the effect before anything is applied
    ///   Exclude            those vouchers are not stored; stored copies are removed by the existing deleted check
    ///                      (VchHistory rows only, through ReplaceVouchers - the same path as a voucher deleted in Tally),
    ///                      followed by the running-balance recalculation. Never ledger balances directly.
    ///   Off                not looked at (1.7.12 behaviour)
    ///
    /// 1.7.14: Exclude removes ONLY what the ledger balances PROVE (NonAccountingRequireProof = true, the default). Every voucher is
    /// stored as read from Tally; after the deleted check the connector compares each ledger's "opening + stored lines" with Tally's
    /// closing balance. A candidate voucher (by base type / post-dated, as above) is removed only when removing it makes EVERY ledger
    /// it touches agree with Tally to the paisa, and the set removed is the only largest set that does so (NonAccountingProof).
    /// A candidate that Tally does count (a post-dated voucher already in Tally's balances, a Delivery Note posting to ledgers, ...)
    /// is kept, and so is anything that would make a matching ledger stop matching. Every removed voucher is written, line by line,
    /// to Reports\non-accounting-removed-[year]-[time].csv BEFORE it is deleted (no file = nothing deleted), and to the run report.
    /// Report mode shows the same proof as a preview ("would be removed"). NonAccountingRequireProof = false = 1.7.13 Exclude
    /// (every candidate left out without proof) - not recommended.
    ///
    /// .config NonAccountingBaseTypes: the base types to treat as non-accounting (comma separated); default = DefaultBaseTypes.
    /// A client who uses one of them in accounting (Tally can be set to post a Delivery Note or a Stock Journal to ledgers)
    /// removes it from the list. .config NonAccountingPostDated (true/false, default true): post-dated vouchers too.
    /// Cancelled and optional vouchers were already never stored (unchanged).
    /// </summary>
    public static class NonAccountingVouchers
    {
        public const string ModeOff = "Off", ModeReport = "Report", ModeExclude = "Exclude";

        public static readonly string[] DefaultBaseTypes =
        {
            "Sales Order", "Purchase Order", "Delivery Note", "Receipt Note", "Rejections In", "Rejections Out",
            "Memorandum", "Stock Journal", "Physical Stock",
        };

        public const string PostDated = "Post-dated";

        /// <summary>Off / Report / Exclude from the .config text (anything else = Report, with a note).</summary>
        public static string ParseMode(string text, List<string> notes)
        {
            string t = (text ?? "").Trim();
            if (t == "") return ModeReport;
            foreach (var m in new[] { ModeOff, ModeReport, ModeExclude })
                if (string.Equals(t, m, StringComparison.OrdinalIgnoreCase)) return m;
            if (notes != null) notes.Add("NonAccountingVouchers \"" + t + "\" is not Off, Report or Exclude; Report is used (nothing is left out).");
            return ModeReport;
        }

        /// <summary>The base types of the .config list (empty / missing = the default list).</summary>
        public static HashSet<string> ParseTypes(string text)
        {
            var o = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (text == null || text.Trim() == "")
            {
                foreach (var d in DefaultBaseTypes) o.Add(d);
                return o;
            }
            foreach (var p in text.Split(',', ';'))
            {
                string x = p.Trim();
                if (x != "") o.Add(x);
            }
            return o;
        }

        /// <summary>
        /// The reason a voucher does not count in Tally's balances: its base type (as listed), "Post-dated", or null (it counts).
        /// baseType falls back to the voucher type name when Tally gave no base type (the type then is a base type itself).
        /// </summary>
        public static string Reason(string baseType, string typeName, bool? isPostDated, ICollection<string> types, bool postDated)
        {
            string bt = (baseType ?? "").Trim();
            if (bt == "") bt = (typeName ?? "").Trim();
            if (bt != "" && types != null && types.Contains(bt)) return CanonicalName(bt, types);
            if (postDated && isPostDated == true) return PostDated;
            return null;
        }

        static string CanonicalName(string bt, IEnumerable<string> types)
        {
            foreach (var t in types) if (string.Equals(t, bt, StringComparison.OrdinalIgnoreCase)) return t;
            return bt;
        }

        /// <summary>A stable signature of the setting (kept in the saved state: a changed setting forces the full deleted check).</summary>
        public static long Signature(string mode, ICollection<string> types, bool postDated)
        {
            return Signature(mode, types, postDated, true);
        }

        /// <summary>1.7.14: the signature including NonAccountingRequireProof (proof = true gives the 1.7.13 value).</summary>
        public static long Signature(string mode, ICollection<string> types, bool postDated, bool requireProof)
        {
            var sb = new StringBuilder((mode ?? "") + (requireProof ? "" : "!NOPROOF"));
            foreach (var t in types.Select(x => x.ToUpperInvariant()).OrderBy(x => x, StringComparer.Ordinal)) sb.Append('|').Append(t);
            sb.Append(postDated ? "|PD" : "|-");
            unchecked
            {
                long h = (long)14695981039346656037UL;          // FNV-1a 64: the same value on every computer and .NET version
                foreach (char c in sb.ToString()) { h ^= c; h *= 1099511628211L; }
                return h & long.MaxValue;
            }
        }
    }

    /// <summary>What one run found, per reason (base type or Post-dated). Report = "would be left out", Exclude = "left out".</summary>
    public sealed class NonAccountingTally
    {
        public sealed class Row
        {
            public string Reason = "";
            public readonly SortedSet<string> TypeNames = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            public int InTally;          // vouchers of the year in Tally (full check)
            public int Stored;           // of those, vouchers with lines in VchHistory now
            public int StoredLines;      // their VchHistory lines
            public decimal StoredDr;     // sum of DRAmount of those lines (negative)
            public decimal StoredCr;     // sum of CRAmount (positive)
            public int Removed;          // Exclude: vouchers whose rows were removed in this run
            public int NotStored;        // Exclude: vouchers changed in Tally and not stored in this run
        }

        public readonly Dictionary<string, Row> Rows = new Dictionary<string, Row>(StringComparer.OrdinalIgnoreCase);
        /// <summary>GUID -> reason, for every non-accounting voucher seen in this run.</summary>
        public readonly Dictionary<string, string> ReasonByGuid = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public Row Get(string reason)
        {
            Row r;
            if (!Rows.TryGetValue(reason, out r)) Rows[reason] = r = new Row { Reason = reason };
            return r;
        }

        public int Vouchers { get { return Rows.Values.Sum(r => r.InTally); } }

        static string A(decimal v) { return v.ToString("0.00", CultureInfo.InvariantCulture); }

        /// <summary>What was found for one reason (before anything is removed).</summary>
        public static string Describe(Row r)
        {
            return r.Reason + " (" + string.Join(", ", r.TypeNames) + "): " + r.InTally + " voucher(s) in Tally, " + r.Stored + " stored in Balantro with " +
                   r.StoredLines + " line(s) (Dr " + A(r.StoredDr) + ", Cr " + A(r.StoredCr) + ")";
        }

        /// <summary>One line per reason, for the run report / log. exclude = after the removal of this run.</summary>
        public IEnumerable<string> Lines(bool exclude)
        {
            foreach (var r in Rows.Values.OrderBy(x => x.Reason, StringComparer.OrdinalIgnoreCase))
                yield return Describe(r) + (exclude ? "; removed now: " + r.Removed + (r.NotStored > 0 ? ", not stored: " + r.NotStored : "")
                                                    : "; nothing changed (would be removed with NonAccountingVouchers = Exclude)");
        }
    }

    /// <summary>1.7.14: one stored voucher that is a non-accounting candidate, with its stored VchHistory lines.</summary>
    public sealed class NonAccCandidate
    {
        public string Guid = "", Reason = "", VchType = "", VchNo = "", DateText = "";
        public readonly List<ReconcileLine> Lines = new List<ReconcileLine>();
        public readonly Dictionary<int, decimal> NetByLedger = new Dictionary<int, decimal>();
        public decimal Dr { get { return Lines.Sum(l => l.Dr); } }
        public decimal Cr { get { return Lines.Sum(l => l.Cr); } }

        public void Add(ReconcileLine l)
        {
            Lines.Add(l);
            decimal cur;
            NetByLedger[l.LedgerId] = (NetByLedger.TryGetValue(l.LedgerId, out cur) ? cur : 0) + l.Dr + l.Cr;
        }
    }

    /// <summary>1.7.14: what the proof decided for one candidate.</summary>
    public sealed class NonAccDecision
    {
        public NonAccCandidate Voucher;
        public bool Remove;
        /// <summary>why it is removed (the ledgers it makes agree) or why it is kept</summary>
        public string Why = "";
    }

    /// <summary>
    /// 1.7.14: decides which non-accounting candidates may be removed, from the ledger balances alone (pure; no database, no Tally).
    ///
    /// diff[ledger] = Balantro (opening + stored lines of the year) - Tally closing balance (debit negative, credit positive).
    /// Removing a voucher subtracts its net per ledger. A set S of candidates is VALID when, for every ledger any voucher of S touches,
    /// diff - net(S) is 0 to the paisa (and the ledger has a Tally balance). Candidates sharing ledgers are decided together
    /// (connected components); in each component the largest valid set is removed, but only when it is the ONLY valid set of that
    /// size (otherwise the balances cannot tell which vouchers Tally leaves out, and nothing of the component is removed).
    /// Components of up to MaxVouchersExact vouchers are searched voucher by voucher; bigger ones by reason (all Sales Orders together,
    /// all post-dated together, ...). Nothing that matches Tally now can be made to stop matching: a voucher touching a matching ledger
    /// only stays valid if its net on that ledger is 0.
    /// </summary>
    public static class NonAccountingProof
    {
        public const decimal Paisa = 0.005m;
        public const int MaxVouchersExact = 16, MaxReasonGroups = 12;

        public static List<NonAccDecision> Decide(IDictionary<int, decimal> diff, ICollection<NonAccCandidate> candidates, ICollection<int> skipLedgers,
                                                  Func<int, string> ledgerName)
        {
            var o = new List<NonAccDecision>();
            if (candidates.Count == 0) return o;
            Func<int, string> nm = id => { string n = ledgerName == null ? null : ledgerName(id); return string.IsNullOrEmpty(n) ? "ledger " + id : n; };
            var skip = new HashSet<int>(skipLedgers ?? new int[0]);
            // a voucher that changes no ledger balance cannot be proven either way: it is kept
            Func<NonAccCandidate, bool> moves = c => c.NetByLedger.Any(kv => !skip.Contains(kv.Key) && Math.Abs(kv.Value) >= Paisa);
            foreach (var c in candidates.Where(c => !moves(c)))
                o.Add(new NonAccDecision { Voucher = c, Remove = false, Why = "kept: its lines change no ledger balance, so the balances cannot show whether Tally counts it" });
            var list = candidates.Where(moves).OrderBy(c => c.Guid, StringComparer.OrdinalIgnoreCase).ToList();

            // components: candidates that share a ledger (the P&L ledger and other skipped ledgers do not join them)
            var parent = Enumerable.Range(0, list.Count).ToArray();
            Func<int, int> find = null;
            find = i => parent[i] == i ? i : (parent[i] = find(parent[i]));
            var firstByLedger = new Dictionary<int, int>();
            for (int i = 0; i < list.Count; i++)
                foreach (var l in list[i].NetByLedger.Keys)
                {
                    if (skip.Contains(l)) continue;
                    int j;
                    if (firstByLedger.TryGetValue(l, out j)) parent[find(i)] = find(j); else firstByLedger[l] = i;
                }
            var comps = Enumerable.Range(0, list.Count).GroupBy(i => find(i)).Select(g => g.Select(i => list[i]).ToList()).ToList();

            foreach (var comp in comps)
            {
                // units: single vouchers, or reason groups when the component is too big
                List<List<NonAccCandidate>> units;
                string unitWord;
                if (comp.Count <= MaxVouchersExact) { units = comp.Select(c => new List<NonAccCandidate> { c }).ToList(); unitWord = "voucher"; }
                else
                {
                    units = comp.GroupBy(c => c.Reason, StringComparer.OrdinalIgnoreCase).Select(g => g.ToList()).ToList();
                    unitWord = "group";
                }
                if (units.Count > MaxReasonGroups && unitWord == "group")
                {
                    foreach (var c in comp) o.Add(new NonAccDecision { Voucher = c, Remove = false, Why = "not proven: " + comp.Count + " connected candidates of " + units.Count + " kinds are too many to decide from the balances" });
                    continue;
                }
                var ledgers = new HashSet<int>(comp.SelectMany(c => c.NetByLedger.Keys).Where(l => !skip.Contains(l)));
                int best = 0, bestCount = 0;
                long bestMask = 0;
                long total = 1L << units.Count;
                for (long mask = 1; mask < total; mask++)
                {
                    var net = new Dictionary<int, decimal>();
                    int size = 0;
                    for (int u = 0; u < units.Count; u++)
                    {
                        if ((mask & (1L << u)) == 0) continue;
                        foreach (var c in units[u])
                        {
                            size++;
                            foreach (var kv in c.NetByLedger)
                            {
                                if (skip.Contains(kv.Key)) continue;
                                decimal cur;
                                net[kv.Key] = (net.TryGetValue(kv.Key, out cur) ? cur : 0) + kv.Value;
                            }
                        }
                    }
                    bool valid = true;
                    foreach (var kv in net)
                    {
                        decimal d;
                        if (!diff.TryGetValue(kv.Key, out d)) { valid = false; break; }        // no Tally balance for this ledger: cannot prove
                        if (Math.Abs(d - kv.Value) >= Paisa) { valid = false; break; }
                    }
                    if (!valid) continue;
                    if (size > best) { best = size; bestCount = 1; bestMask = mask; }
                    else if (size == best) bestCount++;
                }
                if (best == 0)
                {
                    foreach (var c in comp) o.Add(new NonAccDecision { Voucher = c, Remove = false, Why = KeepWhy(c, diff, skip, nm) });
                    continue;
                }
                if (bestCount > 1)
                {
                    foreach (var c in comp) o.Add(new NonAccDecision { Voucher = c, Remove = false, Why = "not proven: " + bestCount + " different sets of " + best + " candidate voucher(s) would each make the ledgers agree with Tally; the balances cannot tell which one Tally leaves out" });
                    continue;
                }
                var chosen = new HashSet<NonAccCandidate>();
                for (int u = 0; u < units.Count; u++) if ((bestMask & (1L << u)) != 0) foreach (var c in units[u]) chosen.Add(c);
                foreach (var c in comp)
                {
                    if (chosen.Contains(c))
                    {
                        var parts = c.NetByLedger.Where(kv => !skip.Contains(kv.Key)).OrderBy(kv => nm(kv.Key), StringComparer.OrdinalIgnoreCase)
                                     .Select(kv => nm(kv.Key) + " " + A(diff[kv.Key]) + " -> 0").ToList();
                        o.Add(new NonAccDecision { Voucher = c, Remove = true, Why = "proven: with " + (chosen.Count == 1 ? "it" : "the " + chosen.Count + " vouchers decided together") + " left out, every ledger touched agrees with Tally (difference before: " + string.Join("; ", parts) + ")" });
                    }
                    else o.Add(new NonAccDecision { Voucher = c, Remove = false, Why = KeepWhy(c, diff, skip, nm) });
                }
            }
            return o;
        }

        static string KeepWhy(NonAccCandidate c, IDictionary<int, decimal> diff, HashSet<int> skip, Func<int, string> nm)
        {
            foreach (var kv in c.NetByLedger.OrderBy(k => nm(k.Key), StringComparer.OrdinalIgnoreCase))
            {
                if (skip.Contains(kv.Key)) continue;
                decimal d;
                if (!diff.TryGetValue(kv.Key, out d)) return "kept: " + nm(kv.Key) + " has no Tally balance to prove it against";
                if (Math.Abs(d) < Paisa) return "kept: Tally counts it - " + nm(kv.Key) + " agrees with Tally now and would differ by " + A(-kv.Value) + " without it";
            }
            return "kept: leaving it out does not make its ledgers agree with Tally (their differences have another cause)";
        }

        static string A(decimal v) { return v.ToString("0.00", CultureInfo.InvariantCulture); }
    }
}
