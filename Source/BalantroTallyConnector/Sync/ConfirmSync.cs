using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using BalantroConnector.Auth;
using BalantroConnector.Store;
using TallySync;

namespace BalantroConnector.Sync
{
    /// <summary>
    /// 1.7.0 "Run confirmations" (decisions P6a / P9a): the website's Confirm from Tally requests of this company. NOTHING IS SENT TO TALLY.
    ///   found by its own REMOTEID          -> the FM entry becomes Synced (Tally's GUID / master id / number), attempt ConfirmedFromTally
    ///   a voucher matches but is not ours  -> conflict AmbiguousTallyMatch (a person decides on the website); the FM entry is unchanged
    ///   not in Tally                       -> attempt NotFoundInTally: for 24 hours a retry can be REQUESTED (and still needs approval)
    ///   ledger: same name and group        -> Synced; same name in another group -> conflict LedgerExistsDifferent (Q7)
    /// </summary>
    public sealed partial class Connector
    {
        public SyncReport RunConfirmations(Session s, CancellationToken ct)
        {
            RequireYear(s);
            return Run(s, "Run confirmations (Confirm from Tally)", ct, rep =>
            {
                StartPushRun(s, rep);
                var reqs = Hist.PushOpenRequests(s.Party.Id, s.Company.GUID, "ConfirmFromTally");
                if (reqs.Count == 0) { Info("No Confirm from Tally request is waiting for this company."); rep.Count("Confirmations waiting", 0); return; }
                foreach (var k in PushKind.All)
                {
                    ct.ThrowIfCancellationRequested();
                    var mine = reqs.Where(r => r.Kind == k).ToDictionary(r => r.EntityId, r => r.Id);
                    if (mine.Count == 0) continue;
                    var one = new SyncReport { Action = k, RunId = rep.RunId };
                    try { ConfirmKind(s, k, mine, one, ct); }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { one.Fail(PushKind.Title(k) + ": " + ex.Message); }
                    rep.Add(one);
                }
            });
        }

        void ConfirmKind(Session s, string kind, Dictionary<long, long> requests, SyncReport rep, CancellationToken ct)
        {
            var who = Runner(rep);
            string title = PushKind.Title(kind);
            // the entry may be new (sync_error empty) or failed: look in both lists
            var rows = new Dictionary<long, Tuple<DataRow, DataSet>>();
            foreach (var failed in new[] { true, false })
            {
                var src = Db.LoadPush(kind, s.Party.Id, failed);
                foreach (DataRow h in src.Tables["Header"].Rows)
                {
                    long id = Util.Long(h, "id");
                    if (requests.ContainsKey(id) && !rows.ContainsKey(id)) rows[id] = Tuple.Create(h, src);
                }
            }

            var claimed = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);   // PushID -> attempt id
            var ids = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);       // PushID -> entity id
            var push = TallySchema.NewPushDataSet();
            foreach (var kv in requests)
            {
                long id = kv.Key, aid = kv.Value;
                string pid = kind + "-" + id;
                if (!Hist.PushClaimRequest(aid, s.Party.Id, s.Company.GUID, who)) { rep.Warnings.Add(pid + ": the request was taken or changed elsewhere; skipped."); continue; }
                Tuple<DataRow, DataSet> e;
                if (!rows.TryGetValue(id, out e))
                {
                    Finish(aid, new PushFinishInfo { Status = "Cancelled", Outcome = "AlreadySynced", AuditEvent = "AttemptCancelled",
                        Error = "The entry is no longer waiting (Synced or deleted). Nothing was searched." }, who, rep);
                    continue;
                }
                if (kind == PushKind.Ledger) { ConfirmLedger(s, id, aid, e.Item1, who, rep, ct); continue; }
                string err;
                try { err = PushMap.Add(kind, e.Item1, e.Item2, push, pid, s.Company); }
                catch (Exception ex) { err = "Could not read the entry: " + ex.Message; }
                if (err != "")
                {
                    Finish(aid, new PushFinishInfo { Status = "Failed", Outcome = "ValidationFailed", AuditEvent = "AttemptFailed",
                        Error = "The entry could not be built to search Tally for it: " + err }, who, rep);
                    rep.Issue(kind, pid, "Not searched", err);
                    continue;
                }
                claimed[pid] = aid;
                ids[pid] = id;
            }
            if (claimed.Count == 0) return;

