using System;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using BalantroConnector.Auth;
using BalantroConnector.Store;
using TallySync;

namespace BalantroConnector.Sync
{
    /// <summary>
    /// 1.5.2: "Delete Financial Year Data" - removes the data the connector pulled for ONE client and ONE financial year
    /// from the Balantro database, so the year can be pulled again from Tally.
    ///  - deleted: VchHistory, LedgerOpClBalance and DailyStock rows of that client and year (iPartyId + iYearId);
    ///  - reset:   YearMaster.iVchAlterID of that year = 0. The row, its id, strYear, isCurrentYear and stock values stay;
    ///  - never:   other years, masters (LedgerMaster, GroupMaster, StockItemMaster), FM entries (sales, purchase, notes,
    ///             bank, journal), BalanceSheetData, PandLAccount, ClosingStock, anything in Tally. No TRUNCATE.
    /// Only users whose users.type is in AdminTypes (YearDataDeleteUserTypes; 1.5.2.2 default DataEntryOperator), read again from
    /// the database each time, and - for normal connector users - assigned to the client.
    /// Every attempt - refused, cancelled, failed or done - is written to ClearDataLog (and the run log when it exists).
    /// Nothing here runs during Connect or a pull: only the button on tab 1 calls it.
    /// Full Data Delete (further down) is a SEPARATE action with its own button, right, preview and confirmation.
    /// </summary>
    public sealed partial class Connector
    {
        /// <summary>A preview older than this must be taken again before deleting.</summary>
        public int YearDeletePreviewMinutes = 30;

        /// <summary>Throws unless the logged-in user may delete year data now (login valid, users.type an admin type).</summary>
        void RequireYearDeleteRight(Session s)
        {
            RequireLogin(s.Party.Id);
            var op = Db.Operator(auth.UserId, s.Party.Id);
            if (!policy.IsAdmin(op.Type))
                throw new AuthException("Only " + (policy.AdminTypes.Length == 0 ? "administrators" : string.Join(" / ", policy.AdminTypes)) +
                                        " users can delete financial-year data (" + auth.Email + " is " + (op.Type == "" ? "unknown" : op.Type) + "). Nothing was deleted.");
            RequireAssignedForDelete(op);
        }

        /// <summary>
        /// 1.5.2.2: deleting a client's data always needs the client assignment (clients_data_entry_operators), even when
        /// RequireAssignedClient is false in the .config. Only an administrator type that is not a normal connector type
        /// (e.g. SuperAdmin listed only in a deletion list) is exempt.
        /// </summary>
        void RequireAssignedForDelete(OperatorInfo op)
        {
            if (!op.AssignedToParty && !policy.ExemptFromAssignment(op.Type))
                throw new AuthException(auth.Email + " is not assigned to this client in Balantro (clients_data_entry_operators), so its data cannot be deleted. Nothing was deleted.");
        }

        /// <summary>
        /// 1.5.2.2: a deletion runs only when its audit can be written. Refused otherwise - loudly, and recorded in the
        /// run log (the only place left) - never silently.
        /// </summary>
        void RequireAudit(Session s, string action)
        {
            string problem = Db.ClearLogProblem();
            if (problem == null) return;
            RunLogOnly(s, action, "Refused", "REFUSED: the audit table cannot be written: " + problem);
            throw new TallySyncException(action + " is disabled because its audit log (ClearDataLog) cannot be written: " + problem +
                                         " Run sql\\10-clear-data-log.sql on this database. Nothing was deleted.");
        }

        /// <summary>Records an attempt in the run log (TallyConnectorRun) when it exists; errors are reported in the log window.</summary>
        string RunLogOnly(Session s, string action, string status, string message)
        {
            try
            {
                long id = Db.StartRun(s.Party.Id, action, s.Company.Name + (s.Year != null ? " / " + s.Year.StrYear : ""), auth.UserId, auth.Email);
                if (id <= 0) return "the run log tables do not exist";
                // TallyConnectorRunItem.kind is nvarchar(50). Keep this a stable short category;
                // the full action name is already preserved in TallyConnectorRun.action.
                string itemKey = s.Year != null ? s.Year.StrYear : action;
                string detailError = null;
                try { Db.AddRunItem(id, "DeleteAttempt", itemKey, status, message); }
                catch (Exception ex) { detailError = ex.Message; Info("Delete attempt detail could not be written: " + ex.Message); }
                // The run MUST be closed even if writing its detail row fails. Otherwise a harmless
                // preview cancellation/refusal leaves status=Running and blocks future deletions.
                try { Db.EndRun(id, status, message); }
                catch (Exception ex)
                {
                    Info("Delete attempt run status could not be closed: " + ex.Message);
                    return detailError == null ? ex.Message : detailError + " | " + ex.Message;
                }
                return detailError;
            }
            catch (Exception ex)
            {
                Info("Warning: the attempt could not be written to the run log either: " + ex.Message);
                return ex.Message;
            }
        }

