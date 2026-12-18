using System;
using System.Data;
using System.Linq;
using BalantroConnector.Store;

/// <summary>TEST ONLY (1.7.16): IFailedRefreshStore in memory, with the same guards as SqlStore.FailedRefresh.</summary>
public sealed partial class MemoryStore : IFailedRefreshStore
{
    public FailedEntryHistory PushEntryHistory(int partyId, string kind, long entityId)
    {
        var mine = Attempts.Where(a => a.Party == partyId && a.Kind == kind && a.EntityId == entityId).OrderByDescending(a => a.Id).ToList();
        var o = new FailedEntryHistory();
        var last = mine.FirstOrDefault(a => a.Origin != "ConfirmFromTally" && a.StartedOnUtc.HasValue && a.Status != "Pending" && a.Status != "Running");
        if (last != null) { o.LastAttemptId = last.Id; o.LastAttemptNo = last.No; o.LastStatus = last.Status; o.LastOutcome = last.Outcome ?? ""; o.LastSnapshot = last.Snapshot ?? ""; }
        var open = mine.FirstOrDefault(a => a.Status == "Pending" || a.Status == "Running");
        if (open != null) { o.OpenAttempt = true; o.OpenOrigin = open.Origin; }
        var c = mine.FirstOrDefault(a => a.Origin == "ConfirmFromTally" && a.Status != "Pending" && a.Status != "Running");
        o.FreshNotFound = c != null && c.Outcome == "NotFoundInTally" && c.EndedOnUtc.HasValue && c.EndedOnUtc.Value > DateTime.UtcNow.AddHours(-SqlStore.ConfirmWindowHours);
        return o;
    }

    DataRow Row(string kind, long id) { return Header(kind).Rows.Cast<DataRow>().FirstOrDefault(x => Convert.ToInt64(x["id"]) == id); }

    public bool PushReturnToPending(int partyId, string kind, long entityId, string expectedSyncError, PushRunner who, string note, string detailsJson)
    { Writes++;
        var r = Row(kind, entityId);
        if (r == null || Convert.ToInt32(r["iPartyId"]) != partyId || r["sync_error"] == DBNull.Value || Convert.ToString(r["sync_error"]) != expectedSyncError) return false;
        if (r.Table.Columns.Contains("tally_guid") && r["tally_guid"] != DBNull.Value && Convert.ToString(r["tally_guid"]) != "") return false;
        if (kind == PushKind.Ledger) { if (!Convert.ToBoolean(r["IsActive"])) return false; }
        else
        {
            string st = Convert.ToString(r["status"]);
            if (st != "saved" && st != "Failed") return false;
            r["status"] = "saved";
        }
        r["sync_error"] = DBNull.Value;
        A(partyId, kind, entityId, null, null, "ReturnedToPending", "Failed", "Pending");
        ReturnNotes.Add(kind + "-" + entityId + ": " + note + " " + detailsJson);
        return true;
    }

    public readonly System.Collections.Generic.List<string> ReturnNotes = new System.Collections.Generic.List<string>();

    public bool PushKeepFailed(int partyId, string kind, long entityId, string expectedSyncError, string newSyncError)
    { Writes++;
        var r = Row(kind, entityId);
        if (r == null || r["sync_error"] == DBNull.Value || Convert.ToString(r["sync_error"]) != expectedSyncError) return false;
        r["sync_error"] = newSyncError;
        return true;
    }
}
