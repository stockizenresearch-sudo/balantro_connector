using System;
using System.Collections.Generic;
using System.Data;
using System.Threading;

namespace TallySync
{
    public sealed partial class TallySyncService
    {
        /// <summary>
        /// Company details, Trial Balance (ledger opening and closing for the period) and outstanding bills
        /// (Bills Receivable and Bills Payable as on toDate). These are full snapshots, not incremental:
        /// replace the previous snapshot of the same company and period in SQL.
        /// </summary>
        public FetchResult FetchOtherInfo(string company, DateTime fromDate, DateTime toDate, CancellationToken ct)
        {
            var co = Tally.Company(ct, company);
            var res = new FetchResult { Company = co, Data = TallySchema.NewPullDataSet(TallySchema.OtherTables) };

            Step("Fetching company details", 0, 3);
            CompanyDetails(ct, co, res);

            Step("Fetching trial balance", 1, 3);
            try { TrialBalanceRows(ct, co, fromDate, toDate, res); }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested || ex is TallyOfflineException) throw;
                res.Warnings.Add("Trial balance: " + ex.Message);
            }

            Step("Fetching outstanding bills", 2, 3);
            foreach (var kind in new[] { "Receivable", "Payable" })
            {
                try { OutstandingRows(ct, co, kind, toDate, res); }
                catch (Exception ex)
                {
                    if (ct.IsCancellationRequested || ex is TallyOfflineException) throw;
                    res.Warnings.Add("Bills " + kind + ": " + ex.Message);
                }
            }
            Step("Other information fetched", 3, 3);
            foreach (DataTable t in res.Data.Tables) Info(t.TableName + ": " + t.Rows.Count + " rows");
            res.NewRows = res.Data.Tables[TallySchema.TrialBalance].Rows.Count + res.Data.Tables[TallySchema.Outstanding].Rows.Count;
            return res;
        }

        void CompanyDetails(CancellationToken ct, TallyCompany co, FetchResult res)
        {
            var t = res.Data.Tables[TallySchema.Company];
            var r = t.NewRow();
            r["CompanyGUID"] = co.GUID;
            r["Name"] = co.Name;
            r["BooksFrom"] = Util.DbDate(co.BooksFrom);
            r["StartingFrom"] = Util.DbDate(co.StartingFrom);
            r["AltMstId"] = co.AltMstId;
            r["AltVchId"] = co.AltVchId;
            r["FetchedOn"] = DateTime.Now;
            try
            {
                Tally.Stream(ct, TallyClient.CollectionRequest(co.Name, "Company",
                    "Name, StateName, CountryName, PinCode, Address, Email, PhoneNumber, IncomeTaxNumber, GSTRegistrationNumber",
                    "$Name = " + Util.TdlQuote(co.Name), null, null), n =>
                {
                    if (!Util.EqualFold(TallyClient.ObjName(n), co.Name)) return;
                    r["State"] = n.Val("STATENAME");
                    r["Country"] = n.Val("COUNTRYNAME");
                    r["Pincode"] = n.Val("PINCODE");
                    r["Address"] = ListText(n, "ADDRESS");
                    r["Email"] = n.Val("EMAIL");
                    r["Phone"] = n.Val("PHONENUMBER");
                    r["PAN"] = n.Val("INCOMETAXNUMBER");
                    r["GSTIN"] = n.Val("GSTREGISTRATIONNUMBER");
                });
            }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested || ex is TallyOfflineException) throw;
                res.Warnings.Add("Company address details: " + ex.Message);
            }
            // TallyPrime 3+: the GSTIN lives in the GST registration (Tax Unit) master
            if (Util.Str(r, "GSTIN") == "")
            {
                try
                {
                    Tally.Stream(ct, TallyClient.CollectionRequest(co.Name, "TaxUnit", "Name, GSTRegNumber, StateName", "", null, null), n =>
                    {
                        string g = Util.FirstNonEmpty(n.Val("GSTREGNUMBER"), n.Val("GSTIN"));
                        if (g != "" && Util.Str(r, "GSTIN") == "")
                        {
                            r["GSTIN"] = g.ToUpperInvariant();
                            if (Util.Str(r, "State") == "") r["State"] = Util.FirstNonEmpty(n.Val("STATENAME"), GstStates.FromGSTIN(g));
                        }
                    });
                }
                catch (Exception ex)
                {
                    if (ct.IsCancellationRequested || ex is TallyOfflineException) throw;
                }
            }
            t.Rows.Add(r);
        }

        void TrialBalanceRows(CancellationToken ct, TallyCompany co, DateTime from, DateTime to, FetchResult res)
        {
            var groups = ReadAll(ct, co.Name, TallySchema.Group, AllFrom(co), AllTo(), res);
            var parents = ParentMap(groups);
            var t = res.Data.Tables[TallySchema.TrialBalance];
            Tally.Stream(ct, TallyClient.CollectionRequest(co.Name, "Ledger", "Name, Parent, OpeningBalance, ClosingBalance", "", from, to), n =>
            {
                string name = TallyClient.ObjName(n);
                if (name == "") return;
                decimal op = Util.ParseAmount(n.Val("OPENINGBALANCE")), cl = Util.ParseAmount(n.Val("CLOSINGBALANCE"));
                if (op == 0 && cl == 0) return;
                t.Rows.Add(co.GUID, from.Date, to.Date, name, n.Val("PARENT"), Top(parents, n.Val("PARENT")), op, cl,
                    cl < 0 ? -cl : 0m, cl > 0 ? cl : 0m);
            });
        }

        /// <summary>
        /// Tally's "Bills Receivable" / "Bills Payable" report. Its XML is a flat list:
        /// BILLFIXED (BILLDATE, BILLREF, BILLPARTY), BILLCL (pending amount), BILLDUE, BILLOVERDUE, repeated per bill.
        /// </summary>
        void OutstandingRows(CancellationToken ct, TallyCompany co, string kind, DateTime asOn, FetchResult res)
        {
            var doc = Tally.Document(ct, TallyClient.ReportRequest(co.Name, "Bills " + kind, AllFrom(co), asOn));
            AddOutstanding(res.Data.Tables[TallySchema.Outstanding], doc, co.GUID, kind, asOn);
        }

        /// <summary>Reads a Bills Receivable / Payable answer into Outstanding rows (public for testing with saved answers).</summary>
        public static void AddOutstanding(DataTable t, Node doc, string companyGuid, string kind, DateTime asOn)
        {
            DataRow cur = null;
            Action<Node> walk = null;
            walk = n =>
            {
                switch (n.Name.ToUpperInvariant())
                {
                    case "BILLFIXED":
                        if (cur != null) t.Rows.Add(cur);
                        cur = t.NewRow();
                        cur["CompanyGUID"] = companyGuid;
                        cur["AsOnDate"] = asOn.Date;
                        cur["Kind"] = kind;
                        cur["PartyName"] = n.Val("BILLPARTY");
                        cur["BillRef"] = n.Val("BILLREF");
                        cur["BillDate"] = Util.DbDate(Util.ParseDate(n.Val("BILLDATE")));
                        return;
                    case "BILLCL":
                        if (cur != null)
                        {
                            decimal a = Util.ParseAmount(n.Text);
                            cur["Amount"] = Math.Abs(a);
                            cur["DrCr"] = a < 0 ? "Dr" : "Cr";
                        }
                        return;
                    case "BILLDUE":
                        if (cur != null) cur["DueDate"] = Util.DbDate(Util.ParseDate(n.Text));
                        return;
                    case "BILLOVERDUE":
                        if (cur != null) cur["OverdueDays"] = (int)Util.Atoi64(Util.LeadingNumber(Util.Clean(n.Text)));
                        return;
                }
                foreach (var k in n.Kids) walk(k);
            };
            walk(doc);
            if (cur != null) t.Rows.Add(cur);
        }
    }
}
