using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using BalantroConnector.Store;
using TallySync;

namespace BalantroConnector.Sync
{
    public sealed partial class Connector
    {
        /// <summary>Reserved Tally ledger whose balance Tally works out itself; left out of the Tally check.</summary>
        const string ProfitAndLoss = "Profit & Loss A/c";

        /// <summary>
        /// Vouchers of the chosen financial year -> VchHistory, LedgerOpClBalance and running balances.
        ///  1. groups and ledgers are synced first (only changes), so every ledger of a voucher is in LedgerMaster
        ///  2. opening and closing balances of the year are read from Tally -> LedgerOpClBalance
        ///  3. vouchers of the year with an AlterID above YearMaster.iVchAlterID are read in parts; each part is saved
        ///     in one transaction (old rows of the same voucher GUID are replaced), then iVchAlterID moves to the end of that part
        ///  4. a voucher that cannot be saved (a ledger missing) is listed as failed and iVchAlterID stops just before it,
        ///     so the next run reads it again; nothing after it is lost
        ///  5. vouchers deleted, cancelled or made optional in Tally are removed
        ///  6. running balances are recalculated for the ledgers touched
        ///  7. each ledger's opening + this year's lines is compared with Tally's closing balance
        /// </summary>
        public SyncReport PullVouchers(Session s, CancellationToken ct)
        {
            RequireYear(s);
            return Run(s, "Pull vouchers " + s.Year.StrYear, ct, rep => VouchersCore(s, rep, ct));
        }

        /// <summary>1.5.1: openings the operator confirmed for the running pull (null = none: every changed opening is held).</summary>
        Dictionary<int, OpeningDiff> approvedOpenings;
        int approvedYearId;

        /// <summary>
        /// 1.5.1: Pull Vouchers again, saving the held openings the operator confirmed. A confirmed opening is saved only when
        /// the saved value and Tally's value are still exactly the ones shown; anything else is held again and shown again.
        /// </summary>
        public SyncReport PullVouchersWithConfirmedOpenings(Session s, int yearId, List<OpeningDiff> confirmed, CancellationToken ct)
        {
            RequireYear(s);
            if (s.Year.Id != yearId) throw new TallySyncException("The financial year was changed after the openings were shown; nothing was saved. Pull again.");
            if (confirmed == null || confirmed.Count == 0) throw new TallySyncException("No opening balances were confirmed.");
            return Run(s, "Pull vouchers " + s.Year.StrYear + " - save " + confirmed.Count + " confirmed opening balance(s)", ct, rep =>
            {
                approvedOpenings = new Dictionary<int, OpeningDiff>();
                foreach (var d in confirmed) approvedOpenings[d.LedgerId] = d;
                approvedYearId = yearId;
                try { VouchersCore(s, rep, ct); }
                finally { approvedOpenings = null; approvedYearId = 0; }
            });
        }

        static string Amt(decimal v) { return v.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture); }

        sealed class YearBalances
        {
            public readonly Dictionary<string, int> LedgerIdByName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<int, OpClRec> ByLedger = new Dictionary<int, OpClRec>();
            public readonly Dictionary<int, string> NameOf = new Dictionary<int, string>();
            public readonly HashSet<int> OpeningChanged = new HashSet<int>();
            /// <summary>1.7.13: the opening Tally gives now (before an opening held by 1.5.1 is kept); empty when the balances were not read</summary>
            public readonly Dictionary<int, decimal> TallyOpening = new Dictionary<int, decimal>();
        }

        /// <summary>1.7.13: the non-accounting vouchers found by the running Pull Vouchers (see NonAccountingVouchers)</summary>
        NonAccountingTally runNonAcc;

        bool NonAccOn { get { return NonAccountingMode == NonAccountingVouchers.ModeReport || NonAccountingMode == NonAccountingVouchers.ModeExclude; } }
        bool NonAccExclude { get { return NonAccountingMode == NonAccountingVouchers.ModeExclude; } }
        /// <summary>1.7.14: Exclude without proof (NonAccountingRequireProof = false): the 1.7.13 behaviour - every candidate is left out</summary>
        bool NonAccBlind { get { return NonAccExclude && !NonAccountingRequireProof; } }
        /// <summary>1.7.14: Report or Exclude with proof: every voucher is stored; the ledger balances decide (ProveNonAccounting)</summary>
        bool NonAccProof { get { return NonAccOn && !NonAccBlind; } }

        string NonAccReason(string baseType, string typeName, bool? postDated)
        {
            return NonAccOn ? NonAccountingVouchers.Reason(baseType, typeName, postDated, NonAccountingTypes, NonAccountingPostDated) : null;
        }

