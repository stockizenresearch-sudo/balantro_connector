using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using BalantroConnector.Auth;
using BalantroConnector.Store;
using TallySync;

namespace BalantroConnector.Sync
{
    /// <summary>
    /// Push: portal entries (status 'saved') -> Tally.
    ///  - each entry gets a fixed PushID (SAL-12, PUR-7 ...) and REMOTEID companyGUID-TS-PushID, so it can never be created twice:
    ///    before sending, Tally is searched for it, and after sending, Tally is read back to confirm it
    ///  - only entries Tally confirms are marked 'Synced' (with Tally's GUID, master id and voucher number)
    ///  - anything else keeps status 'saved' with the reason in sync_error
    ///  - entries dated outside the chosen financial year are not sent
    /// 1.7.0 (Phase 5.2, decisions Q1-Q9, P1-P9):
    ///  - every push is an ATTEMPT in dbo.TallyPushAttempt (script 21), claimed first: one open attempt per entry, so two connectors
    ///    (or two clicks) can never send the same entry at the same time; every change has an audit row
    ///  - a normal Push sends only NEW entries; an entry whose push failed is sent again ONLY as a retry requested on the website by a
    ///    Data Entry Operator and approved by a Supervisor / Manager / Super Admin ("Run approved retries"). The Connector's own Retry
    ///    and "Mark as already in Tally" are removed
    ///  - "created but not confirmed" results are never retried automatically: they become a conflict and need "Confirm from Tally"
    ///    ("Run confirmations", which sends nothing); a retry is possible only after it reported "not found" within 24 hours (P9)
    ///  - Sales / Credit Notes are not sent into a voucher type with Automatic numbering (P2, BlockNumberedPushIntoAutomatic)
    /// </summary>
    public sealed partial class Connector
    {
        public const string RetryRemoved = "Retry from the Connector was removed in 1.7.0. Request the retry on the website (Tally Sync > Push History); " +
                                           "after a Supervisor, Manager or Super Admin approves it, use 'Run approved retries' here.";
        public const string MarkRemoved = "'Mark as already in Tally' was removed in 1.7.0. Request 'Confirm from Tally' on the website (Push History) and use " +
                                          "'Run confirmations' here: the entry is marked Synced only when Tally has it under its own REMOTEID.";

        /// <summary>1.7.0: config BlockNumberedPushIntoAutomatic (decision P2a, default true)</summary>
        public bool BlockNumberedPushIntoAutomatic = true;

        IPushHistoryStore Hist { get { return Db as IPushHistoryStore; } }

        public static string ConnectorVersion
        {
            get { var v = typeof(Connector).Assembly.GetName().Version; return v.Major + "." + v.Minor + "." + v.Build; }
        }

        PushRunner Runner(SyncReport rep)
        {
            return new PushRunner { UserId = auth.UserId, Email = auth.Email ?? "", Machine = Environment.MachineName, Version = ConnectorVersion, RunId = rep.RunId };
        }

        public SyncReport Push(Session s, string kind, bool failedOnly, CancellationToken ct)
        {
            RequireYear(s);
            return Run(s, (failedOnly ? "Retry failed " : "Push ") + PushKind.Title(kind), ct, rep =>
            {
                if (failedOnly) throw new InvalidOperationException(RetryRemoved);
                StartPushRun(s, rep);
                PushCore(s, kind, null, rep, ct);
            });
        }

        /// <summary>Ledgers first (only with PushAllIncludesLedgers), then every voucher kind. New entries only.</summary>
        public SyncReport PushAll(Session s, bool failedOnly, CancellationToken ct)
        {
            RequireYear(s);
            return Run(s, failedOnly ? "Retry all failed" : "Push all", ct, rep =>
            {
                if (failedOnly) throw new InvalidOperationException(RetryRemoved);
                StartPushRun(s, rep);
                bool anyVouchers = true;
                try
                {
                    var counts = Db.PushCounts(s.Party.Id);
                    anyVouchers = PushKind.All.Any(k => k != PushKind.Ledger && counts.ContainsKey(k) && counts[k][0] > 0);
                }
                catch (Exception) { anyVouchers = true; }
                ForKinds(s, rep, ct, anyVouchers, k =>
                {
                    if (k == PushKind.Ledger && !PushAllIncludesLedgers)
                    {
                        // 1.5: a ledger is created in Tally only on an explicit request (the Ledgers button), never as a side effect of Push All
                        int waiting = 0;
                        try { var lc = Db.PushCounts(s.Party.Id); if (lc.ContainsKey(k)) waiting = lc[k][0]; }
                        catch (Exception) { waiting = 0; }
                        if (waiting > 0)
                            rep.Warnings.Add(waiting + " new ledger(s) made in the portal are not in Tally yet. Push All does not create ledgers: " +
                                             "check them and use the Ledgers button (or set PushAllIncludesLedgers = true in the .config file).");
                        return false;
                    }
                    return true;
                }, (k, one) => PushCore(s, k, null, one, ct));
            });
        }

        /// <summary>
        /// 1.7.0: the website's approved retry requests of this company and year, kind by kind (ledgers first).
        /// Each is checked again (P7 / P9 / open conflicts) just before it is sent.
        /// </summary>
        public SyncReport RunApprovedRetries(Session s, CancellationToken ct)
        {
            RequireYear(s);
            return Run(s, "Run approved retries", ct, rep =>
            {
                StartPushRun(s, rep);
                var reqs = Hist.PushOpenRequests(s.Party.Id, s.Company.GUID, "Retry");
                if (reqs.Count == 0) { Info("No approved retry is waiting for this company."); rep.Count("Approved retries waiting", 0); return; }
                var byKind = reqs.GroupBy(r => r.Kind).ToDictionary(g => g.Key, g => g.ToDictionary(r => r.EntityId, r => r.Id));
                ForKinds(s, rep, ct, byKind.Keys.Any(k => k != PushKind.Ledger), k => byKind.ContainsKey(k), (k, one) => PushCore(s, k, byKind[k], one, ct));
            });
        }

