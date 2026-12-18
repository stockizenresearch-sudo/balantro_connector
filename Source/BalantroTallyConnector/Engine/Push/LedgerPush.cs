using System;
using System.Collections.Generic;
using System.Data;
using System.Text;
using System.Threading;

namespace TallySync
{
    public sealed partial class TallySyncService
    {
        /// <summary>
        /// Creates the ledgers of the push table "Ledger" in Tally. Rows with Status Done or Duplicate are skipped.
        /// A ledger whose name (or alias) already exists in Tally is not created again: its row gets Status Duplicate
        /// with the existing ledger's MasterID and GUID.
        /// Required columns: PushID, Name, Parent (the group). All other Ledger columns are optional.
        /// </summary>
        public PushResult PushLedgers(string company, DataSet push, CancellationToken ct)
        {
            var res = new PushResult();
            if (push == null || !push.Tables.Contains(TallySchema.Ledger)) return res;
            TallySchema.EnsurePushColumns(push);
            var t = push.Tables[TallySchema.Ledger];
            var todo = new List<DataRow>();
            foreach (DataRow r in t.Rows) if (ToSend(r)) todo.Add(r); else res.Skipped++;
            if (todo.Count == 0) { Info("Ledgers: nothing to push"); return res; }

            var co = Tally.Company(ct, company);
            var lk = LoadLookups(ct, co, false);
            var ready = new List<DataRow>();
            var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in todo)
            {
                string name = Util.Str(r, "Name"), parent = Util.Str(r, "Parent"), pid = Util.Str(r, "PushID");
                string err = "";
                if (pid == "") err = "PushID is empty.";
                else if (name == "") err = "Name is empty.";
                else if (parent == "") err = "Parent (group) is empty.";
                else if (!lk.Groups.Contains(parent)) err = "Group '" + parent + "' does not exist in Tally.";
                else
                {
                    string g = Util.Str(r, "GSTIN");
                    if (g != "" && g.Length != 15) err = "GSTIN '" + g + "' must have 15 characters.";
                }
                if (err == "" && seen.ContainsKey(name)) err = "Same ledger name as PushID " + seen[name] + " in this push.";
                if (err != "") { Result(r, TallySchema.StatusFailed, err, 0, ""); res.Failed++; continue; }
                seen[name] = pid;
                var existing = lk.Ledger(name);
                if (existing != null)
                {
                    // 1.7.0 (Q7): the same name under ANOTHER group is a conflict, never "already there"
                    if (existing.Parent != "" && !Util.EqualFold(existing.Parent, parent))
                    {
                        Result(r, TallySchema.StatusFailed, "Ledger '" + existing.Name + "' already exists in Tally under the group '" + existing.Parent +
                               "', not '" + parent + "'. Not created and not marked; review it on the website (Push History).", 0, "");
                        Code(r, "LedgerExistsDifferent", "None");
                        res.Failed++;
                        continue;
                    }
                    Result(r, TallySchema.StatusDuplicate, "Ledger '" + existing.Name + "' already exists in Tally.", existing.MasterID, existing.GUID);
                    Code(r, "ConfirmedFromTally", "None");
                    res.Duplicate++;
                    continue;
                }
                ready.Add(r);
            }

            for (int i = 0; i < ready.Count; i += PushBatchSize)
            {
                var part = ready.GetRange(i, Math.Min(PushBatchSize, ready.Count - i));
                Step("Creating ledgers in Tally", i, ready.Count);
                SendLedgers(ct, co, part, res);
            }
            Step("Ledgers pushed", ready.Count, ready.Count);
            Info("Ledgers: " + res);
            return res;
        }

