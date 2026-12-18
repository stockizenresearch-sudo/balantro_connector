using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Text;
using BalantroConnector.Auth;
using BalantroConnector.Store;
using TallySync;

namespace BalantroConnector.Sync
{
    /// <summary>
    /// 1.7.16: Refresh of failed entries ("Refresh" on Failed Entries and Push, and the start of every Push / approved retries run).
    ///
    /// A failed entry (status 'saved' - or the old 'Failed' - with a reason in sync_error) goes back to Pending when it was
    /// CORRECTED on the website after its failed push:
    ///  - the website wrote its "Corrected on ..." mark when the entry was saved again (website 12-12-2026), or
    ///  - its data (header, items, GST, charges; push columns left out) differs from what the failed attempt sent (the
    ///    attempt's entry_snapshot), so a correction made through any other screen counts too.
    /// Back to Pending = sync_error cleared (status 'saved'), with a TallyPushAudit row. The next Push sends it as a NEW entry and
    /// reads it from the database then, so Tally gets the latest website data. Its push id and REMOTEID stay the same, and an
    /// entry sent before is also looked for in Tally by date and amounts first: it can never be created twice.
    ///
    /// Never back to Pending (the 1.7.0 rules are kept):
    ///  - an entry NOT corrected: it is sent again only through a retry requested and approved on the website;
    ///  - an entry Tally may already have: a 1.6.0 "created but not confirmed" text, a last attempt that ended CreatedNotConfirmed /
    ///    BatchUnconfirmed / AmbiguousInTally / TallyAltered, or one stopped before Tally answered ("Stopped") - unless Confirm from
    ///    Tally reported "not found" in the last 24 hours;
    ///  - an entry with an open blocking conflict, or with an open attempt (a retry waiting for approval, an approved retry, a
    ///    confirm request, or a push running): the request decides;
    ///  - a Synced entry or one with a Tally GUID.
    /// When the website's mark is present but one of these applies, the mark is replaced by the reason, so the website shows the
    /// entry as failed again instead of "corrected".
    /// </summary>
    public sealed partial class Connector
    {
        public sealed class FailedRefreshResult
        {
            public int Checked, Returned, KeptFailed, Unchanged;
            public string Problem;
            public readonly List<string> Lines = new List<string>();
            /// <summary>1.7.17: per failed entry ("KIND-id"): [state shown in Failed Entries, what to do].</summary>
            public readonly Dictionary<string, string[]> Decisions = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
            public string Summary()
            {
                if (Problem != null) return "Refresh of failed entries: " + Problem;
                if (Checked == 0) return "Refresh of failed entries: no failed entry.";
                return "Refresh of failed entries: " + Checked + " checked, " + Returned + " corrected entr" + (Returned == 1 ? "y" : "ies") + " back to Pending" +
                       (KeptFailed > 0 ? ", " + KeptFailed + " corrected but not sent again (see the reasons)" : "") +
                       (Unchanged > 0 ? ", " + Unchanged + " not corrected (a retry is requested and approved on the website)" : "") + ".";
            }
        }

        IFailedRefreshStore Fr { get { return Db as IFailedRefreshStore; } }

        /// <summary>Columns that are the result of a push, not the entry's data: left out when the entry is compared with the attempt.</summary>
        static readonly HashSet<string> PushColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "status", "sync_error", "pushed_on", "push_attempts", "updated_at", "created_at", "tally_guid", "tally_master_id", "tally_vch_no",
            "IsActive", "is_reconciled", "reconciled_at", "resolution_remark", "resolution_remark_new", "resolved_at", "running_balance",
        };
        static readonly string[] StoppedLike = { "Stopped" };

        /// <summary>The Refresh button (Failed Entries, Push): checks the failed entries of the connected client and returns corrected ones to Pending.</summary>
        public FailedRefreshResult RefreshFailedEntries(Session s)
        {
            if (s == null || s.Party == null) throw new TallySyncException("Connect to the company first.");
            RequireLogin(s.Party.Id);
            var res = RefreshFailedCore(s, new PushRunner { UserId = auth.UserId, Email = auth.Email ?? "", Machine = Environment.MachineName, Version = ConnectorVersion });
            if (res.Problem != null || res.Returned + res.KeptFailed > 0)
            {
                Info(res.Summary());
                foreach (var l in res.Lines.Take(200)) Info("  " + l);
            }
            if (res.Returned + res.KeptFailed > 0) LogRefreshRun(s, res);
            return res;
        }

