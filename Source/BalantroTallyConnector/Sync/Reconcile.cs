using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using BalantroConnector.Auth;
using BalantroConnector.Store;
using TallySync;

namespace BalantroConnector.Sync
{
    /// <summary>
    /// 1.6.0 (Phase 5.1): reconciliation of one client, Tally company and financial year (or a period inside it)
    /// between TallyPrime and Balantro.
    ///
    /// READ-ONLY against financial data. It reads Tally (vouchers, ledgers, stock) and the Balantro tables
    /// (VchHistory, LedgerOpClBalance, DailyStock, LedgerMaster, StockItemMaster, YearMaster). It writes ONLY its own
    /// rows in dbo.TallyReconciliationRun / dbo.TallyReconciliationItem (through IReconcileStore, which has no method
    /// for anything else) and the usual TallyConnectorRun entry. It never pulls, pushes, repairs or deletes.
    ///
    /// Started only by the operator: "Run requested" (a website request) or "Reconcile this year" on tab 6.
    /// No automatic execution.
    /// </summary>
    public sealed partial class Connector
    {
        /// <summary>Approved limit of difference rows per run; more = is_truncated = 1 (counts stay exact).</summary>
        public const int ReconcileMaxItems = 50000;
        /// <summary>The limit used (.config ReconcileMaxItems, 1 to 50,000; a lower value is only for testing the truncation).</summary>
        public int ReconcileItemLimit = ReconcileMaxItems;
        int ItemLimit { get { return Math.Max(1, Math.Min(ReconcileMaxItems, ReconcileItemLimit)); } }
        /// <summary>.config ReconcileStockDays = All: every day of the period; default MonthEnds: opening day, month ends and the last day.</summary>
        public bool ReconcileStockAllDays;
        /// <summary>Difference rows also listed in the run report / run log (the full list is in the reconciliation tables).</summary>
        const int ReconcileIssuesInReport = 200;

        long reconcileActiveRunId;
        /// <summary>Runs this connector could not close (database unreachable at the end): closed at the next ReconcileList.</summary>
        readonly List<KeyValuePair<long, string>> reconcileUnclosed = new List<KeyValuePair<long, string>>();

        IReconcileStore Rec { get { return Db as IReconcileStore; } }

        // 1.7.9: ConnectorVersion is defined once, in PushSync.cs (this partial class had an identical copy: CS0102 / CS0229)

        public sealed class ReconcileOverview
        {
            public string Problem;
            public int Interrupted;
            public List<ReconcileRunRow> Runs = new List<ReconcileRunRow>();
            public int Requested { get { return Runs.Count(r => r.Status == "Requested"); } }
        }

        sealed class ReconcileInconsistentException : Exception
        {
            public readonly ReconcileSummary Summary;
            public ReconcileInconsistentException(ReconcileSummary s, string m) : base(m) { Summary = s; }
        }

        // ======================================================================== list

        /// <summary>
        /// The open requests and the last runs of the connected client and company. Runs this computer left Running
        /// (connector closed or crashed) become Failed "interrupted", so nothing stays stuck in Running.
        /// </summary>
        public ReconcileOverview ReconcileList(Session s)
        {
            if (s == null || s.Party == null) throw new TallySyncException("Connect to the company first.");
            RequireLogin(s.Party.Id);
            var o = new ReconcileOverview();
            if (Rec == null) { o.Problem = "This database store does not support reconciliation."; return o; }
            o.Problem = Rec.ReconcileTablesProblem();
            if (o.Problem != null) return o;
            lock (reconcileUnclosed)
            {
                foreach (var u in reconcileUnclosed.ToList())
                {
                    try
                    {
                        Rec.ReconcileEnd(u.Key, "Failed", u.Value, null);   // false = it was already closed: fine
                        reconcileUnclosed.Remove(u);
                        Info("Reconciliation #" + u.Key + " closed as Failed now that the database is reachable.");
                    }
                    catch (Exception ex) { Info("Reconciliation #" + u.Key + " still cannot be closed: " + ex.Message); }
                }
            }
            o.Interrupted = Rec.ReconcileMarkInterrupted(s.Party.Id, Environment.MachineName, reconcileActiveRunId);
            if (o.Interrupted > 0) Info("Reconciliation: " + o.Interrupted + " run(s) left Running by this computer were marked Failed (interrupted).");
            o.Runs = Rec.ReconcileRuns(s.Party.Id, s.Company.GUID, 20);
            return o;
        }

        /// <summary>
        /// A run left Running after the connector crashed (its run-log entry stays Running too, so the automatic sweep
        /// waits 6 hours): the operator confirms that no connector is working on it and it becomes Failed. Only a run of
        /// the connected client and company, and never the run this connector is working on. Writes only that run row.
        /// </summary>
        public string ReconcileRelease(Session s, long runId)
        {
            if (s == null || s.Party == null) throw new TallySyncException("Connect to the company first.");
            RequireLogin(s.Party.Id);
            var rec = Rec;
            if (rec == null || rec.ReconcileTablesProblem() != null) throw new TallySyncException("Reconciliation is not available in this database.");
            if (runId == reconcileActiveRunId) throw new TallySyncException("Run #" + runId + " is being worked on by this connector. Use Stop instead.");
            var run = rec.ReconcileRunById(runId);
            if (run == null || run.PartyId != s.Party.Id || !Util.EqualFold(run.CompanyGuid, s.Company.GUID))
                throw new TallySyncException("Run #" + runId + " is not a run of this client and company.");
            if (run.Status != "Running") throw new TallySyncException("Run #" + runId + " is " + run.Status + ", not Running.");
            string msg = "Released by " + auth.Email + " on " + Environment.MachineName + ": the run was left Running (connector closed or crashed on " +
                         (run.Machine == "" ? "?" : run.Machine) + "). Nothing was saved from it.";
            if (!rec.ReconcileEnd(runId, "Failed", msg, null)) throw new TallySyncException("Run #" + runId + " ended meanwhile.");
            Info("Reconciliation #" + runId + ": " + msg);
            return "Run #" + runId + " is now Failed. It can be requested again.";
        }

        // ======================================================================== run