            try { Tally.ConfirmVouchers(s.Company.Name, push, ct); }
            finally
            {
                foreach (DataRow r in push.Tables[TallySchema.Voucher].Rows)
                {
                    string pid = Util.Str(r, "PushID");
                    long aid;
                    if (!claimed.TryGetValue(pid, out aid)) continue;
                    string st = Util.Str(r, "Status"), code = Util.Str(r, "OutcomeCode"), msg = Util.Str(r, "ErrorMessage");
                    string match = Util.Str(r, "MatchMethod");
                    if (st == "" || code == "")
                    {
                        Finish(aid, new PushFinishInfo { Status = "Cancelled", Outcome = "Stopped", AuditEvent = "AttemptCancelled", Error = "Stopped before the search finished." }, who, rep);
                        continue;
                    }
                    if (code == "ConfirmedFromTally")
                    {
                        var o = new PushOutcome { Status = "Synced", TallyGuid = Util.Str(r, "TallyGUID"), TallyMasterId = Util.Long(r, "TallyMasterID"),
                                                  TallyVchNo = Util.Str(r, "TallyVoucherNumber"), Error = "" };
                        Db.SavePushResult(kind, ids[pid], o);
                        rep.Count(title + " confirmed in Tally (now Synced)", 1);
                        rep.Issue(kind, pid, "Synced", msg);
                        Finish(aid, new PushFinishInfo { Status = "Success", Outcome = code, MatchMethod = "RemoteId", AuditEvent = "ConfirmedFromTally",
                            TallyGuid = o.TallyGuid, TallyMasterId = o.TallyMasterId, TallyVchNo = o.TallyVchNo, Error = msg }, who, rep);
                    }
                    else if (code == "AmbiguousInTally")
                    {
                        rep.Count(title + " ambiguous in Tally (conflict)", 1);
                        rep.Issue(kind, pid, "Conflict", msg);
                        Finish(aid, new PushFinishInfo { Status = "Conflict", Outcome = code, MatchMethod = match == "" ? "None" : match, AuditEvent = "AttemptConflict",
                            Error = msg, ConflictType = "AmbiguousTallyMatch",
                            ConflictDetails = "{\"outcome\":\"AmbiguousInTally\",\"message\":" + MiniJson.Quote(msg) + "}" }, who, rep);
                    }
                    else if (code == "NotFoundInTally")
                    {
                        rep.Count(title + " not found in Tally", 1);
                        rep.Issue(kind, pid, "Not in Tally", msg);
                        Finish(aid, new PushFinishInfo { Status = "Success", Outcome = code, MatchMethod = "None", AuditEvent = "ConfirmNotFound", Error = msg }, who, rep);
                    }
                    else
                    {
                        rep.Issue(kind, pid, "Not searched", msg);
                        Finish(aid, new PushFinishInfo { Status = "Failed", Outcome = "ValidationFailed", AuditEvent = "AttemptFailed", Error = msg }, who, rep);
                    }
                }
                try { Db.RecountUploads(kind, s.Party.Id); }
                catch (Exception ex) { rep.Warnings.Add("Upload counters not updated: " + ex.Message); }
            }
        }

        void ConfirmLedger(Session s, long id, long aid, DataRow h, PushRunner who, SyncReport rep, CancellationToken ct)
        {
            string pid = PushKind.Ledger + "-" + id;
            string name = h.Table.Columns.Contains("Name") ? Util.Str(h, "Name").Trim() : "", parent = h.Table.Columns.Contains("Parent") ? Util.Str(h, "Parent").Trim() : "";
            var lk = Tally.SharedLookups ?? Tally.LoadLookups(ct, Tally.Tally.Company(ct, s.Company.Name), false);
            var led = name == "" ? null : lk.Ledger(name);
            if (led == null)
            {
                Finish(aid, new PushFinishInfo { Status = "Success", Outcome = "NotFoundInTally", AuditEvent = "ConfirmNotFound", Error = "No ledger named '" + name + "' in Tally." }, who, rep);
                rep.Issue(PushKind.Ledger, pid, "Not in Tally", name);
                return;
            }
            if (led.Parent != "" && !Util.EqualFold(led.Parent, parent))
            {
                string m = "Tally has the ledger '" + led.Name + "' under the group '" + led.Parent + "', not '" + parent + "'.";
                Finish(aid, new PushFinishInfo { Status = "Conflict", Outcome = "LedgerExistsDifferent", AuditEvent = "AttemptConflict", Error = m, TallyGuid = led.GUID,
                    ConflictType = "LedgerExistsDifferent", ConflictDetails = "{\"tally_group\":" + MiniJson.Quote(led.Parent) + ",\"balantro_group\":" + MiniJson.Quote(parent) + "}" }, who, rep);
                rep.Issue(PushKind.Ledger, pid, "Conflict", m);
                return;
            }
            Db.SavePushResult(PushKind.Ledger, id, new PushOutcome { Status = "Synced", TallyGuid = led.GUID, TallyMasterId = led.MasterID, Error = "" });
            Finish(aid, new PushFinishInfo { Status = "Success", Outcome = "ConfirmedFromTally", AuditEvent = "ConfirmedFromTally", TallyGuid = led.GUID, TallyMasterId = led.MasterID,
                Error = "Found in Tally: '" + led.Name + "' under '" + led.Parent + "'." }, who, rep);
            rep.Count("Ledgers confirmed in Tally (now Synced)", 1);
        }
    }
}