        YearDeleteAudit Who()
        {
            var op = Db.Operator(auth.UserId, 0);
            return new YearDeleteAudit
            {
                UserId = auth.UserId, Email = auth.Email, UserType = op.Exists ? op.Type : auth.Type,
                Machine = Environment.MachineName, WindowsUser = Environment.UserName, IpAddress = LocalIp(),
            };
        }

        static string LocalIp()
        {
            try
            {
                var a = Dns.GetHostAddresses(Dns.GetHostName()).FirstOrDefault(x => x.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(x));
                return a == null ? "" : a.ToString();
            }
            catch (Exception) { return ""; }
        }

        static string WhoText(YearDeleteAudit w)
        {
            return w.Email + " (" + w.UserType + ", users.id " + w.UserId + ") on " + w.Machine + "\\" + w.WindowsUser + (w.IpAddress == "" ? "" : " " + w.IpAddress);
        }

        /// <summary>
        /// Writes an attempt that deleted nothing to ClearDataLog (and, outside a run, to the run log). Returns null when
        /// ClearDataLog was written, else its error - the caller shows it to the operator; it is never only a log line.
        /// </summary>
        string LogAttempt(Session s, string outcome, bool outsideRun)
        {
            string err = null;
            int yearId = s.Year == null ? 0 : s.Year.Id;
            string year = s.Year == null ? "?" : s.Year.StrYear;
            try
            {
                var w = Who();
                Db.LogYearDeleteAttempt(s.Party.Id, yearId, w, "Connector 1.5.2 " + outcome + " | year " + year + " (YearMaster id " + yearId + ") | " + WhoText(w));
            }
            catch (Exception ex) { err = ex.Message; Info("ERROR: the attempt could not be written to ClearDataLog: " + ex.Message); }
            if (outsideRun) RunLogOnly(s, "Delete year data " + year, StatusOf(outcome), outcome);
            Info("Delete year data " + year + ": " + outcome);
            return err;
        }

        /// <summary>
        /// Read only. The counts of the selected year that would be deleted, the counts that stay, the other years and
        /// whatever blocks a deletion. Refused (and logged) for users who may not delete.
        /// </summary>
        public YearDataCounts PreviewYearDelete(Session s)
        {
            RequireYear(s);
            RequireLogin(s.Party.Id);
            RequireAudit(s, "Delete year data " + s.Year.StrYear);
            try { RequireYearDeleteRight(s); }
            catch (AuthException ex)
            {
                string le = LogAttempt(s, "REFUSED (preview): " + ex.Message, true);
                throw new AuthException(ex.Message + AuditNote(le, "this refusal"));
            }
            var p = Db.YearDataPreview(s.Party.Id, s.Year.Id, 0);
            Info("Delete year data " + p.StrYear + " - preview: VchHistory " + p.VchLines + " lines (" + p.Vouchers + " vouchers), LedgerOpClBalance " + p.OpClRows +
                 ", DailyStock " + p.DailyStockRows + "; YearMaster id " + p.YearId + " iVchAlterID " + p.VchAlterId + " -> 0 (row kept)" +
                 (p.Blocking.Count > 0 ? "; BLOCKED: " + string.Join(" | ", p.Blocking) : ""));
            return p;
        }

        /// <summary>The operator closed the confirmation without deleting.</summary>
        public void YearDeleteCancelled(Session s, YearDataCounts p)
        {
            string le = LogAttempt(s, "CANCELLED at the confirmation; nothing deleted (preview: VchHistory " + (p == null ? 0 : p.VchLines) + ", LedgerOpClBalance " +
                          (p == null ? 0 : p.OpClRows) + ", DailyStock " + (p == null ? 0 : p.DailyStockRows) + ")", true);
            if (le != null) throw new TallySyncException("Cancelled - nothing was deleted. But the cancellation could not be written to ClearDataLog: " + le);
        }