        /// <summary>
        /// Runs one reconciliation: a website request (requestId) or, without one, the session's year with the given scope.
        /// Always ends the run as Done, Inconsistent, Failed or Cancelled - never leaves it Running after a handled error.
        /// </summary>
        public SyncReport Reconcile(Session s, long? requestId, string scope, CancellationToken ct)
        {
            if (s == null || s.Party == null) throw new TallySyncException("Connect to the company first.");
            string label = requestId.HasValue ? "Reconcile request #" + requestId.Value : "Reconcile " + (s.Year == null ? "?" : s.Year.StrYear);
            return Run(s, label, ct, rep =>
            {
                var rec = Rec;
                if (rec == null) { rep.Fail("This database store does not support reconciliation."); return; }
                string problem = rec.ReconcileTablesProblem();
                if (problem != null) { rep.Fail(problem); return; }

                string other = rec.OtherConnectorActionRunning(s.Party.Id, rep.RunId);
                if (other != null) { rep.Fail("Another connector action is running for this client: " + other + ". Reconcile when it has ended."); return; }

                var who = new ReconcileRunner
                {
                    UserId = auth.UserId, Email = auth.Email, Machine = Environment.MachineName, IpAddress = LocalIp(),
                    Version = ConnectorVersion, ConnectorRunId = rep.RunId,
                };

                ReconcileRunRow run;
                if (requestId.HasValue)
                {
                    run = rec.ReconcileRunById(requestId.Value);
                    if (run == null) { rep.Fail("Reconciliation request #" + requestId.Value + " does not exist."); return; }
                    if (run.PartyId != s.Party.Id || !Util.EqualFold(run.CompanyGuid, s.Company.GUID))
                    { rep.Fail("Request #" + run.Id + " is for another client or Tally company. Connect to that company to run it. Nothing was changed."); return; }
                    if (run.Status != "Requested")
                    { rep.Fail("Request #" + run.Id + " is " + run.Status + ", not Requested. Refresh the list."); return; }
                    if (!rec.ReconcileClaim(run.Id, s.Party.Id, s.Company.GUID, who))
                    { rep.Fail("Request #" + run.Id + " was taken or changed meanwhile (another connector?). Refresh the list."); return; }
                    run.Status = "Running";
                    Info("Reconciliation request #" + run.Id + " taken (requested by " + (run.RequestedByEmail == "" ? "?" : run.RequestedByEmail) + ").");
                }
                else
                {
                    RequireYear(s);
                    run = new ReconcileRunRow
                    {
                        PartyId = s.Party.Id, CompanyGuid = s.Company.GUID, CompanyName = s.Company.Name, YearId = s.Year.Id, StrYear = s.Year.StrYear,
                        DateFrom = s.Year.From, DateTo = s.Year.To, Scope = NormaliseScope(scope), Status = "Running", RequestedFrom = "Connector",
                    };
                    try { run.Id = rec.ReconcileCreateRunning(run, who); }
                    catch (ReconcileBusyException ex) { rep.Fail(ex.Message); return; }
                    Info("Reconciliation run #" + run.Id + " started for " + run.StrYear + " (" + run.Scope + ").");
                }

                reconcileActiveRunId = run.Id;
                rep.Count("Reconciliation run id", (int)Math.Min(int.MaxValue, run.Id));
                ReconcileSummary partial = null;
                try
                {
                    if (!run.YearId.HasValue)
                        throw new TallySyncException("Request #" + run.Id + " has no financial year; requests by date range only are not supported in connector " + ConnectorVersion + ".");
                    var y = Db.Years(s.Party.Id).FirstOrDefault(x => x.Id == run.YearId.Value);
                    if (y == null) throw new TallySyncException("YearMaster row " + run.YearId.Value + " of this client was not found.");
                    if (!string.IsNullOrEmpty(run.StrYear) && run.StrYear != y.StrYear)
                        throw new TallySyncException("The request names year " + run.StrYear + " but YearMaster row " + y.Id + " is " + y.StrYear + ".");
                    if (run.DateFrom.Date < y.From || run.DateTo.Date > y.To || run.DateTo.Date < run.DateFrom.Date)
                        throw new TallySyncException("The period " + run.DateFrom.ToString("dd-MM-yyyy") + " to " + run.DateTo.ToString("dd-MM-yyyy") + " is not inside " + y.StrYear + ".");

                    var result = ReconcileCore(s, run, y, rep, ct, out partial);
                    rec.ReconcileFinish(run.Id, result.Item1, result.Item2);
                    ReportReconcile(run, result.Item1, result.Item2, rep);
                }
                catch (OperationCanceledException)
                {
                    EndRun(rec, run.Id, "Cancelled", "Stopped by the operator. No difference was saved.", partial, rep);
                    rep.Fail("Reconciliation #" + run.Id + " stopped by the operator.");
                }
                catch (ReconcileInconsistentException ex)
                {
                    EndRun(rec, run.Id, "Inconsistent", ex.Message, ex.Summary, rep);
                    rep.Fail(ex.Message);
                }
                catch (TallyOfflineException ex)
                {
                    EndRun(rec, run.Id, "Failed", "Tally not reachable: " + ex.Message, partial, rep);
                    rep.Fail(ex.Message);
                }
                catch (Exception ex)
                {
                    Info("ERROR reconciliation #" + run.Id + ": " + ex);
                    EndRun(rec, run.Id, "Failed", ex.Message, partial, rep);
                    rep.Fail("Reconciliation #" + run.Id + " failed: " + ex.Message);
                }
                finally
                {
                    reconcileActiveRunId = 0;
                }
            });
        }

        void EndRun(IReconcileStore rec, long runId, string status, string message, ReconcileSummary partial, SyncReport rep)
        {
            try
            {
                if (!rec.ReconcileEnd(runId, status, message, partial))
                    rep.Warnings.Add("Run #" + runId + " was no longer Running when it was closed as " + status + ".");
                Info("Reconciliation #" + runId + ": " + status + " - " + message);
            }
            catch (Exception ex)
            {
                // the database is not reachable: the run stays Running until the next list on this computer marks it interrupted
                rep.Warnings.Add("Run #" + runId + " could not be closed as " + status + " (" + ex.Message + "). This connector closes it as Failed the next time tab 6 is refreshed (or use Release stuck run).");
                lock (reconcileUnclosed)
                    reconcileUnclosed.Add(new KeyValuePair<long, string>(runId, status + " (closed late: the database was not reachable when the run ended): " + message));
                Info("ERROR closing reconciliation #" + runId + ": " + ex.Message);
            }
        }

        static string NormaliseScope(string scope)
        {
            var parts = (scope ?? "").Split(',').Select(x => x.Trim()).ToList();
            var o = new List<string>();
            foreach (var a in new[] { "Vouchers", "Ledgers", "Stock" }) if (parts.Any(p => Util.EqualFold(p, a))) o.Add(a);
            if (o.Count == 0) throw new TallySyncException("Choose what to reconcile (vouchers, ledgers and/or stock).");
            return string.Join(",", o);
        }

        void ReportReconcile(ReconcileRunRow run, ReconcileSummary sum, List<ReconcileItem> items, SyncReport rep)
        {
            Action<string, int?> c = (k, v) => { if (v.HasValue) rep.Count(k, v.Value); };
            c("Vouchers in Tally", sum.VouchersTally); c("Vouchers in Balantro", sum.VouchersBalantro); c("Vouchers matched", sum.VouchersMatched);
            c("Missing in Balantro", sum.VouchersMissingInBalantro); c("Missing in Tally", sum.VouchersMissingInTally); c("Vouchers with differences", sum.VouchersMismatch);
            c("Modified in Tally since the pull", sum.VouchersModified); c("Duplicates", sum.VouchersDuplicate); c("Lines without GUID", sum.VouchersUnmatchedGuid);
            c("Ledgers compared", sum.LedgersCompared); c("Ledgers matched", sum.LedgersMatched); c("Ledgers with differences", sum.LedgersMismatch);
            c("Stock days compared", sum.StockDaysCompared); c("Stock days with differences", sum.StockDaysMismatch);
            c("Stock items compared", sum.StockItemsCompared); c("Stock items with differences", sum.StockItemsMismatch);
            rep.Count("Difference rows saved", items.Count);
            if (sum.IsTruncated) rep.Warnings.Add("More than " + items.Count + " differences: only the first " + items.Count + " were saved (is_truncated = 1). The counts are complete.");
            if (!string.IsNullOrEmpty(sum.Message)) rep.Warnings.Add(sum.Message);
            foreach (var it in items.Take(ReconcileIssuesInReport))
                rep.Issue(it.Area, it.TallyGuid ?? it.LedgerName ?? it.StockItem ?? "", it.Issue,
                          Util.FirstNonEmpty(it.VchType ?? "", "") + (it.VchNo != null ? " " + it.VchNo : "") + (it.LedgerName != null ? " " + it.LedgerName : "") +
                          (it.StockItem != null ? " " + it.StockItem : "") + (it.Difference.HasValue ? " difference " + it.Difference.Value.ToString("0.000", Util.Inv) : ""));
            Info("Reconciliation #" + run.Id + " " + sum.Status + ": match " + (sum.MatchPercent.HasValue ? sum.MatchPercent.Value.ToString("0.00", Util.Inv) + " %" : "n/a") +
                 ", " + items.Count + " difference row(s)" + (sum.IsTruncated ? " (truncated)" : "") + ".");
        }

