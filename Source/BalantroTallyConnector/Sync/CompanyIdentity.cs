using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using BalantroConnector.Store;
using TallySync;

namespace BalantroConnector.Sync
{
    /// <summary>1.7.1: the result of comparing the company open in Tally with the company registered for the Balantro client.</summary>
    public enum CompanyMatchStatus
    {
        /// <summary>exactly one open company with that name, it has a GUID, and the GUID equals the registered GUID</summary>
        Match,
        /// <summary>the open company's GUID is not the registered one (or the registry and the client record disagree)</summary>
        Mismatch,
        /// <summary>Tally gave no GUID, or the client / registry row has no GUID</summary>
        MissingGuid,
        /// <summary>no Balantro client has this GUID, or (RequireCompanyRegistry) the client has no Active registration</summary>
        NotRegistered,
        /// <summary>more than one open company has the selected name, or another open company has the same GUID</summary>
        Ambiguous,
        /// <summary>the selected company is not open in Tally</summary>
        NotOpen,
        /// <summary>Tally did not answer</summary>
        TallyUnavailable,
        /// <summary>the check itself failed (database error, more than one client with this GUID, ...)</summary>
        Error,
        /// <summary>1.7.12: TallyPrime's current (selected) company is another company than the one chosen in the Connector</summary>
        NotSelectedInTally,
    }

    /// <summary>1.7.1: what the "Tally Company Information" box shows, and what Open / Run check before any data is read or written.</summary>
    public sealed class CompanyIdentityInfo
    {
        public string SelectedName = "";
        /// <summary>the company open in Tally (name and GUID exactly as Tally reported them; "" = not known)</summary>
        public string OpenName = "", OpenGuid = "";
        /// <summary>1.7.2: the GUID exactly as Tally sent it (not trimmed): what Copy GUID copies. OpenGuid is the trimmed value compared.</summary>
        public string OpenGuidRaw = "";
        /// <summary>how many companies are open in Tally (-1 = Tally did not answer)</summary>
        public int OpenCount = -1;
        /// <summary>the Balantro client (null = none found)</summary>
        public int? ClientId;
        public string ClientName = "", ClientGuid = "";
        /// <summary>the registered company: from the company registry (script 23), else the client record (users.guid)</summary>
        public string RegisteredName = "", RegisteredGuid = "", RegisteredSource = "";
        public CompanyMatchStatus Status = CompanyMatchStatus.Error;
        public string Message = "";
        /// <summary>information that does not block (name differs, registry not installed, host ...)</summary>
        public readonly List<string> Notes = new List<string>();
        /// <summary>MATCH, but the Tally name and the registered name differ (shown as a warning; does not block)</summary>
        public bool NamesDiffer;
        public DateTime CheckedAt = DateTime.Now;
        /// <summary>1.7.12: TallyPrime's current (selected) company at the time of the check ("" = TallyPrime did not say)</summary>
        public string TallySelectedName = "";
        /// <summary>1.7.12: the GUID the chosen company reported itself (request with SVCURRENTCOMPANY = that company); "" = not asked</summary>
        public string DirectGuid = "";

        /// <summary>Pull and Push are allowed only on MATCH.</summary>
        public bool Allowed { get { return Status == CompanyMatchStatus.Match; } }

        public string StatusText
        {
            get
            {
                switch (Status)
                {
                    case CompanyMatchStatus.Match: return "MATCH";
                    case CompanyMatchStatus.Mismatch: return "MISMATCH";
                    case CompanyMatchStatus.MissingGuid: return "MISSING GUID";
                    case CompanyMatchStatus.NotRegistered: return "NOT REGISTERED";
                    case CompanyMatchStatus.Ambiguous: return "AMBIGUOUS (several companies)";
                    case CompanyMatchStatus.NotOpen: return "COMPANY NOT OPEN";
                    case CompanyMatchStatus.TallyUnavailable: return "TALLY UNAVAILABLE";
                    case CompanyMatchStatus.NotSelectedInTally: return "OTHER COMPANY SELECTED IN TALLYPRIME";
                    default: return "CHECK FAILED";
                }
            }
        }

