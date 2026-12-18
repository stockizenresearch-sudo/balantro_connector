using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;

namespace TallySync
{
    public sealed partial class TallySyncService
    {
        /// <summary>
        /// 1.7.0 "Confirm from Tally" (decisions P6a / P9a): looks for each voucher of the push DataSet in Tally. NOTHING IS SENT TO TALLY.
        ///   Status Done      + ConfirmedFromTally  found by its own REMOTEID: it is this entry
        ///   Status Duplicate + AmbiguousInTally    a voucher matches by number / reference / amounts but was not created by this entry
        ///                                          (another REMOTEID): a person decides on the website
        ///   Status Failed    + NotFoundInTally     not in Tally (the website then allows a retry REQUEST for 24 hours)
        ///   Status Failed    + ValidationFailed    the entry cannot even be searched for (no date / no PushID)
        /// </summary>
        public PushResult ConfirmVouchers(string company, DataSet push, CancellationToken ct)
        {
            var res = new PushResult();
            if (push == null || !push.Tables.Contains(TallySchema.Voucher)) return res;
            TallySchema.EnsurePushColumns(push);
            var rows = push.Tables[TallySchema.Voucher].Rows.Cast<DataRow>().ToList();
            if (rows.Count == 0) return res;

            var co = Tally.Company(ct, company);
            bool anyItems = push.Tables.Contains(TallySchema.VoucherInventory) && push.Tables[TallySchema.VoucherInventory].Rows.Count > 0;
            var lk = LoadLookups(ct, co, anyItems);
            var idx = new Dictionary<string, Dictionary<string, List<DataRow>>>();
            foreach (var tn in TallySchema.VoucherTables) if (tn != TallySchema.Voucher) idx[tn] = ByPushID(push, tn);

            var list = new List<PVoucher>();
            foreach (var h in rows)
            {
                PVoucher v;
                string err = Assemble(h, co, lk, idx, out v);
                if (v.PushID == "" || v.Date == default(DateTime))
                {
                    Result(h, TallySchema.StatusFailed, "Cannot search Tally for this entry: " + err, 0, "");
                    Code(h, "ValidationFailed", "None");
                    res.Failed++;
                    continue;
                }
                // an entry that no longer assembles (a ledger renamed since...) is still searched for, but not by amounts
                if (err != "") v.Expected.Clear();
                list.Add(v);
            }
            if (list.Count == 0) return res;

            Step("Confirm from Tally: searching", 0, list.Count);
            var byMonth = ExistingVouchers(ct, co, list);      // identity of every voucher in the entries' months
            var byDay = ExistingVouchersFull(ct, co, list);    // with reference and amounts, on the entries' own dates
            foreach (var v in list)
            {
                var tv = byMonth.FirstOrDefault(e => Util.EqualFold(e.GUID, v.RemoteID)) ?? byDay.FirstOrDefault(e => Util.EqualFold(e.GUID, v.RemoteID));
                if (tv != null)
                {
                    Result(v.H, TallySchema.StatusDone, "Found in Tally by its REMOTEID: " + tv.Type + " " + tv.Number + " dated " + tv.Date.ToString("dd-MM-yyyy") + ".", tv.MasterID, tv.GUID);
                    Util.Set(v.H, "TallyVoucherNumber", tv.Number);
                    Code(v.H, "ConfirmedFromTally", "RemoteId");
                    res.Done++;
                    continue;
                }
                string how = "Number";
                tv = byDay.FirstOrDefault(e => v.Number != "" && e.Date == v.Date && Util.EqualFold(e.Type, v.Type) && Util.EqualFold(e.Number, v.Number));
                string reference = Util.Str(v.H, "Reference");
                if (tv == null && reference != "")
                {
                    how = "Reference";
                    tv = byDay.FirstOrDefault(e => e.Date == v.Date && Util.EqualFold(e.Type, v.Type) && Util.EqualFold(e.Reference, reference));
                }
                if (tv == null && v.Expected.Count > 0)
                {
                    how = "Amounts";
                    tv = byDay.FirstOrDefault(e => e.Date == v.Date && Util.EqualFold(e.Type, v.Type) && SameAmounts(v.Expected, e.Amounts));
                }
                if (tv != null)
                {
                    Result(v.H, TallySchema.StatusDuplicate, "Tally has a " + tv.Type + " " + tv.Number + " dated " + tv.Date.ToString("dd-MM-yyyy") +
                           " that matches by " + how.ToLowerInvariant() + " but was not created by this entry (its REMOTEID differs). A person must decide.", 0, "");
                    Code(v.H, "AmbiguousInTally", how);
                    res.Duplicate++;
                    continue;
                }
                Result(v.H, TallySchema.StatusFailed, "Not found in Tally (searched by REMOTEID in " + v.Date.ToString("MMM yyyy") +
                       " and by number / reference / amounts on " + v.Date.ToString("dd-MM-yyyy") + ").", 0, "");
                Code(v.H, "NotFoundInTally", "None");
                res.Failed++;
            }
            Step("Confirm from Tally: done", list.Count, list.Count);
            return res;
        }
    }
}