        // ======================================================================== core

        sealed class TallyLedger
        {
            public string Key = "", Name = "", Parent = "", Guid = "";
            public int? Id;
            public bool IsTax;
            public decimal? Opening;
            public decimal Closing;
        }

        sealed class TallyVch
        {
            public string Guid = "", Type = "", No = "", Party = "";
            public DateTime Date;
            public long Alter;
            public decimal Dr, Cr;
            public readonly Dictionary<string, decimal> ByKey = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        }

        sealed class BalVch
        {
            public string Guid = "", Type = "", No = "", DateText = "";
            public DateTime? Date;
            public bool DateValid;
            public long Alter;
            public decimal Dr, Cr;
            public readonly Dictionary<string, decimal> ByKey = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
            public readonly HashSet<string> Accounts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        sealed class BalSnap
        {
            public List<ReconcileLine> Lines;
            public Dictionary<int, OpClRec> OpCl;
            public Dictionary<DateTime, decimal?> Daily;
            public List<StockRec> Items;
            public Dictionary<string, string> OtherYears;
        }

        static string LKey(int id) { return "L" + id.ToString(CultureInfo.InvariantCulture); }

        Tuple<ReconcileSummary, List<ReconcileItem>> ReconcileCore(Session s, ReconcileRunRow run, YearInfo y, SyncReport rep, CancellationToken ct, out ReconcileSummary partialOut)
        {
            var co = s.Company;
            var rec = Rec;
            var sum = new ReconcileSummary();
            partialOut = sum;
            var items = new List<ReconcileItem>();
            int limit = ItemLimit;
            Action<ReconcileItem> add = item => { if (items.Count < limit) items.Add(item); else sum.IsTruncated = true; };
            var notes = new List<string>();

            bool fullYear = run.DateFrom.Date == y.From && run.DateTo.Date == y.To;
            bool doV = run.Has("Vouchers"), doL = run.Has("Ledgers"), doS = run.Has("Stock");
            DateTime from = run.DateFrom.Date, to = run.DateTo.Date;
            sum.TallyCountersBefore = "vch:" + co.AltVchId + "|mst:" + co.AltMstId;

            // ---- masters of Balantro used to map Tally names / GUIDs to LedgerMaster ids (read only)
            var ledgers = Db.Ledgers(s.Party.Id);
            var idByGuid = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var nameById = new Dictionary<int, string>();
            foreach (var l in ledgers.OrderBy(l => l.Id))
            {
                if (l.Guid != "" && !idByGuid.ContainsKey(l.Guid)) idByGuid[l.Guid] = l.Id;
                nameById[l.Id] = l.Name;
            }

            // ================================================================ 1. Tally (read only)
            var tLedgers = new Dictionary<string, TallyLedger>(StringComparer.OrdinalIgnoreCase);
            var keyByName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var tVch = new Dictionary<string, TallyVch>(StringComparer.OrdinalIgnoreCase);
            var tCancelled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            reconNonAcc = new HashSet<string>(StringComparer.OrdinalIgnoreCase);   // 1.7.14
            if (doV || doL)
            {
                Step("Reconcile: reading ledgers from Tally", 0, 0);
                var tree = LoadGroupTree(s, ct, rep);
                ReadTallyLedgers(s, y, fullYear, tree, idByGuid, tLedgers, keyByName, ct);
                Step("Reconcile: reading vouchers from Tally", 0, 0);
                ReadTallyVouchers(s, from, to, keyByName, tVch, tCancelled, ct);
                Info("Reconcile: Tally has " + tVch.Count + " voucher(s) in " + from.ToString("dd-MM-yyyy") + " to " + to.ToString("dd-MM-yyyy") +
                     " (" + tCancelled.Count + " cancelled/optional not counted), " + tLedgers.Count + " ledger(s).");
            }

            bool stockByHand = s.Party.StockManagement;
            var stockDays = new List<DateTime>();
            var tStock = new Dictionary<DateTime, decimal>();
            bool compareItems = doS && !stockByHand && DateTime.Today >= from && DateTime.Today <= to;
            Dictionary<string, DataRow> tItems = null;
            if (doS && !stockByHand)
            {
                stockDays = ReconcileStockDaysList(y, from, to, fullYear);
                int n = 0;
                foreach (var d in stockDays)
                {
                    ct.ThrowIfCancellationRequested();
                    Step("Reconcile: stock value from Tally", ++n, stockDays.Count);
                    tStock[d] = StockValueOn(co.Name, d, ct);
                }
                if (compareItems)
                {
                    var res = Tally.FetchMasters(co.Name, new SyncPoint { MasterAlterID = 0, CompanyGUID = co.GUID }, new[] { TallySchema.StockItem }, ct);
                    rep.Warnings.AddRange(res.Warnings);
                    tItems = new Dictionary<string, DataRow>(StringComparer.OrdinalIgnoreCase);
                    foreach (DataRow r in res.Data.Tables[TallySchema.StockItem].Rows)
                    {
                        string g = Util.Str(r, "GUID");
                        if (g != "") tItems[g] = r;
                    }
                }
            }

            var co2 = Tally.Tally.Company(ct, co.Name);
            sum.TallyCountersAfter = "vch:" + co2.AltVchId + "|mst:" + co2.AltMstId;
            sum.TallyReadAtUtc = DateTime.UtcNow;
            if (sum.TallyCountersAfter != sum.TallyCountersBefore)
                notes.Add("Tally was changed while it was read (" + sum.TallyCountersBefore + " -> " + sum.TallyCountersAfter + "); vouchers changed meanwhile may show as differences. Run it again for a clean result.");

            // ================================================================ 2. Balantro (read only, consistent by fingerprint)
            BalSnap b = null;
            for (int attempt = 1; attempt <= 3 && b == null; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                Step("Reconcile: reading Balantro", attempt, 3);
                string fb = rec.ReconcileFingerprint(s.Party.Id, y.Id);
                var snap = new BalSnap
                {
                    Lines = rec.ReconcileLines(s.Party.Id, y.Id),
                    OpCl = Db.OpCl(s.Party.Id, y.Id),
                    Daily = doS ? Db.DailyStockOfYear(s.Party.Id, y.Id) : new Dictionary<DateTime, decimal?>(),
                    Items = compareItems ? Db.StockItems(s.Party.Id) : new List<StockRec>(),
                    OtherYears = doV ? rec.ReconcileGuidsInOtherYears(s.Party.Id, y.Id) : new Dictionary<string, string>(),
                };
                string fa = rec.ReconcileFingerprint(s.Party.Id, y.Id);
                sum.FingerprintBefore = fb;
                sum.FingerprintAfter = fa;
                if (fb == fa) b = snap;
                else Info("Reconcile: Balantro data of " + y.StrYear + " changed while it was read (attempt " + attempt + " of 3).");
            }
            if (b == null)
                throw new ReconcileInconsistentException(sum, "Balantro data of " + y.StrYear + " changed while it was read, 3 times (a pull or delete running?). No result was saved; run it again when nothing else runs.");
            sum.BalantroReadAtUtc = DateTime.UtcNow;

            // ================================================================ 3. year state
            int lineCount = b.Lines.Count, opclCount = b.OpCl.Count, dailyCount = b.Daily.Count;
            if (lineCount == 0 && opclCount == 0 && dailyCount == 0)
            {
                add(new ReconcileItem
                {
                    Area = "Voucher", Issue = "YearNotPulled",
                    Details = Json.Obj("year", y.StrYear, "vouchers_in_tally", tVch.Count, "note", "Nothing of this year is in Balantro (never pulled, or deleted). Pull it first; nothing was compared."),
                });
                sum.VouchersTally = doV ? (int?)tVch.Count : null;
                sum.VouchersBalantro = doV ? (int?)0 : null;
                sum.MatchPercent = null;
                notes.Add("Year not pulled: nothing compared.");
                sum.Message = string.Join(" ", notes);
                return Tuple.Create(sum, items);
            }

            // Balantro vouchers (grouped by GUID), dates parsed strictly and checked against the year
            var bVch = new Dictionary<string, BalVch>(StringComparer.OrdinalIgnoreCase);
            var noGuid = new List<ReconcileLine>();
            foreach (var l in b.Lines)
            {
                if (string.IsNullOrEmpty(l.Guid)) { noGuid.Add(l); continue; }
                BalVch v;
                if (!bVch.TryGetValue(l.Guid, out v))
                {
                    v = new BalVch { Guid = l.Guid, Type = l.VchType, No = l.VchNo, DateText = l.DateText };
                    v.Date = Dates.ParseVchText(l.DateText);
                    v.DateValid = v.Date.HasValue && v.Date.Value >= y.From && v.Date.Value <= y.To;
                    bVch[l.Guid] = v;
                }
                if (l.AlterId > v.Alter) v.Alter = l.AlterId;
                v.Dr += l.Dr;
                v.Cr += l.Cr;
                string k = LKey(l.LedgerId);
                decimal cur;
                v.ByKey[k] = (v.ByKey.TryGetValue(k, out cur) ? cur : 0) + l.Dr + l.Cr;
                v.Accounts.Add(l.Account);
                string nm;
                if (nameById.TryGetValue(l.LedgerId, out nm)) v.Accounts.Add(Limits.Fit(nm, Limits.Account));
            }
            // a voucher counts for the period when its (valid) date is inside it; a voucher with an invalid date counts only for a full-year run
            Func<BalVch, bool> inPeriod = v => v.DateValid ? (v.Date.Value >= from && v.Date.Value <= to) : fullYear;
            var bInRange = bVch.Values.Where(inPeriod).ToDictionary(v => v.Guid, StringComparer.OrdinalIgnoreCase);

            foreach (var v in bInRange.Values.Where(v => !v.DateValid))
                add(new ReconcileItem
                {
                    Area = "Voucher", Issue = "InvalidDate", TallyGuid = v.Guid, VchType = v.Type, VchNo = v.No, BalantroAlterId = (int)Math.Min(int.MaxValue, v.Alter),
                    Details = Json.Obj("raw_date", v.DateText, "reason", v.Date.HasValue ? "outside " + y.StrYear : "not a date in a known format"),
                });

            // per-voucher issues touching a ledger (for the ledger "source" hints)
            var issuesByKey = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            Action<IEnumerable<string>> touch = ks => { foreach (var k1 in ks) { int c1; issuesByKey[k1] = (issuesByKey.TryGetValue(k1, out c1) ? c1 : 0) + 1; } };

            // ================================================================ 4. vouchers
            int vMatched = 0, vMissB = 0, vMissT = 0, vMismatch = 0, vModified = 0, vDup = 0, vCompared = 0, vNonAccOut = 0;
            if (doV)
            {
                var all = new HashSet<string>(tVch.Keys, StringComparer.OrdinalIgnoreCase);
                all.UnionWith(bInRange.Keys);
                vCompared = all.Count;
                int done = 0;
                foreach (var g in all)
                {
                    if (++done % 500 == 0) { ct.ThrowIfCancellationRequested(); Step("Reconcile: comparing vouchers", done, all.Count); }
                    TallyVch t; BalVch bv;
                    bool inT = tVch.TryGetValue(g, out t), inB = bInRange.TryGetValue(g, out bv);
                    if (inT && !inB && reconNonAcc.Contains(g) && !bVch.ContainsKey(g))
                    {
                        // 1.7.14: a non-accounting candidate (Exclude with proof) not in Balantro: left out by the proof, not missing
                        vNonAccOut++;
                        continue;
                    }
                    if (inT && !inB)
                    {
                        vMissB++;
                        add(new ReconcileItem
                        {
                            Area = "Voucher", Issue = "MissingInBalantro", TallyGuid = g, VchType = t.Type, VchNo = t.No, VchDateTally = t.Date, TallyAlterId = t.Alter,
                            TallyValue = t.Cr, Details = Json.Obj("party", t.Party, "note", bVch.ContainsKey(g) ? "in Balantro with a date outside this period" : "not in VchHistory of " + y.StrYear),
                        });
                        touch(t.ByKey.Keys);
                        continue;
                    }
                    if (!inT && inB)
                    {
                        vMissT++;
                        add(new ReconcileItem
                        {
                            Area = "Voucher", Issue = "MissingInTally", TallyGuid = g, VchType = bv.Type, VchNo = bv.No, VchDateBalantro = bv.DateValid ? bv.Date : null,
                            BalantroAlterId = (int)Math.Min(int.MaxValue, bv.Alter), BalantroValue = bv.Cr,
                            Details = Json.Obj("note", tCancelled.Contains(g) ? "cancelled, optional or non-accounting (Exclude) in Tally (a pull removes it)" : "not in Tally for this period (deleted, moved or another company)"),
                        });
                        touch(bv.ByKey.Keys);
                        continue;
                    }

                    bool issue = false;
                    if (t.Alter > bv.Alter)
                    {
                        vModified++;
                        add(new ReconcileItem
                        {
                            Area = "Voucher", Issue = "Modified", TallyGuid = g, VchType = t.Type, VchNo = t.No, VchDateTally = t.Date,
                            VchDateBalantro = bv.DateValid ? bv.Date : null, TallyAlterId = t.Alter, BalantroAlterId = (int)Math.Min(int.MaxValue, bv.Alter),
                            Details = Json.Obj("note", "changed in Tally after the last pull; the next Pull Vouchers updates it"),
                        });
                    }
                    if (!Util.EqualFold(t.Type, bv.Type))
                    {
                        issue = true;
                        add(new ReconcileItem { Area = "Voucher", Issue = "TypeMismatch", TallyGuid = g, VchType = t.Type, VchNo = t.No, VchDateTally = t.Date, Details = Json.Obj("tally", t.Type, "balantro", bv.Type) });
                    }
                    if (!string.Equals((t.No ?? "").Trim(), (bv.No ?? "").Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        issue = true;
                        add(new ReconcileItem { Area = "Voucher", Issue = "NumberMismatch", TallyGuid = g, VchType = t.Type, VchNo = t.No, VchDateTally = t.Date, Details = Json.Obj("tally", t.No, "balantro", bv.No) });
                    }
                    if (bv.DateValid && bv.Date.Value != t.Date)
                    {
                        issue = true;
                        add(new ReconcileItem { Area = "Voucher", Issue = "DateMismatch", TallyGuid = g, VchType = t.Type, VchNo = t.No, VchDateTally = t.Date, VchDateBalantro = bv.Date });
                    }
                    if (t.Party != "")
                    {
                        string pk;
                        bool partyThere = bv.Accounts.Contains(Limits.Fit(t.Party, Limits.Account)) || (keyByName.TryGetValue(t.Party, out pk) && bv.ByKey.ContainsKey(pk));
                        if (!partyThere)
                        {
                            issue = true;
                            add(new ReconcileItem { Area = "Voucher", Issue = "PartyMismatch", TallyGuid = g, VchType = t.Type, VchNo = t.No, VchDateTally = t.Date, Details = Json.Obj("tally_party", t.Party, "note", "the Tally party ledger is not among the Balantro lines") });
                        }
                    }
                    // amounts per ledger (net), split into tax ledgers (Duties & Taxes) and the others
                    var keys = new HashSet<string>(t.ByKey.Keys, StringComparer.OrdinalIgnoreCase);
                    keys.UnionWith(bv.ByKey.Keys);
                    var diffs = new List<Tuple<string, decimal, decimal, bool>>();
                    foreach (var k in keys)
                    {
                        decimal tv, bvv;
                        t.ByKey.TryGetValue(k, out tv);
                        bv.ByKey.TryGetValue(k, out bvv);
                        if (Math.Abs(tv - bvv) < 0.005m) continue;
                        TallyLedger tl;
                        bool tax = tLedgers.TryGetValue(k, out tl) && tl.IsTax;
                        diffs.Add(Tuple.Create(k, tv, bvv, tax));
                    }
                    Func<string, string> kname = k =>
                    {
                        TallyLedger tl; int id; string nm;
                        if (tLedgers.TryGetValue(k, out tl)) return tl.Name;
                        if (k.StartsWith("L") && int.TryParse(k.Substring(1), out id) && nameById.TryGetValue(id, out nm)) return nm;
                        return k.StartsWith("N:") ? k.Substring(2) : k;
                    };
                    var other = diffs.Where(d => !d.Item4).ToList();
                    var taxd = diffs.Where(d => d.Item4).ToList();
                    if (other.Count > 0)
                    {
                        issue = true;
                        add(new ReconcileItem
                        {
                            Area = "Voucher", Issue = "AmountMismatch", TallyGuid = g, VchType = t.Type, VchNo = t.No, VchDateTally = t.Date,
                            TallyValue = t.Cr, BalantroValue = bv.Cr, Difference = t.Cr - bv.Cr,
                            Details = Json.Arr("ledgers", other.Select(d => Json.Obj("ledger", kname(d.Item1), "tally", d.Item2, "balantro", d.Item3, "difference", d.Item2 - d.Item3))),
                        });
                    }
                    if (taxd.Count > 0)
                    {
                        issue = true;
                        decimal tt = taxd.Sum(d => d.Item2), bt = taxd.Sum(d => d.Item3);
                        add(new ReconcileItem
                        {
                            Area = "Voucher", Issue = "TaxMismatch", TallyGuid = g, VchType = t.Type, VchNo = t.No, VchDateTally = t.Date,
                            TallyValue = tt, BalantroValue = bt, Difference = tt - bt,
                            Details = Json.Arr("tax_ledgers", taxd.Select(d => Json.Obj("ledger", kname(d.Item1), "tally", d.Item2, "balantro", d.Item3, "difference", d.Item2 - d.Item3))),
                        });
                    }
                    if (diffs.Count > 0) touch(diffs.Select(d => d.Item1));
                    if (issue) vMismatch++;
                    else if (t.Alter <= bv.Alter) vMatched++;
                }

                // duplicates: the same GUID in another year of the client
                foreach (var v in bInRange.Values)
                {
                    string years;
                    if (!b.OtherYears.TryGetValue(v.Guid, out years)) continue;
                    vDup++;
                    add(new ReconcileItem { Area = "Voucher", Issue = "Duplicate", TallyGuid = v.Guid, VchType = v.Type, VchNo = v.No, VchDateBalantro = v.DateValid ? v.Date : null,
                                            Details = Json.Obj("source", "Balantro", "note", "the same voucher GUID is also stored in " + years) });
                }
                // duplicates: the same type + number + date under different GUIDs (information; Tally allows it for some voucher types)
                foreach (var grp in bInRange.Values.Where(v => v.No.Trim() != "").GroupBy(v => v.Type.ToUpperInvariant() + "|" + v.No.Trim().ToUpperInvariant() + "|" + (v.DateValid ? v.Date.Value.ToString("yyyyMMdd") : v.DateText)).Where(x => x.Count() > 1))
                {
                    vDup++;
                    var f = grp.First();
                    add(new ReconcileItem { Area = "Voucher", Issue = "Duplicate", VchType = f.Type, VchNo = f.No, VchDateBalantro = f.DateValid ? f.Date : null,
                                            Details = Json.Obj("source", "Balantro", "guids", string.Join(", ", grp.Select(x => x.Guid)), "note", "same type, number and date under different GUIDs") });
                }
                foreach (var grp in tVch.Values.Where(v => v.No.Trim() != "").GroupBy(v => v.Type.ToUpperInvariant() + "|" + v.No.Trim().ToUpperInvariant() + "|" + v.Date.ToString("yyyyMMdd")).Where(x => x.Count() > 1))
                {
                    vDup++;
                    var f = grp.First();
                    add(new ReconcileItem { Area = "Voucher", Issue = "Duplicate", VchType = f.Type, VchNo = f.No, VchDateTally = f.Date,
                                            Details = Json.Obj("source", "Tally", "guids", string.Join(", ", grp.Select(x => x.Guid)), "note", "same type, number and date under different GUIDs in Tally") });
                }
                // lines without GUID (old connector rows): cannot be matched by identity
                foreach (var grp in noGuid.GroupBy(l => l.VchType + "|" + l.VchNo + "|" + l.DateText))
                {
                    var f = grp.First();
                    add(new ReconcileItem { Area = "Voucher", Issue = "UnmatchedGuid", VchType = f.VchType, VchNo = f.VchNo, VchDateBalantro = Dates.ParseVchText(f.DateText),
                                            BalantroValue = grp.Sum(x => x.Cr), Details = Json.Obj("lines", grp.Count(), "raw_date", f.DateText) });
                }

                if (vNonAccOut > 0)
                {
                    // 1.7.14: left out by the non-accounting proof (Exclude): neither compared nor missing
                    vCompared -= vNonAccOut;
                    notes.Add(vNonAccOut + " non-accounting voucher(s) in Tally are not in Balantro because Tally's ledger balances prove Tally leaves them out (NonAccountingVouchers = Exclude); not counted as missing.");
                }
                sum.VouchersTally = tVch.Count - vNonAccOut;
                sum.VouchersBalantro = bInRange.Count;
                sum.VouchersMatched = vMatched;
                sum.VouchersMissingInBalantro = vMissB;
                sum.VouchersMissingInTally = vMissT;
                sum.VouchersMismatch = vMismatch;
                sum.VouchersModified = vModified;
                sum.VouchersDuplicate = vDup;
                sum.VouchersUnmatchedGuid = noGuid.Select(l => l.VchType + "|" + l.VchNo + "|" + l.DateText).Distinct().Count();
            }

            // ================================================================ 5. ledgers
            int lCompared = 0, lMatched = 0, lMismatch = 0;
            if (doL)
            {
                bool balancesMissing = opclCount == 0 && lineCount > 0;
                if (balancesMissing)
                {
                    add(new ReconcileItem
                    {
                        Area = "Ledger", Issue = "BalancesMissing",
                        Details = Json.Obj("year", y.StrYear, "voucher_lines", lineCount, "note", "Balantro has voucher lines but no LedgerOpClBalance rows for this year: openings and closings are not available (not compared as 0). Debit and credit totals are compared."),
                    });
                    notes.Add("Balances missing in Balantro for " + y.StrYear + ".");
                }
                bool compareBalances = fullYear && !balancesMissing;
                if (!fullYear) notes.Add("Period inside the year: ledger openings and closings are not compared (Balantro keeps them per financial year); debit and credit totals are.");

                // movement per ledger key
                var tMove = new Dictionary<string, decimal[]>(StringComparer.OrdinalIgnoreCase);
                foreach (var v in tVch.Values)
                    foreach (var kv in v.ByKey)
                    {
                        decimal[] m;
                        if (!tMove.TryGetValue(kv.Key, out m)) tMove[kv.Key] = m = new decimal[2];
                        if (kv.Value <= 0) m[0] += kv.Value; else m[1] += kv.Value;
                    }
                var bMove = new Dictionary<string, decimal[]>(StringComparer.OrdinalIgnoreCase);
                foreach (var l in b.Lines)
                {
                    if (!string.IsNullOrEmpty(l.Guid))
                    {
                        BalVch v;
                        if (!bInRange.TryGetValue(l.Guid, out v)) continue;
                    }
                    else
                    {
                        var d = Dates.ParseVchText(l.DateText);
                        if (d.HasValue ? (d.Value < from || d.Value > to) : !fullYear) continue;
                    }
                    decimal[] m;
                    string k = LKey(l.LedgerId);
                    if (!bMove.TryGetValue(k, out m)) bMove[k] = m = new decimal[2];
                    m[0] += l.Dr;
                    m[1] += l.Cr;
                }
                // Tally keeps per-voucher sums by ledger (net); compare movement as debit = negative nets, credit = positive nets on both sides
                var bNet = new Dictionary<string, decimal[]>(StringComparer.OrdinalIgnoreCase);
                foreach (var v in bInRange.Values)
                    foreach (var kv in v.ByKey)
                    {
                        decimal[] m;
                        if (!bNet.TryGetValue(kv.Key, out m)) bNet[kv.Key] = m = new decimal[2];
                        if (kv.Value <= 0) m[0] += kv.Value; else m[1] += kv.Value;
                    }
                foreach (var kv in bMove) if (!bNet.ContainsKey(kv.Key)) bNet[kv.Key] = kv.Value;   // lines without GUID

                var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var t in tLedgers.Values) keys.Add(t.Key);
                foreach (var id in b.OpCl.Keys) keys.Add(LKey(id));
                keys.UnionWith(bNet.Keys);
                keys.UnionWith(tMove.Keys);
                var tlByKey = tLedgers.Values.GroupBy(x => x.Key, StringComparer.OrdinalIgnoreCase).ToDictionary(x => x.Key, x => x.First(), StringComparer.OrdinalIgnoreCase);

                foreach (var k in keys)
                {
                    TallyLedger tl;
                    tlByKey.TryGetValue(k, out tl);
                    int id = 0;
                    bool mapped = k.StartsWith("L") && int.TryParse(k.Substring(1), out id);
                    string name = tl != null ? tl.Name : (mapped && nameById.ContainsKey(id) ? nameById[id] : (k.StartsWith("N:") ? k.Substring(2) : k));
                    if (Util.EqualFold(name, ProfitAndLoss)) continue;
                    decimal[] tm, bm;
                    tMove.TryGetValue(k, out tm);
                    bNet.TryGetValue(k, out bm);
                    tm = tm ?? new decimal[2];
                    bm = bm ?? new decimal[2];
                    OpClRec oc = null;
                    if (mapped) b.OpCl.TryGetValue(id, out oc);

                    // nothing anywhere: skip
                    if (tl == null && oc == null && tm[0] == 0 && tm[1] == 0 && bm[0] == 0 && bm[1] == 0) continue;
                    lCompared++;
                    var hints = new List<string>();
                    int vi;
                    if (issuesByKey.TryGetValue(k, out vi)) hints.Add(vi + " voucher(s) of this ledger have differences in this run");
                    int? ledgerId = mapped ? (int?)id : null;
                    bool bad = false;

                    if (!mapped)
                    {
                        bad = true;
                        add(new ReconcileItem { Area = "Ledger", Issue = "ClosingMismatch", LedgerName = name, TallyValue = tl != null ? (decimal?)tl.Closing : null,
                                                Details = Json.Obj("note", "this Tally ledger is not in LedgerMaster (run Pull Masters)", "tally_debit", -tm[0], "tally_credit", tm[1]) });
                        lMismatch++;
                        continue;
                    }
                    if (Math.Abs(tm[0] - bm[0]) >= 0.005m)
                    {
                        bad = true;
                        add(new ReconcileItem { Area = "Ledger", Issue = "DebitMismatch", LedgerId = ledgerId, LedgerName = name, TallyValue = -tm[0], BalantroValue = -bm[0], Difference = -tm[0] + bm[0],
                                                Details = Json.Obj("source", hints.Count > 0 ? string.Join("; ", hints) : "debit lines differ") });
                    }
                    if (Math.Abs(tm[1] - bm[1]) >= 0.005m)
                    {
                        bad = true;
                        add(new ReconcileItem { Area = "Ledger", Issue = "CreditMismatch", LedgerId = ledgerId, LedgerName = name, TallyValue = tm[1], BalantroValue = bm[1], Difference = tm[1] - bm[1],
                                                Details = Json.Obj("source", hints.Count > 0 ? string.Join("; ", hints) : "credit lines differ") });
                    }
                    if (compareBalances)
                    {
                        if (tl == null)
                        {
                            bad = true;
                            add(new ReconcileItem { Area = "Ledger", Issue = "ClosingMismatch", LedgerId = ledgerId, LedgerName = name, BalantroValue = oc != null ? (decimal?)oc.Closing : null,
                                                    Details = Json.Obj("note", "this ledger is not in Tally (deleted or merged there)") });
                        }
                        else
                        {
                            bool openBad = false;
                            if (oc == null || (tl.Opening.HasValue && Math.Abs(tl.Opening.Value - oc.Opening) >= 0.005m))
                            {
                                bad = openBad = true;
                                add(new ReconcileItem { Area = "Ledger", Issue = "OpeningMismatch", LedgerId = ledgerId, LedgerName = name, TallyValue = tl.Opening,
                                                        BalantroValue = oc != null ? (decimal?)oc.Opening : null, Difference = oc != null && tl.Opening.HasValue ? (decimal?)(tl.Opening.Value - oc.Opening) : null,
                                                        Details = Json.Obj("source", oc == null ? "no LedgerOpClBalance row for this ledger (re-pull the year)" : "opening differs (an opening held by connector 1.5.1 stays as saved until confirmed)") });
                            }
                            if (oc == null || Math.Abs(tl.Closing - oc.Closing) >= 0.005m)
                            {
                                bad = true;
                                var h = new List<string>(hints);
                                if (openBad) h.Add("the opening differs");
                                if (h.Count == 0 && oc != null) h.Add("opening and lines agree: the stored closing is older than Tally's (re-pull the year's balances)");
                                add(new ReconcileItem { Area = "Ledger", Issue = "ClosingMismatch", LedgerId = ledgerId, LedgerName = name, TallyValue = tl.Closing,
                                                        BalantroValue = oc != null ? (decimal?)oc.Closing : null, Difference = oc != null ? (decimal?)(tl.Closing - oc.Closing) : null,
                                                        Details = Json.Obj("source", string.Join("; ", h)) });
                            }
                        }
                    }
                    if (bad) lMismatch++; else lMatched++;
                }
                sum.LedgersCompared = lCompared;
                sum.LedgersMatched = lMatched;
                sum.LedgersMismatch = lMismatch;
            }

            // ================================================================ 6. stock (3 decimals)
            int sdCompared = 0, sdBad = 0, siCompared = 0, siBad = 0;
            if (doS)
            {
                if (stockByHand)
                    notes.Add("Stock is entered by hand for this client (isStockManagement = 1): stock not compared.");
                else
                {
                    foreach (var d in stockDays)
                    {
                        decimal? bvv;
                        bool has = b.Daily.TryGetValue(d.Date, out bvv);
                        decimal tv = Math.Round(tStock[d], 3);
                        if (has && !bvv.HasValue)
                        {
                            add(new ReconcileItem { Area = "Stock", Issue = "DuplicateDay", VchDateBalantro = d, TallyValue = tv, Details = Json.Obj("note", "this day is stored more than once in DailyStock; not compared") });
                            continue;
                        }
                        sdCompared++;
                        if (!has)
                        {
                            sdBad++;
                            add(new ReconcileItem { Area = "Stock", Issue = "DayValueMismatch", VchDateTally = d, TallyValue = tv, Details = Json.Obj("note", "no DailyStock row for this day (run Pull Daily Stock)") });
                            continue;
                        }
                        decimal bvr = Math.Round(bvv.Value, 3);
                        if (bvr != tv)
                        {
                            sdBad++;
                            add(new ReconcileItem { Area = "Stock", Issue = "DayValueMismatch", VchDateTally = d, VchDateBalantro = d, TallyValue = tv, BalantroValue = bvr, Difference = tv - bvr,
                                                    Details = Json.Obj("note", d < y.From ? "opening stock (day before the year)" : "closing stock value of the day") });
                        }
                    }
                    sum.StockDaysCompared = sdCompared;
                    sum.StockDaysMismatch = sdBad;

                    if (compareItems && tItems != null)
                    {
                        var bByGuid = new Dictionary<string, StockRec>(StringComparer.OrdinalIgnoreCase);
                        foreach (var it in b.Items) if (it.Guid != "" && !bByGuid.ContainsKey(it.Guid)) bByGuid[it.Guid] = it;
                        foreach (var kv in tItems)
                        {
                            siCompared++;
                            decimal tq = Math.Round(Util.Dec(kv.Value, "ClosingQty"), 3), tval = Math.Round(Util.Dec(kv.Value, "ClosingValue"), 3);
                            string tname = Util.Str(kv.Value, "Name");
                            StockRec bi;
                            if (!bByGuid.TryGetValue(kv.Key, out bi))
                            {
                                siBad++;
                                add(new ReconcileItem { Area = "Stock", Issue = "ItemClosingMismatch", StockItem = tname, TallyValue = tval, Details = Json.Obj("tally_qty", tq, "note", "not in StockItemMaster (run Pull Masters)") });
                                continue;
                            }
                            decimal bq, bval;
                            bool okQ = TryStock(bi.ClosingQty, out bq), okV = TryStock(bi.ClosingValue, out bval);
                            if (!okQ || !okV)
                            {
                                siBad++;
                                add(new ReconcileItem { Area = "Stock", Issue = "InvalidStockValue", StockItem = bi.Name, TallyValue = tval,
                                                        Details = Json.Obj("balantro_closing_qty_text", bi.ClosingQty, "balantro_closing_value_text", bi.ClosingValue, "tally_qty", tq,
                                                                           "note", "StockItemMaster holds a value that is not a number; not compared") });
                                continue;
                            }
                            bq = Math.Round(bq, 3);
                            bval = Math.Round(bval, 3);
                            if (bq != tq || bval != tval)
                            {
                                siBad++;
                                add(new ReconcileItem { Area = "Stock", Issue = "ItemClosingMismatch", StockItem = bi.Name, TallyValue = tval, BalantroValue = bval, Difference = tval - bval,
                                                        Details = Json.Obj("tally_qty", tq, "balantro_qty", bq, "note", "StockItemMaster holds the values of the last Pull Masters") });
                            }
                        }
                        foreach (var bi in b.Items.Where(x => x.Guid != "" && !tItems.ContainsKey(x.Guid)))
                        {
                            siCompared++;
                            siBad++;
                            add(new ReconcileItem { Area = "Stock", Issue = "ItemClosingMismatch", StockItem = bi.Name, Details = Json.Obj("balantro_closing_value_text", bi.ClosingValue, "note", "this stock item is not in Tally") });
                        }
                        sum.StockItemsCompared = siCompared;
                        sum.StockItemsMismatch = siBad;
                    }
                    else notes.Add("Stock items compared only for a period that includes today (StockItemMaster holds the latest pulled closing values).");
                }
            }

            // ================================================================ 7. match %
            int good = vMatched + lMatched + (sdCompared - sdBad) + (siCompared - siBad);
            int total = vCompared + lCompared + sdCompared + siCompared;
            sum.MatchPercent = total == 0 ? (decimal?)null : Math.Round(100m * good / total, 2);
            if (total == 0) notes.Add("Nothing to compare (n/a).");
            if (sum.IsTruncated) notes.Add("More than " + limit + " differences: the first " + limit + " are saved; counts are complete." + (limit < ReconcileMaxItems ? " (test limit ReconcileMaxItems = " + limit + ")" : ""));
            sum.Status = "Done";
            sum.Message = notes.Count == 0 ? null : string.Join(" ", notes);
            return Tuple.Create(sum, items);
        }