        public override string ToString()
        {
            return StatusText + ": open \"" + OpenName + "\" (GUID " + Show(OpenGuid) + "), registered \"" + RegisteredName + "\" (GUID " + Show(RegisteredGuid) + ", " +
                   (RegisteredSource == "" ? "no source" : RegisteredSource) + "). " + Message + (Notes.Count > 0 ? " Notes: " + string.Join(" ", Notes) : "") +
                   (TallySelectedName != "" ? " Selected in TallyPrime: \"" + TallySelectedName + "\"." : "") +
                   (DirectGuid != "" ? " GUID reported by the company itself: " + DirectGuid + "." : "");
        }

        internal static string Show(string guid) { return string.IsNullOrEmpty(guid) ? "(none)" : guid; }
    }

    /// <summary>1.7.1: Pull / Push refused because the company open in Tally is not the registered one. Nothing was read or written.</summary>
    public sealed class CompanyMismatchException : TallySyncException
    {
        public readonly CompanyIdentityInfo Info;
        public CompanyMismatchException(string msg, CompanyIdentityInfo info) : base(msg) { Info = info; }
    }

    /// <summary>
    /// 1.7.1: the comparison itself, without Tally or the database (so it can be tested on its own).
    /// It only reads what it is given; it never changes the registry or the client record.
    /// </summary>
    public static class CompanyIdentity
    {
        public static string Norm(string guid) { return (guid ?? "").Trim(); }
        public static bool SameGuid(string a, string b) { return Norm(a) != "" && Util.EqualFold(Norm(a), Norm(b)); }

        /// <summary>The single open company with this name, or null (none, or more than one).</summary>
        public static TallyCompany FindOpen(IList<TallyCompany> open, string name)
        {
            if (open == null) return null;
            var l = open.Where(c => Util.EqualFold((c.Name ?? "").Trim(), (name ?? "").Trim())).ToList();
            return l.Count == 1 ? l[0] : null;
        }

