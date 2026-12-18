using System;
using System.Collections.Generic;

namespace BalantroConnector.Store
{
    /// <summary>
    /// 1.7.0 (Phase 5.3 / 5.4): the company registry (script 23), company locks and pull schedules (script 22).
    /// Every method works when the tables are missing: *Installed() says whether they exist (an old database keeps working as 1.6.0).
    /// </summary>
    public interface ICompanyStore
    {
        bool RegistryInstalled();
        /// <summary>The Active registration of the client, or null.</summary>
        RegistryRow ActiveRegistration(int partyId);
        /// <summary>The Active registration that holds this Tally company GUID (any client), or null.</summary>
        RegistryRow ActiveRegistrationByGuid(string companyGuid);
        void RegistrySeen(long registryId, string machine, string version, string tallyCompanyName);

        bool LocksInstalled();
        /// <summary>Takes the company lock (or renews it when this computer holds it). null = taken; otherwise who holds it.</summary>
        CompanyLockRow TryLock(int partyId, string companyGuid, string machine, string email, string action, long runId, int leaseMinutes);
        void ReleaseLock(int partyId, string companyGuid, string machine);

        /// <summary>The schedule of the client + company, or null (no row = automatic pull OFF).</summary>
        PullScheduleRow Schedule(int partyId, string companyGuid);
        void ScheduleRan(long scheduleId, string status, string message, string machine);
    }

    public sealed class RegistryRow
    {
        public long Id;
        public int PartyId;
        public string CompanyGuid = "", CompanyName = "", TallyHost = "";
    }

    public sealed class CompanyLockRow
    {
        public string Machine = "", Email = "", Action = "";
        public DateTime AcquiredUtc, ExpiresUtc;
        public override string ToString()
        {
            return Action + " on " + Machine + (Email != "" ? " (" + Email + ")" : "") + " since " + AcquiredUtc.ToLocalTime().ToString("dd-MM-yyyy HH:mm") +
                   ", lease until " + ExpiresUtc.ToLocalTime().ToString("dd-MM-yyyy HH:mm");
        }
    }

    public sealed class PullScheduleRow
    {
        public long Id;
        public bool Enabled, Masters, Vouchers, Stock;
        public int EveryMinutes;
        public TimeSpan? WindowFrom, WindowTo;
        public DateTime? LastRunUtc;

        /// <summary>Due now: ON, the interval has passed, and inside the optional window (local time of this computer; a window may cross midnight).</summary>
        public bool DueAt(DateTime nowUtc, DateTime nowLocal)
        {
            if (!Enabled) return false;
            if (LastRunUtc.HasValue && (nowUtc - LastRunUtc.Value).TotalMinutes < EveryMinutes - 1) return false;
            if (!WindowFrom.HasValue || !WindowTo.HasValue) return true;
            var t = nowLocal.TimeOfDay;
            return WindowFrom.Value < WindowTo.Value ? (t >= WindowFrom.Value && t < WindowTo.Value) : (t >= WindowFrom.Value || t < WindowTo.Value);
        }
    }
}
