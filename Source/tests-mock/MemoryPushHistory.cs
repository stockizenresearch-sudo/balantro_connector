using System;
using System.Collections.Generic;
using System.Linq;
using BalantroConnector.Store;

/// <summary>
/// TEST ONLY (1.7.0): the push history of script 21 in memory, with the same rules as SqlStore.PushHistory and the database
/// (one open attempt per entry, audit row per change, conflicts reused while open). WebsiteRequest / WebsiteApprove do what the
/// website's Push History page does. It proves the connector's logic, not SQL Server.
/// </summary>
public sealed partial class MemoryStore : IPushHistoryStore
{
    public sealed class AttemptRow
    {
        public long Id, EntityId;
        public int Party, No;
        public string Guid = "", Kind = "", Origin = "", Status = "", Outcome = "", Match = "", From = "", Error = "", Machine = "", Snapshot = "", Hash = "";
        public long? RequestedBy, ApprovedBy, ConflictId;
        public DateTime RequestedOnUtc;
        public DateTime? ApprovedOnUtc, StartedOnUtc, EndedOnUtc;
    }
    public sealed class ConflictRow { public long Id, EntityId, AttemptId; public int Party; public string Guid = "", Kind = "", Type = "", Status = "Open"; }
    public sealed class AuditRow { public long Id, EntityId; public int Party; public string Kind = "", Event = "", From = "", To = ""; public long? AttemptId, ConflictId; }

    public readonly List<AttemptRow> Attempts = new List<AttemptRow>();
    public readonly List<ConflictRow> Conflicts = new List<ConflictRow>();
    public readonly List<AuditRow> Audits = new List<AuditRow>();
    /// <summary>true = a database without script 21</summary>
    public bool NoPushHistory;

    static readonly string[] Unconfirmed = { "CreatedNotConfirmed", "BatchUnconfirmed", "AmbiguousInTally", "LegacyUnconfirmed", "TallyAltered" };
    static readonly string[] Blocking = { "CreationNotConfirmed", "AmbiguousTallyMatch", "VoucherNumberDiffers", "LegacyUnconfirmed", "MatchingVoucherNotOurs", "CompanyChanged" };

    void A(int party, string kind, long eid, long? aid, long? cid, string ev, string from, string to)
    {
        Audits.Add(new AuditRow { Id = Audits.Count + 1, Party = party, Kind = kind, EntityId = eid, AttemptId = aid, ConflictId = cid, Event = ev, From = from ?? "", To = to ?? "" });
    }

    bool Open(int party, string kind, long eid) { return Attempts.Any(a => a.Party == party && a.Kind == kind && a.EntityId == eid && (a.Status == "Pending" || a.Status == "Running")); }

    public string PushHistoryProblem() { return NoPushHistory ? "The push history tables are not in this database (test)." : null; }

    public long PushClaimNew(PushClaim c)
    {
        if (Open(c.PartyId, c.Kind, c.EntityId)) return 0;
        var a = new AttemptRow
        {
            Id = Attempts.Count + 1, Party = c.PartyId, Guid = c.CompanyGuid, Kind = c.Kind, EntityId = c.EntityId, Origin = "Push", Status = "Running", From = "Connector",
            No = Attempts.Where(x => x.Party == c.PartyId && x.Kind == c.Kind && x.EntityId == c.EntityId).Select(x => x.No).DefaultIfEmpty(0).Max() + 1,
            RequestedBy = c.Runner.UserId, RequestedOnUtc = DateTime.UtcNow, StartedOnUtc = DateTime.UtcNow, Machine = c.Runner.Machine, Snapshot = c.Snapshot, Hash = c.PayloadHash,
        };
        Attempts.Add(a);
        A(c.PartyId, c.Kind, c.EntityId, a.Id, null, "AttemptClaimed", null, "Running");
        return a.Id;
    }

    public List<PushAttemptRow> PushOpenRequests(int partyId, string companyGuid, string origin)
    {
        return Attempts.Where(a => a.Party == partyId && a.Guid == companyGuid && a.Status == "Pending" && a.Origin == origin && a.From == "Website"
                                   && (origin != "Retry" || a.ApprovedOnUtc.HasValue))
            .Select(a => new PushAttemptRow { Id = a.Id, Kind = a.Kind, EntityId = a.EntityId, Origin = a.Origin, Status = a.Status, CompanyGuid = a.Guid, ApprovedOnUtc = a.ApprovedOnUtc }).ToList();
    }

    public bool PushClaimRequest(long attemptId, int partyId, string companyGuid, PushRunner who)
    {
        var a = Attempts.FirstOrDefault(x => x.Id == attemptId && x.Party == partyId && x.Guid == companyGuid && x.Status == "Pending" && x.From == "Website"
                                             && (x.Origin != "Retry" || x.ApprovedOnUtc.HasValue));
        if (a == null) return false;
        a.Status = "Running"; a.StartedOnUtc = DateTime.UtcNow; a.Machine = who.Machine;
        A(partyId, a.Kind, a.EntityId, a.Id, null, "AttemptClaimed", "Pending", "Running");
        return true;
    }