        static bool TryStock(string s, out decimal v)
        {
            // invariant culture only: "1234.5", "-1,234.500"; anything else (units, local formats, empty) = InvalidStockValue
            string t = (s ?? "").Trim();
            v = 0;
            return t != "" && decimal.TryParse(t, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out v);
        }

        List<DateTime> ReconcileStockDaysList(YearInfo y, DateTime from, DateTime to, bool fullYear)
        {
            var o = new SortedSet<DateTime>();
            if (ReconcileStockAllDays)
            {
                for (var d = fullYear ? from.AddDays(-1) : from; d <= to; d = d.AddDays(1)) o.Add(d);
            }
            else
            {
                if (fullYear) o.Add(y.From.AddDays(-1));
                for (var m = new DateTime(from.Year, from.Month, 1); m <= to; m = m.AddMonths(1))
                {
                    var end = m.AddMonths(1).AddDays(-1);
                    if (end >= from && end <= to) o.Add(end);
                }
                o.Add(to);
            }
            return o.ToList();
        }

        /// <summary>Tally ledgers of the period: GUID -> LedgerMaster id, names -> key, opening (full year only, the pull's rule) and closing. Read only.</summary>
        void ReadTallyLedgers(Session s, YearInfo y, bool fullYear, GroupTree tree, Dictionary<string, int> idByGuid,
                              Dictionary<string, TallyLedger> byKey, Dictionary<string, string> keyByName, CancellationToken ct)
        {
            var co = s.Company;
            var masterOpening = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
            var list = new List<TallyLedger>();
            // the same request as ReadYearBalances (whole financial year); closings are compared only for a full-year run
            Tally.Tally.Stream(ct, TallyClient.CollectionRequest(co.Name, "Ledger", "Name, LanguageName, Parent, GUID, OpeningBalance, ClosingBalance", "", y.From, y.To), n =>
            {
                var t = new TallyLedger { Name = TallyClient.ObjName(n), Parent = n.Val("PARENT"), Guid = n.Val("GUID"), Closing = Util.ParseAmount(n.Val("CLOSINGBALANCE")) };
                int id;
                if (t.Guid != "" && idByGuid.TryGetValue(t.Guid, out id)) { t.Id = id; t.Key = LKey(id); }
                else t.Key = "N:" + t.Name;
                t.IsTax = tree.Chain(t.Parent).Any(g => Util.EqualFold(Util.Str(g, "Name"), "Duties & Taxes"));
                masterOpening[t.Key] = Util.ParseAmount(n.Val("OPENINGBALANCE"));
                foreach (var nm in TallyClient.AllNames(n))
                {
                    if (!keyByName.ContainsKey(nm)) keyByName[nm] = t.Key;
                    string fit = Limits.Fit(nm, Limits.Account);
                    if (!keyByName.ContainsKey(fit)) keyByName[fit] = t.Key;
                }
                list.Add(t);
            });
            if (fullYear)
            {
                DateTime books = BooksOf(s, y);
                bool firstYear = y.From <= books;
                var before = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
                if (!firstYear)
                    Tally.Tally.Stream(ct, TallyClient.CollectionRequest(co.Name, "Ledger", "Name, GUID, ClosingBalance", "", books, y.From.AddDays(-1)), n =>
                    {
                        string g = n.Val("GUID");
                        if (g != "") before[g] = Util.ParseAmount(n.Val("CLOSINGBALANCE"));
                    });
                foreach (var t in list)
                {
                    decimal mo = masterOpening[t.Key], bc;
                    if (tree.IsRevenue(t.Parent)) t.Opening = 0;
                    else if (firstYear) t.Opening = mo;
                    else t.Opening = before.TryGetValue(t.Guid, out bc) ? bc : mo;
                }
            }
            foreach (var t in list) if (!byKey.ContainsKey(t.Key)) byKey[t.Key] = t;
        }