        /// <summary>
        /// Deletes the selected year's pulled data after the operator typed the year exactly. Checks again: the right to
        /// delete, the typed year, that the preview is of this client and year and recent, that nothing blocks, and that
        /// the counts and the checkpoint are still those of the preview. Then one SQL transaction (SqlStore.DeleteYearData).
        /// </summary>
        public SyncReport DeleteYearData(Session s, YearDataCounts preview, string typedYear, CancellationToken ct)
        {
            RequireYear(s);
            var y = s.Year;
            return Run(s, "Delete year data " + y.StrYear, ct, rep =>
            {
                bool committed = false;
                try
                {
                    RequireYearDeleteRight(s);
                    if (preview == null || preview.PartyId != s.Party.Id || preview.YearId != y.Id || preview.StrYear != y.StrYear)
                        throw new TallySyncException("The preview is not of the selected client and year. Nothing was deleted.");
                    if (typedYear == null || typedYear.Trim() != y.StrYear)
                        throw new TallySyncException("The year typed (\"" + typedYear + "\") is not \"" + y.StrYear + "\". Nothing was deleted.");
                    if ((DateTime.Now - preview.TakenAt).TotalMinutes > YearDeletePreviewMinutes)
                        throw new TallySyncException("The preview is older than " + YearDeletePreviewMinutes + " minutes. Nothing was deleted; preview again.");
                    ct.ThrowIfCancellationRequested();

                    var now = Db.YearDataPreview(s.Party.Id, y.Id, rep.RunId);
                    if (now.Blocking.Count > 0) throw new TallySyncException("Deletion refused: " + string.Join(" ", now.Blocking));
                    if (now.VchLines != preview.VchLines || now.OpClRows != preview.OpClRows || now.DailyStockRows != preview.DailyStockRows || now.VchAlterId != preview.VchAlterId)
                        throw new TallySyncException("The data of " + y.StrYear + " changed after the preview (a pull may have run). Nothing was deleted; preview again.");

                    var w = Who();
                    string remarks = "Connector 1.5.2 SUCCESS | year " + y.StrYear + " (YearMaster id " + y.Id + ") | " + WhoText(w) +
                                     " | deleted VchHistory " + preview.VchLines + " lines (" + preview.Vouchers + " vouchers), LedgerOpClBalance " + preview.OpClRows +
                                     ", DailyStock " + preview.DailyStockRows + " | YearMaster row kept, iVchAlterID " + preview.VchAlterId + " -> 0" +
                                     " | not deleted: BalanceSheetData " + Cnt(preview.BalanceSheetRows) + ", PandLAccount " + Cnt(preview.PandLRows) +
                                     ", ClosingStock " + Cnt(preview.ClosingStockRows) + (rep.RunId > 0 ? " | run " + rep.RunId : "");
                    var r = Db.DeleteYearData(preview, w, remarks);
                    committed = true;

                    // committed: the in-memory year and this computer's saved state follow the database
                    y.VchAlterId = 0;
                    SyncState.Delete(StateFolder, "vouchers", s.Company.GUID, y.StrYear);
                    SyncState.Delete(StateFolder, "stock", s.Company.GUID, y.StrYear);
                    rep.Count("VchHistory lines deleted", r.VchLines);
                    rep.Count("LedgerOpClBalance rows deleted", r.OpClRows);
                    rep.Count("DailyStock rows deleted", r.DailyStockRows);
                    rep.Issue("Delete year data", y.StrYear, "Done", remarks);
                    Info("Deleted the pulled data of " + y.StrYear + " (ClearDataLog id " + r.LogId + "). YearMaster id " + y.Id + " kept; iVchAlterID " + r.OldVchAlterId +
                         " -> 0. Pull Masters is not needed; Pull Vouchers (and Daily Stock) read the year again from Tally.");
                }
                catch (Exception ex)
                {
                    if (committed)
                    {
                        // the deletion and its ClearDataLog row are already saved; only the steps after it failed
                        Info("Warning: the deletion was committed (see ClearDataLog), but a later step failed: " + ex.Message);
                        rep.Warnings.Add("The year's data was deleted and logged; a step after it failed: " + ex.Message);
                        return;
                    }
                    string le = LogAttempt(s, (ex is AuthException ? "REFUSED: " : "FAILED (nothing deleted): ") + ex.Message, false);
                    if (le != null) rep.Errors.Add("This attempt could not be written to ClearDataLog: " + le);
                    throw;
                }
            }, false);
        }

        static string Cnt(int? n) { return n.HasValue ? n.Value.ToString() : "no table"; }

        static string StatusOf(string outcome) { return outcome.StartsWith("REFUSED") ? "Refused" : outcome.StartsWith("CANCELLED") ? "Cancelled" : "Failed"; }