        void SendLedgers(CancellationToken ct, TallyCompany co, List<DataRow> part, PushResult res)
        {
            var before = Tally.Company(ct, co.Name).AltMstId;
            var xml = new StringBuilder();
            foreach (var r in part) xml.Append(LedgerXml(r));
            var ir = Tally.Import(ct, TallyClient.ImportRequest(co.Name, "All Masters", xml.ToString()));

            // read back what exists now, by name
            var found = new Dictionary<string, LedgerInfo>(StringComparer.OrdinalIgnoreCase);
            var names = new List<string>();
            foreach (var r in part) names.Add("$Name = " + Util.TdlQuote(Util.Str(r, "Name")));
            Tally.Stream(ct, TallyClient.CollectionRequest(co.Name, "Ledger", "Name, Parent, GUID, MasterID, AlterID", string.Join(" OR ", names), AllFrom(co), AllTo()), n =>
            {
                var li = LedgerInfoFrom(n);
                if (li.Name != "") found[li.Name] = li;
            });

            var missing = new List<DataRow>();
            foreach (var r in part)
            {
                LedgerInfo li;
                if (found.TryGetValue(Util.Str(r, "Name"), out li)) { Result(r, TallySchema.StatusDone, "", li.MasterID, li.GUID); res.Done++; }
                else missing.Add(r);
            }
            if (missing.Count == 0) return;
            if (part.Count == 1)
            {
                string msg = ir.ErrorText();
                Result(part[0], TallySchema.StatusFailed, Friendly(msg == "" ? "Tally did not create the ledger." : msg), 0, "");
                res.Failed++;
                return;
            }
            // a batch with errors: send the missing ones one by one to get each one's own message (they are provably not in Tally)
            foreach (var r in missing) SendLedgers(ct, co, new List<DataRow> { r }, res);
        }