        /// <summary>The work, also run at the start of every Push (so a corrected entry is sent even without a Refresh first).</summary>
        internal FailedRefreshResult RefreshFailedCore(Session s, PushRunner who) { return RefreshFailedCore(s, who, false); }

        /// <summary>
        /// 1.7.17: with <paramref name="dryRun"/> nothing is written: only the decision of every failed entry is worked out (the
        /// same rules as the Refresh and Push), for the Failed Entries list ("Status" and "What to do").
        /// </summary>
        internal FailedRefreshResult RefreshFailedCore(Session s, PushRunner who, bool dryRun)
        {
            var res = new FailedRefreshResult();
            var hist = Hist;
            var fr = Fr;
            if (hist == null || fr == null) { res.Problem = "this database store does not support it."; return res; }
            string problem = hist.PushHistoryProblem();
            if (problem != null) { res.Problem = problem; return res; }
            foreach (var kind in PushKind.All)
            {
                DataSet src;
                try { src = Db.LoadPush(kind, s.Party.Id, true); }
                catch (Exception ex) { res.Lines.Add(PushKind.Title(kind) + ": not checked - " + ex.Message); continue; }
                var heads = src.Tables["Header"];
                if (!heads.Columns.Contains("sync_error")) continue;
                foreach (DataRow h in heads.Rows)
                {
                    long id = Util.Long(h, "id");
                    string pid = kind + "-" + id;
                    string err = Util.Str(h, "sync_error");
                    if (err == "") continue;
                    res.Checked++;
                    if (heads.Columns.Contains("tally_guid") && Util.Str(h, "tally_guid") != "")
                    {
                        res.Unchanged++;
                        res.Decisions[pid] = new[] { "In Tally (GUID)", "It has a Tally GUID, so it is never sent again automatically. Check it in Tally; the website's Push History shows its attempts." };
                        continue;
                    }
                    bool marked = err.StartsWith(SqlStore.CorrectedMark, StringComparison.OrdinalIgnoreCase);
                    string previous = marked ? PreviousReason(err) : err;
                    FailedEntryHistory eh;
                    try { eh = fr.PushEntryHistory(s.Party.Id, kind, id); }
                    catch (Exception ex) { res.Lines.Add(pid + ": not checked - " + ex.Message); continue; }

                    string changedWhy = null;
                    if (marked) changedWhy = "corrected on the website";
                    else if (eh.LastAttemptId > 0 && eh.LastSnapshot != "" && DataChanged(h, src, id, eh.LastSnapshot))
                        changedWhy = "its data differs from what attempt " + eh.LastAttemptNo + " sent";
                    if (changedWhy == null)
                    {
                        res.Unchanged++;
                        string openWhy = eh.OpenAttempt ? Blocked(s, kind, id, previous, eh, hist) : null;
                        res.Decisions[pid] = openWhy != null
                            ? new[] { "Request open", "Not changed since the failed push, and " + openWhy }
                            : new[] { "Needs correction",
                                      "Not changed on the website since the failed push" + (eh.LastAttemptId > 0 && eh.LastSnapshot == "" ? " (no record of the data sent then)" : "") + ". " +
                                      "Correct it on the website (Transaction Management or FM: Edit, Save), then click Refresh counts here: it moves to Pending and the next Push sends it. " +
                                      "If the cause was fixed outside the entry (for example the ledger was created in Tally), request a retry on the website (Tally Sync > Push History); after approval click Run approved retries." };
                        continue;
                    }

                    string block = Blocked(s, kind, id, previous, eh, hist);
                    if (block != null)
                    {
                        res.KeptFailed++;
                        res.Lines.Add(pid + " (" + Number(kind, h) + "): corrected, but not back to Pending - " + block);
                        res.Decisions[pid] = new[] { "Corrected - blocked", "Corrected on the website, but not sent again automatically: " + block };
                        if (dryRun) continue;
                        if (marked)
                        {
                            string text = "Not sent again automatically: " + block + " Previous reason: " + previous;
                            try { fr.PushKeepFailed(s.Party.Id, kind, id, err, text.Length > 3900 ? text.Substring(0, 3900) : text); }
                            catch (Exception ex) { res.Lines.Add(pid + ": the reason could not be written - " + ex.Message); }
                        }
                        continue;
                    }
                    if (dryRun)
                    {
                        res.Decisions[pid] = new[] { "Corrected", "Corrected (" + changedWhy + "): it moves to Pending at Refresh counts and the next Push sends the latest data." };
                        continue;
                    }
                    string details = "{\"previous_reason\":" + MiniJson.Quote(previous.Length > 2000 ? previous.Substring(0, 2000) : previous) +
                                     ",\"why\":" + MiniJson.Quote(changedWhy) + ",\"last_attempt_id\":" + eh.LastAttemptId.ToString(CultureInfo.InvariantCulture) + "}";
                    bool ok;
                    try { ok = fr.PushReturnToPending(s.Party.Id, kind, id, err, who, "Failed entry " + changedWhy + ": back to Pending, sent as a new entry at the next Push.", details); }
                    catch (Exception ex) { res.Lines.Add(pid + ": not changed - " + ex.Message); continue; }
                    if (ok)
                    {
                        res.Returned++;
                        res.Lines.Add(pid + " (" + Number(kind, h) + "): " + changedWhy + " - back to Pending.");
                        res.Decisions[pid] = new[] { "Back to Pending", "Corrected (" + changedWhy + "): back to Pending; the next Push sends it." };
                    }
                    else res.Lines.Add(pid + ": changed meanwhile (pushed, edited or synced elsewhere); left as it is.");
                }
            }
            return res;
        }

