using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using BalantroConnector.Store;
using TallySync;

namespace BalantroConnector.Sync
{
    /// <summary>
    /// 1.7.14: non-accounting vouchers decided by Tally's own ledger balances (see NonAccountingProof).
    ///
    /// Runs in every Pull Vouchers after the deleted check, before the running balances, when NonAccountingVouchers is Report or
    /// Exclude (with proof). Cost: one GROUP BY over the year's lines (the same query the check against Tally already makes); the
    /// lines are read only when some ledger does not agree with Tally, and then only those ledgers' lines and the candidates' lines.
    ///   Report   nothing changes; the run report lists what WOULD be removed and what is kept, voucher by voucher, with the proof
    ///   Exclude  the proven vouchers' lines are written to Reports\non-accounting-removed-[year]-[time].csv, then deleted in one
    ///            transaction scoped to this party and year (rolled back when the line count is not the one backed up);
    ///            the running balances of their ledgers are recalculated by the next step. Ledger balances are never written.
    /// </summary>
    public sealed partial class Connector
    {
        /// <summary>1.7.14: GUIDs whose lines this run removed (proven)</summary>
        List<string> nonAccRemovedNow;
        /// <summary>1.7.14: the vouchers of the year in Tally (not cancelled / optional) seen by this run's full deleted check, or null</summary>
        HashSet<string> lastFullCheckLive;

        void LogNonAccountingSettings(Session s, SyncReport rep)
        {
            string text = "NonAccountingVouchers = " + NonAccountingMode +
                          (NonAccExclude ? (NonAccountingRequireProof ? " (with proof)" : " (WITHOUT proof: NonAccountingRequireProof = false)") : "") +
                          "; NonAccountingBaseTypes = " + string.Join(", ", NonAccountingTypes.OrderBy(x => x, StringComparer.OrdinalIgnoreCase)) +
                          "; NonAccountingPostDated = " + (NonAccountingPostDated ? "true" : "false") +
                          "; settings file: " + (string.IsNullOrEmpty(SettingsFile) ? "(not known)" : SettingsFile + (File.Exists(SettingsFile) ? "" : " (NOT FOUND: built-in defaults)")) +
                          "; connector " + ConnectorVersion;
            Info("Settings: " + text);
            rep.Issue("Settings", "NonAccountingVouchers", NonAccountingMode, text);
        }

        static string NaAmt(decimal v) { return v.ToString("0.00", CultureInfo.InvariantCulture); }

        static string Describe(NonAccCandidate c)
        {
            return "'" + c.VchType + "' no. " + (c.VchNo == "" ? "(none)" : c.VchNo) + " dated " + (c.DateText == "" ? "?" : c.DateText) + ", reason " + c.Reason +
                   ", GUID " + c.Guid + ", " + c.Lines.Count + " line(s), Dr " + NaAmt(c.Dr) + ", Cr " + NaAmt(c.Cr);
        }

        void ProveNonAccounting(Session s, YearBalances bal, SyncReport rep, HashSet<int> touched, SyncState state, CancellationToken ct)
        {
            var y = s.Year;
            bool apply = NonAccExclude;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            Step("Checking non-accounting vouchers against Tally's balances", 0, 0);

            // 1. Balantro (opening + stored lines) - Tally closing, per ledger
            var mv = Db.YearMovement(s.Party.Id, y.Id);
            var diff = new Dictionary<int, decimal>();
            var skip = new HashSet<int>();
            var mismatched = new List<int>();
            foreach (var kv in bal.ByLedger)
            {
                string name;
                bal.NameOf.TryGetValue(kv.Key, out name);
                if (Util.EqualFold(name, ProfitAndLoss)) { skip.Add(kv.Key); continue; }
                decimal m;
                mv.TryGetValue(kv.Key, out m);
                decimal d = kv.Value.Opening + m - kv.Value.Closing;
                diff[kv.Key] = d;
                if (Math.Abs(d) >= NonAccountingProof.Paisa) mismatched.Add(kv.Key);
            }
            if (mismatched.Count == 0)
            {
                Info("Non-accounting " + y.StrYear + ": every ledger agrees with Tally - nothing to remove (" + sw.ElapsedMilliseconds + " ms)");
                return;
            }

            // 2. candidates: stored vouchers on those ledgers whose base type is listed (or post-dated, when this run read the flag)
            var typeByGuid = Db.VoucherTypesOfLedgers(s.Party.Id, y.Id, mismatched);
            Dictionary<string, string> baseTypes = null;
            var reasonByGuid = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in typeByGuid)
            {
                string r;
                if (runNonAcc != null && runNonAcc.ReasonByGuid.TryGetValue(kv.Key, out r)) { reasonByGuid[kv.Key] = r; continue; }
                if (baseTypes == null) baseTypes = Tally.VoucherBaseTypes(ct, s.Company.Name, s.Company);
                string bt;
                if (!baseTypes.TryGetValue(kv.Value, out bt)) bt = kv.Value;
                reasonByGuid[kv.Key] = NonAccountingVouchers.Reason(bt, kv.Value, null, NonAccountingTypes, false);
            }
            var candGuids = reasonByGuid.Where(kv => kv.Value != null).Select(kv => kv.Key).ToList();
            if (candGuids.Count == 0)
            {
                Info("Non-accounting " + y.StrYear + ": " + mismatched.Count + " ledger(s) do not agree with Tally, but none of their vouchers is a non-accounting candidate - nothing to remove (" + sw.ElapsedMilliseconds + " ms)");
                return;
            }

