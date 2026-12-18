using System;
using System.Collections.Generic;
using System.Data;
using System.Threading;

namespace TallySync
{
    public sealed partial class TallySyncService
    {
        /// <summary>
        /// Finds rows you hold that no longer exist in Tally (deleted there).
        ///
        /// known: the GUIDs you have in SQL. Required column GUID; optional ObjectType ("Voucher" or a master
        /// type such as "Ledger"), Name, VoucherTypeName, Date (they are copied into the answer).
        /// Rows without ObjectType are treated as vouchers.
        ///
        /// Returns a DeletedItems table: delete these GUIDs (and, for vouchers, their child rows) in SQL.
        /// </summary>
        public DataTable CheckDeleted(string company, DataTable known, CancellationToken ct)
        {
            var co = Tally.Company(ct, company);
            var outT = TallySchema.NewTable(TallySchema.DeletedItems);
            if (known == null || known.Rows.Count == 0) return outT;
            if (!known.Columns.Contains("GUID")) throw new TallySyncException("The known-items table needs a GUID column.");
            bool hasType = known.Columns.Contains("ObjectType");

            // which kinds do we have to check?
            bool needVouchers = false;
            var masterTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (DataRow r in known.Rows)
            {
                string ot = hasType ? Util.Str(r, "ObjectType") : "";
                if (ot == "" || Util.EqualFold(ot, "Voucher")) needVouchers = true;
                else masterTypes.Add(ot);
                if (known.Columns.Contains("CompanyGUID"))
                {
                    string cg = Util.Str(r, "CompanyGUID");
                    if (cg != "" && !Util.EqualFold(cg, co.GUID))
                        throw new TallySyncException("The known-items list contains rows of another company (" + cg + "). Pass only rows of \"" + co.Name + "\".");
                }
            }

            var inTally = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            DateTime from = AllFrom(co), to = AllTo();
            if (needVouchers)
            {
                long top = co.AltVchId;
                if (top > 0)
                {
                    const long w = 50000;
                    for (long a = 0; a < top; a += w)
                    {
                        long b = Math.Min(a + w, top);
                        Step("Reading the voucher list from Tally", a, top);
                        Tally.Stream(ct, TallyClient.CollectionRequest(company, "Voucher", VoucherIDFetch, "$AlterID > " + a + " AND $AlterID <= " + b, from, to), n =>
                        {
                            var g = n.Val("GUID");
                            if (g != "") inTally.Add(g);
                        });
                    }
                    // anything changed while we were reading (AlterID above top) also exists
                    Tally.Stream(ct, TallyClient.CollectionRequest(company, "Voucher", VoucherIDFetch, "$AlterID > " + top + " AND $AlterID <= " + (top + 1000000000L), from, to), n =>
                    {
                        var g = n.Val("GUID");
                        if (g != "") inTally.Add(g);
                    });
                }
                else
                {
                    for (var y = from; y <= to; y = y.AddYears(1))
                    {
                        Step("Reading the voucher list from Tally " + y.Year, 0, 0);
                        Tally.Stream(ct, TallyClient.CollectionRequest(company, "Voucher", VoucherIDFetch, "", y, y.AddYears(1).AddDays(-1)), n =>
                        {
                            var g = n.Val("GUID");
                            if (g != "") inTally.Add(g);
                        });
                    }
                }
            }
            foreach (var mt in masterTypes)
            {
                if (Array.IndexOf(TallySchema.MasterTables, mt) < 0 && !Util.EqualFold(mt, "Voucher"))
                    throw new TallySyncException("Unknown ObjectType \"" + mt + "\" in the known-items list.");
                Step("Reading the " + mt + " list from Tally", 0, 0);
                string typeName = mt;
                foreach (var x in TallySchema.MasterTables) if (Util.EqualFold(x, mt)) typeName = x;
                Tally.Stream(ct, TallyClient.CollectionRequest(company, typeName, "Name, GUID, MasterID", "", from, to), n =>
                {
                    var g = n.Val("GUID");
                    if (g != "") inTally.Add(g);
                });
            }

            foreach (DataRow r in known.Rows)
            {
                string g = Util.Str(r, "GUID");
                if (g == "" || inTally.Contains(g)) continue;
                string ot = hasType ? Util.Str(r, "ObjectType") : "";
                outT.Rows.Add(co.GUID, ot == "" ? "Voucher" : ot, g, Util.Str(r, "Name"), Util.Str(r, "VoucherTypeName"), Util.DbDate(Util.Date(r, "Date")));
            }
            Info("Deleted check: " + outT.Rows.Count + " of " + known.Rows.Count + " known items are no longer in Tally");
            return outT;
        }

        /// <summary>A known-items table (the input of CheckDeleted) built from fetched data: vouchers and masters.</summary>
        public static DataTable KnownItemsFrom(DataSet pulled)
        {
            var t = TallySchema.NewTable(TallySchema.DeletedItems);
            t.TableName = "KnownItems";
            if (pulled.Tables.Contains(TallySchema.Voucher))
                foreach (DataRow r in pulled.Tables[TallySchema.Voucher].Rows)
                    t.Rows.Add(r["CompanyGUID"], "Voucher", r["GUID"], r["VoucherNumber"], r["VoucherTypeName"], r["Date"]);
            foreach (var mt in TallySchema.MasterTables)
                if (pulled.Tables.Contains(mt))
                    foreach (DataRow r in pulled.Tables[mt].Rows)
                        t.Rows.Add(r["CompanyGUID"], mt, r["GUID"], r["Name"], DBNull.Value, DBNull.Value);
            return t;
        }
    }
}