        void VouchersCore(Session s, SyncReport rep, CancellationToken ct)
        {
            var y = s.Year;
            var co = s.Company;

            // 1. masters first
            var tree = LoadGroupTree(s, ct, rep);
            bool groupsChanged = SyncGroups(s, tree, rep, ct);
            SyncLedgers(s, tree, groupsChanged, rep, ct);

            // 1.3: what the last complete run of this year knew (null = do everything as in 1.2)
            long start = y.VchAlterId;
            var state = UseSavedState && !ForceFullCheck ? SyncState.Load(StateFolder, "vouchers", co.GUID, y.StrYear) : null;
            if (state != null && state.Long("syncedAlter") != start) state = null;          // another computer (or a stopped run) moved on since
            // 1.7.13: another non-accounting setting than the last complete run = the full deleted check runs (it counts / removes them)
            long nonAccSig = NonAccOn ? NonAccountingVouchers.Signature(NonAccountingMode, NonAccountingTypes, NonAccountingPostDated, NonAccountingRequireProof) : 0;
            if (state != null && state.Long("nonAccSig") != (nonAccSig == 0 ? -1 : nonAccSig)) state = null;
            runNonAcc = new NonAccountingTally();
            nonAccRemovedNow = new List<string>();
            lastFullCheckLive = null;
            LogNonAccountingSettings(s, rep);
            // 1.7.14: vouchers left out by an earlier Exclude come back when the setting changes: the year is read again from AlterID 0
            //         (stored rows are replaced, never duplicated). Also when a voucher left out earlier is no longer a candidate in Tally.
            var naState = UseSavedState ? SyncState.Load(StateFolder, "nonacc", co.GUID, y.StrYear) : null;
            if (naState != null && naState.Long("excludeUsed") == 1 && (naState.Long("sig") != (nonAccSig == 0 ? -1 : nonAccSig) || naState.Long("refetch") == 1))
            {
                string why = naState.Long("refetch") == 1 ? "a voucher left out earlier is no longer a non-accounting candidate in Tally"
                                                          : "the non-accounting setting changed since vouchers were left out";
                Info("Non-accounting: " + why + " - all vouchers of " + y.StrYear + " are read again from Tally (stored rows are replaced, not duplicated)");
                rep.Warnings.Add("Non-accounting: " + why + "; all vouchers of " + y.StrYear + " were read again from Tally so that nothing left out earlier stays out unproven.");
                start = 0;
                state = null;
            }
            if (co.AltVchId > 0 && start > co.AltVchId)
            {
                rep.Warnings.Add("YearMaster.iVchAlterID of " + y.StrYear + " (" + start + ") is above Tally's voucher counter (" + co.AltVchId +
                                 "): the company was restored or rewritten. All vouchers of the year are read again (stored rows are replaced, not duplicated).");
                start = 0;
                state = null;
            }
            DateTime books = BooksOf(s, y);   // 1.5.1: the start found by DiscoverYears
            bool firstYear = y.From <= books;

            // 2. balances of the year. 1.3: not read again when nothing in Tally changed since the last complete run:
            //    same voucher and master counters, same number of vouchers in the earlier years, and the stored rows are all there.
            YearBalances bal = null;
            bool balancesRead = false;
            long? earlierCount = null;
            var balAt = state == null ? null : state.Time("balancesAt");
            if (approvedOpenings == null &&                        // 1.5.1: a run that saves confirmed openings always reads them from Tally
                state != null && state.Long("balancesOk") == 1 && co.AltVchId == state.Long("altVchId") && co.AltMstId == state.Long("altMstId") &&
                balAt.HasValue && (DateTime.UtcNow - balAt.Value).TotalHours < FullCheckHours)   // and read from Tally at least every FullCheckHours
            {
                bool same = true;
                if (!firstYear)
                {
                    earlierCount = Tally.Tally.VoucherCount(ct, co.Name, books, y.From.AddDays(-1));
                    same = earlierCount.HasValue && earlierCount.Value == state.Long("earlierCount");
                }
                var stored = Db.OpCl(s.Party.Id, y.Id);
                if (same && stored.Count > 0 && stored.Count == state.Long("opclCount"))
                {
                    bal = BalancesFromDb(s, stored);
                    Info("Balances of " + y.StrYear + ": nothing changed in Tally since the last complete run - kept (" + stored.Count + " ledgers)");
                    rep.Count("Ledger balances kept (unchanged)", stored.Count);
                }
            }
            if (bal == null) { bal = ReadYearBalances(s, tree, rep, ct); balancesRead = true; }
            var touched = new HashSet<int>(bal.OpeningChanged);

            // 3./4. vouchers
            bool stopped = false;
            int parts = 0;
            var seen = new List<VoucherId>();
            Tally.PeriodFrom = y.From;
            Tally.PeriodTo = y.To;
            try
            {
                var sp = new SyncPoint { CompanyGUID = co.GUID, CompanyName = co.Name, VoucherAlterID = start };
                Tally.FetchVouchers(co.Name, sp, ct, (part, spPart) =>
                {
                    parts++;
                    if (!balancesRead)
                    {
                        // vouchers changed after all: read the balances as in 1.2 before saving them
                        bal = ReadYearBalances(s, tree, rep, ct);
                        balancesRead = true;
                        touched.UnionWith(bal.OpeningChanged);
                    }
                    long minFailed = SaveVoucherPart(s, part, bal, rep, touched, seen);
                    if (minFailed > 0)
                    {
                        long keep = Math.Max(start, minFailed - 1);
                        Db.SaveYearVchAlterId(y.Id, keep);
                        y.VchAlterId = keep;
                        rep.Fail("Some vouchers could not be saved (see the list). YearMaster.iVchAlterID is kept at " + keep +
                                 " so they are read again on the next run. Fix the cause (usually pull masters) and run Pull Vouchers again.");
                        stopped = true;
                        return false;
                    }
                    Db.SaveYearVchAlterId(y.Id, spPart.VoucherAlterID);
                    y.VchAlterId = spPart.VoucherAlterID;
                    return true;
                });
            }
            finally
            {
                Tally.PeriodFrom = null;
                Tally.PeriodTo = null;
            }
            if (parts == 0)
            {
                // nothing new in Tally: still make sure the counter is not behind
                Info("Vouchers: nothing new or changed in " + y.StrYear + " since AlterID " + start);
                if (co.AltVchId > y.VchAlterId) { Db.SaveYearVchAlterId(y.Id, co.AltVchId); y.VchAlterId = co.AltVchId; }
            }

            // 5. deleted / cancelled in Tally
            //    1.3: every voucher changed or added since the last run was just read (by AlterID). What AlterIDs cannot show is a
            //    deletion (or a voucher moved to another year). The stored list of the year then has one voucher more than Tally:
            //    if Tally's count equals the list's count and the database still has exactly the vouchers of the list, nothing was
            //    deleted. Otherwise - and at least every FullCheckHours - the whole list is read and compared, as in 1.2.
            int removed = 0;
            bool fullDone = false;
            if (!stopped)
            {
                bool fastOk = false;
                if (state != null && !ForceFullCheck)
                {
                    foreach (var v in seen) state.Vouchers[v.Guid] = v;
                    var last = state.Time("lastFull");
                    if (last.HasValue && (DateTime.UtcNow - last.Value).TotalHours < FullCheckHours)
                    {
                        long? yc = Tally.Tally.VoucherCount(ct, co.Name, y.From, y.To);
                        int inDb = Db.VoucherGuidCount(s.Party.Id, y.Id);
                        int known = state.Vouchers.Count, knownStored = state.Vouchers.Values.Count(v => v.Stored);
                        if (yc.HasValue && yc.Value == known && inDb == knownStored)
                        {
                            fastOk = true;
                            Info("Deleted check: Tally has " + yc.Value + " vouchers in " + y.StrYear + ", the same as known (" + knownStored + " stored) - none deleted. " +
                                 "Full check at least every " + FullCheckHours + " h (last " + last.Value.ToLocalTime().ToString("dd-MM HH:mm") + ").");
                            rep.Count("Vouchers removed (deleted in Tally)", 0);
                        }
                        else
                            Info("Deleted check: counts differ (Tally " + (yc.HasValue ? yc.Value.ToString() : "?") + ", known " + known + ", stored " + inDb + "/" + knownStored + ") - full check");
                    }
                }
                if (!fastOk)
                {
                    var all = new List<VoucherId>();
                    removed = RemoveDeleted(s, rep, touched, ct, all);
                    if (removed < 0) { stopped = true; removed = 0; }   // Tally sent nothing: no shortcut next time
                    else
                    {
                        fullDone = true;
                        var storedNow = Db.VoucherGuidsOfYear(s.Party.Id, y.Id);
                        state = new SyncState { Kind = "vouchers", Company = co.GUID, Year = y.StrYear };
                        foreach (var v in all) { v.Stored = storedNow.Contains(v.Guid); state.Vouchers[v.Guid] = v; }
                        state.SetTime("lastFull", DateTime.UtcNow);
                    }
                }
                if (removed > 0 && !balancesRead)
                {
                    // a deletion changes the closing balances: read them as in 1.2
                    bal = ReadYearBalances(s, tree, rep, ct);
                    balancesRead = true;
                    touched.UnionWith(bal.OpeningChanged);
                }
            }

            // 5b. 1.7.14: non-accounting vouchers - removed only when Tally's ledger balances prove that Tally leaves them out
            if (!stopped && NonAccProof)
            {
                try { ProveNonAccounting(s, bal, rep, touched, state, ct); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { rep.Warnings.Add("Non-accounting check stopped (" + ex.Message + "); nothing was removed by it."); }
            }

            // 6. running balances
            RecalcRunning(s, touched, rep, ct);

            // 7. compare with Tally
            if (!stopped) CheckAgainstTally(s, bal, rep);

            // 1.3: remember what this complete run knew; a run that did not complete leaves no shortcut behind
            if (!UseSavedState) return;
            if (!stopped && NonAccOn) SaveNonAccState(s, naState, nonAccSig);   // 1.7.14: what Exclude left out (also after a run with errors)
            if (stopped || !rep.Ok || state == null) { SyncState.Delete(StateFolder, "vouchers", co.GUID, y.StrYear); return; }
            try
            {
                if (!firstYear && !earlierCount.HasValue) earlierCount = Tally.Tally.VoucherCount(ct, co.Name, books, y.From.AddDays(-1));
                state.Set("syncedAlter", y.VchAlterId);
                state.Set("nonAccSig", nonAccSig == 0 ? -1 : nonAccSig);
                state.Set("altVchId", co.AltVchId);
                state.Set("altMstId", co.AltMstId);
                state.Set("earlierCount", earlierCount ?? -1);
                // 1.5.1: held openings = the saved balances are not what Tally says: the next run reads them again (and asks again)
                state.Set("balancesOk", (firstYear || earlierCount.HasValue) && rep.HeldOpenings.Count == 0 ? 1 : 0);
                state.Set("opclCount", Db.OpCl(s.Party.Id, y.Id).Count);
                if (balancesRead || !balAt.HasValue) state.SetTime("balancesAt", DateTime.UtcNow);
                state.Save(StateFolder);
                if (fullDone) Info("Saved state for the next run (" + state.Vouchers.Count + " vouchers known)");
            }
            catch (Exception ex)
            {
                SyncState.Delete(StateFolder, "vouchers", co.GUID, y.StrYear);
                rep.Warnings.Add("The state for faster runs could not be saved (" + ex.Message + "); the next run does the full checks.");
            }
        }

        /// <summary>The year's balances as stored by the last complete run (used when nothing changed in Tally).</summary>
        YearBalances BalancesFromDb(Session s, Dictionary<int, OpClRec> stored)
        {
            var res = new YearBalances();
            foreach (var l in Db.Ledgers(s.Party.Id)) res.NameOf[l.Id] = l.Name;
            foreach (var kv in stored) res.ByLedger[kv.Key] = kv.Value;
            return res;
        }

        /// <summary>Opening and closing balance of every ledger for the year, from Tally -> LedgerOpClBalance.</summary>
        YearBalances ReadYearBalances(Session s, Connector.GroupTree tree, SyncReport rep, CancellationToken ct)
        {
            var y = s.Year;
            var co = s.Company;
            Step("Reading opening and closing balances of " + y.StrYear, 0, 0);
            var idByGuid = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var l in Db.Ledgers(s.Party.Id).OrderBy(l => l.Id)) if (l.Guid != "" && !idByGuid.ContainsKey(l.Guid)) idByGuid[l.Guid] = l.Id;

            DateTime books = BooksOf(s, y);   // 1.5.1: the start found by DiscoverYears
            const string fetch = "Name, LanguageName, Parent, GUID, OpeningBalance, ClosingBalance";
            var res = new YearBalances();
            var parentOf = new Dictionary<int, string>();
            var masterOpening = new Dictionary<int, decimal>();
            var closing = new Dictionary<int, decimal>();
            Tally.Tally.Stream(ct, TallyClient.CollectionRequest(co.Name, "Ledger", fetch, "", y.From, y.To), n =>
            {
                int id;
                if (!idByGuid.TryGetValue(n.Val("GUID"), out id)) return;
                foreach (var nm in TallyClient.AllNames(n)) if (!res.LedgerIdByName.ContainsKey(nm)) res.LedgerIdByName[nm] = id;
                res.NameOf[id] = TallyClient.ObjName(n);
                parentOf[id] = n.Val("PARENT");
                masterOpening[id] = Util.ParseAmount(n.Val("OPENINGBALANCE"));
                closing[id] = Util.ParseAmount(n.Val("CLOSINGBALANCE"));
            });
            var before = new Dictionary<int, decimal>();
            bool firstYear = y.From <= books;
            if (!firstYear)
            {
                Tally.Tally.Stream(ct, TallyClient.CollectionRequest(co.Name, "Ledger", "Name, GUID, ClosingBalance", "", books, y.From.AddDays(-1)), n =>
                {
                    int id;
                    if (idByGuid.TryGetValue(n.Val("GUID"), out id)) before[id] = Util.ParseAmount(n.Val("CLOSINGBALANCE"));
                });
            }

            var old = Db.OpCl(s.Party.Id, y.Id);
            var rows = new List<OpClRec>();
            // 1.5.1: an opening already saved for this year is never overwritten without the operator's confirmation.
            //        It stays as saved and the difference is reported (log, run report, run log); the screen then asks.
            rep.HeldOpenings.Clear();
            int confirmedSaved = 0, confirmedStale = 0;
            foreach (var id in closing.Keys)
            {
                bool revenue = tree.IsRevenue(parentOf[id]);
                decimal op;
                if (revenue) op = 0;
                else if (firstYear) op = masterOpening[id];
                else
                {
                    decimal b;
                    op = before.TryGetValue(id, out b) ? b : masterOpening[id];
                }
                res.TallyOpening[id] = op;                                            // 1.7.13: for the ledger check report
                OpClRec o;
                if (!old.TryGetValue(id, out o)) res.OpeningChanged.Add(id);         // a ledger new to this year: nothing to protect
                else if (Math.Round(o.Opening, 2) == Math.Round(op, 2)) op = o.Opening;  // same to the paisa: keep the saved value as it is
                else
                {
                    OpeningDiff ok;
                    if (approvedOpenings != null && approvedYearId == y.Id && approvedOpenings.TryGetValue(id, out ok) && ok.Saved == o.Opening && ok.Tally == op)
                    {
                        confirmedSaved++;
                        res.OpeningChanged.Add(id);
                        rep.Issue("Opening", res.NameOf[id], "Changed (confirmed)", "saved " + Amt(o.Opening) + " -> " + Amt(op) + " as confirmed by " + auth.Email);
                    }
                    else
                    {
                        if (approvedOpenings != null && approvedOpenings.ContainsKey(id)) confirmedStale++;
                        var held = new OpeningDiff { LedgerId = id, Ledger = res.NameOf[id], Saved = o.Opening, Tally = op };
                        rep.HeldOpenings.Add(held);
                        rep.Issue("Opening", held.Ledger, "Held - needs confirmation", held.ToString());
                        op = o.Opening;                                               // keep what is saved
                    }
                }
                var r = new OpClRec { LedgerId = id, Opening = op, Closing = closing[id] };
                rows.Add(r);
                res.ByLedger[id] = r;
            }
            int missing = closing.Count == 0 ? 0 : idByGuid.Count - closing.Count;
            if (rep.HeldOpenings.Count > 0)
            {
                rep.HeldOpeningsYearId = y.Id;
                rep.Count("Opening balances held (differ from Tally, not saved)", rep.HeldOpenings.Count);
                rep.Warnings.Add(rep.HeldOpenings.Count + " opening balance(s) of " + y.StrYear + " already saved in Balantro differ from what Tally gives now " +
                                 "(first: " + rep.HeldOpenings[0] + "). They were NOT changed. Check them (Issues: Opening / Held) and confirm on the screen " +
                                 "to save Tally's values. Until then \"Check against Tally\" shows these ledgers as mismatches.");
                foreach (var h in rep.HeldOpenings.Take(50)) Info("Opening held: " + h);
                if (rep.HeldOpenings.Count > 50) Info("Opening held: ... and " + (rep.HeldOpenings.Count - 50) + " more (see the run report)");
            }
            if (approvedOpenings != null)
            {
                rep.Count("Opening balances changed (confirmed)", confirmedSaved);
                if (confirmedStale > 0)
                    rep.Warnings.Add(confirmedStale + " confirmed opening(s) were not saved because Tally or Balantro changed after they were shown; they are listed again.");
            }
            Db.ReplaceOpCl(s.Party.Id, y.Id, rows);
            rep.Count("Ledger balances saved", rows.Count);
            Info("LedgerOpClBalance " + y.StrYear + ": " + rows.Count + " ledgers (" + res.OpeningChanged.Count + " openings new or changed)");
            if (missing > 0) rep.Warnings.Add(missing + " ledger(s) in LedgerMaster are no longer in Tally (deleted or merged there); their rows are kept.");
            return res;
        }

