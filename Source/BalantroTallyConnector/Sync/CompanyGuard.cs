using System;
using BalantroConnector.Store;
using TallySync;

namespace BalantroConnector.Sync
{
    /// <summary>
    /// 1.7.0 (Phase 5.3 / 5.4, decisions M-05 / M-06):
    ///  - registry (script 23): a company is worked on only when it is registered to this client, with the same Tally GUID, on THIS
    ///    computer (one Connector per Tally host). Checked when the company is opened and again before every action
    ///  - company lock (script 22): one Connector at a time per company, as a lease (CompanyLockLeaseMinutes) so a crashed
    ///    Connector cannot block a company for ever
    /// Without the tables (an older database) both are skipped and the Connector behaves as 1.6.0.
    /// </summary>
    public sealed partial class Connector
    {
        /// <summary>config RequireCompanyRegistry (default true): with script 23 installed, an unregistered company is refused</summary>
        public bool RequireCompanyRegistry = true;
        /// <summary>config CompanyLockLeaseMinutes (default 180)</summary>
        public int CompanyLockLeaseMinutes = 180;

        /// <summary>1.7.1: renamed from "Companies" - that name is also the method Companies(CancellationToken) of Connector (C# error CS0102)</summary>
        ICompanyStore CompanyStore { get { return Db as ICompanyStore; } }

        void CheckRegistry(TallyCompany co, PartyInfo party)
        {
            var cs = CompanyStore;
            if (cs == null || !cs.RegistryInstalled()) return;
            string me = Environment.MachineName;
            var byGuid = cs.ActiveRegistrationByGuid(co.GUID);
            if (byGuid != null && byGuid.PartyId != party.Id)
                throw new TallySyncException("The Tally company \"" + co.Name + "\" (GUID " + co.GUID + ") is registered to another Balantro client (id " + byGuid.PartyId +
                                             "). Nothing was done. Check the company registry on the website (Tally Companies).");
            var reg = cs.ActiveRegistration(party.Id);
            if (reg == null)
            {
                if (RequireCompanyRegistry)
                    throw new TallySyncException("\"" + co.Name + "\" is not registered for " + party.Name + ". A Super Admin registers it on the website (Tally Companies) " +
                                                 "with this computer (" + me + ") as its Tally host. Nothing was done.");
                Info("Warning: \"" + co.Name + "\" is not registered (RequireCompanyRegistry = false).");
                return;
            }
            if (!Util.EqualFold(reg.CompanyGuid.Trim(), co.GUID.Trim()))
                throw new TallySyncException("The Tally company open in Tally (GUID " + co.GUID + ") is not the one registered for " + party.Name + " (GUID " + reg.CompanyGuid +
                                             "). Nothing was done. Open the right company in Tally, or ask a Super Admin to correct the registry.");
            if (!Util.EqualFold(reg.TallyHost.Trim(), me))
                throw new TallySyncException(party.Name + " is registered to the Tally host " + reg.TallyHost + "; this computer is " + me +
                                             ". One Connector per Tally host: use the Connector on " + reg.TallyHost + ", or ask a Super Admin to change the host. Nothing was done.");
            try { cs.RegistrySeen(reg.Id, me, ConnectorVersion, co.Name); }
            catch (Exception ex) { Info("Warning: the registry 'last seen' could not be written: " + ex.Message); }
        }

        /// <summary>true = this run holds the company lock (release it at the end). Throws when another Connector holds it.</summary>
        bool TakeCompanyLock(Session s, string action, SyncReport rep)
        {
            var cs = CompanyStore;
            if (cs == null || !cs.LocksInstalled()) return false;
            var holder = cs.TryLock(s.Party.Id, s.Company.GUID, Environment.MachineName, auth.Email, action, rep.RunId, CompanyLockLeaseMinutes);
            if (holder != null)
                throw new InvalidOperationException("Another Connector is working on " + s.Party.Name + ": " + holder + ". Nothing was done; try again when it has finished.");
            return true;
        }

        void ReleaseCompanyLock(Session s)
        {
            var cs = CompanyStore;
            if (cs == null) return;
            try { cs.ReleaseLock(s.Party.Id, s.Company.GUID, Environment.MachineName); }
            catch (Exception ex) { Info("Warning: the company lock could not be released (it expires by itself): " + ex.Message); }
        }
    }
}
