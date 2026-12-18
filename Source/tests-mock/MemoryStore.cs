using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using BalantroConnector.Store;

/// <summary>
/// TEST ONLY: an in-memory copy of the Balantro tables the connector uses, with the same rules as SqlStore
/// (identity ids, delete+insert by GUID, the push status filters). Used to test the connector logic against the mock Tally;
/// it does not prove anything about SQL Server itself.
/// </summary>
public sealed partial class MemoryStore : IStore
{
    public readonly List<PartyInfo> Users = new List<PartyInfo>();
    public readonly List<YearInfo> YearRows = new List<YearInfo>();
    public readonly List<GroupRec> GroupRows = new List<GroupRec>();
    public readonly Dictionary<int, int> GroupParty = new Dictionary<int, int>();
    public readonly List<LedgerRec> LedgerRows = new List<LedgerRec>();
    public readonly Dictionary<int, int> LedgerParty = new Dictionary<int, int>();
    /// <summary>website-owned GST mapping columns (ledger id -> CGSTLedgerId): the connector must never change them</summary>
    public readonly Dictionary<int, int> GstMapping = new Dictionary<int, int>();
    public readonly List<StockRec> StockRows = new List<StockRec>();
    public readonly List<Tuple<int, int, OpClRec>> OpClRows = new List<Tuple<int, int, OpClRec>>();
    public readonly List<VchRow> Vch = new List<VchRow>();
    public readonly List<Tuple<int, int, DateTime, decimal>> Daily = new List<Tuple<int, int, DateTime, decimal>>();
    public readonly Dictionary<string, DataSet> PushData = new Dictionary<string, DataSet>();
    public readonly List<string[]> RunLog = new List<string[]>();
    public bool FailNextReplace;
    /// <summary>users rows of operators: id -> (type, active); and the client assignments (client id, operator id)</summary>
    public readonly Dictionary<long, Tuple<string, bool>> OperatorRows = new Dictionary<long, Tuple<string, bool>>();
    public readonly HashSet<Tuple<int, long>> Assigned = new HashSet<Tuple<int, long>>();
    public int Writes;
    int nextId = 1000, nextVch = 1;

    public sealed class VchRow
    {
        public int Id, PartyId, YearId, LedgerId;
        public string Account, VchType, VchNo, DateText, PartyGuid, Guid;
        public decimal Dr, Cr;
        public decimal? Running;
        public long AlterId;
    }

    public List<SchemaProblem> CheckSchema() { return new List<SchemaProblem>(); }

    public OperatorInfo Operator(long userId, int partyId)
    {
        Tuple<string, bool> o;
        if (!OperatorRows.TryGetValue(userId, out o)) return new OperatorInfo();
        return new OperatorInfo { Exists = true, Type = o.Item1, IsActive = o.Item2, AssignedToParty = Assigned.Contains(Tuple.Create(partyId, userId)) };
    }

    public PartyInfo FindParty(string companyGuid)
    {
        var l = Users.Where(u => string.Equals(u.Guid, companyGuid, StringComparison.OrdinalIgnoreCase)).ToList();
        if (l.Count > 1) throw new InvalidOperationException("more than one client");
        if (l.Count == 0) return null;
        var u0 = l[0];
        return new PartyInfo { Id = u0.Id, Name = u0.Name, Guid = u0.Guid, GroupAlterId = u0.GroupAlterId, LedgerAlterId = u0.LedgerAlterId, StockAlterId = u0.StockAlterId, StockManagement = u0.StockManagement };
    }

    public List<YearInfo> Years(int partyId)
    {
        return YearRows.Where(y => y.PartyId == partyId).Select(y => new YearInfo { Id = y.Id, PartyId = y.PartyId, StrYear = y.StrYear, IsCurrent = y.IsCurrent, VchAlterId = y.VchAlterId, OpeningStock = y.OpeningStock, ClosingStock = y.ClosingStock }).ToList();
    }

    public YearInfo EnsureYear(int partyId, string strYear)
    { Writes++;
        if (!YearRows.Any(y => y.PartyId == partyId && y.StrYear == strYear)) YearRows.Add(new YearInfo { Id = nextId++, PartyId = partyId, StrYear = strYear });
        return Years(partyId).First(y => y.StrYear == strYear);
    }