        /// <summary>Tally vouchers of the period, read exactly as Pull Vouchers reads them (same request, same line rule). Read only.</summary>
        /// <summary>1.7.14: Tally vouchers of the reconciliation that are non-accounting candidates (Exclude with proof)</summary>
        HashSet<string> reconNonAcc = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void ReadTallyVouchers(Session s, DateTime from, DateTime to, Dictionary<string, string> keyByName,
                               Dictionary<string, TallyVch> into, HashSet<string> cancelled, CancellationToken ct)
        {
            var co = s.Company;
            Tally.PeriodFrom = from;
            Tally.PeriodTo = to;
            try
            {
                var sp = new SyncPoint { CompanyGUID = co.GUID, CompanyName = co.Name, VoucherAlterID = 0 };
                Tally.FetchVouchers(co.Name, sp, ct, (part, spPart) =>
                {
                    ct.ThrowIfCancellationRequested();
                    var heads = part.Tables[TallySchema.Voucher];
                    var ledgerLines = Index(part.Tables[TallySchema.VoucherLedger]);
                    var accLines = Index(part.Tables[TallySchema.VoucherInvAccounting]);
                    foreach (DataRow h in heads.Rows)
                    {
                        string guid = Util.Str(h, "GUID");
                        if (guid == "") continue;
                        var date = Util.Date(h, "Date");
                        if (Util.Bool(h, "IsCancelled") == true || Util.Bool(h, "IsOptional") == true || !date.HasValue) { cancelled.Add(guid); continue; }
                        // 1.7.13: with NonAccountingVouchers = Exclude a pull does not store them either (the same rule on both sides)
                        // 1.7.14: with proof (the default) a pull stores them and removes only the proven ones, so they are compared like any
                        //         voucher; one that Balantro does not have is not reported as missing (see reconNonAcc below)
                        string naR = NonAccExclude ? NonAccReason(Util.Str(h, "BaseVoucherType"), Util.Str(h, "VoucherTypeName"),
                                                                  h.Table.Columns.Contains("IsPostDated") ? Util.Bool(h, "IsPostDated") : null) : null;
                        if (naR != null && NonAccBlind) { cancelled.Add(guid); continue; }
                        if (naR != null) reconNonAcc.Add(guid);
                        if (date.Value < from || date.Value > to) continue;
                        var v = new TallyVch
                        {
                            Guid = guid, Date = date.Value, Alter = Util.Long(h, "AlterID"),
                            Type = Limits.Fit(Util.Str(h, "VoucherTypeName"), Limits.VchType),
                            No = Limits.Fit(Util.FirstNonEmpty(Util.Str(h, "VoucherNumber"), Util.Str(h, "Reference")), Limits.VchNo),
                            Party = Util.Str(h, "PartyLedgerName"),
                        };
                        // the same line rule as Pull Vouchers: the item ledgers too unless the ledger lines already balance
                        var vl = Get(ledgerLines, guid);
                        var va = Get(accLines, guid);
                        var entries = vl.Select(r => new KeyValuePair<string, decimal>(Util.Str(r, "LedgerName"), Util.Dec(r, "Amount"))).ToList();
                        bool complete = entries.Count > 0 && entries.Sum(e => e.Value) == 0;
                        if (!complete) entries.AddRange(va.Select(r => new KeyValuePair<string, decimal>(Util.Str(r, "LedgerName"), Util.Dec(r, "Amount"))));
                        foreach (var e in entries)
                        {
                            string k;
                            if (!keyByName.TryGetValue(e.Key, out k)) k = "N:" + e.Key;
                            decimal cur;
                            v.ByKey[k] = (v.ByKey.TryGetValue(k, out cur) ? cur : 0) + e.Value;
                            if (e.Value <= 0) v.Dr += e.Value; else v.Cr += e.Value;
                        }
                        into[guid] = v;
                    }
                    return true;
                });
            }
            finally
            {
                Tally.PeriodFrom = null;
                Tally.PeriodTo = null;
            }
        }