        /// <summary>Saves one part of the fetched vouchers in one transaction. Returns the lowest AlterID that could not be saved (0 = all saved).</summary>
        long SaveVoucherPart(Session s, DataSet part, YearBalances bal, SyncReport rep, HashSet<int> touched, List<VoucherId> seen)
        {
            var heads = part.Tables[TallySchema.Voucher];
            var ledgerLines = Index(part.Tables[TallySchema.VoucherLedger]);
            var accLines = Index(part.Tables[TallySchema.VoucherInvAccounting]);
            var guids = new List<string>();
            var lines = new List<VchLineRec>();
            long minFailed = 0;
            int saved = 0, removed = 0, failed = 0, nonAccNotStored = 0, nonAccStored = 0;

            foreach (DataRow h in heads.Rows)
            {
                string guid = Util.Str(h, "GUID");
                long alter = Util.Long(h, "AlterID");
                var date = Util.Date(h, "Date");
                string type = Util.Str(h, "VoucherTypeName"), no = Util.FirstNonEmpty(Util.Str(h, "VoucherNumber"), Util.Str(h, "Reference"));
                string label = type + " " + no + (date.HasValue ? " dated " + date.Value.ToString("dd-MM-yyyy") : "");
                if (Util.Bool(h, "IsCancelled") == true || Util.Bool(h, "IsOptional") == true || !date.HasValue)
                {
                    guids.Add(guid);
                    removed++;
                    if (date.HasValue) seen.Add(new VoucherId { Guid = guid, AlterId = alter, Date = date.Value, Stored = false });
                    continue;
                }

                // 1.7.13: a voucher that does not change ledger balances in Tally (by base type, or post-dated)
                string naReason = NonAccReason(Util.Str(h, "BaseVoucherType"), type, h.Table.Columns.Contains("IsPostDated") ? Util.Bool(h, "IsPostDated") : null);
                if (naReason != null)
                {
                    runNonAcc.ReasonByGuid[guid] = naReason;
                    runNonAcc.Get(naReason).TypeNames.Add(type);
                    if (NonAccBlind)                          // 1.7.14: only without proof; with proof it is stored and the balances decide
                    {
                        guids.Add(guid);                      // = cancelled: its old rows (if any) are replaced by none
                        nonAccNotStored++;
                        runNonAcc.Get(naReason).NotStored++;
                        seen.Add(new VoucherId { Guid = guid, AlterId = alter, Date = date.Value, Stored = false });
                        continue;
                    }
                    nonAccStored++;                           // Report / Exclude with proof: stored as read from Tally
                }

                // ledger lines; the item ledgers too unless the ledger lines already balance (some releases list them twice)
                var vl = Get(ledgerLines, guid);
                var va = Get(accLines, guid);
                var entries = vl.Select(r => new KeyValuePair<string, decimal>(Util.Str(r, "LedgerName"), Util.Dec(r, "Amount"))).ToList();
                bool ledgersComplete = entries.Count > 0 && entries.Sum(e => e.Value) == 0;
                if (!ledgersComplete) entries.AddRange(va.Select(r => new KeyValuePair<string, decimal>(Util.Str(r, "LedgerName"), Util.Dec(r, "Amount"))));

                var mine = new List<VchLineRec>();
                string missing = null;
                foreach (var e in entries)
                {
                    int id;
                    if (!bal.LedgerIdByName.TryGetValue(e.Key, out id)) { missing = e.Key; break; }
                    mine.Add(new VchLineRec
                    {
                        LedgerId = id, Account = Limits.Fit(e.Key, Limits.Account), VchType = Limits.Fit(type, Limits.VchType), VchNo = Limits.Fit(no, Limits.VchNo),
                        Date = date.Value, DateText = Dates.VchText(date.Value), Dr = e.Value <= 0 ? e.Value : 0, Cr = e.Value > 0 ? e.Value : 0,
                        Guid = guid, AlterId = alter,
                    });
                }
                if (missing != null)
                {
                    failed++;
                    if (minFailed == 0 || alter < minFailed) minFailed = alter;
                    // 1.7.15: with the voucher's references (a pulled voucher has no Balantro number: N/A)
                    rep.Issue("Voucher", label, "Failed", "Ledger '" + missing + "' is not in LedgerMaster (AlterID " + alter + ", GUID " + guid + "). The voucher was not saved; its old rows are kept.",
                              new VoucherRef { Operation = "PULL", VoucherType = type, Date = date, TallyNo = no, TallyGuid = guid, Company = s.Company.Name + " (Balantro client " + s.Party + ")" });
                    continue;
                }
                guids.Add(guid);
                lines.AddRange(mine);
                saved++;
                seen.Add(new VoucherId { Guid = guid, AlterId = alter, Date = date.Value, Stored = mine.Count > 0 });
            }

            if (guids.Count > 0)
            {
                Step("Saving vouchers", 0, 0);
                touched.UnionWith(Db.ReplaceVouchers(s.Party.Id, s.Year.Id, s.Company.GUID, guids, lines));
            }
            rep.Count("Vouchers saved", saved);
            rep.Count("Voucher lines saved", lines.Count);
            if (removed > 0) rep.Count("Cancelled/optional (not stored)", removed);
            if (nonAccNotStored > 0) rep.Count("Non-accounting vouchers (not stored)", nonAccNotStored);
            if (nonAccStored > 0) rep.Count(NonAccExclude ? "Non-accounting candidates stored (the balances decide)" : "Non-accounting vouchers stored (report only)", nonAccStored);
            if (failed > 0) rep.Count("Vouchers failed", failed);
            Info("Saved " + saved + " vouchers (" + lines.Count + " lines)" + (failed > 0 ? ", " + failed + " FAILED" : ""));
            return minFailed;
        }