        /// <summary>
        /// 1.7.17: the failed entries (as FailedPush) with two more columns: "state" and "next_step" - why the entry is still failed and
        /// exactly what to do (the same rules as Refresh counts and Push, worked out without changing anything).
        /// </summary>
        public DataTable FailedPushExplained(Session s)
        {
            RequireLogin(s.Party.Id);
            var t = Db.FailedPush(s.Party.Id);
            if (!t.Columns.Contains("kind")) return t;
            t.Columns.Add("state");
            t.Columns.Add("next_step");
            FailedRefreshResult r = null;
            try { r = RefreshFailedCore(s, new PushRunner { UserId = auth.UserId, Email = auth.Email ?? "", Machine = Environment.MachineName, Version = ConnectorVersion }, true); }
            catch (AuthException) { throw; }
            catch (Exception ex) { Info("Failed Entries: the next step could not be worked out - " + ex.Message); }
            foreach (DataRow row in t.Rows)
            {
                string key = Convert.ToString(row["kind"]) + "-" + Convert.ToString(row["id"]);
                string[] d;
                if (r != null && r.Decisions.TryGetValue(key, out d)) { row["state"] = d[0]; row["next_step"] = d[1]; }
                else { row["state"] = "Failed"; row["next_step"] = r != null && r.Problem != null ? r.Problem : "Correct it on the website, or request a retry there (Tally Sync > Push History)."; }
            }
            return t;
        }

        /// <summary>Why a corrected failed entry may not go back to Pending, or null.</summary>
        static string Blocked(Session s, string kind, long id, string previous, FailedEntryHistory eh, IPushHistoryStore hist)
        {
            if (eh.OpenAttempt)
                return eh.OpenOrigin == "Retry" ? "a retry request is open on the website (it is sent by Run approved retries once approved)."
                     : eh.OpenOrigin == "ConfirmFromTally" ? "a Confirm from Tally request is open (Run confirmations)."
                     : "an attempt is running for it now.";
            string gate = hist.PushRetryGate(s.Party.Id, kind, id, previous);
            if (gate != null) return gate;
            if (Array.IndexOf(StoppedLike, eh.LastOutcome) >= 0 && !eh.FreshNotFound)
                return "its last attempt was stopped before Tally answered, so Tally may have it: request Confirm from Tally on the website first.";
            return null;
        }