            // 3. every stored line of the candidates (also on ledgers that agree with Tally: removing must not break those)
            var cands = new Dictionary<string, NonAccCandidate>(StringComparer.OrdinalIgnoreCase);
            foreach (var l in Db.VoucherLinesOfGuids(s.Party.Id, y.Id, candGuids))
            {
                NonAccCandidate c;
                if (!cands.TryGetValue(l.Guid, out c))
                    cands[l.Guid] = c = new NonAccCandidate { Guid = l.Guid, Reason = reasonByGuid[l.Guid], VchType = l.VchType, VchNo = l.VchNo, DateText = l.DateText };
                c.Add(l);
            }
            var decisions = NonAccountingProof.Decide(diff, cands.Values.ToList(), skip, id => { string n; return bal.NameOf.TryGetValue(id, out n) ? n : null; });
            var removeList = decisions.Where(d => d.Remove).ToList();
            var keepList = decisions.Where(d => !d.Remove).ToList();

            foreach (var d in keepList)
                rep.Issue("Non-accounting", d.Voucher.Guid, apply ? "Kept (not proven)" : "Report: kept", Describe(d.Voucher) + "; " + d.Why);
            rep.Count(apply ? "Non-accounting candidates kept (not proven)" : "Non-accounting candidates kept (report only)", keepList.Count);

            if (!apply)
            {
                foreach (var d in removeList)
                {
                    rep.Issue("Non-accounting", d.Voucher.Guid, "Report: would be removed", Describe(d.Voucher) + "; " + d.Why + ". Nothing changed (NonAccountingVouchers = Report).");
                    Info("Non-accounting " + y.StrYear + " (report only): would remove " + Describe(d.Voucher));
                }
                rep.Count("Non-accounting vouchers that would be removed (proven, report only)", removeList.Count);
                Info("Non-accounting " + y.StrYear + ": " + candGuids.Count + " candidate(s) on " + mismatched.Count + " ledger(s) not agreeing with Tally; " +
                     removeList.Count + " proven (report only), " + keepList.Count + " kept (" + sw.ElapsedMilliseconds + " ms)");
                return;
            }
            if (removeList.Count == 0)
            {
                rep.Count("Non-accounting vouchers removed (proven)", 0);
                Info("Non-accounting " + y.StrYear + ": " + candGuids.Count + " candidate(s), none proven - nothing removed (" + sw.ElapsedMilliseconds + " ms)");
                return;
            }

            // 4. backup BEFORE anything is deleted (no backup = nothing deleted)
            string backup = WriteNonAccBackup(s, removeList);
            if (backup == null)
            {
                rep.Warnings.Add("Non-accounting: " + removeList.Count + " voucher(s) are proven to be left out by Tally, but the backup file could not be written (State folder not set or not writable). Nothing was removed.");
                foreach (var d in removeList) rep.Issue("Non-accounting", d.Voucher.Guid, "Not removed (no backup)", Describe(d.Voucher) + "; " + d.Why);
                return;
            }

            // 5. delete (this party and year only; rolled back when the line count differs from the backup)
            var guids = removeList.Select(d => d.Voucher.Guid).ToList();
            int expected = removeList.Sum(d => d.Voucher.Lines.Count);
            HashSet<int> ledgers;
            try { ledgers = Db.RemoveVouchersOfYear(s.Party.Id, y.Id, guids, expected); }
            catch (Exception ex)
            {
                rep.Warnings.Add("Non-accounting: the proven vouchers could not be removed (" + ex.Message + "); nothing was removed. Backup: " + backup);
                return;
            }
            touched.UnionWith(ledgers);
            foreach (var d in removeList)
            {
                string text = Describe(d.Voucher) + "; " + d.Why + ". Its VchHistory lines were removed (backup: " + backup + ")";
                rep.Issue("Non-accounting", d.Voucher.Guid, "Removed (proven)", text);
                Info("Non-accounting " + y.StrYear + ": removed " + text);
                nonAccRemovedNow.Add(d.Voucher.Guid);
                VoucherId v;
                if (state != null && state.Vouchers.TryGetValue(d.Voucher.Guid, out v)) v.Stored = false;
            }
            rep.Count("Non-accounting vouchers removed (proven)", removeList.Count);
            rep.Count("Non-accounting lines removed (proven)", expected);
            rep.Warnings.Add("Non-accounting: " + removeList.Count + " voucher(s) (" + expected + " line(s)) removed from " + y.StrYear + " because Tally's ledger balances prove Tally leaves them out. Backup of every removed line: " + backup);
            Info("Non-accounting " + y.StrYear + ": " + removeList.Count + " removed, " + keepList.Count + " kept (" + sw.ElapsedMilliseconds + " ms)");
        }

