using System;
using System.Collections.Generic;
using System.Linq;
using BalantroConnector.Store;

/// <summary>
/// 1.7.1: the company registry (script 23) and the company lock (script 22) in memory, for Test171.
/// Off by default (RegistryOn / LocksOn = false), so every older test sees a database without these tables, as before.
/// Every write is counted, so a test can prove that a refused action wrote nothing.
/// </summary>
public sealed partial class MemoryStore : ICompanyStore
{
    public bool RegistryOn, LocksOn;
    public readonly List<RegistryRow> Registry = new List<RegistryRow>();
    /// <summary>Status per registry row id (only "Active" rows are used, as in SqlStore)</summary>
    public readonly Dictionary<long, string> RegistryStatus = new Dictionary<long, string>();
    public int RegistrySeenCalls, LockCalls, ReleaseCalls;

    public bool RegistryInstalled() { return RegistryOn; }

    public RegistryRow ActiveRegistration(int partyId)
    {
        return Registry.Where(r => r.PartyId == partyId && Status(r) == "Active").Select(Copy).FirstOrDefault();
    }

    public RegistryRow ActiveRegistrationByGuid(string companyGuid)
    {
        string g = (companyGuid ?? "").Trim();
        return Registry.Where(r => Status(r) == "Active" && string.Equals(r.CompanyGuid.Trim(), g, StringComparison.OrdinalIgnoreCase)).Select(Copy).FirstOrDefault();
    }

    public void RegistrySeen(long registryId, string machine, string version, string tallyCompanyName) { RegistrySeenCalls++; }

    public bool LocksInstalled() { return LocksOn; }

    public CompanyLockRow TryLock(int partyId, string companyGuid, string machine, string email, string action, long runId, int leaseMinutes) { LockCalls++; return null; }

    public void ReleaseLock(int partyId, string companyGuid, string machine) { ReleaseCalls++; }

    public PullScheduleRow Schedule(int partyId, string companyGuid) { return null; }

    public void ScheduleRan(long scheduleId, string status, string message, string machine) { }

    /// <summary>The registry as text (to prove it was not changed).</summary>
    public string RegistryText()
    {
        return string.Join(" | ", Registry.Select(r => r.Id + "/" + r.PartyId + "/" + r.CompanyGuid + "/" + r.CompanyName + "/" + r.TallyHost + "/" + Status(r)));
    }

    string Status(RegistryRow r) { string s; return RegistryStatus.TryGetValue(r.Id, out s) ? s : "Active"; }

    static RegistryRow Copy(RegistryRow r) { return new RegistryRow { Id = r.Id, PartyId = r.PartyId, CompanyGuid = r.CompanyGuid, CompanyName = r.CompanyName, TallyHost = r.TallyHost }; }
}