        /// <param name="selectedName">the company chosen on the screen (or of the session)</param>
        /// <param name="open">every company open in Tally (Tally's company list)</param>
        /// <param name="client">the Balantro client (of the session, or found by the GUID); null = none</param>
        /// <param name="registryInstalled">script 23 is installed</param>
        /// <param name="reg">the Active registration of the client (null = none)</param>
        /// <param name="regOfOpenGuid">the Active registration that holds the open GUID, any client (null = none)</param>
        /// <param name="requireRegistry">config RequireCompanyRegistry</param>
        /// <param name="machine">this computer (for the host note only; the host is enforced by CheckRegistry)</param>
        public static CompanyIdentityInfo Evaluate(string selectedName, IList<TallyCompany> open, PartyInfo client, bool registryInstalled, RegistryRow reg,
                                                   RegistryRow regOfOpenGuid, bool requireRegistry, string machine)
        {
            var i = new CompanyIdentityInfo { SelectedName = selectedName ?? "", OpenCount = open == null ? -1 : open.Count };
            if (client != null) { i.ClientId = client.Id; i.ClientName = client.Name ?? ""; i.ClientGuid = Norm(client.Guid); }
            if (registryInstalled && reg != null)
            {
                i.RegisteredName = reg.CompanyName ?? "";
                i.RegisteredGuid = Norm(reg.CompanyGuid);
                i.RegisteredSource = "company registry (Tally Companies)";
            }
            else if (client != null)
            {
                i.RegisteredName = client.Name ?? "";
                i.RegisteredGuid = Norm(client.Guid);
                i.RegisteredSource = "client record (users.guid)";
            }

            // ---- the company open in Tally
            if (open == null) return Set(i, CompanyMatchStatus.TallyUnavailable, "Tally did not answer, so the open company cannot be checked.");
            if (i.SelectedName.Trim() == "")
                return Set(i, CompanyMatchStatus.NotOpen, open.Count == 0 ? "No company is open in Tally." : "Choose the company (" + open.Count + " open in Tally).");
            var same = open.Where(c => Util.EqualFold((c.Name ?? "").Trim(), i.SelectedName.Trim())).ToList();
            if (same.Count == 0)
                return Set(i, CompanyMatchStatus.NotOpen, "\"" + i.SelectedName + "\" is not open in Tally" +
                                                         (open.Count > 0 ? " (open: " + string.Join("; ", open.Select(c => c.Name)) + ")." : " (no company is open)."));
            if (same.Count > 1)
                return Set(i, CompanyMatchStatus.Ambiguous, same.Count + " companies named \"" + i.SelectedName + "\" are open in Tally (GUIDs " +
                                                            string.Join(", ", same.Select(c => CompanyIdentityInfo.Show(Norm(c.GUID)))) + "). Close all but the right one in Tally.");
            var co = same[0];
            i.OpenName = co.Name ?? "";
            i.OpenGuidRaw = co.GUID ?? "";
            i.OpenGuid = Norm(co.GUID);
            if (i.OpenGuid == "") return Set(i, CompanyMatchStatus.MissingGuid, "Tally did not report a GUID for \"" + i.OpenName + "\".");
            var twins = open.Where(c => !ReferenceEquals(c, co) && SameGuid(c.GUID, i.OpenGuid)).ToList();
            if (twins.Count > 0)
                return Set(i, CompanyMatchStatus.Ambiguous, "Another open company has the same GUID " + i.OpenGuid + ": " + string.Join("; ", twins.Select(c => "\"" + c.Name + "\"")) +
                                                            ". A copy of a company keeps its GUID; close the copy in Tally.");
            if (open.Count > 1) i.Notes.Add(open.Count + " companies are open in Tally; only \"" + i.OpenName + "\" is checked and used.");

            // ---- the Balantro client and its registration
            if (client == null)
                return Set(i, CompanyMatchStatus.NotRegistered, "No Balantro client has the GUID " + i.OpenGuid + ". Nothing is registered automatically.");
            if (i.ClientGuid == "")
                return Set(i, CompanyMatchStatus.MissingGuid, "The Balantro client " + client + " has no GUID (users.guid is empty).");
            if (registryInstalled)
            {
                if (regOfOpenGuid != null && regOfOpenGuid.PartyId != client.Id)
                    return Set(i, CompanyMatchStatus.Mismatch, "The open company (GUID " + i.OpenGuid + ") is registered to another Balantro client (id " + regOfOpenGuid.PartyId + "), not to " + client + ".");
                if (reg == null)
                {
                    if (requireRegistry)
                        return Set(i, CompanyMatchStatus.NotRegistered, client + " has no Active company registration. A Super Admin registers it on the website (Tally Companies).");
                    i.Notes.Add("Not registered (RequireCompanyRegistry = false): compared with the client record (users.guid).");
                }
                else
                {
                    if (i.RegisteredGuid == "") return Set(i, CompanyMatchStatus.MissingGuid, "The registration of " + client + " has no company GUID.");
                    if (!SameGuid(i.RegisteredGuid, i.ClientGuid))
                        return Set(i, CompanyMatchStatus.Mismatch, "The registry GUID (" + i.RegisteredGuid + ") and the client record users.guid (" + i.ClientGuid + ") of " + client +
                                                                   " disagree. Neither is changed automatically; a Super Admin must correct them.");
                    if (!string.IsNullOrEmpty(machine) && Norm(reg.TallyHost) != "" && !Util.EqualFold(Norm(reg.TallyHost), machine))
                        i.Notes.Add("Registered Tally host is " + reg.TallyHost + "; this computer is " + machine + " (actions are refused here by the host check).");
                }
            }
            else i.Notes.Add("Company registry (script 23) is not installed: compared with the client record (users.guid).");

            if (!SameGuid(i.OpenGuid, i.RegisteredGuid))
                return Set(i, CompanyMatchStatus.Mismatch, "The open company \"" + i.OpenName + "\" has GUID " + i.OpenGuid + "; " + client + " is registered with GUID " + i.RegisteredGuid + ".");
            if (!Util.EqualFold(i.OpenName.Trim(), i.RegisteredName.Trim()))
            {
                i.NamesDiffer = true;
                i.Notes.Add("The names differ (Tally \"" + i.OpenName + "\", registered \"" + i.RegisteredName + "\"). The GUID matches, so Pull / Push are allowed; make sure this is the right company.");
            }
            return Set(i, CompanyMatchStatus.Match, "The open company is the registered company of " + client + ".");
        }