        /// <summary>The reason after "Previous reason:" in the website's mark.</summary>
        static string PreviousReason(string mark)
        {
            int i = mark.IndexOf("Previous reason:", StringComparison.OrdinalIgnoreCase);
            return i < 0 ? "" : mark.Substring(i + "Previous reason:".Length).Trim();
        }

        /// <summary>true when the entry (push columns left out) is not what the attempt's snapshot holds. An unreadable snapshot = false (not proven).</summary>
        internal static bool DataChanged(DataRow h, DataSet src, long id, string attemptSnapshot)
        {
            string then, now;
            try
            {
                then = Canonical(MiniJson.Parse(attemptSnapshot));
                now = Canonical(MiniJson.Parse(Snapshot(h, src, id)));
            }
            catch (Exception) { return false; }
            return !string.Equals(then, now, StringComparison.Ordinal);
        }

        /// <summary>A stable text of a parsed snapshot: keys sorted, push columns and child row ids left out, numbers normalised, texts trimmed.</summary>
        static string Canonical(object o)
        {
            var b = new StringBuilder();
            Canon(b, o, 0);
            return b.ToString();
        }

        static void Canon(StringBuilder b, object o, int depth)
        {
            var d = o as Dictionary<string, object>;
            if (d != null)
            {
                b.Append('{');
                foreach (var k in d.Keys.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                {
                    if (PushColumns.Contains(k)) continue;
                    if (depth >= 2 && (k.Equals("id", StringComparison.OrdinalIgnoreCase))) continue;   // child rows may be written again with new ids
                    b.Append(k.ToLowerInvariant()).Append(':');
                    Canon(b, d[k], depth + 1);
                    b.Append(';');
                }
                b.Append('}');
                return;
            }
            var l = o as List<object>;
            if (l != null)
            {
                var parts = l.Select(x => { var sb = new StringBuilder(); Canon(sb, x, depth + 1); return sb.ToString(); }).OrderBy(x => x, StringComparer.Ordinal);
                b.Append('[').Append(string.Join(",", parts)).Append(']');
                return;
            }
            if (o == null) { b.Append("null"); return; }
            if (o is decimal) { b.Append(((decimal)o / 1.0000000000000000000000000000m).ToString(CultureInfo.InvariantCulture)); return; }
            if (o is double) { b.Append(((double)o).ToString("R", CultureInfo.InvariantCulture)); return; }
            if (o is bool) { b.Append((bool)o ? "1" : "0"); return; }
            string str = Convert.ToString(o, CultureInfo.InvariantCulture).Trim();
            decimal dv;
            // "1000.00" and 1000 are the same value; a text with leading zeros ("00123", a reference) stays a text
            bool leadingZero = str.Length > 1 && str[0] == '0' && str[1] != '.';
            if (str.Length > 0 && str.Length < 30 && !leadingZero &&
                decimal.TryParse(str, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out dv))
            {
                b.Append((dv / 1.0000000000000000000000000000m).ToString(CultureInfo.InvariantCulture));
                return;
            }
            b.Append('"').Append(str).Append('"');
        }

        void LogRefreshRun(Session s, FailedRefreshResult res)
        {
            try
            {
                long run = Db.StartRun(s.Party.Id, "Refresh failed entries", s.Company != null ? s.Company.Name : "", auth.UserId, auth.Email ?? "");
                if (run <= 0) return;
                foreach (var l in res.Lines.Take(500))
                {
                    int sp = l.IndexOf(' ');
                    string key = sp > 0 ? l.Substring(0, sp) : l;
                    string kind = key.Contains("-") ? key.Substring(0, key.IndexOf('-')) : "";
                    Db.AddRunItem(run, kind, key, l.Contains("back to Pending") ? "Back to Pending" : "Not sent again", l.Length > 1000 ? l.Substring(0, 1000) : l);
                }
                Db.EndRun(run, "Done", res.Summary());
            }
            catch (Exception ex) { Info("Refresh of failed entries: the run log could not be written (" + ex.Message + ")."); }
        }
    }
}