        /// <summary>The &lt;LEDGER&gt; element for one push row.</summary>
        public static string LedgerXml(DataRow r)
        {
            string name = Util.Str(r, "Name"), parent = Util.Str(r, "Parent");
            string gstin = Util.Str(r, "GSTIN").ToUpperInvariant();
            string state = Util.FirstNonEmpty(Util.Str(r, "State"), GstStates.FromGSTIN(gstin));
            string country = Util.FirstNonEmpty(Util.Str(r, "Country"), state != "" ? "India" : "");
            string regType = Util.Str(r, "GSTRegistrationType");
            if (regType == "" && gstin != "") regType = "Regular";
            string mailing = Util.FirstNonEmpty(Util.Str(r, "MailingName"), name);
            string address = Util.Str(r, "Address"), pin = Util.Str(r, "Pincode");

            var b = new StringBuilder();
            b.Append("<LEDGER NAME=\"" + Util.Esc(name) + "\" ACTION=\"Create\">");
            b.Append("<NAME.LIST TYPE=\"String\"><NAME>" + Util.Esc(name) + "</NAME>");
            foreach (var a in Util.Str(r, "Alias").Split('\n'))
                if (a.Trim() != "" && !Util.EqualFold(a.Trim(), name)) b.Append("<NAME>" + Util.Esc(a.Trim()) + "</NAME>");
            b.Append("</NAME.LIST>");
            b.Append("<PARENT>" + Util.Esc(parent) + "</PARENT>");

            var bw = Util.Bool(r, "IsBillWiseOn");
            if (bw.HasValue) b.Append("<ISBILLWISEON>" + Util.YesNo(bw.Value) + "</ISBILLWISEON>");
            var cc = Util.Bool(r, "IsCostCentresOn");
            if (cc.HasValue) b.Append("<ISCOSTCENTRESON>" + Util.YesNo(cc.Value) + "</ISCOSTCENTRESON>");
            string cp = Util.Str(r, "CreditPeriod");
            if (cp != "") b.Append("<BILLCREDITPERIOD>" + Util.Esc(cp) + "</BILLCREDITPERIOD>");
            decimal ob = Util.Dec(r, "OpeningBalance");
            if (ob != 0) b.Append("<OPENINGBALANCE>" + Util.AmountText(ob) + "</OPENINGBALANCE>");

            // older releases read these plain fields
            b.Append("<MAILINGNAME.LIST TYPE=\"String\"><MAILINGNAME>" + Util.Esc(mailing) + "</MAILINGNAME></MAILINGNAME.LIST>");
            AddressList(b, address);
            if (state != "") b.Append("<LEDSTATENAME>" + Util.Esc(state) + "</LEDSTATENAME>");
            if (country != "") b.Append("<COUNTRYNAME>" + Util.Esc(country) + "</COUNTRYNAME>");
            if (pin != "") b.Append("<PINCODE>" + Util.Esc(pin) + "</PINCODE>");
            if (gstin != "") b.Append("<PARTYGSTIN>" + Util.Esc(gstin) + "</PARTYGSTIN>");
            if (regType != "") b.Append("<GSTREGISTRATIONTYPE>" + Util.Esc(regType) + "</GSTREGISTRATIONTYPE>");
            string v;
            if ((v = Util.Str(r, "Email")) != "") b.Append("<EMAIL>" + Util.Esc(v) + "</EMAIL>");
            if ((v = Util.Str(r, "Phone")) != "") b.Append("<LEDGERPHONE>" + Util.Esc(v) + "</LEDGERPHONE>");
            if ((v = Util.Str(r, "Mobile")) != "") b.Append("<LEDGERMOBILE>" + Util.Esc(v) + "</LEDGERMOBILE>");
            if ((v = Util.Str(r, "PAN")) != "") b.Append("<INCOMETAXNUMBER>" + Util.Esc(v.ToUpperInvariant()) + "</INCOMETAXNUMBER>");
            if ((v = Util.Str(r, "BankName")) != "") b.Append("<BANKINGCONFIGBANK>" + Util.Esc(v) + "</BANKINGCONFIGBANK>");
            if ((v = Util.Str(r, "BankAccountNo")) != "") b.Append("<BANKDETAILS>" + Util.Esc(v) + "</BANKDETAILS>");
            if ((v = Util.Str(r, "IFSC")) != "") b.Append("<IFSCODE>" + Util.Esc(v.ToUpperInvariant()) + "</IFSCODE>");

            // TallyPrime 3 and later keep GST and address details in dated lists (older releases ignore these tags)
            if (gstin != "" || regType != "")
            {
                b.Append("<LEDGSTREGDETAILS.LIST><APPLICABLEFROM>20170701</APPLICABLEFROM>");
                if (regType != "") b.Append("<GSTREGISTRATIONTYPE>" + Util.Esc(regType) + "</GSTREGISTRATIONTYPE>");
                if (state != "") b.Append("<PLACEOFSUPPLY>" + Util.Esc(state) + "</PLACEOFSUPPLY>");
                if (gstin != "") b.Append("<GSTIN>" + Util.Esc(gstin) + "</GSTIN>");
                b.Append("<ISOTHTERRITORYASSESSEE>No</ISOTHTERRITORYASSESSEE><CONSIDERPURCHASEFORTAXPAYMENT>No</CONSIDERPURCHASEFORTAXPAYMENT>" +
                         "<ISCOMMONPARTY>No</ISCOMMONPARTY><ISTRANSPORTER>No</ISTRANSPORTER></LEDGSTREGDETAILS.LIST>");
            }
            if (state != "" || address != "" || pin != "")
            {
                b.Append("<LEDMAILINGDETAILS.LIST>");
                AddressList(b, address);
                b.Append("<APPLICABLEFROM>20170701</APPLICABLEFROM><MAILINGNAME>" + Util.Esc(mailing) + "</MAILINGNAME>");
                if (state != "") b.Append("<STATE>" + Util.Esc(state) + "</STATE>");
                if (pin != "") b.Append("<PINCODE>" + Util.Esc(pin) + "</PINCODE>");
                if (country != "") b.Append("<COUNTRY>" + Util.Esc(country) + "</COUNTRY>");
                b.Append("</LEDMAILINGDETAILS.LIST>");
            }
            b.Append("</LEDGER>");
            return b.ToString();
        }

        static void AddressList(StringBuilder b, string address)
        {
            if (string.IsNullOrEmpty(address)) return;
            b.Append("<ADDRESS.LIST TYPE=\"String\">");
            foreach (var line0 in address.Replace("\r", "").Split('\n'))
            {
                var line = line0.Trim();
                if (line != "") b.Append("<ADDRESS>" + Util.Esc(line) + "</ADDRESS>");
            }
            b.Append("</ADDRESS.LIST>");
        }
    }
}
