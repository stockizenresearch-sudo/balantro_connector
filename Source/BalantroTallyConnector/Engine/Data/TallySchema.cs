using System;
using System.Collections.Generic;
using System.Data;

namespace TallySync
{
    /// <summary>
    /// The DataSet layout for pulled and pushed data. Pull and push use the same table and column names;
    /// push tables add PushID (links a header to its rows) and the result columns.
    ///
    /// Conventions
    ///   Amount columns keep Tally's sign: debit is negative, credit positive (the same as Tally's XML).
    ///   Dates are DateTime (time part 0), Yes/No fields are bool, quantities and rates are decimal with their unit in a separate column.
    ///   RowState is "New" (created in Tally since the last fetch) or "Changed" (fetched before, then edited in Tally):
    ///   for Changed rows delete the old rows with that GUID (header and child tables) and insert the new ones.
    /// </summary>
    public static class TallySchema
    {
        // table names
        public const string Group = "Group", Ledger = "Ledger", VoucherType = "VoucherType", CostCategory = "CostCategory",
            CostCentre = "CostCentre", Currency = "Currency", Unit = "Unit", StockGroup = "StockGroup", StockCategory = "StockCategory",
            Godown = "Godown", StockItem = "StockItem";

        public const string Voucher = "Voucher", VoucherLedger = "VoucherLedger", VoucherBill = "VoucherBill",
            VoucherCostCentre = "VoucherCostCentre", VoucherBank = "VoucherBank", VoucherInventory = "VoucherInventory",
            VoucherBatch = "VoucherBatch", VoucherInvAccounting = "VoucherInvAccounting";

        public const string Company = "Company", TrialBalance = "TrialBalance", Outstanding = "Outstanding",
            DeletedItems = "DeletedItems", SyncInfo = "SyncInfo";

        /// <summary>The 11 master types, in the order they are fetched (the table name is Tally's object type).</summary>
        public static readonly string[] MasterTables = { Group, Ledger, VoucherType, CostCategory, CostCentre, Currency, Unit, StockGroup, StockCategory, Godown, StockItem };

        public static readonly string[] VoucherTables = { Voucher, VoucherLedger, VoucherBill, VoucherCostCentre, VoucherBank, VoucherInventory, VoucherBatch, VoucherInvAccounting };

        public static readonly string[] OtherTables = { Company, TrialBalance, Outstanding };

        // push result values
        public const string StatusPending = "Pending", StatusDone = "Done", StatusFailed = "Failed", StatusDuplicate = "Duplicate";

        // column lists: Name:type  (s string, i int, l long, d decimal, t date, b bool)
        const string MasterKey = "CompanyGUID:s GUID:s MasterID:l AlterID:l RowState:s Name:s";
        const string ChildKey = "CompanyGUID:s VoucherGUID:s";