        /// <summary>Reports\non-accounting-removed-[year]-[time].csv: every line about to be removed, as stored. null = not written.</summary>
        string WriteNonAccBackup(Session s, List<NonAccDecision> removeList)
        {
            if (string.IsNullOrEmpty(StateFolder)) return null;
            try
            {
                string root = Path.GetDirectoryName(StateFolder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                string dir = Path.Combine(string.IsNullOrEmpty(root) ? StateFolder : root, "Reports");
                Directory.CreateDirectory(dir);
                string file = Path.Combine(dir, "non-accounting-removed-" + s.Year.StrYear.Replace('/', '-') + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture) + ".csv");
                var sb = new StringBuilder();
                sb.AppendLine("iPartyId,iYearId,strYear,CompanyGUID,iVchId,strGUID,vchType,vchNo,strVchDate,iLedgerId,trnAccount,DRAmount,CRAmount,iAlterId,Reason,Proof,RemovedOn,Connector");
                string now = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                foreach (var d in removeList)
                    foreach (var l in d.Voucher.Lines.OrderBy(x => x.Id))
                        sb.AppendLine(string.Join(",", new[]
                        {
                            s.Party.Id.ToString(CultureInfo.InvariantCulture), s.Year.Id.ToString(CultureInfo.InvariantCulture), s.Year.StrYear, s.Company.GUID,
                            l.Id.ToString(CultureInfo.InvariantCulture), l.Guid, l.VchType, l.VchNo, l.DateText, l.LedgerId.ToString(CultureInfo.InvariantCulture), l.Account,
                            NaAmt(l.Dr), NaAmt(l.Cr), l.AlterId.ToString(CultureInfo.InvariantCulture), d.Voucher.Reason, d.Why, now, ConnectorVersion,
                        }.Select(x => CsvCell(x))));
                File.WriteAllText(file, sb.ToString(), new UTF8Encoding(true));
                // read back: the file must hold every line before anything is deleted
                int back = File.ReadAllLines(file, Encoding.UTF8).Length - 1;
                if (back < removeList.Sum(d => d.Voucher.Lines.Count)) return null;
                return file;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// The per company / year record of what Exclude left out (State folder, kind "nonacc"): the setting it was done with, every GUID
        /// removed (with reason and time), and "refetch" when a voucher left out is no longer a candidate in Tally (the next run then
        /// reads the whole year again, so it comes back).
        /// </summary>
        void SaveNonAccState(Session s, SyncState old, long nonAccSig)
        {
            if (string.IsNullOrEmpty(StateFolder)) return;
            var st = new SyncState { Kind = "nonacc", Company = s.Company.GUID, Year = s.Year.StrYear };
            if (old != null) foreach (var kv in old.Values) if (kv.Key.StartsWith("removed:", StringComparison.Ordinal)) st.Values[kv.Key] = kv.Value;
            string now = DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            foreach (var g in nonAccRemovedNow ?? new List<string>())
            {
                string reason;
                st.Values["removed:" + g] = ((runNonAcc != null && runNonAcc.ReasonByGuid.TryGetValue(g, out reason)) ? reason : "candidate") + " | " + now;
            }
            bool refetch = false;
            var removedKeys = st.Values.Keys.Where(k => k.StartsWith("removed:", StringComparison.Ordinal)).ToList();
            if (removedKeys.Count > 0 && lastFullCheckLive != null)
            {
                var storedNow = Db.VoucherGuidsOfYear(s.Party.Id, s.Year.Id);
                foreach (var k in removedKeys)
                {
                    string g = k.Substring("removed:".Length);
                    if (storedNow.Contains(g)) { st.Values.Remove(k); continue; }                   // stored again (read again / rollback)
                    if (!lastFullCheckLive.Contains(g)) { st.Values.Remove(k); continue; }          // deleted / cancelled in Tally
                    if (runNonAcc == null || !runNonAcc.ReasonByGuid.ContainsKey(g)) refetch = true; // no longer a candidate: bring it back
                }
            }
            bool used = st.Values.Keys.Any(k => k.StartsWith("removed:", StringComparison.Ordinal)) || NonAccBlind;
            st.Set("excludeUsed", used ? 1 : 0);
            st.Set("sig", nonAccSig == 0 ? -1 : nonAccSig);
            st.Set("refetch", refetch ? 1 : 0);
            try { st.Save(StateFolder); } catch (Exception) { }
        }
    }
}