    public void PushFinish(long attemptId, PushFinishInfo f, PushRunner who)
    {
        var a = Attempts.First(x => x.Id == attemptId);
        if (a.Status != "Running") throw new InvalidOperationException("Push attempt " + attemptId + " is " + a.Status + ", not Running.");
        if (!string.IsNullOrEmpty(f.ConflictType))
        {
            var c = Conflicts.FirstOrDefault(x => x.Party == a.Party && x.Guid == a.Guid && x.Kind == a.Kind && x.EntityId == a.EntityId && x.Type == f.ConflictType && x.Status == "Open");
            if (c == null)
            {
                c = new ConflictRow { Id = Conflicts.Count + 1, Party = a.Party, Guid = a.Guid, Kind = a.Kind, EntityId = a.EntityId, AttemptId = a.Id, Type = f.ConflictType };
                Conflicts.Add(c);
                A(a.Party, a.Kind, a.EntityId, a.Id, c.Id, "ConflictOpened", null, "Open");
            }
            a.ConflictId = c.Id;
        }
        a.Status = f.Status; a.Outcome = f.Outcome; a.Match = f.MatchMethod; a.Error = f.Error ?? ""; a.EndedOnUtc = DateTime.UtcNow;
        if (!string.IsNullOrEmpty(f.Snapshot)) { a.Snapshot = f.Snapshot; a.Hash = f.PayloadHash; }
        A(a.Party, a.Kind, a.EntityId, a.Id, a.ConflictId, f.AuditEvent, "Running", f.Status);
    }

    public string PushRetryGate(int partyId, string kind, long entityId, string syncError)
    {
        var mine = Attempts.Where(a => a.Party == partyId && a.Kind == kind && a.EntityId == entityId).OrderByDescending(a => a.Id).ToList();
        bool unconfirmed = SqlStore.IsLegacyUnconfirmed(syncError);
        var last = mine.FirstOrDefault(a => a.Origin != "ConfirmFromTally" && a.StartedOnUtc.HasValue && a.Status != "Pending" && a.Status != "Running");
        if (last != null && Unconfirmed.Contains(last.Outcome)) unconfirmed = true;
        if (unconfirmed)
        {
            var c = mine.FirstOrDefault(a => a.Origin == "ConfirmFromTally" && a.Status != "Pending" && a.Status != "Running");
            if (c == null || c.Outcome != "NotFoundInTally" || !c.EndedOnUtc.HasValue || c.EndedOnUtc.Value < DateTime.UtcNow.AddHours(-SqlStore.ConfirmWindowHours))
                return "Tally may already have this voucher (created but not confirmed) and Confirm from Tally has not reported it as not found in the last 24 hours. Not sent.";
        }
        var b = Conflicts.FirstOrDefault(x => x.Party == partyId && x.Kind == kind && x.EntityId == entityId && x.Status == "Open" && Blocking.Contains(x.Type));
        return b == null ? null : "An open conflict (" + b.Type + ") must be resolved on the website first. Not sent.";
    }

    public int PushMarkInterrupted(int partyId, string machine)
    {
        int n = 0;
        foreach (var a in Attempts.Where(x => x.Party == partyId && x.Status == "Running" && x.Machine == machine).ToList())
        {
            a.Status = "Failed"; a.Outcome = "Stopped"; a.EndedOnUtc = DateTime.UtcNow;
            A(partyId, a.Kind, a.EntityId, a.Id, null, "ClaimReleased", "Running", "Failed");
            n++;
        }
        return n;
    }

    // ---------------------------------------------------------------- what the website does (test helpers)

    /// <summary>A Data Entry Operator requests a Retry or a ConfirmFromTally on the website.</summary>
    public long WebsiteRequest(int party, string guid, string kind, long entityId, string origin, long byUser)
    {
        if (Open(party, kind, entityId)) throw new InvalidOperationException("A request for this entry is already open.");
        var a = new AttemptRow
        {
            Id = Attempts.Count + 1, Party = party, Guid = guid, Kind = kind, EntityId = entityId, Origin = origin, Status = "Pending", From = "Website",
            RequestedBy = byUser, RequestedOnUtc = DateTime.UtcNow,
            No = Attempts.Where(x => x.Party == party && x.Kind == kind && x.EntityId == entityId).Select(x => x.No).DefaultIfEmpty(0).Max() + 1,
        };
        Attempts.Add(a);
        A(party, kind, entityId, a.Id, null, origin == "Retry" ? "RetryRequested" : "ConfirmRequested", null, "Pending");
        return a.Id;
    }

    /// <summary>A Supervisor / Manager / Super Admin approves a retry (never the requester: CK_TallyPushAttempt_NoSelfApproval).</summary>
    public void WebsiteApprove(long attemptId, long byUser)
    {
        var a = Attempts.First(x => x.Id == attemptId);
        if (a.RequestedBy == byUser) throw new InvalidOperationException("self-approval");
        a.ApprovedBy = byUser; a.ApprovedOnUtc = DateTime.UtcNow;
        A(a.Party, a.Kind, a.EntityId, a.Id, null, "RetryApproved", "Pending", "Pending");
    }

    public AttemptRow LastAttempt(string kind, long entityId) { return Attempts.Where(a => a.Kind == kind && a.EntityId == entityId).OrderByDescending(a => a.Id).FirstOrDefault(); }
}