        static readonly Dictionary<string, string> Columns = new Dictionary<string, string>
        {
            { Group, MasterKey + " Parent:s PrimaryGroup:s ReservedName:s IsRevenue:b IsDeemedPositive:b AffectsGrossProfit:b IsSubLedger:b" },
            { Ledger, MasterKey + " Alias:s Parent:s PrimaryGroup:s MailingName:s Address:s State:s Country:s Pincode:s Email:s Phone:s Mobile:s PAN:s " +
                      "GSTRegistrationType:s GSTIN:s IsBillWiseOn:b IsCostCentresOn:b CreditPeriod:s OpeningBalance:d ClosingBalance:d BankName:s BankAccountNo:s IFSC:s" },
            { VoucherType, MasterKey + " Parent:s BaseType:s Abbr:s NumberingMethod:s IsActive:b" },
            { CostCategory, MasterKey + " AllocateRevenue:b AllocateNonRevenue:b" },
            { CostCentre, MasterKey + " Parent:s Category:s" },
            { Currency, MasterKey + " FormalName:s DecimalPlaces:i" },
            { Unit, MasterKey + " FormalName:s IsSimpleUnit:b BaseUnits:s AdditionalUnits:s Conversion:d DecimalPlaces:i" },
            { StockGroup, MasterKey + " Parent:s BaseUnits:s" },
            { StockCategory, MasterKey + " Parent:s" },
            { Godown, MasterKey + " Parent:s Address:s" },
            { StockItem, MasterKey + " Alias:s Parent:s Category:s BaseUnits:s HSN:s GSTRate:d Taxability:s OpeningQty:d OpeningRate:d OpeningValue:d ClosingQty:d ClosingValue:d" },

            { Voucher, "CompanyGUID:s GUID:s MasterID:l AlterID:l RowState:s Date:t EffectiveDate:t VoucherTypeName:s BaseVoucherType:s VoucherNumber:s " +
                       "Reference:s ReferenceDate:t Narration:s PartyLedgerName:s PartyGSTIN:s PlaceOfSupply:s IsCancelled:b IsOptional:b IsInvoice:b PersistedView:s Amount:d IsPostDated:b" },   // 1.7.13: IsPostDated (last: no positional Add uses it)
            { VoucherLedger, ChildKey + " LedgerLine:i LedgerName:s Amount:d IsDeemedPositive:b IsPartyLedger:b" },
            { VoucherBill, ChildKey + " LedgerLine:i BillLine:i Name:s BillType:s Amount:d" },
            { VoucherCostCentre, ChildKey + " LedgerLine:i CostLine:i Category:s Name:s Amount:d" },
            { VoucherBank, ChildKey + " LedgerLine:i BankLine:i InstrumentNumber:s InstrumentDate:t TransactionType:s" },
            { VoucherInventory, ChildKey + " ItemLine:i StockItemName:s ActualQty:d BilledQty:d Unit:s Rate:d RateUnit:s Discount:d Amount:d IsDeemedPositive:b" },
            { VoucherBatch, ChildKey + " ItemLine:i BatchLine:i GodownName:s BatchName:s ActualQty:d Amount:d" },
            { VoucherInvAccounting, ChildKey + " ItemLine:i AccLine:i LedgerName:s Amount:d" },

            { Company, "CompanyGUID:s Name:s BooksFrom:t StartingFrom:t State:s Country:s Pincode:s Address:s Email:s Phone:s PAN:s GSTIN:s AltMstId:l AltVchId:l FetchedOn:t" },
            { TrialBalance, "CompanyGUID:s FromDate:t ToDate:t LedgerName:s Parent:s PrimaryGroup:s OpeningBalance:d ClosingBalance:d ClosingDr:d ClosingCr:d" },
            { Outstanding, "CompanyGUID:s AsOnDate:t Kind:s PartyName:s BillRef:s BillDate:t DueDate:t Amount:d DrCr:s OverdueDays:i" },
            { DeletedItems, "CompanyGUID:s ObjectType:s GUID:s Name:s VoucherTypeName:s Date:t" },
            { SyncInfo, "CompanyGUID:s CompanyName:s Kind:s FromAlterID:l ToAlterID:l MaxMasterID:l Rows:i FetchedOn:t" },
        };

        const string PushResult = "Status:s TallyMasterID:l TallyGUID:s ErrorMessage:s PushedOn:t";

        static Type TypeOf(char c)
        {
            switch (c)
            {
                case 'i': return typeof(int);
                case 'l': return typeof(long);
                case 'd': return typeof(decimal);
                case 't': return typeof(DateTime);
                case 'b': return typeof(bool);
                default: return typeof(string);
            }
        }

        static void AddColumns(DataTable t, string spec)
        {
            foreach (var part in spec.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var bits = part.Split(':');
                if (t.Columns.Contains(bits[0])) continue;
                t.Columns.Add(bits[0], TypeOf(bits[1][0]));
            }
        }

        /// <summary>An empty pull table.</summary>
        public static DataTable NewTable(string name)
        {
            string spec;
            if (!Columns.TryGetValue(name, out spec)) throw new ArgumentException("unknown table " + name);
            var t = new DataTable(name);
            AddColumns(t, spec);
            if (t.Columns.Contains("GUID") && name != DeletedItems) t.PrimaryKey = new[] { t.Columns["GUID"] };
            return t;
        }

        /// <summary>An empty pull DataSet with the given tables.</summary>
        public static DataSet NewPullDataSet(params string[] tables)
        {
            var ds = new DataSet("TallyPull");
            foreach (var n in tables) ds.Tables.Add(NewTable(n));
            return ds;
        }

        /// <summary>
        /// An empty push DataSet: Ledger and the 8 voucher tables with PushID and the result columns
        /// (Status, TallyMasterID, TallyGUID, ErrorMessage, PushedOn; Voucher also TallyVoucherNumber).
        /// Child tables link to the Voucher row through PushID.
        /// </summary>
        public static DataSet NewPushDataSet()
        {
            var ds = new DataSet("TallyPush");
            var names = new List<string> { Ledger };
            names.AddRange(VoucherTables);
            foreach (var n in names)
            {
                var t = new DataTable(n);
                t.Columns.Add("PushID", typeof(string));
                AddColumns(t, Columns[n]);
                if (n == Ledger) AddColumns(t, PushResult);
                if (n == Voucher) AddColumns(t, PushResult + " TallyVoucherNumber:s");
                ds.Tables.Add(t);
            }
            return ds;
        }