        static Dictionary<string, List<DataRow>> Index(DataTable t)
        {
            var m = new Dictionary<string, List<DataRow>>(StringComparer.OrdinalIgnoreCase);
            foreach (DataRow r in t.Rows)
            {
                string g = Util.Str(r, "VoucherGUID");
                List<DataRow> l;
                if (!m.TryGetValue(g, out l)) m[g] = l = new List<DataRow>();
                l.Add(r);
            }
            return m;
        }

        static List<DataRow> Get(Dictionary<string, List<DataRow>> m, string k)
        {
            List<DataRow> l;
            return m.TryGetValue(k, out l) ? l : new List<DataRow>();
        }

        /// <summary>
        /// Removes stored vouchers of the year that Tally no longer has in the year (deleted, cancelled, optional or moved to another date).
        /// Full deleted check (as in 1.2). Returns the number removed, or -1 when Tally sent no vouchers at all while some are stored
        /// (nothing removed then). 'all' receives every voucher of the year in Tally (cancelled and optional included).
        /// </summary>
        int RemoveDeleted(Session s, SyncReport rep, HashSet<int> touched, CancellationToken ct, List<VoucherId> all)
        {
            var y = s.Year;
            Step("Checking for vouchers deleted in Tally", 0, 0);
            var live = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int seen = 0;
            // 1.7.13: the voucher type and post-dated flag too, to find the non-accounting vouchers of the whole year
            var baseTypes = NonAccOn ? Tally.VoucherBaseTypes(ct, s.Company.Name, s.Company) : null;
            var na = runNonAcc ?? new NonAccountingTally();
            var naTally = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string fetch = "GUID, AlterID, Date, IsCancelled, IsOptional" + (NonAccOn ? ", VoucherTypeName, IsPostDated" : "");
            Tally.Tally.Stream(ct, TallyClient.CollectionRequest(s.Company.Name, "Voucher", fetch, "", y.From, y.To), n =>
            {
                seen++;
                string g = n.Val("GUID");
                var d = Util.ParseDate(n.Val("DATE"));
                if (g != "" && d.HasValue) all.Add(new VoucherId { Guid = g, AlterId = Util.Atoi64(n.Val("ALTERID")), Date = d.Value });
                if (Util.Yes(n.Val("ISCANCELLED")) || Util.Yes(n.Val("ISOPTIONAL"))) return;
                if (g == "") return;
                if (baseTypes != null)
                {
                    string tn = Util.FirstNonEmpty(n.Val("VOUCHERTYPENAME"), n.Attr("VCHTYPE")), bt;
                    if (!baseTypes.TryGetValue(tn, out bt)) bt = tn;
                    string pd = n.Val("ISPOSTDATED");
                    string reason = NonAccReason(bt, tn, pd == "" ? (bool?)null : Util.Yes(pd));
                    if (reason != null)
                    {
                        naTally[g] = reason;
                        na.ReasonByGuid[g] = reason;
                        var row = na.Get(reason);
                        row.InTally++;
                        row.TypeNames.Add(tn);
                        if (NonAccBlind) return;             // 1.7.13 Exclude without proof: not "live", removed below like a deleted voucher
                    }
                }
                live.Add(g);
            });
            lastFullCheckLive = live;                         // 1.7.14: for the record of what Exclude left out
            var stored = Db.VoucherGuidsOfYear(s.Party.Id, y.Id);
            if (seen == 0 && stored.Count > 0)
            {
                rep.Warnings.Add("Tally returned no vouchers for " + y.StrYear + " while " + stored.Count + " are stored. Nothing was removed (check that the right company and period are open in Tally).");
                return -1;
            }
            if (naTally.Count > 0) ReportNonAccounting(s, rep, na, naTally, stored);   // counted BEFORE anything is removed
            var gone = stored.Where(g => !live.Contains(g)).ToList();
            int naGone = 0;
            if (gone.Count > 0)
            {
                touched.UnionWith(Db.ReplaceVouchers(s.Party.Id, y.Id, s.Company.GUID, gone, new List<VchLineRec>()));
                foreach (var g in gone)
                {
                    string reason;
                    if (naTally.TryGetValue(g, out reason)) { naGone++; na.Get(reason).Removed++; }
                }
                foreach (var g in gone)                       // 1.7.14: every voucher (1.7.13 listed the first 500)
                {
                    string reason;
                    if (naTally.TryGetValue(g, out reason))
                        rep.Issue("Voucher", g, "Removed (non-accounting)", reason + " voucher: it does not change ledger balances in Tally (NonAccountingVouchers = Exclude); its VchHistory rows were removed.");
                    else
                        rep.Issue("Voucher", g, "Removed", "Deleted, cancelled or moved out of " + y.StrYear + " in Tally; its VchHistory rows were removed.");
                }
            }
            rep.Count("Vouchers removed (deleted in Tally)", gone.Count - naGone);
            if (NonAccBlind && naTally.Count > 0)
            {
                rep.Count("Non-accounting vouchers removed (without proof)", naGone);
                foreach (var line in na.Lines(true)) Info("Non-accounting: " + line);
            }
            Info("Deleted check: " + live.Count + " vouchers in Tally for " + y.StrYear + ", " + gone.Count + " removed" + (naGone > 0 ? " (" + naGone + " non-accounting)" : ""));
            return gone.Count;
        }

