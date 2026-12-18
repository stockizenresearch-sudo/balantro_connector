using System;
using System.Data;
using System.Linq;
using System.Text;
using System.Threading;
using BalantroConnector.Store;
using BalantroConnector.Sync;
using TallySync;

/// 1.4 TESTS: sales invoice discount % per item and Other Charges lines; totals check before sending.
public static class Test14
{
    static int pass, fail;
    static readonly StringBuilder Out = new StringBuilder();
    static void Check(string id, string name, bool ok, string detail = "")
    {
        if (ok) pass++; else fail++;
        Out.AppendLine((ok ? "PASS " : "FAIL ") + id + "  " + name + (detail != "" ? "   [" + detail + "]" : ""));
    }

    static DataSet Src(bool withDiscountColumn, bool withCharges, decimal total)
    {
        var ds = new DataSet();
        var h = new DataTable("Header");
        foreach (var c in new[] { "id", "date", "invoice_no", "vchType", "party_name", "gst_no", "place_of_supply", "sales_ledger_name", "sales_ledger", "gst_mode",
                                  "amount", "cgst", "sgst", "igst", "cgst_ledger_name", "sgst_ledger_name", "igst_ledger_name", "roundoff", "roundoff_ledger_name", "total_amount", "Remarks" })
            h.Columns.Add(c, c == "date" ? typeof(DateTime) : (new[] { "id" }.Contains(c) ? typeof(long) : (new[] { "amount", "cgst", "sgst", "igst", "roundoff", "total_amount" }.Contains(c) ? typeof(decimal) : typeof(string))));
        h.Rows.Add(218L, new DateTime(2024, 6, 2), "61", "Sales", "Patel & Sons", "24AAACP0025Q1Z5", "Gujarat", "Sales GST 18%", "Sales GST 18%", "standard",
                   4820m, 433.8m, 433.8m, 0m, "CGST", "SGST", "IGST", 0.4m, "Round Off", total, "");
        ds.Tables.Add(h);
        var it = new DataTable("Items");
        it.Columns.Add("id", typeof(long)); it.Columns.Add("transaction_id", typeof(long)); it.Columns.Add("item_name"); it.Columns.Add("quantity", typeof(decimal));
        it.Columns.Add("rate", typeof(decimal)); it.Columns.Add("amount", typeof(decimal)); it.Columns.Add("unit");
        if (withDiscountColumn) it.Columns.Add("discount_percent", typeof(decimal));
        var r = it.NewRow(); r["id"] = 1L; r["transaction_id"] = 218L; r["item_name"] = "MS Pipe 1in"; r["quantity"] = 12m; r["rate"] = 400m; r["unit"] = "Nos";
        r["amount"] = withDiscountColumn ? 4320m : 4800m; if (withDiscountColumn) r["discount_percent"] = 10m;
        it.Rows.Add(r);
        ds.Tables.Add(it);
        ds.Tables.Add(new DataTable("Gst"));
        if (withCharges)
        {
            var ch = new DataTable("Charges");
            ch.Columns.Add("id", typeof(long)); ch.Columns.Add("transaction_id", typeof(long)); ch.Columns.Add("ledger_name"); ch.Columns.Add("amount", typeof(decimal));
            ch.Rows.Add(1L, 218L, "Freight Inward", 500m);
            ds.Tables.Add(ch);
        }
        return ds;
    }

    static decimal Sum(DataSet push, string pid)
    {
        decimal s = 0;
        foreach (var t in new[] { TallySchema.VoucherLedger, TallySchema.VoucherInvAccounting })
            foreach (DataRow r in push.Tables[t].Rows) if (Util.Str(r, "PushID") == pid) s += Util.Dec(r, "Amount");
        return s;
    }