    public void SaveYearVchAlterId(int yearId, long alterId) { Writes++; YearRows.First(y => y.Id == yearId).VchAlterId = alterId; }

    public void SaveManualStock(int yearId, decimal? opening, decimal? closing)
    {
        var y = YearRows.First(x => x.Id == yearId);
        if (opening.HasValue) y.OpeningStock = opening;
        if (closing.HasValue) y.ClosingStock = closing;
    }

    public void SaveMasterAlterIds(int partyId, long? g, long? l, long? s)
    { Writes++;
        var u = Users.First(x => x.Id == partyId);
        if (g.HasValue) u.GroupAlterId = g.Value;
        if (l.HasValue) u.LedgerAlterId = l.Value;
        if (s.HasValue) u.StockAlterId = s.Value;
    }

    public List<GroupRec> Groups(int partyId)
    {
        return GroupRows.Where(g => GroupParty[g.Id] == partyId).Select(g => new GroupRec { Id = g.Id, Name = g.Name, Guid = g.Guid, ParentId = g.ParentId, IsRevenue = g.IsRevenue, IsReserved = g.IsReserved }).ToList();
    }

    public void SaveGroups(int partyId, List<GroupRec> rows)
    { Writes++;
        foreach (var g in rows)
        {
            if (g.Id == 0) { g.Id = nextId++; GroupRows.Add(new GroupRec { Id = g.Id, Name = g.Name, Guid = g.Guid, ParentId = g.ParentId, IsRevenue = g.IsRevenue, IsReserved = g.IsReserved }); GroupParty[g.Id] = partyId; }
            else { var o = GroupRows.First(x => x.Id == g.Id); o.Name = g.Name; o.Guid = g.Guid; o.ParentId = g.ParentId; o.IsRevenue = g.IsRevenue; o.IsReserved = g.IsReserved; }
        }
    }

    static LedgerRec Copy(LedgerRec l)
    {
        return new LedgerRec { Id = l.Id, Name = l.Name, Guid = l.Guid, Parents = l.Parents, OpBl = l.OpBl, ClBl = l.ClBl, GstNo = l.GstNo, Address = l.Address, Pincode = l.Pincode, State = l.State, RegType = l.RegType, PrimaryId = l.PrimaryId, SubId = l.SubId, SubToSubId = l.SubToSubId };
    }

    public List<LedgerRec> Ledgers(int partyId) { return LedgerRows.Where(l => LedgerParty[l.Id] == partyId).Select(Copy).ToList(); }

    public void SaveLedgers(int partyId, string companyGuid, List<LedgerRec> rows)
    { Writes++;
        foreach (var l in rows)
        {
            if (l.Id == 0) { l.Id = nextId++; LedgerRows.Add(Copy(l)); LedgerParty[l.Id] = partyId; }
            else { int i = LedgerRows.FindIndex(x => x.Id == l.Id); LedgerRows[i] = Copy(l); }
        }
    }

    public List<StockRec> StockItems(int partyId) { return StockRows.Select(x => new StockRec { Id = x.Id, Name = x.Name, Parent = x.Parent, BaseUnits = x.BaseUnits, ClosingQty = x.ClosingQty, ClosingValue = x.ClosingValue, Guid = x.Guid }).ToList(); }

    public void SaveStockItems(int partyId, List<StockRec> rows)
    {
        foreach (var x in rows)
        {
            if (x.Id == 0) { x.Id = nextId++; StockRows.Add(x); }
            else { int i = StockRows.FindIndex(o => o.Id == x.Id); StockRows[i] = x; }
        }
    }

    public Dictionary<int, OpClRec> OpCl(int partyId, int yearId)
    {
        var o = new Dictionary<int, OpClRec>();
        foreach (var t in OpClRows.Where(t => t.Item1 == partyId && t.Item2 == yearId)) if (!o.ContainsKey(t.Item3.LedgerId)) o[t.Item3.LedgerId] = new OpClRec { LedgerId = t.Item3.LedgerId, Opening = t.Item3.Opening, Closing = t.Item3.Closing };
        return o;
    }