        static string AuditNote(string err, string what)
        {
            return err == null ? "" : " ALSO: " + what + " could not be written to ClearDataLog (" + err + ").";
        }

        // ================================================================== Full Data Delete (ALL years of one client)

        /// <summary>The words the operator types (with the Tally company name) to confirm a Full Data Delete.</summary>
        public const string FullDeleteWords = "FULL DELETE";

        void RequireFullDeleteRight(Session s)
        {
            RequireLogin(s.Party.Id);
            var op = Db.Operator(auth.UserId, s.Party.Id);
            if (!policy.IsFullDeleteAdmin(op.Type))
                throw new AuthException("Only " + (policy.FullDeleteTypes.Length == 0 ? "administrators" : string.Join(" / ", policy.FullDeleteTypes)) +
                                        " users can run Full Data Delete (" + auth.Email + " is " + (op.Type == "" ? "unknown" : op.Type) + "). Nothing was deleted.");
            RequireAssignedForDelete(op);
        }

        string LogFullAttempt(Session s, string outcome, bool outsideRun)
        {
            string err = null;
            try
            {
                var w = Who();
                Db.LogYearDeleteAttempt(s.Party.Id, 0, w, "Connector 1.5.2 FULL DATA DELETE " + outcome + " | client " + s.Party + " / Tally company " + s.Company.Name + " | " + WhoText(w));
            }
            catch (Exception ex) { err = ex.Message; Info("ERROR: the attempt could not be written to ClearDataLog: " + ex.Message); }
            if (outsideRun) RunLogOnly(s, "Full Data Delete (all years) " + s.Company.Name, StatusOf(outcome), outcome);
            Info("Full Data Delete (" + s.Company.Name + "): " + outcome);
            return err;
        }

        /// <summary>Read only: every year of the client with its counts, the tables kept, and what blocks. Refused (and logged) for non-administrators.</summary>
        public ClientDataCounts PreviewFullDelete(Session s)
        {
            if (s == null || s.Party == null) throw new TallySyncException("Connect to the company first.");
            RequireLogin(s.Party.Id);
            RequireAudit(s, "Full Data Delete");
            try { RequireFullDeleteRight(s); }
            catch (AuthException ex)
            {
                string le = LogFullAttempt(s, "REFUSED (preview): " + ex.Message, true);
                throw new AuthException(ex.Message + AuditNote(le, "this refusal"));
            }
            var p = Db.ClientDataPreview(s.Party.Id, 0);
            Info("Full Data Delete - preview of client " + s.Party + ": " + p.Years.Count + " financial year(s), VchHistory " + p.VchLines + " lines (" + p.Vouchers +
                 " vouchers), LedgerOpClBalance " + p.OpClRows + ", DailyStock " + p.DailyStockRows +
                 (p.Blocking.Count > 0 ? "; BLOCKED: " + string.Join(" | ", p.Blocking) : ""));
            return p;
        }

        public void FullDeleteCancelled(Session s, ClientDataCounts p)
        {
            string le = LogFullAttempt(s, "CANCELLED at the confirmation; nothing deleted (preview: " + (p == null ? 0 : p.Years.Count) + " years, VchHistory " +
                              (p == null ? 0 : p.VchLines) + ", LedgerOpClBalance " + (p == null ? 0 : p.OpClRows) + ", DailyStock " + (p == null ? 0 : p.DailyStockRows) + ")", true);
            if (le != null) throw new TallySyncException("Cancelled - nothing was deleted. But the cancellation could not be written to ClearDataLog: " + le);
        }

