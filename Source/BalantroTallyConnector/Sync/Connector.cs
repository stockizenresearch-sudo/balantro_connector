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
    /// <summary>The Tally company, its Balantro client and the financial year chosen on the screen.</summary>
    public sealed class Session
    {
        public TallyCompany Company;
        public PartyInfo Party;
        public YearInfo Year;
        /// <summary>
        /// 1.5.1: the date the company's books begin, as the connector uses it (see Connector.DiscoverYears): the earlier of
        /// Tally's books-beginning date and the first financial year in which Tally has vouchers. null = not worked out.
        /// Kept here (not in Company) because Refresh replaces Company before every action.
        /// </summary>
        public DateTime? BooksStart;
        /// <summary>1.5.1: where BooksStart came from (shown in the log)</summary>
        public string BooksSource = "";
        /// <summary>1.5.1: vouchers per financial year found while discovering the years (start year -> count)</summary>
        public readonly SortedDictionary<int, long> YearVoucherCounts = new SortedDictionary<int, long>();
    }

    /// <summary>1.5.1: an opening balance of a year already synced that Tally now gives differently; held until confirmed.</summary>
    public sealed class OpeningDiff
    {
        public int LedgerId;
        public string Ledger = "";
        public decimal Saved, Tally;
        public decimal Difference { get { return Tally - Saved; } }
        public override string ToString()
        {
            return Ledger + ": saved " + Saved.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) +
                   ", Tally now " + Tally.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) +
                   " (difference " + Difference.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + ")";
        }
    }

    /// <summary>One problem with one entry (shown on the screen and saved in the run log).</summary>
    public sealed class ItemIssue
    {
        public string Kind = "", Key = "", Status = "", Message = "";
        /// <summary>1.7.15: where the voucher is in Balantro and Tally (null when the issue is not about one voucher)</summary>
        public VoucherRef Ref;
    }

    /// <summary>
    /// 1.7.15: the references of one voucher in a Pull / Push error, so it can be found at once in Balantro and in Tally.
    /// Only values the connector actually has are filled; the rest are shown as N/A (nothing is made up).
    /// </summary>
    public sealed class VoucherRef
    {
        public string Operation = "", VoucherType = "", BalantroNo = "", BalantroRef = "", TallyNo = "", TallyGuid = "", Company = "";
        public DateTime? Date;

        public static string Na(string v) { return string.IsNullOrWhiteSpace(v) ? "N/A" : v.Trim(); }

        /// <summary>one line, the same labels every time (easy to search in the log file)</summary>
        public string Line(string status, string error)
        {
            return "Operation: " + Na(Operation) + " | Voucher Type: " + Na(VoucherType) + " | Voucher Date: " + (Date.HasValue ? Date.Value.ToString("dd-MM-yyyy") : "N/A") +
                   " | Balantro Voucher No: " + Na(BalantroNo) + " | Balantro Reference: " + Na(BalantroRef) + " | Tally Voucher No: " + Na(TallyNo) +
                   (string.IsNullOrWhiteSpace(TallyGuid) ? "" : " | Tally GUID: " + TallyGuid.Trim()) +
                   " | Company: " + Na(Company) + " | Status: " + Na(status) + " | Error: " + LogSafe.Clean(error);
        }
    }

    /// <summary>1.7.15: keeps passwords and connection strings out of the log lines written for errors.</summary>
    public static class LogSafe
    {
        static readonly System.Text.RegularExpressions.Regex Secret = new System.Text.RegularExpressions.Regex(
            @"(?i)\b(bearer)\s+[^;|\s]+|\b(password|pwd|token|authorization)\s*[=:]\s*(?:bearer\s+)?[^;|\s]+|\b(user id|uid|data source|server|initial catalog|database)\s*=\s*[^;|\s]+",
            System.Text.RegularExpressions.RegexOptions.Compiled);

        public static string Clean(string s)
        {
            if (string.IsNullOrEmpty(s)) return "N/A";
            s = Secret.Replace(s, m => (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value) + "=***");
            return s.Replace("\r", " ").Replace("\n", " ").Trim();
        }
    }

    /// <summary>What one action (pull or push) did.</summary>
    public sealed class SyncReport
    {
        public string Action = "";
        /// <summary>false = something failed; the details are in Errors and Issues</summary>
        public bool Ok = true;
        public long RunId;
        public readonly List<KeyValuePair<string, int>> Counts = new List<KeyValuePair<string, int>>();
        public readonly List<string> Warnings = new List<string>();
        public readonly List<string> Errors = new List<string>();
        public readonly List<ItemIssue> Issues = new List<ItemIssue>();
        /// <summary>1.5.1: openings of an already-synced year that differ from Tally and were NOT saved (need the operator's confirmation)</summary>
        public readonly List<OpeningDiff> HeldOpenings = new List<OpeningDiff>();
        /// <summary>1.5.1: the YearMaster id the held openings belong to</summary>
        public int HeldOpeningsYearId;

        public void Count(string what, int n)
        {
            for (int i = 0; i < Counts.Count; i++)
                if (Counts[i].Key == what) { Counts[i] = new KeyValuePair<string, int>(what, Counts[i].Value + n); return; }
            Counts.Add(new KeyValuePair<string, int>(what, n));
        }

        public int Get(string what)
        {
            foreach (var c in Counts) if (c.Key == what) return c.Value;
            return 0;
        }

        public void Fail(string message) { Ok = false; Errors.Add(message); }

        public void Issue(string kind, string key, string status, string message)
        {
            Issues.Add(new ItemIssue { Kind = kind, Key = key, Status = status, Message = message });
        }

        /// <summary>1.7.15: an issue about one voucher, with its Balantro / Tally references</summary>
        public void Issue(string kind, string key, string status, string message, VoucherRef r)
        {
            Issues.Add(new ItemIssue { Kind = kind, Key = key, Status = status, Message = message, Ref = r });
        }

        public void Add(SyncReport o)
        {
            if (!o.Ok) Ok = false;
            foreach (var c in o.Counts) Count(c.Key, c.Value);
            Warnings.AddRange(o.Warnings);
            Errors.AddRange(o.Errors);
            Issues.AddRange(o.Issues);
            if (o.HeldOpenings.Count > 0) { HeldOpenings.AddRange(o.HeldOpenings); HeldOpeningsYearId = o.HeldOpeningsYearId; }
        }

        public string Summary()
        {
            var parts = Counts.Select(c => c.Key + ": " + c.Value).ToList();
            string s = (Ok ? "Done" : "Not completed") + (parts.Count > 0 ? " - " + string.Join(", ", parts) : "");
            if (Errors.Count > 0) s += ". Errors: " + string.Join(" | ", Errors.Take(3)) + (Errors.Count > 3 ? " ..." : "");
            if (Warnings.Count > 0) s += ". " + Warnings.Count + " warning(s)";
            return s;
        }
    }

    /// <summary>
    /// The connector: pull (Tally -> Balantro tables) and push (portal entries -> Tally) for one company and year.
    /// All methods block; call them from a background thread.
    /// </summary>
    public sealed partial class Connector
    {
        internal readonly IStore Db;
        public readonly TallySyncService Tally;

        /// <summary>progress text (worker thread)</summary>
        public event Action<string> Log;
        /// <summary>stage, done, total (worker thread)</summary>
        public event Action<string, long, long> Progress;

        // ---- 1.3 performance settings (BalantroTallyConnector.exe.config)
        /// <summary>false = no shortcuts at all: every run does all checks exactly as version 1.2</summary>
        public bool UseSavedState = true;
        /// <summary>1.5: false = Push All sends vouchers only; new ledgers are created in Tally only with the Ledgers button</summary>
        public bool PushAllIncludesLedgers;
        /// <summary>where the state of the last complete runs is kept (null = no shortcuts)</summary>
        public string StateFolder;
        /// <summary>the full deleted check (whole voucher list of the year) runs at least this often</summary>
        public double FullCheckHours = 24;
        /// <summary>1.7.13: .config NonAccountingVouchers = Off / Report (default) / Exclude - see NonAccountingVouchers</summary>
        public string NonAccountingMode = NonAccountingVouchers.ModeReport;
        /// <summary>1.7.13: .config NonAccountingBaseTypes (base voucher types that do not change ledger balances)</summary>
        public HashSet<string> NonAccountingTypes = NonAccountingVouchers.ParseTypes(null);
        /// <summary>1.7.13: .config NonAccountingPostDated: post-dated vouchers are non-accounting too</summary>
        public bool NonAccountingPostDated = true;
        /// <summary>1.7.14: .config NonAccountingRequireProof: Exclude removes only what the ledger balances prove (default true)</summary>
        public bool NonAccountingRequireProof = true;
        /// <summary>1.7.14: the .config file these settings came from (written to the run log of every Pull Vouchers)</summary>
        public string SettingsFile = "";
        /// <summary>this run: ignore the saved state and do every check (the "Full check" tick box)</summary>
        public bool ForceFullCheck;
        /// <summary>Daily stock: "Fast" (ask Tally only for days that can have changed, then verify a sample) or "EveryDay" (as 1.2)</summary>
        public bool DailyStockEveryDay;
        /// <summary>Daily stock: days not asked from Tally that are checked against Tally after each run</summary>
        public int StockVerifyDays = 3;

        readonly AuthSession auth;
        readonly AuthPolicy policy;

        /// <summary>The logged-in user. Every pull and push checks it first.</summary>
        public AuthSession User { get { return auth; } }

        /// <summary>A connector works only for a logged-in user (see Auth\AuthService.cs); without one nothing can be read or written.</summary>
        public Connector(IStore db, TallyClient tally, AuthSession user, AuthPolicy policy)
        {
            if (user == null) throw new AuthException("Log in first.");
            Db = db;
            auth = user;
            this.policy = policy ?? new AuthPolicy();
            Tally = new TallySyncService(tally);
            Tally.Log += m => { var h = Log; if (h != null) h(m); };
            Tally.Progress += (s, d, t) => Step(s, d, t);
        }

        /// <summary>
        /// The login gate, run before every operation:
        ///  - the API login must still be valid (not expired)
        ///  - the user must still exist and be active in users, with an allowed type (DataEntryOperator)
        ///  - with RequireAssignedClient, the user must be assigned to this client (clients_data_entry_operators)
        /// </summary>
        public void RequireLogin(int? partyId)
        {
            if (!auth.IsValid)
                throw new AuthException("Your login has expired (" + auth.ExpiresUtc.ToLocalTime().ToString("dd-MM-yyyy HH:mm") + "). Log in again.");
            if (!partyId.HasValue) return;
            var op = Db.Operator(auth.UserId, partyId.Value);
            if (!op.Exists || !op.IsActive) throw new AuthException("Your user (" + auth.Email + ") is not active in Balantro.");
            if (!policy.CanLogIn(op.Type)) throw new AuthException(policy.WhoMayLogIn() + " (" + auth.Email + " is " + op.Type + ").");
            // 1.5.2: administrators (AdminTypes) are not assigned to clients in clients_data_entry_operators
            if (policy.RequireAssignedClient && !op.AssignedToParty && !policy.ExemptFromAssignment(op.Type))
                throw new AuthException(auth.Email + " is not assigned to this client in Balantro (clients_data_entry_operators). Ask an administrator to assign the client.");
        }

        internal void Info(string msg)
        {
            var h = Log;
            if (h != null) h(DateTime.Now.ToString("HH:mm:ss") + "  " + msg);
        }

        internal void Step(string stage, long done, long total)
        {
            var h = Progress;
            if (h != null) h(stage, done, total);
        }

        // ------------------------------------------------------------ session

        public List<TallyCompany> Companies(CancellationToken ct)
        {
            RequireLogin(null);
            return Tally.Companies(ct);
        }

        /// <summary>Finds the Balantro client of a Tally company (users.guid = Tally company GUID).</summary>
        public Session Open(string companyName, CancellationToken ct)
        {
            var co = Tally.Tally.Company(ct, companyName);
            // 1.7.1: with two open companies of this name (or an open copy with the same GUID) Tally's answer above is one of them,
            // chosen by Tally: refuse before the GUID is used to find the client
            var pre = CompanyIdentity.Evaluate(companyName, Tally.Companies(ct), null, false, null, null, RequireCompanyRegistry, Environment.MachineName);
            if (pre.Status == CompanyMatchStatus.Ambiguous)
            {
                LastCompanyCheck = pre;
                throw new CompanyMismatchException("Connect blocked - company check " + pre.StatusText + ": " + pre.Message +
                                                   " Nothing was read from Tally or written to Balantro.", pre);
            }
            if (string.IsNullOrEmpty(co.GUID)) throw new TallySyncException("Tally did not report a GUID for \"" + co.Name + "\".");
            var party = Db.FindParty(co.GUID);
            if (party == null)
                throw new TallySyncException("No Balantro client has the GUID of \"" + co.Name + "\" (" + co.GUID + "). " +
                                             "Set users.guid of the client to this GUID first (nothing was changed).");
            RequireLogin(party.Id);
            // 1.7.1: open company = registered company (one company of that name, no copy with the same GUID, GUID = registry
            // GUID = users.guid). Before CheckRegistry (which writes "last seen") and before the years are read from Tally.
            RequireCompanyMatch(co.Name, new Session { Company = co, Party = party }, "Connect", ct);
            CheckRegistry(co, party);   // 1.7.0: registered, same GUID, this host
            Info("Company \"" + co.Name + "\" is Balantro client " + party + "; logged in as " + auth);
            var session = new Session { Company = co, Party = party };
            DiscoverYears(session, ct);
            return session;
        }

        /// <summary>1.5.1: how many financial years before Tally's start date are checked for vouchers.</summary>
        public int HistoryYears = 15;

        /// <summary>
        /// 1.5.1: works out when the company's books really begin, using only read requests to Tally (nothing is written).
        ///  - logs BOOKSFROM / STARTINGFROM exactly as Tally sent them;
        ///  - the reported start = BooksFrom, else StartingFrom, else today (the rule of 1.5.0);
        ///  - asks Tally (the existing voucher-count request) how many vouchers are dated in the HistoryYears years before
        ///    the reported start. None = the reported start stands (one request). Some = each of those years is counted
        ///    and the first year with vouchers becomes the start. A gap year with no vouchers does not stop the search.
        ///  - Tally gives no count = the reported start stands and a warning is logged; nothing is guessed.
        /// A year whose openings were taken from the ledger masters because the start was wrong is protected by the
        /// opening check of ReadYearBalances: its saved openings are not overwritten without the operator's confirmation.
        /// </summary>
        public void DiscoverYears(Session s, CancellationToken ct)
        {
            var co = s.Company;
            Info("Company dates from Tally: BOOKSFROM = \"" + co.BooksFromRaw + "\" (" + Show(co.BooksFrom) + "), STARTINGFROM = \"" +
                 co.StartingFromRaw + "\" (" + Show(co.StartingFrom) + ")");
            DateTime reported;
            string source;
            if (co.BooksFrom.HasValue) { reported = co.BooksFrom.Value; source = "Tally's books-beginning date (BOOKSFROM)"; }
            else if (co.StartingFrom.HasValue) { reported = co.StartingFrom.Value; source = "Tally's current period start (STARTINGFROM) - BOOKSFROM was not usable"; }
            else { reported = new DateTime(YearInfo.StartOf(DateTime.Today), 4, 1); source = "the current financial year - Tally gave neither BOOKSFROM nor STARTINGFROM"; }
            int reportedFy = YearInfo.StartOf(reported);
            s.BooksStart = reported;
            s.BooksSource = source;
            s.YearVoucherCounts.Clear();

            int firstProbe = reportedFy - Math.Max(0, HistoryYears);
            if (firstProbe < reportedFy)
            {
                DateTime from = new DateTime(firstProbe, 4, 1), to = new DateTime(reportedFy, 4, 1).AddDays(-1);
                long? before = Tally.Tally.VoucherCount(ct, co.Name, from, to);
                if (!before.HasValue)
                    Info("Warning: Tally did not answer the voucher count for " + Show(from) + " to " + Show(to) +
                         "; earlier years cannot be checked. The start stays " + Show(reported) + " (" + source + ").");
                else if (before.Value == 0)
                    Info("Tally has no vouchers dated " + Show(from) + " to " + Show(to) + ".");
                else
                {
                    Info("Tally has " + before.Value + " voucher(s) dated before " + Show(reported) + " - counting each earlier year");
                    int earliest = 0;
                    for (int y = firstProbe; y < reportedFy; y++)
                    {
                        ct.ThrowIfCancellationRequested();
                        long? n = Tally.Tally.VoucherCount(ct, co.Name, new DateTime(y, 4, 1), new DateTime(y + 1, 3, 31));
                        if (!n.HasValue) { Info("Warning: Tally did not answer the voucher count of " + YearInfo.Name(y) + "."); continue; }
                        s.YearVoucherCounts[y] = n.Value;
                        if (n.Value > 0 && earliest == 0) earliest = y;
                    }
                    if (earliest > 0)
                    {
                        s.BooksStart = new DateTime(earliest, 4, 1);
                        s.BooksSource = "the first financial year with vouchers in Tally (" + YearInfo.Name(earliest) + "); " + source + " was " + Show(reported);
                    }
                    else Info("Warning: the per-year counts did not confirm the earlier vouchers; the start stays " + Show(reported) + ".");
                }
            }
            if (!s.YearVoucherCounts.ContainsKey(reportedFy))
            {
                long? n = Tally.Tally.VoucherCount(ct, co.Name, new DateTime(reportedFy, 4, 1), new DateTime(reportedFy + 1, 3, 31));
                if (n.HasValue) s.YearVoucherCounts[reportedFy] = n.Value;
            }
            Info("Books begin (used by the connector): " + Show(s.BooksStart) + " - from " + s.BooksSource);
            int startFy = YearInfo.StartOf(s.BooksStart.Value);
            var shown = s.YearVoucherCounts.Where(kv => kv.Key >= startFy).Select(kv => YearInfo.Name(kv.Key) + " = " + kv.Value).ToList();
            if (shown.Count > 0) Info("Vouchers per financial year in Tally (counted so far): " + string.Join(", ", shown));
        }

        static string Show(DateTime? d) { return d.HasValue ? d.Value.ToString("dd-MM-yyyy") : "none"; }

        /// <summary>
        /// 1.5.1: the books-beginning date used for a year: the start found by DiscoverYears, else (a session made before
        /// discovery ran) the rule of 1.5.0. Used to decide whether a year is the company's first one and for "earlier years".
        /// </summary>
        internal static DateTime BooksOf(Session s, YearInfo y)
        {
            return s.BooksStart ?? s.Company.BooksFrom ?? s.Company.StartingFrom ?? y.From;
        }

        /// <summary>
        /// Financial years from the books beginning to the current year, plus any year already in YearMaster.
        /// 1.5.1: the books beginning is the one found by DiscoverYears (earliest year with vouchers in Tally).
        /// Listing a year writes nothing; a YearMaster row is created only when the operator chooses the year ("Use this year").
        /// </summary>
        public List<string> FinancialYears(Session s)
        {
            var set = new SortedSet<int>();
            DateTime books = s.BooksStart ?? s.Company.BooksFrom ?? s.Company.StartingFrom ?? DateTime.Today;
            for (int y = YearInfo.StartOf(books); y <= YearInfo.StartOf(DateTime.Today); y++) set.Add(y);
            foreach (var y in Db.Years(s.Party.Id))
            {
                try { set.Add(y.StartYear); } catch (FormatException) { }
            }
            return set.Reverse().Select(YearInfo.Name).ToList();
        }

        /// <summary>The year to preselect: the client's current year in YearMaster, else today's financial year.</summary>
        public string DefaultYear(Session s)
        {
            var cur = Db.Years(s.Party.Id).FirstOrDefault(y => y.IsCurrent);
            return cur != null ? cur.StrYear : YearInfo.Name(YearInfo.StartOf(DateTime.Today));
        }

        public YearInfo SelectYear(Session s, string strYear)
        {
            RequireLogin(s.Party.Id);
            s.Year = Db.EnsureYear(s.Party.Id, strYear);
            Info("Financial year " + s.Year.StrYear + " (YearMaster id " + s.Year.Id + ", vouchers synced to AlterID " + s.Year.VchAlterId + ")");
            return s.Year;
        }

        /// <summary>Re-reads the company counters and the client row (call before each action).</summary>
        void Refresh(Session s, CancellationToken ct)
        {
            var co = Tally.Tally.Company(ct, s.Company.Name);
            if (!Util.EqualFold(co.GUID, s.Party.Guid))
                throw new TallySyncException("The company open in Tally is no longer the one selected (GUID " + co.GUID + "). Connect again.");
            s.Company = co;
            var p = Db.FindParty(co.GUID);
            if (p != null) s.Party = p;
            if (s.Year != null)
            {
                var y = Db.Years(s.Party.Id).FirstOrDefault(x => x.Id == s.Year.Id);
                if (y != null) s.Year = y;
            }
        }

        /// <summary>Runs one action with its run-log entry. Exceptions become errors of the report.</summary>
        SyncReport Run(Session s, string action, CancellationToken ct, Action<SyncReport> body, bool needTally = true)
        {
            var rep = new SyncReport { Action = action };
            // no login, no work: nothing is read from Tally or written to the database, not even the run log
            try { RequireLogin(s.Party.Id); }
            catch (Exception ex)
            {
                rep.Fail(ex.Message);
                Info(action + ": refused - " + ex.Message);
                return rep;
            }
            // 1.7.1: the company check comes before anything else that needs Tally: on anything but MATCH nothing is read from
            // Tally (beyond the company list) and nothing is written to Balantro, not even the run log (as for the login above).
            if (needTally)
            {
                try { RequireCompanyMatch(s.Company.Name, s, action, ct); }
                catch (OperationCanceledException) { rep.Fail("Stopped by the user. Nothing was done."); return rep; }
                catch (Exception ex)
                {
                    rep.Fail(ex.Message);
                    Info(action + ": refused - " + ex.Message);
                    return rep;
                }
            }
            try { rep.RunId = Db.StartRun(s.Party.Id, action, s.Company.Name + (s.Year != null ? " / " + s.Year.StrYear : ""), auth.UserId, auth.Email); }
            catch (Exception ex) { rep.Warnings.Add("The run log could not be written: " + ex.Message); }
            Info("---- " + action + " ----");
            bool locked = false;
            try
            {
                if (needTally)
                {
                    Refresh(s, ct);   // 1.5.2: deleting Balantro data does not need Tally
                    CheckRegistry(s.Company, s.Party);   // 1.7.0: the company open in Tally may have changed since Open
                }
                locked = TakeCompanyLock(s, action, rep);   // 1.7.0: one Connector at a time per company (script 22)
                body(rep);
            }
            catch (OperationCanceledException) { rep.Fail("Stopped by the user. Nothing after the last saved step was saved; run it again to continue."); }
            catch (TallyOfflineException ex) { rep.Fail(ex.Message); }
            catch (Exception ex) { rep.Fail(ex.Message); Info("ERROR " + ex); }
            finally { if (locked) ReleaseCompanyLock(s); }
            foreach (var w in rep.Warnings) Info("Warning: " + w);
            foreach (var e in rep.Errors) Info("ERROR: " + e);
            Info(action + ": " + rep.Summary());
            if (rep.RunId > 0)
            {
                // Detail rows are best-effort. Closing the parent run is not: if any AddRunItem
                // fails (for example because kind exceeds nvarchar(50)), the run must not remain
                // Running and block other operations for this client.
                try
                {
                    foreach (var i in rep.Issues.Take(2000)) Db.AddRunItem(rep.RunId, i.Kind, i.Key, i.Status, i.Message);
                    foreach (var w in rep.Warnings.Take(200)) Db.AddRunItem(rep.RunId, "Warning", "", "Warning", w);
                }
                catch (Exception ex) { Info("Some run detail rows could not be written: " + ex.Message); }
                finally
                {
                    try { Db.EndRun(rep.RunId, rep.Ok ? "Done" : "Failed", rep.Summary()); }
                    catch (Exception ex) { Info("The run status could not be closed: " + ex.Message); }
                }
            }
            return rep;
        }

        // ---- data for the screens (also behind the login)
        public Dictionary<string, int[]> PushCounts(Session s) { RequireLogin(s.Party.Id); return Db.PushCounts(s.Party.Id); }
        public DataTable FailedPush(Session s) { RequireLogin(s.Party.Id); return Db.FailedPush(s.Party.Id); }
        public DataTable History(Session s) { RequireLogin(s.Party.Id); return Db.RunHistory(s.Party.Id, 200); }
        public DataTable HistoryItems(Session s, long runId) { RequireLogin(s.Party.Id); return Db.RunItems(runId); }

        static void RequireYear(Session s)
        {
            if (s.Year == null) throw new TallySyncException("Choose the financial year first.");
        }

        // ------------------------------------------------------------ masters

        /// <summary>Groups, ledgers and stock items. full = read every master again (not only the changed ones).</summary>
        public SyncReport PullMasters(Session s, bool full, CancellationToken ct)
        {
            return Run(s, "Pull masters", ct, rep => MastersCore(s, full, true, rep, ct));
        }

        void MastersCore(Session s, bool full, bool withStock, SyncReport rep, CancellationToken ct)
        {
            var tree = LoadGroupTree(s, ct, rep);
            bool groupsChanged = SyncGroups(s, tree, rep, ct);
            SyncLedgers(s, tree, full || groupsChanged, rep, ct);
            if (withStock) SyncStockItems(s, full, rep, ct);
        }

        /// <summary>All Tally groups, read in full every time (a short list).</summary>
        internal sealed class GroupTree
        {
            public readonly Dictionary<string, DataRow> ByName = new Dictionary<string, DataRow>(StringComparer.OrdinalIgnoreCase);
            public readonly List<DataRow> Rows = new List<DataRow>();
            public long MaxAlter;

            public static bool IsRoot(string parent) { return parent == "" || Util.EqualFold(parent, "Primary"); }

            /// <summary>The chain from the primary group down to the given group (empty if unknown).</summary>
            public List<DataRow> Chain(string groupName)
            {
                var o = new List<DataRow>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                string cur = groupName ?? "";
                while (cur != "" && seen.Add(cur))
                {
                    DataRow r;
                    if (!ByName.TryGetValue(cur, out r)) break;
                    o.Insert(0, r);
                    string p = Util.Str(r, "Parent");
                    if (IsRoot(p) || Util.EqualFold(p, cur)) break;
                    cur = p;
                }
                return o;
            }

            public bool IsRevenue(string groupName)
            {
                foreach (var g in Chain(groupName))
                    if (Util.Bool(g, "IsRevenue") == true) return true;
                return false;
            }
        }

        internal GroupTree LoadGroupTree(Session s, CancellationToken ct, SyncReport rep)
        {
            var res = Tally.FetchMasters(s.Company.Name, new SyncPoint(), new[] { TallySchema.Group }, ct);
            rep.Warnings.AddRange(res.Warnings);
            var t = new GroupTree();
            foreach (DataRow r in res.Data.Tables[TallySchema.Group].Rows)
            {
                string n = Util.Str(r, "Name");
                if (n == "") continue;
                t.ByName[n] = r;
                t.Rows.Add(r);
                long a = Util.Long(r, "AlterID");
                if (a > t.MaxAlter) t.MaxAlter = a;
            }
            return t;
        }

        /// <summary>
        /// GroupMaster: one row per Tally group, matched by PartyGUID (= the group's Tally GUID, as the old connector stored it).
        /// Rows from before without that GUID are matched by name. Any depth; iParentGroupId 0 = primary group.
        /// Returns true if a group was added or changed.
        /// </summary>
        bool SyncGroups(Session s, GroupTree tree, SyncReport rep, CancellationToken ct)
        {
            Step("Saving groups", 0, tree.Rows.Count);
            var db = Db.Groups(s.Party.Id);
            var tallyGuids = new HashSet<string>(tree.Rows.Select(r => Util.Str(r, "GUID")), StringComparer.OrdinalIgnoreCase);
            var byGuid = new Dictionary<string, GroupRec>(StringComparer.OrdinalIgnoreCase);
            var byName = new Dictionary<string, GroupRec>(StringComparer.OrdinalIgnoreCase);
            foreach (var g in db.OrderBy(g => g.Id))
            {
                if (g.Guid != "" && !byGuid.ContainsKey(g.Guid)) byGuid[g.Guid] = g;
                else if (g.Guid != "" && byGuid.ContainsKey(g.Guid)) rep.Warnings.Add("GroupMaster has two rows with the GUID of '" + g.Name + "' (ids " + byGuid[g.Guid].Id + " and " + g.Id + "); id " + byGuid[g.Guid].Id + " is used.");
                if ((g.Guid == "" || !tallyGuids.Contains(g.Guid)) && !byName.ContainsKey(g.Name)) byName[g.Name] = g;
            }

            // depth of each group, so parents are saved before their children
            var depth = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in tree.Rows) depth[Util.Str(r, "Name")] = Math.Max(1, tree.Chain(Util.Str(r, "Name")).Count);
            var idOf = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);   // group name -> GroupMaster id
            int added = 0, changed = 0;
            foreach (var level in tree.Rows.GroupBy(r => depth[Util.Str(r, "Name")]).OrderBy(g => g.Key))
            {
                ct.ThrowIfCancellationRequested();
                var save = new List<GroupRec>();
                var pending = new List<KeyValuePair<string, GroupRec>>();
                foreach (var r in level)
                {
                    string name = Util.Str(r, "Name"), guid = Util.Str(r, "GUID"), parent = Util.Str(r, "Parent");
                    int parentId = 0;
                    if (!GroupTree.IsRoot(parent) && !idOf.TryGetValue(parent, out parentId))
                        rep.Warnings.Add("Group '" + name + "': parent group '" + parent + "' was not found; saved as a primary group.");
                    GroupRec g;
                    if (!byGuid.TryGetValue(guid, out g) && byName.TryGetValue(Limits.Fit(name, Limits.GroupName), out g))
                        byName.Remove(g.Name);
                    bool isNew = g == null;
                    if (isNew) g = new GroupRec();
                    var n = new GroupRec
                    {
                        Id = g.Id, Name = Limits.Fit(name, Limits.GroupName), Guid = guid, ParentId = parentId,
                        IsRevenue = tree.IsRevenue(name), IsReserved = Util.Str(r, "ReservedName") != "",
                    };
                    if (n.Name != name) rep.Warnings.Add("Group name '" + name + "' is longer than " + Limits.GroupName + " characters; it is saved shortened.");
                    if (isNew || g.Name != n.Name || !Util.EqualFold(g.Guid, n.Guid) || g.ParentId != n.ParentId || g.IsRevenue != n.IsRevenue || g.IsReserved != n.IsReserved)
                    {
                        save.Add(n);
                        if (isNew) added++; else changed++;
                    }
                    pending.Add(new KeyValuePair<string, GroupRec>(name, n));
                }
                if (save.Count > 0) Db.SaveGroups(s.Party.Id, save);
                foreach (var p in pending) idOf[p.Key] = p.Value.Id;
            }
            Db.SaveMasterAlterIds(s.Party.Id, Math.Max(tree.MaxAlter, s.Company.AltMstId), null, null);
            rep.Count("Groups added", added);
            rep.Count("Groups changed", changed);
            Info("Groups: " + tree.Rows.Count + " in Tally, " + added + " added, " + changed + " changed");
            return added + changed > 0;
        }

        /// <summary>The GroupMaster ids of a ledger's group chain: level 1 (primary), 2 and 3.</summary>
        static void GroupLevels(GroupTree tree, Dictionary<string, int> groupIdByGuid, string parent, LedgerRec l)
        {
            var chain = tree.Chain(parent);
            Func<int, int> id = i =>
            {
                if (i >= chain.Count) return 0;
                int v;
                return groupIdByGuid.TryGetValue(Util.Str(chain[i], "GUID"), out v) ? v : 0;
            };
            l.PrimaryId = id(0);
            l.SubId = id(1);
            l.SubToSubId = id(2);
        }

        /// <summary>
        /// LedgerMaster: new and changed ledgers (all of them when full), matched by strGUID.
        /// The website's GST mapping columns are never written.
        /// </summary>
        void SyncLedgers(Session s, GroupTree tree, bool full, SyncReport rep, CancellationToken ct)
        {
            long after = full ? 0 : s.Party.LedgerAlterId;
            if (after > s.Company.AltMstId && s.Company.AltMstId > 0)
            {
                rep.Warnings.Add("users.iLedgerAlterID (" + after + ") is above Tally's master counter (" + s.Company.AltMstId + "): the company was restored or replaced. All ledgers are read again.");
                after = 0;
            }
            var res = Tally.FetchMasters(s.Company.Name, new SyncPoint { MasterAlterID = after, CompanyGUID = s.Company.GUID }, new[] { TallySchema.Ledger }, ct);
            rep.Warnings.AddRange(res.Warnings);
            var rows = res.Data.Tables[TallySchema.Ledger].Rows.Cast<DataRow>().ToList();

            var groupIdByGuid = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var g in Db.Groups(s.Party.Id)) if (g.Guid != "" && !groupIdByGuid.ContainsKey(g.Guid)) groupIdByGuid[g.Guid] = g.Id;

            var db = Db.Ledgers(s.Party.Id);
            var byGuid = new Dictionary<string, LedgerRec>(StringComparer.OrdinalIgnoreCase);
            var byName = new Dictionary<string, LedgerRec>(StringComparer.OrdinalIgnoreCase);
            foreach (var l in db.OrderBy(l => l.Id))
            {
                if (l.Guid != "")
                {
                    if (!byGuid.ContainsKey(l.Guid)) byGuid[l.Guid] = l;
                    else rep.Warnings.Add("LedgerMaster has two rows with the GUID of '" + l.Name + "' (ids " + byGuid[l.Guid].Id + " and " + l.Id + "); id " + byGuid[l.Guid].Id + " is used.");
                }
                else if (!byName.ContainsKey(l.Name)) byName[l.Name] = l;
            }

            var save = new List<LedgerRec>();
            int added = 0, changed = 0, i = 0;
            foreach (var r in rows)
            {
                if ((++i & 255) == 0) { ct.ThrowIfCancellationRequested(); Step("Checking ledgers", i, rows.Count); }
                string name = Util.Str(r, "Name"), guid = Util.Str(r, "GUID");
                LedgerRec old;
                if (!byGuid.TryGetValue(guid, out old) && byName.TryGetValue(Limits.Fit(name, Limits.LedgerName), out old)) byName.Remove(old.Name);
                var n = new LedgerRec
                {
                    Id = old != null ? old.Id : 0,
                    Name = Limits.Fit(name, Limits.LedgerName), Guid = guid,
                    Parents = Limits.Fit(Util.Str(r, "Parent"), Limits.Parents),
                    OpBl = AmountText(Util.Dec(r, "OpeningBalance")),
                    ClBl = AmountText(Util.Dec(r, "ClosingBalance")),
                    GstNo = Limits.Fit(Util.Str(r, "GSTIN"), Limits.GstNo),
                    Address = Limits.Fit(Util.Str(r, "Address").Replace("\n", ", "), Limits.Address),
                    Pincode = Limits.Fit(Util.Str(r, "Pincode"), Limits.Pincode),
                    State = Limits.Fit(Util.Str(r, "State"), Limits.State),
                    RegType = Limits.Fit(Util.Str(r, "GSTRegistrationType"), Limits.RegType),
                };
                if (n.Name != name) rep.Warnings.Add("Ledger name '" + name + "' is longer than " + Limits.LedgerName + " characters; it is saved shortened (vouchers are still matched by GUID).");
                GroupLevels(tree, groupIdByGuid, Util.Str(r, "Parent"), n);
                if (old == null) { save.Add(n); added++; }
                else if (!SameLedger(old, n)) { save.Add(n); changed++; }
            }
            if (save.Count > 0)
            {
                Step("Saving ledgers", 0, save.Count);
                Db.SaveLedgers(s.Party.Id, s.Company.GUID, save);
            }
            Db.SaveMasterAlterIds(s.Party.Id, null, res.NewSyncPoint.MasterAlterID, null);
            s.Party.LedgerAlterId = res.NewSyncPoint.MasterAlterID;
            rep.Count("Ledgers added", added);
            rep.Count("Ledgers changed", changed);
            Info("Ledgers: " + rows.Count + " read from Tally" + (full ? " (full)" : " (changed since AlterID " + after + ")") + ", " + added + " added, " + changed + " changed");
        }

        static bool SameLedger(LedgerRec a, LedgerRec b)
        {
            return a.Name == b.Name && Util.EqualFold(a.Guid, b.Guid) && a.Parents == b.Parents && SameAmount(a.OpBl, b.OpBl) && SameAmount(a.ClBl, b.ClBl) &&
                   a.GstNo == b.GstNo && a.Address == b.Address && a.Pincode == b.Pincode && a.State == b.State && a.RegType == b.RegType &&
                   a.PrimaryId == b.PrimaryId && a.SubId == b.SubId && a.SubToSubId == b.SubToSubId;
        }

        static bool SameAmount(string a, string b) { return Util.ParseAmount(a) == Util.ParseAmount(b); }

        internal static string AmountText(decimal d) { return d.ToString("0.00", Util.Inv); }

        /// <summary>StockItemMaster: new and changed items (all when full), matched by strGUID.</summary>
        void SyncStockItems(Session s, bool full, SyncReport rep, CancellationToken ct)
        {
            long after = full ? 0 : s.Party.StockAlterId;
            if (after > s.Company.AltMstId && s.Company.AltMstId > 0) after = 0;
            var res = Tally.FetchMasters(s.Company.Name, new SyncPoint { MasterAlterID = after, CompanyGUID = s.Company.GUID }, new[] { TallySchema.StockItem }, ct);
            rep.Warnings.AddRange(res.Warnings);
            var db = Db.StockItems(s.Party.Id);
            var byGuid = new Dictionary<string, StockRec>(StringComparer.OrdinalIgnoreCase);
            foreach (var x in db.OrderBy(x => x.Id)) if (x.Guid != "" && !byGuid.ContainsKey(x.Guid)) byGuid[x.Guid] = x;
            var save = new List<StockRec>();
            int added = 0, changed = 0;
            foreach (DataRow r in res.Data.Tables[TallySchema.StockItem].Rows)
            {
                var n = new StockRec
                {
                    Name = Limits.Fit(Util.Str(r, "Name"), Limits.Item), Parent = Limits.Fit(Util.Str(r, "Parent"), Limits.Item),
                    BaseUnits = Limits.Fit(Util.Str(r, "BaseUnits"), Limits.Item), Guid = Util.Str(r, "GUID"),
                    ClosingQty = Util.NumText(Util.Dec(r, "ClosingQty")), ClosingValue = AmountText(Util.Dec(r, "ClosingValue")),
                };
                StockRec old;
                if (byGuid.TryGetValue(n.Guid, out old))
                {
                    n.Id = old.Id;
                    if (old.Name == n.Name && old.Parent == n.Parent && old.BaseUnits == n.BaseUnits && old.ClosingQty == n.ClosingQty && old.ClosingValue == n.ClosingValue) continue;
                    changed++;
                }
                else added++;
                save.Add(n);
            }
            if (save.Count > 0) Db.SaveStockItems(s.Party.Id, save);
            Db.SaveMasterAlterIds(s.Party.Id, null, null, res.NewSyncPoint.MasterAlterID);
            rep.Count("Stock items added", added);
            rep.Count("Stock items changed", changed);
            Info("Stock items: " + added + " added, " + changed + " changed");
        }

        /// <summary>Saves hand-entered opening and closing stock of the chosen year (isStockManagement = 1 only).</summary>
        public SyncReport SaveManualStock(Session s, decimal? opening, decimal? closing, CancellationToken ct)
        {
            return Run(s, "Save manual stock", ct, rep =>
            {
                RequireYear(s);
                if (!s.Party.StockManagement) throw new TallySyncException("This client does not manage stock by hand (users.isStockManagement is not 1).");
                // stored with the sign the old connector used (multiplied by -1)
                Db.SaveManualStock(s.Year.Id, opening.HasValue ? -opening.Value : (decimal?)null, closing.HasValue ? -closing.Value : (decimal?)null);
                rep.Count("Years updated", 1);
            });
        }
    }

    /// <summary>Column sizes of the Balantro tables; longer text is shortened (with a warning) instead of failing the insert.</summary>
    public static class Limits
    {
        public const int GroupName = 50, LedgerName = 100, Parents = 50, Account = 100, VchType = 100, VchNo = 100, GstNo = 20, Address = 100,
                         Pincode = 10, State = 50, RegType = 50, Item = 500, Guid = 100;

        public static string Fit(string s, int max)
        {
            s = s ?? "";
            return s.Length <= max ? s : s.Substring(0, max);
        }
    }
}
