using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using BalantroConnector.Store;

namespace BalantroConnector.Sync
{
    /// <summary>
    /// 1.7.13 (Report B, R4): the reconciliation of one ledger that does not add up to Tally's closing balance after Pull Vouchers.
    /// Amounts use the stored convention: debit negative, credit positive (a negative balance is Dr).
    ///
    ///   calculated closing = Balantro opening + Dr movement + Cr movement     (Dr movement is negative)
    ///   difference         = calculated closing - Tally closing
    ///
    /// A ledger mismatch is NOT a failed voucher: every voucher was saved; the ledger's total differs. The likely cause is named
    /// only when the figures prove it (to the paisa): the opening held by 1.5.1, the non-accounting vouchers stored for this
    /// ledger, or both. Otherwise the voucher-level comparison (Reconcile, tab 6: missing in Balantro / missing in Tally /
    /// amount differences per voucher) is the next step; this check reads no voucher list from Tally per ledger.
    /// Pure: no database, no Tally (tested on its own).
    /// </summary>
    public sealed class LedgerCheckRow
    {
        public int LedgerId;
        public string Name = "";
        public decimal? TallyOpening;            // null = the balances were not read from Tally in this run (unchanged since the last complete run)
        public decimal BalantroOpening;
        public decimal DrMovement;               // sum of DRAmount (<= 0)
        public decimal CrMovement;               // sum of CRAmount (>= 0)
        public bool MovementSplit = true;        // false = only the net movement was available
        public decimal Calculated;
        public decimal TallyClosing;
        public decimal Difference;
        public int Lines;
        /// <summary>vchType -> [lines, Dr, Cr] of the stored lines</summary>
        public readonly SortedDictionary<string, decimal[]> ByType = new SortedDictionary<string, decimal[]>(StringComparer.OrdinalIgnoreCase);
        public int NonAccountingLines;
        public decimal NonAccountingNet;
        public readonly SortedSet<string> NonAccountingReasons = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        public string Cause = "";

        public decimal? OpeningDifference { get { return TallyOpening.HasValue ? (decimal?)(BalantroOpening - TallyOpening.Value) : null; } }

        static string A(decimal v) { return v.ToString("0.00", CultureInfo.InvariantCulture); }
        static string Side(decimal v) { return v < 0 ? " Dr" : v > 0 ? " Cr" : ""; }
        static string Bal(decimal v) { return A(Math.Abs(v)) + Side(v); }

        public string Types()
        {
            return string.Join("; ", ByType.Select(kv => kv.Key + ": " + kv.Value[0].ToString("0", CultureInfo.InvariantCulture) + " line(s) Dr " + A(-kv.Value[1]) + " Cr " + A(kv.Value[2])));
        }

        /// <summary>The text of the run report row.</summary>
        public string Text()
        {
            var sb = new StringBuilder();
            sb.Append("Tally opening ").Append(TallyOpening.HasValue ? Bal(TallyOpening.Value) : "not read in this run (unchanged since the last complete run)");
            sb.Append(" | Balantro opening ").Append(Bal(BalantroOpening));
            if (MovementSplit) sb.Append(" | Dr movement ").Append(A(-DrMovement)).Append(" | Cr movement ").Append(A(CrMovement));
            else sb.Append(" | net movement ").Append(A(DrMovement + CrMovement));
            sb.Append(" | calculated closing ").Append(Bal(Calculated));
            sb.Append(" | Tally closing ").Append(Bal(TallyClosing));
            sb.Append(" | difference ").Append(A(Difference));
            if (ByType.Count > 0) sb.Append(" | voucher types: ").Append(Types());
            if (NonAccountingLines > 0)
                sb.Append(" | non-accounting lines stored: ").Append(NonAccountingLines).Append(" (").Append(string.Join(", ", NonAccountingReasons)).Append(", net ").Append(A(NonAccountingNet)).Append(")");
            sb.Append(" | ").Append(Cause);
            return sb.ToString();
        }