        /// <summary>
        /// Deletes ALL pulled data of the client (every year) after the operator typed FULL DELETE and the Tally company
        /// name exactly. Checks again: the right, both typed texts, the preview (same client, recent), blockers, and that
        /// the years, checkpoints and counts are still those of the preview. Then one SQL transaction (SqlStore.DeleteClientData).
        /// Masters, FM entries, BalanceSheetData / PandLAccount / ClosingStock, other clients and Tally are never touched.
        /// </summary>
        public SyncReport FullDataDelete(Session s, ClientDataCounts preview, string typedWords, string typedCompany, CancellationToken ct)
        {
            if (s == null || s.Party == null) throw new TallySyncException("Connect to the company first.");
            return Run(s, "Full Data Delete (all years) " + s.Company.Name, ct, rep =>
            {
                bool committed = false;
                try
                {
                    RequireFullDeleteRight(s);
                    if (preview == null || preview.PartyId != s.Party.Id)
                        throw new TallySyncException("The preview is not of the connected client. Nothing was deleted.");
                    if (typedWords == null || typedWords.Trim() != FullDeleteWords)
                        throw new TallySyncException("\"" + FullDeleteWords + "\" was not typed exactly. Nothing was deleted.");
                    if (typedCompany == null || typedCompany.Trim() != s.Company.Name.Trim())
                        throw new TallySyncException("The company name typed (\"" + typedCompany + "\") is not \"" + s.Company.Name + "\". Nothing was deleted.");
                    if ((DateTime.Now - preview.TakenAt).TotalMinutes > YearDeletePreviewMinutes)
                        throw new TallySyncException("The preview is older than " + YearDeletePreviewMinutes + " minutes. Nothing was deleted; preview again.");
                    ct.ThrowIfCancellationRequested();

                    var now = Db.ClientDataPreview(s.Party.Id, rep.RunId);
                    if (now.Blocking.Count > 0) throw new TallySyncException("Full Data Delete refused: " + string.Join(" ", now.Blocking));
                    if (now.Years.Count != preview.Years.Count || now.YearsChecksum != preview.YearsChecksum || now.VchLines != preview.VchLines ||
                        now.OpClRows != preview.OpClRows || now.DailyStockRows != preview.DailyStockRows)
                        throw new TallySyncException("The client's data changed after the preview (a pull may have run). Nothing was deleted; preview again.");

                    var w = Who();
                    string years = string.Join(", ", preview.Years.Select(y => y.StrYear + " (id " + y.YearId + ": " + y.VchLines + "/" + y.OpClRows + "/" + y.DailyStockRows + ", AlterID " + y.VchAlterId + "->0)"));
                    string remarks = "Connector 1.5.2 FULL DATA DELETE SUCCESS | client " + s.Party + " / Tally company " + s.Company.Name + " | " + WhoText(w) +
                                     " | deleted VchHistory " + preview.VchLines + " lines (" + preview.Vouchers + " vouchers), LedgerOpClBalance " + preview.OpClRows +
                                     ", DailyStock " + preview.DailyStockRows + " | years (VchHistory/OpCl/Daily): " + years +
                                     (preview.OrphanVchLines + preview.OrphanOpClRows + preview.OrphanDailyStockRows > 0
                                         ? " | rows without a YearMaster year: " + preview.OrphanVchLines + "/" + preview.OrphanOpClRows + "/" + preview.OrphanDailyStockRows : "") +
                                     " | YearMaster rows kept | masters, FM entries, BalanceSheetData, PandLAccount, ClosingStock not deleted" + (rep.RunId > 0 ? " | run " + rep.RunId : "");
                    var r = Db.DeleteClientData(preview, w, remarks);
                    committed = true;

                    foreach (var y in preview.Years)
                    {
                        SyncState.Delete(StateFolder, "vouchers", s.Company.GUID, y.StrYear);
                        SyncState.Delete(StateFolder, "stock", s.Company.GUID, y.StrYear);
                    }
                    if (s.Year != null) s.Year.VchAlterId = 0;
                    rep.Count("Financial years reset (iVchAlterID = 0, rows kept)", r.YearsReset);
                    rep.Count("VchHistory lines deleted", r.VchLines);
                    rep.Count("LedgerOpClBalance rows deleted", r.OpClRows);
                    rep.Count("DailyStock rows deleted", r.DailyStockRows);
                    rep.Issue("Full Data Delete", s.Company.Name, "Done", remarks);
                    Info("Full Data Delete done (ClearDataLog id " + r.LogId + "): all pulled data of " + s.Party + " deleted; " + r.YearsReset +
                         " YearMaster checkpoint(s) reset to 0. Masters kept. Pull Vouchers / Daily Stock per year to read the data again from Tally.");
                }
                catch (Exception ex)
                {
                    if (committed)
                    {
                        Info("Warning: the Full Data Delete was committed (see ClearDataLog), but a later step failed: " + ex.Message);
                        rep.Warnings.Add("All pulled data was deleted and logged; a step after it failed: " + ex.Message);
                        return;
                    }
                    string le = LogFullAttempt(s, (ex is AuthException ? "REFUSED: " : "FAILED (nothing deleted): ") + ex.Message, false);
                    if (le != null) rep.Errors.Add("This attempt could not be written to ClearDataLog: " + le);
                    throw;
                }
            }, false);
        }
    }
}