        // ======================================================================== small JSON writer (details column)

        /// <summary>Writes valid JSON for TallyReconciliationItem.details (CHECK ISJSON). Values: string, number, bool, null, or JSON from Obj/Arr.</summary>
        internal static class Json
        {
            sealed class Raw { public string Text; }

            public static string Obj(params object[] kv)
            {
                var b = new StringBuilder("{");
                for (int i = 0; i + 1 < kv.Length; i += 2)
                {
                    if (i > 0) b.Append(',');
                    b.Append(MiniJson.Quote(Convert.ToString(kv[i], CultureInfo.InvariantCulture))).Append(':').Append(Value(kv[i + 1]));
                }
                return b.Append('}').ToString();
            }

            public static string Arr(string name, IEnumerable<string> objects)
            {
                return "{" + MiniJson.Quote(name) + ":[" + string.Join(",", objects) + "]}";
            }

            static string Value(object v)
            {
                if (v == null) return "null";
                if (v is string) return MiniJson.Quote((string)v);
                if (v is bool) return (bool)v ? "true" : "false";
                if (v is decimal) return ((decimal)v).ToString("0.###", CultureInfo.InvariantCulture);
                if (v is int || v is long) return Convert.ToString(v, CultureInfo.InvariantCulture);
                if (v is double) return ((double)v).ToString("R", CultureInfo.InvariantCulture);
                return MiniJson.Quote(Convert.ToString(v, CultureInfo.InvariantCulture));
            }
        }
    }
}