        /// <summary>Removed in 1.7.0 (decision P6a). Kept so that an old caller gets the reason instead of a missing method.</summary>
        public SyncReport MarkAsInTally(Session s, string kind, IEnumerable<long> ids, CancellationToken ct)
        {
            return Run(s, "Mark as already in Tally: " + PushKind.Title(kind), ct, rep => { throw new InvalidOperationException(MarkRemoved); }, false);
        }

        /// <summary>Push needs script 21 (Pull, Reconcile and the screens do not). Ends attempts left Running by this computer.</summary>
        void StartPushRun(Session s, SyncReport rep)
        {
            var h = Hist;
            string p = h == null ? "This database store has no push history (script 21): Connector 1.7.0 does not push without it." : h.PushHistoryProblem();
            if (p != null) throw new InvalidOperationException(p);
            Tally.BlockNumberedIntoAutomatic = BlockNumberedPushIntoAutomatic;
            int n = h.PushMarkInterrupted(s.Party.Id, Environment.MachineName);
            if (n > 0) rep.Warnings.Add(n + " push attempt(s) left running by an earlier session on this computer were ended as interrupted (Failed / Stopped). " +
                                        "Nothing is sent again for them without a website request; Tally is always checked by REMOTEID first.");
            // 1.7.16: failed entries corrected on the website go back to Pending first, so this Push sends them with the latest data
            try
            {
                var fr = RefreshFailedCore(s, Runner(rep));
                if (fr.Problem == null && fr.Returned > 0)
                {
                    rep.Count("Corrected failed entries back to Pending", fr.Returned);
                    Info(fr.Summary());
                }
                if (fr.Problem == null && fr.KeptFailed > 0)
                    rep.Warnings.Add(fr.KeptFailed + " corrected failed entr" + (fr.KeptFailed == 1 ? "y was" : "ies were") + " not sent again: " +
                                     string.Join(" | ", fr.Lines.Where(l => l.Contains("not back to Pending")).Take(10)));
                foreach (var l in fr.Lines) Info("  " + l);
            }
            catch (Exception ex) { rep.Warnings.Add("Refresh of failed entries not done: " + ex.Message); }
        }