    public void ReplaceOpCl(int partyId, int yearId, List<OpClRec> rows)
    {
        OpClRows.RemoveAll(t => t.Item1 == partyId && t.Item2 == yearId);
        foreach (var r in rows) OpClRows.Add(Tuple.Create(partyId, yearId, new OpClRec { LedgerId = r.LedgerId, Opening = Math.Round(r.Opening, 2), Closing = Math.Round(r.Closing, 2) }));
    }

    public HashSet<int> ReplaceVouchers(int partyId, int yearId, string companyGuid, ICollection<string> guids, List<VchLineRec> lines)
    { Writes++;
        if (FailNextReplace) { FailNextReplace = false; throw new Exception("Simulated SQL error (transaction rolled back)"); }
        var set = new HashSet<string>(guids, StringComparer.OrdinalIgnoreCase);
        var affected = new HashSet<int>(Vch.Where(v => v.PartyId == partyId && v.Guid != null && set.Contains(v.Guid)).Select(v => v.LedgerId));
        Vch.RemoveAll(v => v.PartyId == partyId && v.Guid != null && set.Contains(v.Guid));
        foreach (var l in lines)
        {
            Vch.Add(new VchRow { Id = nextVch++, PartyId = partyId, YearId = yearId, LedgerId = l.LedgerId, Account = l.Account, VchType = l.VchType, VchNo = l.VchNo, DateText = l.DateText, PartyGuid = companyGuid, Guid = l.Guid, Dr = Math.Round(l.Dr, 2), Cr = Math.Round(l.Cr, 2), AlterId = l.AlterId, Running = null });
            affected.Add(l.LedgerId);
        }
        return affected;
    }