        /// <summary>decRunningBalance = year opening + all lines up to and including this one (date order, then row order).</summary>
        void RecalcRunning(Session s, HashSet<int> touched, SyncReport rep, CancellationToken ct)
        {
            // lines saved by a run that stopped before this step still have no running balance
            touched.UnionWith(Db.LedgersNeedingRunning(s.Party.Id, s.Year.Id));
            if (touched.Count == 0) return;
            ct.ThrowIfCancellationRequested();
            Step("Recalculating running balances", 0, touched.Count);
            var openings = Db.OpCl(s.Party.Id, s.Year.Id);
            var lines = Db.LinesOfLedgers(s.Party.Id, s.Year.Id, touched.ToList());
            var op = new Dictionary<int, decimal>();
            foreach (var kv in openings) op[kv.Key] = kv.Value.Opening;
            RunningBalance.Compute(lines, op);
            Db.SaveRunning(lines);
            rep.Count("Running balances updated (ledgers)", touched.Count);
            Info("Running balances recalculated for " + touched.Count + " ledgers (" + lines.Count + " lines)");
        }

        /// <summary>
        /// Opening + lines of the year must equal Tally's closing balance at the year end.
        /// 1.7.13: each ledger that does not add up gets its reconciliation (LedgerCheck): Tally opening, Balantro opening, Dr and Cr
        /// movement, calculated closing, Tally closing, difference, voucher types, the non-accounting lines stored for it, and the cause
        /// when the figures prove it. Written to the run report and to Reports\ledger-check-[year]-[time].csv. A ledger that does not
        /// add up is reported as "Not matching Tally", never as a failed voucher. Read only.
        /// </summary>
        void CheckAgainstTally(Session s, YearBalances bal, SyncReport rep)
        {
            var mv = Db.YearMovement(s.Party.Id, s.Year.Id);
            int ok = 0;
            var bad = new List<int>();
            foreach (var kv in bal.ByLedger)
            {
                string name;
                bal.NameOf.TryGetValue(kv.Key, out name);
                if (Util.EqualFold(name, ProfitAndLoss)) continue;
                decimal m;
                mv.TryGetValue(kv.Key, out m);
                decimal mine = kv.Value.Opening + m;
                if (Math.Abs(mine - kv.Value.Closing) < 0.01m) { ok++; continue; }
                bad.Add(kv.Key);
            }
            rep.Count("Ledgers matching Tally", ok);
            rep.Count("Ledgers not matching Tally", bad.Count);
            if (bad.Count > 0)
            {
                // the stored lines of the year (read only), only when something does not add up
                Dictionary<int, List<ReconcileLine>> byLedger = null;
                try
                {
                    var rec = Rec;
                    if (rec != null)
                    {
                        var want = new HashSet<int>(bad);
                        byLedger = new Dictionary<int, List<ReconcileLine>>();
                        foreach (var l in rec.ReconcileLines(s.Party.Id, s.Year.Id))
                        {
                            if (!want.Contains(l.LedgerId)) continue;
                            List<ReconcileLine> list;
                            if (!byLedger.TryGetValue(l.LedgerId, out list)) byLedger[l.LedgerId] = list = new List<ReconcileLine>();
                            list.Add(l);
                        }
                    }
                }
                catch (Exception ex)
                {
                    byLedger = null;
                    rep.Warnings.Add("The voucher lines of the ledgers not matching Tally could not be read (" + ex.Message + "); only the net movement is shown.");
                }
                var nonAcc = runNonAcc == null ? new Dictionary<string, string>() : runNonAcc.ReasonByGuid;
                var rows = new List<LedgerCheckRow>();
                foreach (var id in bad)
                {
                    string name;
                    bal.NameOf.TryGetValue(id, out name);
                    decimal m, to;
                    mv.TryGetValue(id, out m);
                    decimal? tallyOpening = bal.TallyOpening.TryGetValue(id, out to) ? (decimal?)to : null;
                    List<ReconcileLine> lines = null;
                    if (byLedger != null && !byLedger.TryGetValue(id, out lines)) lines = new List<ReconcileLine>();
                    var row = LedgerCheck.Build(id, name, bal.ByLedger[id], tallyOpening, m, lines, nonAcc);
                    rows.Add(row);
                    rep.Issue("Check", row.Name, "Not matching Tally", row.Text());
                }
                int explained = rows.Count(r => r.Cause.StartsWith("cause:", StringComparison.Ordinal));
                rep.Warnings.Add(bad.Count + " ledger(s) do not add up to Tally's closing balance for " + s.Year.StrYear + " (all vouchers were saved; see Check / Not matching Tally" +
                                 (explained > 0 ? "; the cause is shown for " + explained : "") + ").");
                WriteLedgerCheckCsv(s, rows, rep);
            }
            Info("Check against Tally: " + ok + " ledgers match, " + bad.Count + " do not match");
        }