        void ForKinds(Session s, SyncReport rep, CancellationToken ct, bool anyVouchers, Func<string, bool> wanted, Action<string, SyncReport> body)
        {
            try
            {
                foreach (var k in PushKind.All)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!wanted(k)) continue;
                    if (k != PushKind.Ledger && anyVouchers && Tally.SharedLookups == null)
                    {
                        // 1.3: after the ledgers, read what exists in Tally once for all voucher kinds
                        Tally.StartPushSession();
                        Tally.SharedLookups = Tally.LoadLookups(ct, Tally.Tally.Company(ct, s.Company.Name), true);
                    }
                    var one = new SyncReport { Action = k, RunId = rep.RunId };
                    try { body(k, one); }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { one.Fail(PushKind.Title(k) + ": " + ex.Message); }
                    rep.Add(one);
                }
            }
            finally { Tally.EndPushSession(); }
        }

        // ------------------------------------------------------------------ one kind

        /// <summary>
        /// approved == null: a normal Push of NEW entries (never attempted, no reason in sync_error).
        /// approved != null: entity id -> attempt id of the approved website retry requests of this kind.
        /// </summary>
        void PushCore(Session s, string kind, Dictionary<long, long> approved, SyncReport rep, CancellationToken ct)
        {
            var hist = Hist;
            var who = Runner(rep);
            bool retry = approved != null;
            var src = Db.LoadPush(kind, s.Party.Id, retry);
            var heads = src.Tables["Header"];
            string title = PushKind.Title(kind);

            var rowsById = new Dictionary<long, DataRow>();
            foreach (DataRow h in heads.Rows) rowsById[Util.Long(h, "id")] = h;
            if (retry)
            {
                // a request whose entry is no longer waiting (Synced, deleted, back to new): ended without sending anything
                foreach (var kv in approved.Where(a => !rowsById.ContainsKey(a.Key)).ToList())
                {
                    if (!hist.PushClaimRequest(kv.Value, s.Party.Id, s.Company.GUID, who)) continue;
                    Finish(kv.Value, new PushFinishInfo { Status = "Cancelled", Outcome = "AlreadySynced", AuditEvent = "AttemptCancelled",
                        Error = "The entry is no longer waiting for a retry (Synced, deleted, or no longer failed). Nothing was sent." }, who, rep);
                    rep.Issue(kind, kind + "-" + kv.Key, "Cancelled", "No longer waiting for a retry; nothing sent.");
                }
            }
            if (heads.Rows.Count == 0) { Info(title + ": nothing to push"); return; }

            var push = TallySchema.NewPushDataSet();
            var mapped = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);   // PushID -> Balantro id
            var attempt = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);  // PushID -> attempt id
            var snaps = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase); // PushID -> snapshot, hash
            var refs = new Dictionary<string, VoucherRef>(StringComparer.OrdinalIgnoreCase);   // 1.7.15: PushID -> its references for error lines
            int outside = 0, needRequest = 0, busy = 0;
            TallyLookups bankLookups = null;
            var batch = Guid.NewGuid();
            int pos = 0;
            foreach (DataRow h in heads.Rows)
            {
                long id = Util.Long(h, "id");
                string pid = kind + "-" + id;
                if (retry && !approved.ContainsKey(id)) continue;
                refs[pid] = RefOf(kind, h, id, s);
                string err0 = heads.Columns.Contains("sync_error") ? Util.Str(h, "sync_error") : "";
                if (!retry && err0 != "") { needRequest++; continue; }    // failed before: only an approved website request sends it again
                if (kind != PushKind.Ledger)
                {
                    var d = Util.Date(h, DateColumn(kind));
                    if (d.HasValue && (d.Value < s.Year.From || d.Value > s.Year.To)) { outside++; continue; }   // a request stays Pending
                }
                string snap = Snapshot(h, src, id), hash = Sha256(snap);
                long aid;
                if (retry)
                {
                    aid = approved[id];
                    string gate = hist.PushRetryGate(s.Party.Id, kind, id, err0);
                    if (!hist.PushClaimRequest(aid, s.Party.Id, s.Company.GUID, who)) { busy++; continue; }
                    if (gate != null)
                    {
                        Finish(aid, new PushFinishInfo { Status = "Cancelled", Outcome = "Stopped", AuditEvent = "AttemptCancelled", Error = gate, Snapshot = snap, PayloadHash = hash }, who, rep);
                        rep.Issue(kind, pid, "Not sent", gate, refs[pid]);
                        continue;
                    }
                }
                else
                {
                    aid = hist.PushClaimNew(new PushClaim
                    {
                        PartyId = s.Party.Id, CompanyGuid = s.Company.GUID, YearId = s.Year.Id, StrYear = s.Year.StrYear, Kind = kind, EntityId = id,
                        RemoteId = s.Company.GUID + "-TS-" + pid, Snapshot = snap, PayloadHash = hash, EntryUpdatedAt = UpdatedAt(h),
                        BalantroNumber = Number(kind, h), BatchRef = batch, BatchPosition = ++pos, Runner = who,
                    });
                    if (aid == 0) { busy++; continue; }
                }
                attempt[pid] = aid;
                snaps[pid] = new[] { snap, hash };

                string err = "";
                if (kind == PushKind.Bank)
                {
                    // 1.7.16: a bank Payment / Receipt / Contra is never sent without a valid Bank Name: a ledger in Tally under Bank Accounts,
                    // Bank OD A/c or Bank OCC A/c. Checked against Tally itself BEFORE the voucher is built, so an invalid entry is never
                    // part of the batch sent to Tally.
                    try
                    {
                        if (Util.Str(h, "bank_name").Trim() == "") err = "Bank Name (bank_name) is empty: a bank entry is never sent without its bank ledger.";
                        else
                        {
                            if (bankLookups == null) bankLookups = Tally.SharedLookups ?? Tally.LoadLookups(ct, Tally.Tally.Company(ct, s.Company.Name), false);
                            string bp = bankLookups.BankLedgerProblem(Util.Str(h, "bank_name"));
                            if (bp != null) err = bp + " Choose the bank ledger of this entry on the website (Bank Name); it is sent at the next Push after the correction.";
                            // 1.7.17: a Contra's other ledger must be a bank (also OD / OCC) or cash ledger in Tally
                            else if (Util.EqualFold(Util.Str(h, "vch_type").Trim(), "Contra"))
                            {
                                string cp = bankLookups.ContraLedgerProblem(Util.Str(h, "ledger_name"));
                                if (cp != null) err = cp;
                            }
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { err = "The Bank Name could not be checked in Tally (" + ex.Message + "); not sent."; }
                }
                if (err == "")
                {
                    try { err = PushMap.Add(kind, h, src, push, pid, s.Company); }
                    catch (Exception ex) { err = "Could not read the entry: " + ex.Message; }
                }
                if (err != "")
                {
                    var o = new PushOutcome { Status = "Failed", Error = err };
                    Save(kind, id, o, rep, pid, refs[pid]);
                    Finish(aid, new PushFinishInfo { Status = "Failed", Outcome = "ValidationFailed", AuditEvent = "AttemptFailed", Error = err,
                                                     Snapshot = retry ? snap : null, PayloadHash = retry ? hash : null }, who, rep);
                    continue;
                }
                mapped[pid] = id;
                if (kind != PushKind.Ledger && (retry || (heads.Columns.Contains("push_attempts") && Util.Long(h, "push_attempts") > 0)))
                {
                    // sent before: also look for it in Tally by date and amounts before sending again
                    var vt = push.Tables[TallySchema.Voucher];
                    if (!vt.Columns.Contains("CheckAmounts")) vt.Columns.Add("CheckAmounts", typeof(bool));
                    foreach (DataRow v in vt.Rows) if (Util.Str(v, "PushID") == pid) v["CheckAmounts"] = true;
                }
            }
            if (outside > 0)
            {
                rep.Count(title + " outside " + s.Year.StrYear + " (not sent)", outside);
                rep.Warnings.Add(outside + " " + title + " entr" + (outside == 1 ? "y is" : "ies are") + " dated outside " + s.Year.StrYear + " and were not sent; choose their year to push them.");
            }
            if (needRequest > 0)
            {
                rep.Count(title + " waiting for a retry request", needRequest);
                rep.Warnings.Add(needRequest + " " + title + " entr" + (needRequest == 1 ? "y" : "ies") + " failed before and " + (needRequest == 1 ? "is" : "are") +
                                 " not sent by Push: a Data Entry Operator requests the retry on the website and a Supervisor / Manager approves it.");
            }
            if (busy > 0) rep.Warnings.Add(busy + " " + title + " entr" + (busy == 1 ? "y has" : "ies have") + " an attempt open elsewhere (another connector or an earlier click) and " +
                                           (busy == 1 ? "was" : "were") + " not sent now.");

            if (mapped.Count > 0)
            {
                DataTable results = kind == PushKind.Ledger ? push.Tables[TallySchema.Ledger] : push.Tables[TallySchema.Voucher];
                try
                {
                    if (kind == PushKind.Ledger) Tally.PushLedgers(s.Company.Name, push, ct);
                    else Tally.PushVouchers(s.Company.Name, push, null, false, ct);
                }
                finally
                {
                    // whatever Tally answered is saved even if the push stopped half way; the rest: attempt ended, FM entry unchanged
                    foreach (DataRow r in results.Rows)
                    {
                        string pid = Util.Str(r, "PushID");
                        long id;
                        if (!mapped.TryGetValue(pid, out id)) continue;
                        var o = Outcome(kind, r, s.Company);
                        string[] sn = snaps[pid];
                        if (o == null)
                        {
                            Finish(attempt[pid], new PushFinishInfo { Status = "Cancelled", Outcome = "Stopped", AuditEvent = "AttemptCancelled",
                                Error = "Stopped before Tally answered for this entry. The entry is unchanged; Tally is checked by REMOTEID before it is ever sent again.",
                                Snapshot = retry ? sn[0] : null, PayloadHash = retry ? sn[1] : null }, who, rep);
                            continue;
                        }
                        Save(kind, id, o, rep, pid, refs[pid]);
                        var f = FinishFor(kind, r, o);
                        if (retry) { f.Snapshot = sn[0]; f.PayloadHash = sn[1]; }
                        Finish(attempt[pid], f, who, rep);
                    }
                    try { Db.RecountUploads(kind, s.Party.Id); }
                    catch (Exception ex) { rep.Warnings.Add("Upload counters not updated: " + ex.Message); }
                }
            }
            Info(title + ": " + rep.Get(title + " synced") + " synced, " + rep.Get(title + " failed") + " failed");
        }

        /// <summary>The attempt's result. A failure to write it is reported, never hidden (the attempt then stays Running and blocks a new push of the entry).</summary>
        void Finish(long attemptId, PushFinishInfo f, PushRunner who, SyncReport rep)
        {
            try { Hist.PushFinish(attemptId, f, who); }
            catch (Exception ex)
            {
                rep.Warnings.Add("Push attempt " + attemptId + ": the result could not be written to the push history (" + ex.Message + "). " +
                                 "The attempt stays Running and blocks the entry until the next start of a push on this computer ends it as interrupted.");
            }
        }

        /// <summary>Attempt status / outcome / conflict from the engine row and the Balantro result.</summary>
        static PushFinishInfo FinishFor(string kind, DataRow r, PushOutcome o)
        {
            string code = r.Table.Columns.Contains("OutcomeCode") ? Util.Str(r, "OutcomeCode") : "";
            string match = r.Table.Columns.Contains("MatchMethod") ? Util.Str(r, "MatchMethod") : "";
            var f = new PushFinishInfo { TallyGuid = o.TallyGuid, TallyMasterId = o.TallyMasterId, TallyVchNo = o.TallyVchNo, Error = o.Error, MatchMethod = match == "" ? "None" : match };
            if (o.Status == "Synced")
            {
                f.Status = "Success"; f.AuditEvent = "AttemptSucceeded";
                f.Outcome = code != "" ? code : (Util.EqualFold(Util.Str(r, "Status"), TallySchema.StatusDuplicate) ? "AlreadyInTallyByRemoteId" : "Created");
                return f;
            }
            f.Outcome = code != "" ? code : "TallyRejected";
            switch (f.Outcome)
            {
                case "CreatedNotConfirmed":
                case "BatchUnconfirmed": f.ConflictType = "CreationNotConfirmed"; break;
                case "MatchingVoucherNotOurs": f.ConflictType = "MatchingVoucherNotOurs"; break;
                case "LedgerExistsDifferent": f.ConflictType = "LedgerExistsDifferent"; break;
            }
            if (f.ConflictType != null)
            {
                f.Status = "Conflict"; f.AuditEvent = "AttemptConflict";
                f.ConflictDetails = "{\"outcome\":" + MiniJson.Quote(f.Outcome) + ",\"message\":" + MiniJson.Quote(o.Error ?? "") + "}";
            }
            else { f.Status = "Failed"; f.AuditEvent = "AttemptFailed"; }
            return f;
        }

        static string Number(string kind, DataRow h)
        {
            foreach (var c in new[] { "invoice_no", "note_no", "journal_no", "ref_no", "Name" })
                if (h.Table.Columns.Contains(c) && Util.Str(h, c) != "") return Util.Str(h, c);
            return "";
        }

        static DateTime? UpdatedAt(DataRow h)
        {
            if (!h.Table.Columns.Contains("updated_at") || h["updated_at"] == DBNull.Value) return null;
            try { return Convert.ToDateTime(h["updated_at"]); } catch (Exception) { return null; }
        }

        /// <summary>P4a: the entry as it was sent, as JSON (header columns + child rows). No XML is stored.</summary>
        static string Snapshot(DataRow h, DataSet src, long id)
        {
            var b = new StringBuilder("{\"header\":");
            Obj(b, h);
            foreach (var t in new[] { "Items", "Gst", "Charges" })
            {
                b.Append(",\"" + t.ToLowerInvariant() + "\":[");
                bool first = true;
                if (src.Tables.Contains(t) && src.Tables[t].Columns.Contains("transaction_id"))
                    foreach (DataRow r in src.Tables[t].Rows)
                    {
                        if (Util.Long(r, "transaction_id") != id) continue;
                        if (!first) b.Append(',');
                        Obj(b, r);
                        first = false;
                    }
                b.Append(']');
            }
            return b.Append('}').ToString();
        }

        static void Obj(StringBuilder b, DataRow r)
        {
            b.Append('{');
            bool first = true;
            foreach (DataColumn c in r.Table.Columns)
            {
                if (!first) b.Append(',');
                first = false;
                b.Append(MiniJson.Quote(c.ColumnName)).Append(':');
                object v = r[c];
                if (v == null || v == DBNull.Value) b.Append("null");
                else if (v is DateTime) b.Append(MiniJson.Quote(((DateTime)v).ToString("yyyy-MM-ddTHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture)));
                else if (v is decimal || v is int || v is long || v is short || v is double || v is float || v is byte)
                    b.Append(Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture));
                else if (v is bool) b.Append((bool)v ? "true" : "false");
                else if (v is byte[]) b.Append("null");
                else b.Append(MiniJson.Quote(Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture)));
            }
            b.Append('}');
        }

        static string Sha256(string s)
        {
            using (var sha = SHA256.Create())
            {
                var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(s ?? ""));
                var o = new StringBuilder(64);
                foreach (var x in bytes) o.Append(x.ToString("x2"));
                return o.ToString();
            }
        }

        static string DateColumn(string kind)
        {
            switch (kind)
            {
                case PushKind.CreditNote:
                case PushKind.DebitNote: return "note_date";
                case PushKind.Bank: return "txn_date";
                default: return "date";
            }
        }

        void Save(string kind, long id, PushOutcome o, SyncReport rep, string pid, VoucherRef r = null)
        {
            Db.SavePushResult(kind, id, o);
            string title = PushKind.Title(kind);
            if (o.Status == "Synced") rep.Count(title + " synced", 1);
            else rep.Count(title + " failed", 1);
            if (o.Status != "Synced" || o.Error != "")
            {
                if (r != null) { r.TallyNo = o.TallyVchNo ?? ""; r.TallyGuid = o.TallyGuid ?? ""; }
                rep.Issue(kind, pid, o.Status, o.Error, r);
            }
        }

        /// <summary>
        /// 1.7.15: what identifies the entry in Balantro (its number, its id) and in Tally (filled from Tally's answer), for the
        /// error lines of a push. Only values present in the entry are used.
        /// </summary>
        static VoucherRef RefOf(string kind, DataRow h, long id, Session s)
        {
            string type = PushKind.Title(kind);
            foreach (var c in new[] { "voucher_type", "vch_type", "txn_type", "type" })
                if (kind == PushKind.Bank && h.Table.Columns.Contains(c) && Util.Str(h, c) != "") { type = Util.Str(h, c) + " (bank)"; break; }
            DateTime? d = null;
            if (kind != PushKind.Ledger) { try { d = Util.Date(h, DateColumn(kind)); } catch (Exception) { d = null; } }
            return new VoucherRef
            {
                Operation = "PUSH", VoucherType = type, Date = d, BalantroNo = Number(kind, h), BalantroRef = PushKind.Title(kind) + " entry id " + id,
                Company = s.Company.Name + " (Balantro client " + s.Party + ")",
            };
        }

        /// <summary>
        /// Turns the engine's result into the Balantro status. Only what Tally confirms becomes Synced:
        ///  - Done with Tally's GUID / master id (read back after sending)
        ///  - Duplicate found by its own REMOTEID (it was sent before, e.g. a run that stopped half way)
        ///  - for ledgers: a ledger of that name already in Tally UNDER THE SAME GROUP (1.7.0, Q7)
        /// A voucher Tally already has under the same type, number and date but not sent by the connector is not
        /// marked: it may be a different entry, so it stays failed (with a conflict) until someone checks it.
        /// The texts of "created but not confirmed" keep the 1.6.0 wording the website recognises (P7).
        /// </summary>
        static PushOutcome Outcome(string kind, DataRow r, TallyCompany co)
        {
            string st = Util.Str(r, "Status");
            if (st == "") return null;
            var o = new PushOutcome
            {
                TallyGuid = Util.Str(r, "TallyGUID"), TallyMasterId = Util.Long(r, "TallyMasterID"),
                TallyVchNo = r.Table.Columns.Contains("TallyVoucherNumber") ? Util.Str(r, "TallyVoucherNumber") : "",
                Error = Util.Str(r, "ErrorMessage"),
            };
            string remote = co.GUID + "-TS-" + Util.Str(r, "PushID");
            if (Util.EqualFold(st, TallySchema.StatusDone))
            {
                if (o.TallyGuid == "" && o.TallyMasterId == 0)
                {
                    o.Status = "Failed";
                    o.Error = "Tally reported the entry as created but it could not be read back to confirm it. It is NOT sent again automatically: " +
                              "use Confirm from Tally on the website (Push History).";
                    if (r.Table.Columns.Contains("OutcomeCode") && Util.Str(r, "OutcomeCode") == "") r["OutcomeCode"] = "CreatedNotConfirmed";
                }
                else { o.Status = "Synced"; o.Error = ""; }
            }
            else if (Util.EqualFold(st, TallySchema.StatusDuplicate))
            {
                if (kind == PushKind.Ledger || Util.EqualFold(o.TallyGuid, remote)) { o.Status = "Synced"; o.Error = "Already in Tally: " + o.Error; }
                else
                {
                    o.Status = "Failed";
                    o.Error = "Not created: " + o.Error + " It could not be confirmed as this entry (entered in Tally by hand, or an earlier push). " +
                              "Review it on the website (Push History): resolve the conflict there, or correct the entry on the portal.";
                    o.TallyGuid = ""; o.TallyMasterId = 0; o.TallyVchNo = "";
                    if (r.Table.Columns.Contains("OutcomeCode")) r["OutcomeCode"] = "MatchingVoucherNotOurs";
                }
            }
            else
            {
                o.Status = "Failed";
                if (o.Error == "") o.Error = "Tally did not create the entry.";
                if (o.Error.IndexOf("Voucher date is missing", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    // 1.3.1: Tally's own wording is misleading - the date was sent. Seen with Tally in Educational mode.
                    DateTime? d = r.Table.Columns.Contains("Date") && r["Date"] is DateTime ? (DateTime)r["Date"] : (DateTime?)null;
                    o.Error += " [Connector: the date " + (d.HasValue ? d.Value.ToString("dd-MM-yyyy") + " " : "") + "was sent. Tally gives this message when it refuses the date: " +
                               "in Educational (unlicensed) mode Tally accepts only the 1st, 2nd and 31st of a month; also check that the date is inside the company's books period.]";
                }
                o.TallyGuid = ""; o.TallyMasterId = 0; o.TallyVchNo = "";
            }
            return o;
        }
    }

    /// <summary>Balantro portal rows -> rows of the push DataSet (same tables and columns as the pull).</summary>
    public static class PushMap
    {
        /// <summary>Adds one entry; returns "" or why it cannot be sent.</summary>
        public static string Add(string kind, DataRow h, DataSet src, DataSet push, string pid, TallyCompany co)
        {
            switch (kind)
            {
                case PushKind.Ledger: return Ledger(h, push, pid);
                case PushKind.Sales: return Invoice(h, src, push, pid, "Sales", "vchType", "date", "invoice_no", true, true, "sales_ledger_name", "sales_ledger", "amount");
                case PushKind.Purchase: return Invoice(h, src, push, pid, "Purchase", "vchType", "date", "invoice_no", false, false, "purchase_ledger_name", "purchase_ledger", "amount");
                case PushKind.CreditNote: return Invoice(h, src, push, pid, "Credit Note", "vch_type", "note_date", "note_no", false, true, "sales_ledger_name", "sales_ledger", "taxable_amount");
                case PushKind.DebitNote: return Invoice(h, src, push, pid, "Debit Note", "vch_type", "note_date", "note_no", true, false, "purchase_ledger_name", "purchase_ledger", "taxable_amount");
                case PushKind.Journal: return Journal(h, src, push, pid);
                case PushKind.Bank: return Bank(h, push, pid);
            }
            return "Unknown kind " + kind;
        }

        /// <summary>"24-Gujarat", "24" or "Gujarat" -> "Gujarat" (Tally wants the state name).</summary>
        public static string StateName(string pos)
        {
            pos = (pos ?? "").Trim();
            var m = System.Text.RegularExpressions.Regex.Match(pos, @"^(\d{1,2})\s*(?:[-:]\s*(.*))?$");
            if (!m.Success) return pos;
            if (m.Groups[2].Success && m.Groups[2].Value.Trim() != "") return m.Groups[2].Value.Trim();
            string name;
            return GstStates.ByCode.TryGetValue(m.Groups[1].Value.PadLeft(2, '0'), out name) ? name : pos;
        }

        static string S(DataRow r, string col) { return r.Table.Columns.Contains(col) ? Util.Str(r, col) : ""; }
        static decimal D(DataRow r, string col) { return r.Table.Columns.Contains(col) ? Util.Dec(r, col) : 0; }

        static List<DataRow> Children(DataSet src, string table, long id)
        {
            var o = new List<DataRow>();
            if (!src.Tables.Contains(table)) return o;
            foreach (DataRow r in src.Tables[table].Rows) if (Util.Long(r, "transaction_id") == id) o.Add(r);
            return o.OrderBy(r => Util.Long(r, "id")).ToList();
        }

        static DataRow Head(DataSet push, string pid, string type, string baseType, DateTime date, string number, string reference, string narration, string party)
        {
            var v = push.Tables[TallySchema.Voucher].NewRow();
            v["PushID"] = pid;
            v["VoucherTypeName"] = type;
            v["BaseVoucherType"] = baseType;
            v["Date"] = date;
            v["VoucherNumber"] = number;
            if (reference != "") { v["Reference"] = reference; v["ReferenceDate"] = date; }
            v["Narration"] = narration;
            v["PartyLedgerName"] = party;
            v["Status"] = TallySchema.StatusPending;
            push.Tables[TallySchema.Voucher].Rows.Add(v);
            return v;
        }

        /// <summary>
        /// 1.7.18: ledger lines added up per (ledger name, GST rate), in the order they first appear. Amounts are summed exactly
        /// (decimal, already rounded to the paisa per row), so the voucher total and the GST total do not change.
        /// </summary>
        internal sealed class GroupedLines
        {
            public sealed class Item { public string Ledger; public decimal Rate; public decimal Amount; }
            readonly Dictionary<string, Item> byKey = new Dictionary<string, Item>(StringComparer.OrdinalIgnoreCase);
            public readonly List<Item> Lines = new List<Item>();

            public void Add(string ledger, decimal rate, decimal amount)
            {
                string key = ledger.Trim() + "\u0001" + decimal.Round(rate, 4).ToString(System.Globalization.CultureInfo.InvariantCulture);
                Item it;
                if (!byKey.TryGetValue(key, out it))
                {
                    it = new Item { Ledger = ledger, Rate = rate };
                    byKey[key] = it;
                    Lines.Add(it);
                }
                it.Amount += amount;
            }
        }

        static void Line(DataSet push, string pid, ref int line, string ledger, decimal amount, bool? isParty = null)
        {
            var t = push.Tables[TallySchema.VoucherLedger];
            var r = t.NewRow();
            r["PushID"] = pid;
            r["LedgerLine"] = ++line;
            r["LedgerName"] = ledger;
            r["Amount"] = amount;
            r["IsDeemedPositive"] = amount < 0;
            if (isParty.HasValue) r["IsPartyLedger"] = isParty.Value;
            t.Rows.Add(r);
        }

        /// <summary>
        /// Sales, Purchase, Credit Note and Debit Note, as the old connector built them:
        /// party = total_amount; sales/purchase ledger = amount (or the items, or the custom GST rows' ledger_name/amount);
        /// taxes from the header (gst_mode standard) or from the *CustomGst rows (custom); round-off as stored.
        /// partyDebit: Sales and Debit Note debit the party; Purchase and Credit Note credit it.
        /// </summary>
        static string Invoice(DataRow h, DataSet src, DataSet push, string pid, string defType, string typeCol, string dateCol, string noCol,
                              bool partyDebit, bool numbered, string ledgerCol, string ledgerCol2, string amountCol)
        {
            long id = Util.Long(h, "id");
            var d = Util.Date(h, dateCol);
            if (!d.HasValue) return dateCol + " is empty.";
            string party = S(h, "party_name");
            if (party == "") party = S(h, "party_ledger");
            if (party == "") return "party_name is empty.";
            string no = S(h, noCol);
            string type = S(h, typeCol) != "" ? S(h, typeCol) : defType;
            string ledger = S(h, ledgerCol) != "" ? S(h, ledgerCol) : S(h, ledgerCol2);
            decimal total = D(h, "total_amount");
            if (total == 0) return "total_amount is 0.";
            int sign = partyDebit ? 1 : -1;     // +1: party Dr (negative), others Cr (positive)
            bool custom = Util.EqualFold(S(h, "gst_mode"), "custom");
            var items = Children(src, "Items", id);
            var gst = custom ? Children(src, "Gst", id) : new List<DataRow>();

            // Sales / Credit Note: the invoice number is the Tally voucher number.
            // Purchase / Debit Note: the supplier's number goes in Reference (Tally numbers the voucher itself), so two
            // suppliers with the same bill number on the same day can never be mistaken for one another.
            var head = Head(push, pid, type, defType, d.Value, numbered ? no : "", no, Narration(Util.FirstNonEmpty(S(h, "Remarks"), S(h, "remarks")), no, party), party);
            if (S(h, "gst_no") != "") head["PartyGSTIN"] = S(h, "gst_no");
            if (S(h, "place_of_supply") != "") head["PlaceOfSupply"] = StateName(S(h, "place_of_supply"));

            int line = 0;
            Line(push, pid, ref line, party, -sign * total, true);
            string against = S(h, "against_invoice");
            if (against != "")
            {
                var b = push.Tables[TallySchema.VoucherBill].NewRow();
                b["PushID"] = pid; b["LedgerLine"] = 1; b["BillLine"] = 1; b["Name"] = against; b["BillType"] = "Agst Ref"; b["Amount"] = -sign * total;
                push.Tables[TallySchema.VoucherBill].Rows.Add(b);
            }

            if (items.Count > 0)
            {
                if (ledger == "") return ledgerCol + " is empty (the items need a sales or purchase ledger).";
                int il = 0;
                foreach (var it in items)
                {
                    string name = S(it, "item_name");
                    if (name == "") return "An item has no item_name.";
                    decimal q = D(it, "quantity"), rate = D(it, "rate");
                    decimal amt = Math.Round(q * rate, 2, MidpointRounding.AwayFromZero);
                    if (q == 0 && rate == 0) amt = D(it, "amount");
                    // 1.4: discount % of the line (sales invoice). The portal's line amount is already after the discount.
                    decimal disc = D(it, "discount_percent");
                    if (disc > 0 && disc < 100)
                        amt = D(it, "amount") > 0 ? D(it, "amount") : Math.Round(q * rate * (1 - disc / 100), 2, MidpointRounding.AwayFromZero);
                    else disc = 0;
                    string unit = S(it, "unit");
                    var r = push.Tables[TallySchema.VoucherInventory].NewRow();
                    r["PushID"] = pid; r["ItemLine"] = ++il; r["StockItemName"] = name; r["ActualQty"] = q; r["BilledQty"] = q;
                    r["Unit"] = unit; r["Rate"] = rate; r["RateUnit"] = unit; r["Amount"] = sign * amt; r["IsDeemedPositive"] = sign < 0;
                    if (disc != 0) r["Discount"] = disc;
                    push.Tables[TallySchema.VoucherInventory].Rows.Add(r);
                    var a = push.Tables[TallySchema.VoucherInvAccounting].NewRow();
                    a["PushID"] = pid; a["ItemLine"] = il; a["AccLine"] = 1; a["LedgerName"] = ledger; a["Amount"] = sign * amt;
                    push.Tables[TallySchema.VoucherInvAccounting].Rows.Add(a);
                }
                // 1.4: Other Charges (Freight, Packing ...) of a sales invoice: one ledger line each, same side as the items
                foreach (var c in Children(src, "Charges", id))
                {
                    decimal ca = D(c, "amount");
                    if (ca == 0) continue;
                    string cl = S(c, "ledger_name");
                    if (cl == "") return "Other charge " + Util.Long(c, "id") + " has no ledger_name.";
                    Line(push, pid, ref line, cl, sign * ca);
                }
            }
            else if (custom && gst.Any(g => S(g, "ledger_name") != ""))
            {
                // 1.7.18: one line per sales/purchase ledger and GST rate (rows of the same ledger and rate are added up)
                var byLedger = new GroupedLines();
                foreach (var g in gst) if (S(g, "ledger_name") != "" && D(g, "amount") != 0) byLedger.Add(S(g, "ledger_name"), D(g, "gst_rate"), D(g, "amount"));
                foreach (var gl in byLedger.Lines) if (gl.Amount != 0) Line(push, pid, ref line, gl.Ledger, sign * gl.Amount);
            }
            else
            {
                if (ledger == "") return ledgerCol + " is empty.";
                Line(push, pid, ref line, ledger, sign * D(h, amountCol));
            }

            if (custom)
            {
                // 1.7.18: GST is added up BEFORE the voucher is built: one line per GST ledger and GST rate. Two items (or rows)
                // at the same rate send one CGST, one SGST or one IGST entry, not one per row; different rates stay apart.
                var byTax = new GroupedLines();
                foreach (var g in gst)
                    foreach (var tax in new[] { "sgst", "cgst", "igst" })
                    {
                        string tl = S(g, tax + "_ledger_name");
                        decimal ta = D(g, tax + "_amount");
                        if (tl != "" && ta != 0) byTax.Add(tl, D(g, "gst_rate"), ta);
                        else if (tl == "" && ta != 0) return "Custom GST row " + Util.Long(g, "id") + ": " + tax + "_amount is set but " + tax + "_ledger_name is empty.";
                    }
                foreach (var gl in byTax.Lines) if (gl.Amount != 0) Line(push, pid, ref line, gl.Ledger, sign * gl.Amount);
            }
            else
            {
                foreach (var tax in new[] { "sgst", "cgst", "igst" })
                {
                    string tl = S(h, tax + "_ledger_name");
                    decimal ta = D(h, tax);
                    if (tl != "" && ta != 0) Line(push, pid, ref line, tl, sign * ta);
                    else if (tl == "" && ta != 0) return tax + " is " + Util.AmountText(ta) + " but " + tax + "_ledger_name is empty.";
                }
            }
            string ro = S(h, "roundoff_ledger_name");
            decimal rv = D(h, "roundoff");
            if (ro != "" && rv != 0) Line(push, pid, ref line, ro, sign * rv);
            return "";
        }

        /// <summary>Journal: dr lines are debited (debit column), the others credited (credit column).</summary>
        static string Journal(DataRow h, DataSet src, DataSet push, string pid)
        {
            long id = Util.Long(h, "id");
            var d = Util.Date(h, "date");
            if (!d.HasValue) return "date is empty.";
            var rows = Children(src, "Items", id);
            if (rows.Count < 2) return "A journal needs at least two lines (journal_transaction_items).";
            Head(push, pid, "Journal", "Journal", d.Value, "", S(h, "journal_no"), S(h, "narration"), "");
            int line = 0;
            foreach (var r in rows)
            {
                string led = S(r, "ledger_name");
                if (led == "") return "A journal line has no ledger_name.";
                bool dr = Util.EqualFold(S(r, "dr_cr").Trim(), "dr");
                decimal a = dr ? -Math.Abs(D(r, "debit")) : Math.Abs(D(r, "credit"));
                if (a == 0) return "Journal line '" + led + "' has no amount.";
                Line(push, pid, ref line, led, a);
            }
            return "";
        }

        static readonly System.Text.RegularExpressions.Regex OcrAutoRemarks = new System.Text.RegularExpressions.Regex(
            @"^(?:(?:FINANCIAL YEAR SETUP PENDING|AMOUNTS PENDING|PARTY MAPPING PENDING|OCR PARTIAL DRAFT)[^.]*\.\s*)*OCR: document\b.*check against the document",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Singleline);

        /// <summary>
        /// 1.7.17 (website 12-12-2026, issue 6): the voucher narration. The automatic text that earlier OCR versions wrote into Remarks
        /// ("OCR: document #264 ... check against the document", with its pending markers) is never sent to Tally: it becomes the
        /// invoice / note number, else the party. Remarks a user typed are sent unchanged.
        /// </summary>
        internal static string Narration(string remarks, string number, string party)
        {
            string r = (remarks ?? "").Trim();
            if (r == "" || !OcrAutoRemarks.IsMatch(r)) return remarks ?? "";
            return (number ?? "").Trim() != "" ? number.Trim() : (party ?? "").Trim();
        }

        /// <summary>Bank statement lines, as the old connector built them (Payment, Receipt or Contra between bank_name and ledger_name).</summary>
        static string Bank(DataRow h, DataSet push, string pid)
        {
            var d = Util.Date(h, "txn_date");
            if (!d.HasValue) return "txn_date is empty.";
            string bank = S(h, "bank_name"), other = S(h, "ledger_name");
            if (bank == "") return "Bank Name (bank_name) is empty: a bank entry is never sent without its bank ledger.";
            if (other == "") return "ledger_name is empty.";
            if (string.Equals(bank.Trim(), other.Trim(), StringComparison.OrdinalIgnoreCase))
                return "Bank Name '" + bank.Trim() + "' and the ledger are the same ledger.";
            decimal amt = Math.Abs(D(h, "amount"));
            if (amt == 0) amt = Math.Abs(D(h, "debit")) + Math.Abs(D(h, "credit"));
            if (amt == 0) return "amount is 0.";
            string vt = S(h, "vch_type"), tt = S(h, "txn_type");
            bool credit = Util.EqualFold(tt, "Credit");
            if (vt == "") vt = credit ? "Receipt" : Util.EqualFold(tt, "Debit") ? "Payment" : "";
            string narration = S(h, "narration");
            if (S(h, "cheque_no") != "") narration = (narration + " Cheque No: " + S(h, "cheque_no")).Trim();
            int line = 0;
            if (Util.EqualFold(vt, "Receipt"))
            {
                Head(push, pid, "Receipt", "Receipt", d.Value, "", S(h, "ref_no"), narration != "" ? narration : "Being payment received.", other);
                Line(push, pid, ref line, bank, -amt, false);
                Line(push, pid, ref line, other, amt, true);
            }
            else if (Util.EqualFold(vt, "Payment"))
            {
                Head(push, pid, "Payment", "Payment", d.Value, "", S(h, "ref_no"), narration != "" ? narration : "Being payment made.", other);
                Line(push, pid, ref line, other, -amt, true);
                Line(push, pid, ref line, bank, amt, false);
            }
            else if (Util.EqualFold(vt, "Contra"))
            {
                Head(push, pid, "Contra", "Contra", d.Value, "", S(h, "ref_no"), narration != "" ? narration : "-", "");
                // money into the bank (Credit in the statement): bank Dr, other Cr; otherwise the reverse
                Line(push, pid, ref line, credit ? bank : other, -amt);
                Line(push, pid, ref line, credit ? other : bank, amt);
            }
            else return "vch_type '" + vt + "' is not Payment, Receipt or Contra.";
            return "";
        }

        /// <summary>A portal ledger (ledgers table). OpeningType Dr = debit (negative in Tally).</summary>
        static string Ledger(DataRow h, DataSet push, string pid)
        {
            string name = S(h, "Name");
            if (name == "") return "Name is empty.";
            if (S(h, "Parent") == "") return "Parent (group) is empty.";
            var t = push.Tables[TallySchema.Ledger];
            var r = t.NewRow();
            r["PushID"] = pid;
            r["Name"] = name.Trim();
            r["Parent"] = S(h, "Parent").Trim();
            r["MailingName"] = Util.FirstNonEmpty(S(h, "MailingName"), name);
            var addr = new List<string>();
            foreach (var c in new[] { "AddressLine1", "AddressLine2", "City" }) if (S(h, c) != "") addr.Add(S(h, c));
            r["Address"] = string.Join("\n", addr);
            r["State"] = S(h, "State");
            r["Country"] = S(h, "Country");
            r["Pincode"] = S(h, "Pincode");
            r["GSTIN"] = S(h, "GstNo");
            r["GSTRegistrationType"] = S(h, "GstRegistrationType");
            decimal ob = Math.Abs(D(h, "OpeningBalance"));
            r["OpeningBalance"] = Util.EqualFold(S(h, "OpeningType").Trim(), "Dr") ? -ob : ob;
            string p = Util.Lower(S(h, "Parent"));
            if (p.Contains("sundry debtors") || p.Contains("sundry creditors")) r["IsBillWiseOn"] = true;
            r["Status"] = TallySchema.StatusPending;
            t.Rows.Add(r);
            return "";
        }
    }
}