        static CompanyIdentityInfo Set(CompanyIdentityInfo i, CompanyMatchStatus st, string msg)
        {
            i.Status = st;
            i.Message = msg;
            return i;
        }
    }

    public sealed partial class Connector
    {
        /// <summary>1.7.1: the last company check of Open / Run (for the screen).</summary>
        public CompanyIdentityInfo LastCompanyCheck;

        /// <summary>
        /// 1.7.1: compares the company open in Tally with the registered company. READ-ONLY: one small request to Tally
        /// (the list of open companies) and reads of users / TallyCompanyRegistry. Nothing is written, not even the registry "last seen".
        /// session = null (before Connect): the client is looked up by the GUID of the open company.
        /// </summary>
        public CompanyIdentityInfo CompanyInfo(string companyName, Session session, CancellationToken ct)
        {
            RequireLogin(null);
            // 1.7.12: never the information of an earlier check: the list, TallyPrime's selected company and the chosen company's own
            // GUID are read from TallyPrime NOW, on every call (Refresh company, Connect, and before every Pull / Push)
            List<TallyCompany> open;
            try { open = Tally.Companies(ct); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                var u = CompanyIdentity.Evaluate(companyName, null, session != null ? session.Party : null, false, null, null, RequireCompanyRegistry, Environment.MachineName);
                u.Message = "Tally did not answer: " + ex.Message;
                return u;
            }
            string selectedInTally = null;
            TallyCompany direct = null;
            try
            {
                selectedInTally = ActiveCompanyCheck != ActiveCheckMode.Off ? Tally.Tally.ActiveCompanyName(ct) : null;
                // the GUID asked from the company itself (SVCURRENTCOMPANY = that company), not taken from the list of all companies
                if (CompanyIdentity.FindOpen(open, companyName) != null)
                {
                    try { direct = Tally.Tally.Company(ct, companyName); }
                    catch (OperationCanceledException) { throw; }
                    catch (TallyOfflineException) { throw; }
                    catch (Exception) { direct = null; }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                var u = CompanyIdentity.Evaluate(companyName, null, session != null ? session.Party : null, false, null, null, RequireCompanyRegistry, Environment.MachineName);
                u.Message = "Tally did not answer: " + ex.Message;
                return u;
            }
            var listed = CompanyIdentity.FindOpen(open, companyName);
            string listGuid = listed != null ? CompanyIdentity.Norm(listed.GUID) : "";
            string directGuid = direct != null ? CompanyIdentity.Norm(direct.GUID) : "";
            if (listed != null && directGuid != "" && !CompanyIdentity.SameGuid(listGuid, directGuid))
            {
                Info("Company check: TallyPrime's company list gave \"" + listed.Name + "\" the GUID " + CompanyIdentityInfo.Show(listGuid) +
                     "; the company itself reports " + directGuid + " (used).");
                open = open.Select(c => ReferenceEquals(c, listed) ? Clone(c, direct.GUID) : c).ToList();
            }
            else if (listed != null && listGuid == "" && directGuid != "")
                open = open.Select(c => ReferenceEquals(c, listed) ? Clone(c, direct.GUID) : c).ToList();

            CompanyIdentityInfo result;
            try
            {
                var co = CompanyIdentity.FindOpen(open, companyName);
                string guid = co != null ? CompanyIdentity.Norm(co.GUID) : "";
                // the session's client only while the session is for THIS company; else the client is found by the GUID read now
                bool sameCompany = session != null && Util.EqualFold((session.Company.Name ?? "").Trim(), (companyName ?? "").Trim());
                PartyInfo client = sameCompany ? session.Party : (guid != "" ? Db.FindParty(guid) : null);
                var cs = CompanyStore;
                bool installed = cs != null && cs.RegistryInstalled();
                RegistryRow reg = installed && client != null ? cs.ActiveRegistration(client.Id) : null;
                RegistryRow byGuid = installed && guid != "" ? cs.ActiveRegistrationByGuid(guid) : null;
                result = CompanyIdentity.Evaluate(companyName, open, client, installed, reg, byGuid, RequireCompanyRegistry, Environment.MachineName);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                result = new CompanyIdentityInfo { SelectedName = companyName ?? "", OpenCount = open.Count, Status = CompanyMatchStatus.Error, Message = "The company check failed: " + ex.Message };
                var co = CompanyIdentity.FindOpen(open, companyName);
                if (co != null) { result.OpenName = co.Name; result.OpenGuidRaw = co.GUID ?? ""; result.OpenGuid = CompanyIdentity.Norm(co.GUID); }
            }
            result.DirectGuid = directGuid;
            result.TallySelectedName = selectedInTally ?? "";
            // 1.7.12: the company chosen in the Connector must be the company selected in TallyPrime (when TallyPrime says which)
            if (ActiveCompanyCheck != ActiveCheckMode.Off)
            {
                if (selectedInTally == null)
                    result.Notes.Add("TallyPrime did not say which company is selected; the company chosen in the Connector is checked.");
                else if (!Util.EqualFold(selectedInTally.Trim(), (companyName ?? "").Trim()))
                {
                    string msg = "TallyPrime's selected company is \"" + selectedInTally + "\", but the Connector is set to \"" + companyName + "\".";
                    if (ActiveCompanyCheck == ActiveCheckMode.Block && result.Status != CompanyMatchStatus.TallyUnavailable)
                    {
                        result.Status = CompanyMatchStatus.NotSelectedInTally;
                        result.Message = msg + " Select the same company in TallyPrime and in the Connector, then click Refresh company. Pull and Push are blocked meanwhile.";
                    }
                    else result.Notes.Add(msg);
                }
            }
            return result;
        }

        /// <summary>1.7.12: how strictly the company chosen in the Connector must be TallyPrime's selected company (config TallyActiveCompanyCheck)</summary>
        public enum ActiveCheckMode { Off, Warn, Block }

        /// <summary>1.7.12: Block for the window (config, default); Off for the scheduled /auto-pull (its company is fixed and GUID-checked)</summary>
        public ActiveCheckMode ActiveCompanyCheck = ActiveCheckMode.Off;

        static TallyCompany Clone(TallyCompany c, string guid)
        {
            return new TallyCompany
            {
                Name = c.Name, GUID = guid ?? "", BooksFrom = c.BooksFrom, StartingFrom = c.StartingFrom, BooksFromRaw = c.BooksFromRaw,
                StartingFromRaw = c.StartingFromRaw, AltMstId = c.AltMstId, AltVchId = c.AltVchId,
            };
        }

        /// <summary>1.7.12: TallyPrime's selected company (null = TallyPrime did not say). Read-only.</summary>
        public string TallySelectedCompany(CancellationToken ct)
        {
            RequireLogin(null);
            return Tally.Tally.ActiveCompanyName(ct);
        }

        /// <summary>
        /// 1.7.1: the gate of Open and of every Pull / Push (Run with needTally). Anything but MATCH throws CompanyMismatchException;
        /// the caller then reads nothing more from Tally and writes nothing to Balantro (not even the run log).
        /// </summary>
        CompanyIdentityInfo RequireCompanyMatch(string companyName, Session session, string action, CancellationToken ct)
        {
            var info = CompanyInfo(companyName, session, ct);
            LastCompanyCheck = info;
            foreach (var n in info.Notes) Info("Company check: " + n);
            if (!info.Allowed)
                throw new CompanyMismatchException(action + " blocked - company check " + info.StatusText + ": " + info.Message +
                                                   " Nothing was read from Tally or written to Balantro. Use \"Refresh Company\" on tab 1 to check again.", info);
            Info("Company check MATCH: \"" + info.OpenName + "\" GUID " + info.OpenGuid + " = registered GUID (" + info.RegisteredSource + ").");
            return info;
        }
    }
}