    public static string Run(int port)
    {
        pass = fail = 0; Out.Clear();
        var co = new TallyCompany { Name = "Shah Traders Pvt Ltd", GUID = "test-co" };

        // 1. discount + other charges
        var push = TallySchema.NewPushDataSet();
        string err = PushMap.Add(PushKind.Sales, Src(true, true, 5688m).Tables["Header"].Rows[0], Src(true, true, 5688m), push, "sales-218", co);
        var inv = push.Tables[TallySchema.VoucherInventory].Rows.Cast<DataRow>().First();
        var lines = push.Tables[TallySchema.VoucherLedger].Rows.Cast<DataRow>().ToList();
        Check("T14.1", "Discount 10%: item amount 4,320 (12 x 400 less 10%) and Discount 10 on the item line",
              err == "" && Util.Dec(inv, "Amount") == 4320m && Util.Dec(inv, "Discount") == 10m, "err='" + err + "' amount=" + Util.Dec(inv, "Amount") + " discount=" + Util.Dec(inv, "Discount"));
        var freight = lines.FirstOrDefault(l => Util.Str(l, "LedgerName") == "Freight Inward");
        Check("T14.2", "Other Charges: Freight Inward 500 as its own ledger line on the sales side",
              freight != null && Util.Dec(freight, "Amount") == 500m, freight == null ? "missing" : "amount=" + Util.Dec(freight, "Amount"));
        Check("T14.3", "Debit and credit totals match (party 5,688 = items + charges + CGST + SGST + round-off)", Sum(push, "sales-218") == 0m, "sum=" + Sum(push, "sales-218"));

        // 2. wrong total -> the engine's existing check stops it before Tally (unchanged from 1.3.1)
        try
        {
            push = TallySchema.NewPushDataSet();
            var bad = Src(true, true, 5700m);
            err = PushMap.Add(PushKind.Sales, bad.Tables["Header"].Rows[0], bad, push, "sales-218", co);
            var svc0 = new TallySyncService(new TallyClient("localhost", port));
            string why = "";
            try { svc0.PreviewVoucherXml("Shah Traders Pvt Ltd", push, "sales-218", CancellationToken.None); } catch (Exception ex) { why = ex.Message; }
            Check("T14.4", "A total that does not match the lines is refused before Tally (same check as before)", err == "" && why.StartsWith("Debit and credit do not match"), why);
        }
        catch (Exception ex) { Check("T14.4", "wrong total", false, ex.Message); }

        // 3. database without the 1.4 columns/table: works as 1.3.1 (no discount, no charges)
        push = TallySchema.NewPushDataSet();
        var old = Src(false, false, 5664m);
        old.Tables["Header"].Rows[0]["amount"] = 4800m; old.Tables["Header"].Rows[0]["cgst"] = 432m; old.Tables["Header"].Rows[0]["sgst"] = 432m; old.Tables["Header"].Rows[0]["roundoff"] = 0m;
        err = PushMap.Add(PushKind.Sales, old.Tables["Header"].Rows[0], old, push, "sales-218", co);
        inv = push.Tables[TallySchema.VoucherInventory].Rows.Cast<DataRow>().First();
        Check("T14.5", "Without the new columns: same as 1.3.1 (amount = qty x rate, no discount)",
              err == "" && Util.Dec(inv, "Amount") == 4800m && Util.Dec(inv, "Discount") == 0m && Sum(push, "sales-218") == 0m, "err='" + err + "' amount=" + Util.Dec(inv, "Amount"));

        // 4. the XML sent to Tally (simulated Tally for the masters)
        try
        {
            push = TallySchema.NewPushDataSet();
            var src = Src(true, true, 5688m);
            PushMap.Add(PushKind.Sales, src.Tables["Header"].Rows[0], src, push, "sales-218", co);
            var svc = new TallySyncService(new TallyClient("localhost", port));
            string xml = svc.PreviewVoucherXml("Shah Traders Pvt Ltd", push, "sales-218", CancellationToken.None);
            Check("T14.6", "XML: item line has <DISCOUNT>10</DISCOUNT> and amount 4320", xml.Contains("<DISCOUNT>10</DISCOUNT>") && xml.Contains("<AMOUNT>4320.00</AMOUNT>"),
                  xml.Contains("<DISCOUNT>") ? "" : "no DISCOUNT tag");
            Check("T14.7", "XML: Freight Inward ledger line with amount 500", xml.Contains("<LEDGERNAME>Freight Inward</LEDGERNAME>") && xml.Contains("<AMOUNT>500.00</AMOUNT>"), "");
            System.IO.File.WriteAllText("/tmp/claude-0/bc/t14-voucher.xml", xml);
        }
        catch (Exception ex) { Check("T14.6", "XML preview against the simulated Tally", false, ex.Message); }

        Out.AppendLine("RESULT: " + pass + " passed, " + fail + " failed");
        return Out.ToString();
    }
}