    // 1.7.14
    ReconcileLine ToLine(VchRow v) { return new ReconcileLine { Id = v.Id, Guid = v.Guid ?? "", VchType = v.VchType ?? "", VchNo = v.VchNo ?? "", DateText = v.DateText ?? "", LedgerId = v.LedgerId, Account = v.Account ?? "", Dr = v.Dr, Cr = v.Cr, AlterId = v.AlterId }; }
    public Dictionary<string, string> VoucherTypesOfLedgers(int partyId, int yearId, ICollection<int> ledgerIds)
    {
        var set = new HashSet<int>(ledgerIds);
        var o = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var v in Vch.Where(v => v.PartyId == partyId && v.YearId == yearId && set.Contains(v.LedgerId) && !string.IsNullOrEmpty(v.Guid)))
            if (!o.ContainsKey(v.Guid)) o[v.Guid] = v.VchType ?? "";
        return o;
    }
    public List<ReconcileLine> VoucherLinesOfGuids(int partyId, int yearId, ICollection<string> guids)
    {
        var set = new HashSet<string>(guids, StringComparer.OrdinalIgnoreCase);
        return Vch.Where(v => v.PartyId == partyId && v.YearId == yearId && v.Guid != null && set.Contains(v.Guid)).Select(ToLine).ToList();
    }
    public int RemoveCalls;
    public HashSet<int> RemoveVouchersOfYear(int partyId, int yearId, ICollection<string> guids, int expectedLines)
    { Writes++; RemoveCalls++;
        var set = new HashSet<string>(guids, StringComparer.OrdinalIgnoreCase);
        var rows = Vch.Where(v => v.PartyId == partyId && v.YearId == yearId && v.Guid != null && set.Contains(v.Guid)).ToList();
        if (rows.Count != expectedLines) throw new InvalidOperationException("Non-accounting removal stopped: " + rows.Count + " line(s), " + expectedLines + " expected. Nothing was deleted.");
        Vch.RemoveAll(v => v.PartyId == partyId && v.YearId == yearId && v.Guid != null && set.Contains(v.Guid));
        return new HashSet<int>(rows.Select(r => r.LedgerId));
    }

    public HashSet<string> VoucherGuidsOfYear(int partyId, int yearId)
    {
        return new HashSet<string>(Vch.Where(v => v.PartyId == partyId && v.YearId == yearId && !string.IsNullOrEmpty(v.Guid)).Select(v => v.Guid), StringComparer.OrdinalIgnoreCase);
    }

    public List<RunLine> LinesOfLedgers(int partyId, int yearId, ICollection<int> ledgerIds)
    {
        var set = new HashSet<int>(ledgerIds);
        return Vch.Where(v => v.PartyId == partyId && v.YearId == yearId && set.Contains(v.LedgerId))
                  .Select(v => { var d = Dates.ParseVchText(v.DateText); return new RunLine { VchId = v.Id, LedgerId = v.LedgerId, Date = d.HasValue ? d.Value : DateTime.MinValue, Dr = v.Dr, Cr = v.Cr }; }).ToList();
    }

    public void SaveRunning(List<RunLine> lines)
    {
        var m = lines.ToDictionary(l => l.VchId, l => Math.Round(l.Running, 2));
        foreach (var v in Vch) { decimal r; if (m.TryGetValue(v.Id, out r)) v.Running = r; }
    }

    public HashSet<int> LedgersNeedingRunning(int partyId, int yearId)
    {
        return new HashSet<int>(Vch.Where(v => v.PartyId == partyId && v.YearId == yearId && !v.Running.HasValue).Select(v => v.LedgerId));
    }

    public Dictionary<int, decimal> YearMovement(int partyId, int yearId)
    {
        return Vch.Where(v => v.PartyId == partyId && v.YearId == yearId).GroupBy(v => v.LedgerId).ToDictionary(g => g.Key, g => g.Sum(v => v.Dr + v.Cr));
    }

    public int VoucherLineCount(int partyId, int yearId) { return Vch.Count(v => v.PartyId == partyId && v.YearId == yearId); }

    /// <summary>1.7.15 bench: simulated time of one database round trip (a remote SQL Server) for the DailyStock calls; 0 = none</summary>
    public static int DbRoundTripMs;
    /// <summary>1.7.15 bench: DailyStock calls that went to the "database" (one transaction each)</summary>
    public int DailyRoundTrips;

    void RoundTrip() { DailyRoundTrips++; if (DbRoundTripMs > 0) System.Threading.Thread.Sleep(DbRoundTripMs); }

    public void SaveDailyStock(int partyId, int yearId, DateTime day, decimal value)
    {
        RoundTrip();
        SaveDay(partyId, yearId, day, value);
    }

    void SaveDay(int partyId, int yearId, DateTime day, decimal value)
    {
        Daily.RemoveAll(t => t.Item1 == partyId && t.Item2 == yearId && t.Item3 == day.Date);
        Daily.Add(Tuple.Create(partyId, yearId, day.Date, Math.Round(value, 3)));
    }

    public int DailyWrites;
    public int VoucherGuidCount(int partyId, int yearId) { return VoucherGuidsOfYear(partyId, yearId).Count; }

    public Dictionary<DateTime, decimal?> DailyStockOfYear(int partyId, int yearId)
    {
        RoundTrip();
        var o = new Dictionary<DateTime, decimal?>();
        foreach (var t in Daily.Where(t => t.Item1 == partyId && t.Item2 == yearId)) o[t.Item3] = o.ContainsKey(t.Item3) ? (decimal?)null : t.Item4;
        return o;
    }

    public void SaveDailyStockDays(int partyId, int yearId, IDictionary<DateTime, decimal> days)
    {
        DailyWrites++;
        RoundTrip();
        foreach (var kv in days) SaveDay(partyId, yearId, kv.Key, kv.Value);
    }

    public DateTime? LastDailyStock(int partyId, int yearId)
    {
        var l = Daily.Where(t => t.Item1 == partyId && t.Item2 == yearId).ToList();
        return l.Count == 0 ? (DateTime?)null : l.Max(t => t.Item3);
    }

    // ---------------------------------------------------------------- push

    public DataTable Header(string kind) { return PushData[kind].Tables["Header"]; }

    static bool Waiting(string kind, DataRow r, bool failedOnly)
    {
        // 1.7.16 (as SqlStore.Filter): waiting = no reason in sync_error; any reason (also "Retry requested" / "Corrected on") = failed
        bool err = r.Table.Columns.Contains("sync_error") && r["sync_error"] != DBNull.Value;
        if (kind == PushKind.Ledger)
            return Convert.ToBoolean(r["IsActive"]) && (failedOnly ? err : !err);
        if (r.Table.Columns.Contains("is_delete") && r["is_delete"] != DBNull.Value && Convert.ToBoolean(r["is_delete"])) return false;
        string st = Convert.ToString(r["status"]);
        return failedOnly ? (st == "Failed" || (st == "saved" && err)) : (st == "saved" && !err);
    }

    public DataSet LoadPush(string kind, int partyId, bool failedOnly)
    {
        var src = PushData[kind];
        var ds = new DataSet();
        var h = src.Tables["Header"].Clone();
        h.TableName = "Header";
        var ids = new HashSet<long>();
        foreach (DataRow r in src.Tables["Header"].Rows)
            if (Convert.ToInt32(r["iPartyId"]) == partyId && Waiting(kind, r, failedOnly)) { h.ImportRow(r); ids.Add(Convert.ToInt64(r["id"])); }
        ds.Tables.Add(h);
        foreach (var name in new[] { "Items", "Gst" })
        {
            var t = src.Tables.Contains(name) ? src.Tables[name].Clone() : new DataTable();
            t.TableName = name;
            if (src.Tables.Contains(name)) foreach (DataRow r in src.Tables[name].Rows) if (ids.Contains(Convert.ToInt64(r["transaction_id"]))) t.ImportRow(r);
            ds.Tables.Add(t);
        }
        return ds;
    }

    public Dictionary<string, int[]> PushCounts(int partyId)
    {
        var o = new Dictionary<string, int[]>();
        foreach (var k in PushData.Keys)
            o[k] = new[] { Header(k).Rows.Cast<DataRow>().Count(r => Waiting(k, r, false)), Header(k).Rows.Cast<DataRow>().Count(r => Waiting(k, r, true)) };
        return o;
    }

    public void SavePushResult(string kind, long id, PushOutcome o)
    { Writes++;
        var r = Header(kind).Rows.Cast<DataRow>().First(x => Convert.ToInt64(x["id"]) == id);
        bool ok = o.Status == "Synced";
        if (kind == PushKind.Ledger)
        {
            if (!Convert.ToBoolean(r["IsActive"])) return;
            if (ok) r["IsActive"] = false;
        }
        else
        {
            string st = Convert.ToString(r["status"]);
            if (st != "saved" && st != "Failed") return;
            r["status"] = ok ? "Synced" : "Failed";
            r["tally_vch_no"] = o.TallyVchNo == "" ? (object)DBNull.Value : o.TallyVchNo;
        }
        r["tally_guid"] = o.TallyGuid == "" ? (object)DBNull.Value : o.TallyGuid;
        r["tally_master_id"] = o.TallyMasterId > 0 ? (object)o.TallyMasterId : DBNull.Value;
        r["sync_error"] = ok || o.Error == "" ? (object)DBNull.Value : o.Error;
        r["pushed_on"] = DateTime.Now;
        r["push_attempts"] = (r["push_attempts"] == DBNull.Value ? 0 : Convert.ToInt32(r["push_attempts"])) + 1;
    }

    public void RecountUploads(string kind, int partyId) { }

    // ---------------------------------------------------------------- run log
    long run;
    // ---- 1.5.2: delete one financial year's pulled data (same rules as SqlStore, without SQL)
    public readonly List<string> ClearLog = new List<string>();
    public bool FailNextYearDelete;

    public YearDataCounts YearDataPreview(int partyId, int yearId, long ownRunId)
    {
        var rows = YearRows.Where(y => y.PartyId == partyId).ToList();
        if (!rows.Any(y => y.Id == yearId)) throw new InvalidOperationException("YearMaster row " + yearId + " does not belong to client " + partyId);
        YearDataCounts res = null;
        var others = new List<YearDataCounts>();
        foreach (var y in rows)
        {
            var c = new YearDataCounts
            {
                PartyId = partyId, YearId = y.Id, StrYear = y.StrYear, IsCurrent = y.IsCurrent, VchAlterId = y.VchAlterId,
                OpeningStock = y.OpeningStock, ClosingStock = y.ClosingStock,
                VchLines = Vch.Count(v => v.PartyId == partyId && v.YearId == y.Id),
                Vouchers = Vch.Where(v => v.PartyId == partyId && v.YearId == y.Id && !string.IsNullOrEmpty(v.Guid)).Select(v => v.Guid).Distinct().Count(),
                OpClRows = OpClRows.Count(o => o.Item1 == partyId && o.Item2 == y.Id),
                DailyStockRows = Daily.Count(d => d.Item1 == partyId && d.Item2 == y.Id),
            };
            if (y.Id == yearId) res = c; else others.Add(c);
        }
        res.OtherYears.AddRange(others);
        return res;
    }

    public YearDeleteResult DeleteYearData(YearDataCounts e, YearDeleteAudit who, string remarks)
    {
        var y = YearRows.FirstOrDefault(r => r.Id == e.YearId && r.PartyId == e.PartyId && r.StrYear == e.StrYear);
        if (y == null) throw new InvalidOperationException("The YearMaster row of this client and year was not found or changed. Nothing was deleted.");
        if (y.VchAlterId != e.VchAlterId) throw new InvalidOperationException("The voucher checkpoint of this year changed after the preview (a pull ran). Nothing was deleted; preview again.");
        int v = Vch.Count(r => r.PartyId == e.PartyId && r.YearId == e.YearId);
        int o = OpClRows.Count(r => r.Item1 == e.PartyId && r.Item2 == e.YearId);
        int d = Daily.Count(r => r.Item1 == e.PartyId && r.Item2 == e.YearId);
        if (v != e.VchLines || o != e.OpClRows || d != e.DailyStockRows) throw new InvalidOperationException("The number of rows of this year changed after the preview. Nothing was deleted; preview again.");
        if (FailNextYearDelete) { FailNextYearDelete = false; throw new InvalidOperationException("simulated failure: rolled back"); }
        Writes++;
        Daily.RemoveAll(r => r.Item1 == e.PartyId && r.Item2 == e.YearId);
        OpClRows.RemoveAll(r => r.Item1 == e.PartyId && r.Item2 == e.YearId);
        Vch.RemoveAll(r => r.PartyId == e.PartyId && r.YearId == e.YearId);
        long old = y.VchAlterId;
        y.VchAlterId = 0;
        ClearLog.Add("OK " + e.PartyId + "/" + e.YearId + " " + remarks);
        return new YearDeleteResult { VchLines = v, OpClRows = o, DailyStockRows = d, OldVchAlterId = old, LogId = ClearLog.Count };
    }

    public ClientDataCounts ClientDataPreview(int partyId, long ownRunId)
    {
        var res = new ClientDataCounts { PartyId = partyId, ClientName = Users.Where(u => u.Id == partyId).Select(u => u.Name).FirstOrDefault() ?? "" };
        foreach (var y in YearRows.Where(r => r.PartyId == partyId).OrderBy(r => r.StrYear))
            res.Years.Add(new YearDataCounts
            {
                PartyId = partyId, YearId = y.Id, StrYear = y.StrYear, VchAlterId = y.VchAlterId,
                VchLines = Vch.Count(v => v.PartyId == partyId && v.YearId == y.Id),
                OpClRows = OpClRows.Count(o => o.Item1 == partyId && o.Item2 == y.Id),
                DailyStockRows = Daily.Count(d => d.Item1 == partyId && d.Item2 == y.Id),
            });
        res.VchLines = Vch.Count(v => v.PartyId == partyId);
        res.OpClRows = OpClRows.Count(o => o.Item1 == partyId);
        res.DailyStockRows = Daily.Count(d => d.Item1 == partyId);
        res.YearsChecksum = YearsChecksum(partyId);
        return res;
    }

    int YearsChecksum(int partyId)
    {
        int h = 17;
        foreach (var y in YearRows.Where(r => r.PartyId == partyId).OrderBy(r => r.Id)) h = unchecked(h * 31 + y.Id * 7 + (int)y.VchAlterId);
        return h;
    }

    public YearDeleteResult DeleteClientData(ClientDataCounts e, YearDeleteAudit who, string remarks)
    {
        var years = YearRows.Where(r => r.PartyId == e.PartyId).ToList();
        if (years.Count != e.Years.Count || YearsChecksum(e.PartyId) != e.YearsChecksum) throw new InvalidOperationException("The financial years of this client or their checkpoints changed after the preview. Nothing was deleted; preview again.");
        int v = Vch.Count(r => r.PartyId == e.PartyId), o = OpClRows.Count(r => r.Item1 == e.PartyId), d = Daily.Count(r => r.Item1 == e.PartyId);
        if (v != e.VchLines || o != e.OpClRows || d != e.DailyStockRows) throw new InvalidOperationException("The number of rows of this client changed after the preview. Nothing was deleted; preview again.");
        if (FailNextYearDelete) { FailNextYearDelete = false; throw new InvalidOperationException("simulated failure: rolled back"); }
        Writes++;
        Daily.RemoveAll(r => r.Item1 == e.PartyId);
        OpClRows.RemoveAll(r => r.Item1 == e.PartyId);
        Vch.RemoveAll(r => r.PartyId == e.PartyId);
        foreach (var y in years) y.VchAlterId = 0;
        ClearLog.Add("OK FULL " + e.PartyId + " " + remarks);
        return new YearDeleteResult { VchLines = v, OpClRows = o, DailyStockRows = d, YearsReset = years.Count, LogId = ClearLog.Count };
    }

    /// <summary>set to simulate a database without a usable ClearDataLog</summary>
    public string AuditProblem;
    public string ClearLogProblem() { return AuditProblem; }

    public void LogYearDeleteAttempt(int partyId, int yearId, YearDeleteAudit who, string remarks)
    {
        if (AuditProblem != null) throw new InvalidOperationException("Invalid object name 'ClearDataLog'.");
        ClearLog.Add("ATTEMPT " + partyId + "/" + yearId + " " + remarks);
    }

    public long StartRun(int partyId, string action, string detail, long userId, string userEmail) { RunLog.Add(new[] { "run", action, detail, userEmail }); return ++run; }
    public void EndRun(long runId, string status, string summary) { RunLog.Add(new[] { "end", status, summary }); }
    public void AddRunItem(long runId, string kind, string key, string status, string message) { RunLog.Add(new[] { kind, key, status, message }); }
    public DataTable RunHistory(int partyId, int top) { return new DataTable(); }
    public DataTable RunItems(long runId) { return new DataTable(); }
    /// <summary>1.7.17 tests: the failed entries (any sync_error, not Synced), with the columns SqlStore.FailedPush returns.</summary>
    public DataTable FailedPush(int partyId)
    {
        var t = new DataTable();
        t.Columns.Add("kind"); t.Columns.Add("id", typeof(long)); t.Columns.Add("number"); t.Columns.Add("entry_date", typeof(DateTime));
        t.Columns.Add("party"); t.Columns.Add("amount", typeof(decimal)); t.Columns.Add("attempts"); t.Columns.Add("pushed_on", typeof(DateTime)); t.Columns.Add("reason");
        foreach (var k in PushKind.All)
        {
            DataSet ds;
            if (!PushData.TryGetValue(k, out ds) || !ds.Tables["Header"].Columns.Contains("sync_error")) continue;
            foreach (DataRow r in ds.Tables["Header"].Rows)
            {
                string err = r["sync_error"] == DBNull.Value ? "" : Convert.ToString(r["sync_error"]);
                string st = r.Table.Columns.Contains("status") && r["status"] != DBNull.Value ? Convert.ToString(r["status"]) : "";
                if (err == "" || st == "Synced") continue;
                t.Rows.Add(k, Convert.ToInt64(r["id"]), "", DBNull.Value, "", DBNull.Value, "", DBNull.Value, err);
            }
        }
        return t;
    }
}
