using System;
using System.Collections.Generic;
using System.Globalization;

namespace BalantroConnector.Store
{
    /// <summary>The Balantro client (users row) whose guid is the Tally company GUID.</summary>
    public sealed class PartyInfo
    {
        public int Id;
        public string Name = "";
        public string Guid = "";
        public long GroupAlterId, LedgerAlterId, StockAlterId;
        /// <summary>users.isStockManagement = 1: opening/closing stock is entered by hand in YearMaster and never overwritten.</summary>
        public bool StockManagement;
        public override string ToString() { return Name + " (id " + Id + ")"; }
    }

    /// <summary>One YearMaster row. strYear is "2025-2026" = 1 Apr 2025 to 31 Mar 2026.</summary>
    public sealed class YearInfo
    {
        public int Id;
        public int PartyId;
        public string StrYear = "";
        public bool IsCurrent;
        /// <summary>YearMaster.iVchAlterID: vouchers of this year are synced up to this Tally AlterID.</summary>
        public long VchAlterId;
        public decimal? OpeningStock, ClosingStock;

        public int StartYear
        {
            get
            {
                int y;
                var p = (StrYear ?? "").Split('-');
                if (p.Length >= 1 && int.TryParse(p[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out y)) return y;
                throw new FormatException("YearMaster.strYear '" + StrYear + "' is not like 2025-2026.");
            }
        }
        public DateTime From { get { return new DateTime(StartYear, 4, 1); } }
        public DateTime To { get { return new DateTime(StartYear + 1, 3, 31); } }

        public static string Name(int startYear) { return startYear + "-" + (startYear + 1); }
        public static int StartOf(DateTime d) { return d.Month >= 4 ? d.Year : d.Year - 1; }
        public override string ToString() { return StrYear; }
    }

    public sealed class GroupRec
    {
        public int Id;
        public string Name = "", Guid = "";
        public int ParentId;
        public bool IsRevenue, IsReserved;
    }

    /// <summary>A LedgerMaster row. The CGST/SGST/IGST mapping columns belong to the website and are never written.</summary>
    public sealed class LedgerRec
    {
        public int Id;
        public string Name = "", Guid = "", Parents = "", OpBl = "0", ClBl = "0";
        public string GstNo = "", Address = "", Pincode = "", State = "", RegType = "";
        public int PrimaryId, SubId, SubToSubId;
    }

    public sealed class StockRec
    {
        public int Id;
        public string Name = "", Parent = "", BaseUnits = "", ClosingQty = "", ClosingValue = "", Guid = "";
    }

    public sealed class OpClRec
    {
        public int LedgerId;
        public decimal Opening, Closing;
    }

    /// <summary>A VchHistory row (one ledger line of one voucher). Debit is negative in DRAmount, credit positive in CRAmount.</summary>
    public sealed class VchLineRec
    {
        public long Id;
        public int LedgerId;
        public string Account = "", VchType = "", VchNo = "", DateText = "", Guid = "";
        public decimal Dr, Cr, Running;
        public long AlterId;
        public DateTime Date;
    }

    /// <summary>What the running-balance step reads and writes.</summary>
    public sealed class RunLine
    {
        public long VchId;
        public int LedgerId;
        public DateTime Date;
        public decimal Dr, Cr, Running;
    }

    public sealed class PushOutcome
    {
        public string Status = "";      // Synced or Failed
        public string TallyGuid = "";
        public long TallyMasterId;
        public string TallyVchNo = "";
        public string Error = "";
    }

    /// <summary>Kinds of portal entries the connector pushes. The value is used in logs and in PushIDs.</summary>
    public static class PushKind
    {
        public const string Ledger = "LED", Sales = "SAL", Purchase = "PUR", CreditNote = "CN", DebitNote = "DN", Journal = "JV", Bank = "BNK";
        public static readonly string[] All = { Ledger, Sales, Purchase, CreditNote, DebitNote, Journal, Bank };

        public static string Title(string k)
        {
            switch (k)
            {
                case Ledger: return "Ledgers";
                case Sales: return "Sales";
                case Purchase: return "Purchase";
                case CreditNote: return "Credit Notes";
                case DebitNote: return "Debit Notes";
                case Journal: return "Journal (JV)";
                case Bank: return "Bank (Payment / Receipt / Contra)";
            }
            return k;
        }
    }