        /// <summary>Adds missing push result columns to tables the caller filled from SQL.</summary>
        public static void EnsurePushColumns(DataSet ds)
        {
            // 1.7.0: OutcomeCode / MatchMethod say exactly what happened (written to dbo.TallyPushAttempt by the connector)
            if (ds.Tables.Contains(Ledger)) AddColumns(ds.Tables[Ledger], PushResult + " OutcomeCode:s MatchMethod:s");
            if (ds.Tables.Contains(Voucher)) AddColumns(ds.Tables[Voucher], PushResult + " TallyVoucherNumber:s OutcomeCode:s MatchMethod:s");
        }

        /// <summary>Copies all rows of src into dst (same table names). Rows with an existing GUID replace the old row.</summary>
        public static void Merge(DataSet dst, DataSet src)
        {
            foreach (DataTable t in src.Tables)
            {
                if (!dst.Tables.Contains(t.TableName)) dst.Tables.Add(t.Clone());
                var d = dst.Tables[t.TableName];
                d.BeginLoadData();
                foreach (DataRow r in t.Rows) d.LoadDataRow(r.ItemArray, LoadOption.OverwriteChanges);
                d.EndLoadData();
            }
        }

        public static object Db(string s) { return string.IsNullOrEmpty(s) ? (object)DBNull.Value : s; }

        /// <summary>
        /// CREATE TABLE statements for MS SQL Server matching the DataSet, a starting point for your tables
        /// (pull tables named prefix + table, for example Tally_Voucher; push tables pushPrefix + table, for example Push_Voucher).
        /// </summary>
        public static string SqlCreateScript(string prefix, string pushPrefix)
        {
            var b = new System.Text.StringBuilder();
            b.AppendLine("-- Tally Sync tables. Amounts keep Tally's sign: debit negative, credit positive.");
            var pull = new List<string>(MasterTables);
            pull.AddRange(VoucherTables);
            pull.AddRange(new[] { Company, TrialBalance, Outstanding, DeletedItems, SyncInfo });
            foreach (var n in pull) AppendCreate(b, prefix + n, NewTable(n), false);
            foreach (DataTable t in NewPushDataSet().Tables) AppendCreate(b, pushPrefix + t.TableName, t, true);
            return b.ToString();
        }

        static void AppendCreate(System.Text.StringBuilder b, string name, DataTable t, bool push)
        {
            b.AppendLine();
            b.AppendLine("CREATE TABLE [dbo].[" + name + "] (");
            if (push) b.AppendLine("    [RowID] BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,");
            var cols = new List<string>();
            foreach (DataColumn c in t.Columns)
            {
                string sql;
                if (c.DataType == typeof(int)) sql = "INT";
                else if (c.DataType == typeof(long)) sql = "BIGINT";
                else if (c.DataType == typeof(decimal)) sql = "DECIMAL(19,4)";
                else if (c.DataType == typeof(bool)) sql = "BIT";
                else if (c.DataType == typeof(DateTime)) sql = c.ColumnName.EndsWith("On", StringComparison.Ordinal) ? "DATETIME" : "DATE";
                else if (c.ColumnName == "Narration" || c.ColumnName == "Address" || c.ColumnName == "Alias" || c.ColumnName == "ErrorMessage") sql = "NVARCHAR(MAX)";
                else if (c.ColumnName.EndsWith("GUID", StringComparison.Ordinal)) sql = "NVARCHAR(100)";
                else sql = "NVARCHAR(400)";
                bool key = c.ColumnName == "CompanyGUID" || (!push && (c.ColumnName == "GUID" || c.ColumnName == "VoucherGUID")) || c.ColumnName == "PushID";
                cols.Add("    [" + c.ColumnName + "] " + sql + (key ? " NOT NULL" : " NULL"));
            }
            b.AppendLine(string.Join(",\r\n", cols));
            b.AppendLine(");");
            if (t.Columns.Contains("VoucherGUID") && !push) b.AppendLine("CREATE INDEX [IX_" + name + "_Voucher] ON [dbo].[" + name + "] ([CompanyGUID], [VoucherGUID]);");
            else if (t.Columns.Contains("GUID") && !push) b.AppendLine("CREATE INDEX [IX_" + name + "_GUID] ON [dbo].[" + name + "] ([CompanyGUID], [GUID]);");
            if (push) b.AppendLine("CREATE INDEX [IX_" + name + "_Push] ON [dbo].[" + name + "] ([CompanyGUID], [PushID]);");
        }
    }
}