        public static readonly string[] CsvHeader =
        {
            "LedgerId", "Ledger", "TallyOpening", "BalantroOpening", "DrMovement", "CrMovement", "CalculatedClosing", "TallyClosing", "Difference",
            "Lines", "VoucherTypes", "NonAccountingLines", "NonAccountingNet", "NonAccountingTypes", "Cause",
        };

        /// <summary>Signed amounts (debit negative), invariant culture.</summary>
        public string[] Csv()
        {
            return new[]
            {
                LedgerId.ToString(CultureInfo.InvariantCulture), Name, TallyOpening.HasValue ? A(TallyOpening.Value) : "", A(BalantroOpening),
                MovementSplit ? A(DrMovement) : "", MovementSplit ? A(CrMovement) : "", A(Calculated), A(TallyClosing), A(Difference),
                Lines.ToString(CultureInfo.InvariantCulture), Types(), NonAccountingLines.ToString(CultureInfo.InvariantCulture), A(NonAccountingNet),
                string.Join(", ", NonAccountingReasons), Cause,
            };
        }
    }

    public static class LedgerCheck
    {
        const decimal Paisa = 0.01m;

        /// <summary>
        /// Builds the row of one ledger. lines = its stored lines of the year (null = not available: net movement only);
        /// nonAccounting = voucher GUID -> reason for the non-accounting vouchers known in this run.
        /// </summary>
        public static LedgerCheckRow Build(int ledgerId, string name, OpClRec opcl, decimal? tallyOpening, decimal netMovement,
                                           IEnumerable<ReconcileLine> lines, IDictionary<string, string> nonAccounting)
        {
            var r = new LedgerCheckRow { LedgerId = ledgerId, Name = name ?? ("ledger id " + ledgerId), TallyOpening = tallyOpening,
                                         BalantroOpening = opcl.Opening, TallyClosing = opcl.Closing };
            if (lines == null)
            {
                r.MovementSplit = false;
                r.DrMovement = netMovement < 0 ? netMovement : 0;
                r.CrMovement = netMovement > 0 ? netMovement : 0;
            }
            else
            {
                foreach (var l in lines)
                {
                    r.Lines++;
                    r.DrMovement += l.Dr;
                    r.CrMovement += l.Cr;
                    decimal[] t;
                    string type = string.IsNullOrEmpty(l.VchType) ? "(no type)" : l.VchType;
                    if (!r.ByType.TryGetValue(type, out t)) r.ByType[type] = t = new decimal[3];
                    t[0]++;
                    t[1] += l.Dr;
                    t[2] += l.Cr;
                    string reason;
                    if (nonAccounting != null && !string.IsNullOrEmpty(l.Guid) && nonAccounting.TryGetValue(l.Guid, out reason))
                    {
                        r.NonAccountingLines++;
                        r.NonAccountingNet += l.Dr + l.Cr;
                        r.NonAccountingReasons.Add(reason);
                    }
                }
            }
            r.Calculated = r.BalantroOpening + r.DrMovement + r.CrMovement;
            r.Difference = r.Calculated - r.TallyClosing;
            r.Cause = Cause(r);
            return r;
        }

        static bool Same(decimal a, decimal b) { return Math.Abs(a - b) < Paisa; }

        /// <summary>The cause, named only when the figures account for the whole difference.</summary>
        public static string Cause(LedgerCheckRow r)
        {
            decimal op = r.OpeningDifference ?? 0;
            bool opDiff = r.OpeningDifference.HasValue && Math.Abs(op) >= Paisa;
            bool na = r.NonAccountingLines > 0 && Math.Abs(r.NonAccountingNet) >= Paisa;
            if (opDiff && Same(r.Difference, op))
                return "cause: the opening saved in Balantro differs from Tally's (held opening: confirm it on the screen)";
            if (na && Same(r.Difference, r.NonAccountingNet))
                return "cause: non-accounting vouchers stored for this ledger (they do not count in Tally; see NonAccountingVouchers)";
            if (opDiff && na && Same(r.Difference, op + r.NonAccountingNet))
                return "cause: the held opening and the non-accounting vouchers stored for this ledger together";
            return "cause not found from the totals: run Reconcile (tab 6) for the voucher-level list - vouchers missing in Balantro, " +
                   "missing in Tally or with different amounts";
        }
    }
}