    public static class Dates
    {
        static readonly CultureInfo En = CultureInfo.InvariantCulture;
        /// <summary>The date text VchHistory uses ("1-Apr-25", the same as PHP date('j-M-y')).</summary>
        public static string VchText(DateTime d) { return d.ToString("d-MMM-yy", En); }

        public static DateTime? ParseVchText(string s)
        {
            DateTime d;
            if (string.IsNullOrEmpty(s)) return null;
            var formats = new[] { "d-MMM-yy", "dd-MMM-yy", "d-MMM-yyyy", "dd-MMM-yyyy", "yyyy-MM-dd", "dd-MM-yyyy" };
            if (DateTime.TryParseExact(s.Trim(), formats, En, DateTimeStyles.None, out d)) return d;
            return null;
        }
    }

    /// <summary>The logged-in user as the database sees it (checked before every pull and push).</summary>
    /// <summary>
    /// 1.5.2: what "Delete Financial Year Data" would delete for one client and year (read only), plus the counts that
    /// stay, the other years (never touched) and the reasons the deletion cannot run (Blocking).
    /// </summary>
    public sealed class YearDataCounts
    {
        public int PartyId, YearId;
        public string StrYear = "";
        public long VchAlterId;
        public bool IsCurrent;
        public decimal? OpeningStock, ClosingStock;
        /// <summary>deleted: VchHistory lines, distinct voucher GUIDs among them, LedgerOpClBalance rows, DailyStock rows</summary>
        public int VchLines, Vouchers, OpClRows, DailyStockRows;
        /// <summary>not deleted (shown only); null = the table does not exist</summary>
        public int? BalanceSheetRows, PandLRows, ClosingStockRows;
        public readonly List<YearDataCounts> OtherYears = new List<YearDataCounts>();
        /// <summary>non-empty = the deletion is refused (unexpected foreign keys or triggers, no audit table, a run in progress ...)</summary>
        public readonly List<string> Blocking = new List<string>();
        public DateTime TakenAt = DateTime.Now;
    }

    /// <summary>1.5.2: who asks for a deletion (written to ClearDataLog and the run log).</summary>
    public sealed class YearDeleteAudit
    {
        public long UserId;
        public string Email = "", UserType = "", Machine = "", WindowsUser = "", IpAddress = "";
    }

    /// <summary>
    /// 1.5.2: what "Full Data Delete" would delete for one client across ALL its years (read only): per-year counts,
    /// rows of the client not linked to one of its YearMaster rows, the tables that stay (with counts) and the blockers.
    /// </summary>
    public sealed class ClientDataCounts
    {
        public int PartyId;
        public string ClientName = "";
        public readonly List<YearDataCounts> Years = new List<YearDataCounts>();
        /// <summary>totals deleted (all years, and rows whose iYearId is not one of the client's years)</summary>
        public int VchLines, Vouchers, OpClRows, DailyStockRows;
        public int OrphanVchLines, OrphanOpClRows, OrphanDailyStockRows;
        /// <summary>fingerprint of (iYearId, iVchAlterID) of all the client's YearMaster rows at the preview</summary>
        public int YearsChecksum;
        /// <summary>tables that are NOT deleted, with the client's row count (-1 = table or iPartyId column missing)</summary>
        public readonly Dictionary<string, int> Kept = new Dictionary<string, int>();
        public readonly List<string> Blocking = new List<string>();
        public DateTime TakenAt = DateTime.Now;
    }

    /// <summary>1.5.2: what a committed deletion did.</summary>
    public sealed class YearDeleteResult
    {
        public int VchLines, OpClRows, DailyStockRows;
        /// <summary>Full Data Delete: YearMaster checkpoints reset to 0</summary>
        public int YearsReset;
        public long OldVchAlterId;
        public long LogId;
    }

    public sealed class OperatorInfo
    {
        public bool Exists, IsActive, AssignedToParty;
        public string Type = "";
        public int Role;
    }

    public sealed class SchemaProblem
    {
        public string Table = "", Column = "", Message = "";
        /// <summary>true = pull or push cannot run at all; false = only that feature is off</summary>
        public bool Blocking;
        public override string ToString() { return Message; }
    }
}