        /// <summary>1.7.13: Reports\ledger-check-[year]-[yyyyMMdd-HHmmss].csv next to the State folder (UTF-8, signed amounts: debit negative).</summary>
        void WriteLedgerCheckCsv(Session s, List<LedgerCheckRow> rows, SyncReport rep)
        {
            if (string.IsNullOrEmpty(StateFolder) || rows.Count == 0) return;
            try
            {
                string root = Path.GetDirectoryName(StateFolder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                string dir = Path.Combine(string.IsNullOrEmpty(root) ? StateFolder : root, "Reports");
                Directory.CreateDirectory(dir);
                string file = Path.Combine(dir, "ledger-check-" + s.Year.StrYear.Replace('/', '-') + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".csv");
                var sb = new StringBuilder();
                sb.AppendLine(string.Join(",", LedgerCheckRow.CsvHeader.Select(x => CsvCell(x))));
                foreach (var r in rows) sb.AppendLine(string.Join(",", r.Csv().Select(x => CsvCell(x))));
                File.WriteAllText(file, sb.ToString(), new UTF8Encoding(true));
                Info("Ledger check written to " + file);
                rep.Warnings.Add("Ledger reconciliation of the " + rows.Count + " ledger(s) not matching Tally: " + file);
            }
            catch (Exception ex)
            {
                rep.Warnings.Add("The ledger reconciliation file could not be written (" + ex.Message + "); the rows are in the run report.");
            }
        }

        static string CsvCell(string v)
        {
            string t = v ?? "";
            if (t.Length > 0 && "=+-@".IndexOf(t[0]) >= 0 && !IsNumber(t)) t = "'" + t;           // no formula when opened in Excel
            return t.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0 ? "\"" + t.Replace("\"", "\"\"") + "\"" : t;
        }

        static bool IsNumber(string t)
        {
            decimal d;
            return decimal.TryParse(t, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out d);
        }
    }

    /// <summary>1.7.13: the non-accounting vouchers of the year as found by the full deleted check (counted before anything is removed).</summary>
    public sealed partial class Connector
    {
        void ReportNonAccounting(Session s, SyncReport rep, NonAccountingTally na, Dictionary<string, string> naTally, HashSet<string> stored)
        {
            bool linesRead = false;
            try
            {
                var rec = Rec;
                if (rec != null)
                {
                    var counted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var l in rec.ReconcileLines(s.Party.Id, s.Year.Id))
                    {
                        string reason;
                        if (string.IsNullOrEmpty(l.Guid) || !naTally.TryGetValue(l.Guid, out reason)) continue;
                        var r = na.Get(reason);
                        if (counted.Add(l.Guid)) r.Stored++;
                        r.StoredLines++;
                        r.StoredDr += l.Dr;
                        r.StoredCr += l.Cr;
                    }
                    linesRead = true;
                }
            }
            catch (Exception ex)
            {
                rep.Warnings.Add("The stored lines of the non-accounting vouchers could not be read (" + ex.Message + "); only the voucher counts are shown.");
            }
            if (!linesRead)
                foreach (var kv in naTally) if (stored.Contains(kv.Key)) na.Get(kv.Value).Stored++;

            rep.Count(NonAccExclude ? "Non-accounting vouchers found" : "Non-accounting vouchers found (report only)", naTally.Count);
            foreach (var r in na.Rows.Values.Where(x => x.InTally > 0).OrderBy(x => x.Reason, StringComparer.OrdinalIgnoreCase))
            {
                string text = NonAccountingTally.Describe(r) + (NonAccExclude ? "; the stored ones are removed now (VchHistory rows only, then running balances)"
                                                                               : "; nothing changed - set NonAccountingVouchers = Exclude to leave them out");
                rep.Issue("Non-accounting", r.Reason, NonAccExclude ? "Excluded" : "Report only", text);
                Info("Non-accounting " + s.Year.StrYear + ": " + text);
            }
        }
    }

    public sealed partial class Connector
    {
        /// <summary>Recalculates the running balance of every ledger of the chosen year (repair; nothing is read from Tally).</summary>
        public SyncReport RecalculateYear(Session s, CancellationToken ct)
        {
            RequireYear(s);
            return Run(s, "Recalculate running balances " + s.Year.StrYear, ct, rep =>
            {
                var all = new HashSet<int>(Db.YearMovement(s.Party.Id, s.Year.Id).Keys);
                RecalcRunning(s, all, rep, ct);
            });
        }
    }

    /// <summary>The running balance, kept separate so it can be tested on its own.</summary>
    public static class RunningBalance
    {
        /// <summary>Sets Running on every line: opening of the ledger + the lines so far (date, then row id). Debit negative.</summary>
        public static void Compute(List<RunLine> lines, Dictionary<int, decimal> openings)
        {
            foreach (var g in lines.GroupBy(l => l.LedgerId))
            {
                decimal run;
                if (!openings.TryGetValue(g.Key, out run)) run = 0;
                foreach (var l in g.OrderBy(l => l.Date).ThenBy(l => l.VchId))
                {
                    run += l.Dr + l.Cr;
                    l.Running = run;
                }
            }
        }
    }
}
