using System;
using System.Collections.Generic;
using System.Configuration;
using System.Data.SqlClient;
using System.Globalization;
using System.IO;
using System.Linq;
using BalantroConnector.Auth;

namespace BalantroConnector.App
{
    /// <summary>
    /// Everything that can be set without changing code, read from BalantroTallyConnector.exe.config
    /// (next to the exe). Change the file with Notepad and start the connector again.
    /// 1.7.10: the DATABASE CONNECTION is no longer kept in that file. It belongs to the computer and is kept, encrypted for it,
    /// in %ProgramData%\BalantroConnector\database.dat (LocalDbConfig). The .config file holds application settings only, is
    /// the same on every PC, and is never written with a connection or encrypted by the Connector.
    /// </summary>
    public sealed class AppConfig
    {
        /// <summary>
        /// 1.7.5: the central Balantro login API, used when the .config file does not set LoginApiUrl (or is missing), so a copied
        /// exe always reaches the login screen. The same value as the packaged App.config; a .config value still overrides it.
        /// </summary>
        public const string DefaultLoginApiUrl = "https://balantro.com/api/v1/emp_sign_in";
        /// <summary>the name of the settings file the build produces (next to BalantroTallyConnector.exe)</summary>
        public const string StandardConfigName = "BalantroTallyConnector.exe.config";
        /// <summary>1.7.10: the placeholder kept in the application settings file (never a real connection)</summary>
        public const string PlaceholderConnectionString = "Data Source=tcp:YOUR_SQL_SERVER,1433;Initial Catalog=Balantro;User ID=balantro_connector;Password=YOUR_PASSWORD;" +
                                                          "Encrypt=True;TrustServerCertificate=True;Connect Timeout=30;Application Name=BalantroTallyConnector";

        public string ConnectionString = "";
        public string LoginApiUrl = "";
        /// <summary>
        /// 1.7.11: the Balantro server endpoint that provisions the database connection after the login. Default: derived from
        /// LoginApiUrl (".../api/v1/emp_sign_in" -> ".../api/v1/connector/database-config"). Must be https.
        /// </summary>
        public string DbProvisioningUrl = "";
        public AuthPolicy Auth = new AuthPolicy();
        public string TallyHost = "localhost";
        public int TallyPort = 9000;
        public int SqlCommandTimeoutSeconds = 600;
        public int PushBatchSize = 50;
        // 1.3 speed settings
        public bool UseSavedState = true;
        public double DeletedCheckFullEveryHours = 24;
        /// <summary>1.7.13: non-accounting vouchers (orders, notes, memorandum, stock journal...): Off / Report (default) / Exclude</summary>
        public string NonAccountingMode = BalantroConnector.Sync.NonAccountingVouchers.ModeReport;
        public HashSet<string> NonAccountingBaseTypes = BalantroConnector.Sync.NonAccountingVouchers.ParseTypes(null);
        public bool NonAccountingPostDated = true;
        /// <summary>1.7.14: Exclude removes only what the ledger balances prove (see NonAccountingProof); false = 1.7.13 Exclude</summary>
        public bool NonAccountingRequireProof = true;
        public bool DailyStockEveryDay;
        public int DailyStockVerifyDays = 3;
        /// <summary>1.6.0: reconciliation compares the stock value of every day (All) instead of the opening day, month ends and the last day (MonthEnds, default)</summary>
        public bool ReconcileStockAllDays;
        /// <summary>1.6.0: difference rows saved per run (1 to 50,000; default 50,000). Lower only to test the truncation.</summary>
        public int ReconcileMaxItems = 50000;
        public bool TallyUtf8;
        public int BulkFromRows = 50;
        public long VoucherWindow = 5000;
        /// <summary>1.5: Push All also creates the ledgers made in the portal (false = only the Ledgers button does, an explicit choice)</summary>
        public bool PushAllIncludesLedgers;
        /// <summary>1.7.0 (P2a): Sales / Credit Notes are not sent with their number into a voucher type with Automatic numbering</summary>
        public bool BlockNumberedPushIntoAutomatic = true;
        /// <summary>1.7.0 (5.4): with script 23 installed, a company that is not registered (to this host) is refused</summary>
        public bool RequireCompanyRegistry = true;
        /// <summary>
        /// 1.7.12: the company chosen in the Connector window must be TallyPrime's selected (current) company. Block (default) = Connect,
        /// Pull and Push are refused while TallyPrime has another company selected; Warn = a note only; Off = not checked.
        /// The scheduled /auto-pull never uses it (its company is fixed and GUID-checked).
        /// </summary>
        public string TallyActiveCompanyCheck = "Block";
        /// <summary>1.7.0 (5.3): how long a company lock lasts if the Connector stops without releasing it</summary>
        public int CompanyLockLeaseMinutes = 180;
        /// <summary>1.5.1: financial years before Tally's start date checked for vouchers on Connect (0 = none)</summary>
        public int HistoryYears = 15;
        public readonly List<string> Problems = new List<string>();
        /// <summary>the "Balantro" connection string is not set yet (or cannot be used): the Database connection window asks for it AFTER the login</summary>
        public bool ConnectionMissing;
        /// <summary>
        /// 1.7.5: the connection string is in the .config file but cannot be used on this computer - typically the section was
        /// encrypted with Windows DPAPI on ANOTHER computer (the developer PC) and the file was copied ("Key not valid for use in
        /// specified state"). It no longer stops the start-up: the operator logs in, then enters the connection for this computer.
        /// </summary>
        public bool ConnectionUnreadable;
        public string ConnectionUnreadableReason = "";
        /// <summary>
        /// 1.7.7: WHY the connection counts as not set, and in WHICH file (no password): no "Balantro" entry (with the names
        /// that were found), an empty value, or the template placeholders still in Data Source / User ID / Password.
        /// </summary>
        public string ConnectionMissingDetail = "";
        /// <summary>1.7.10: where an unusable connection file of this computer was kept (Backup folder), or ""</summary>
        public string ConnectionBackupFile = "";
        public readonly List<string> Notes = new List<string>();

        public string ConfigFile { get { return AppDomain.CurrentDomain.SetupInformation.ConfigurationFile; } }
        /// <summary>1.7.10: where the database connection of this computer is kept</summary>
        public string ConnectionStore { get { return LocalDbConfig.FilePath; } }

        public string DatabaseLabel
        {
            get
            {
                try
                {
                    var b = new SqlConnectionStringBuilder(ConnectionString);
                    return b.InitialCatalog + " on " + b.DataSource + (b.IntegratedSecurity ? " (Windows login)" : " (SQL login " + b.UserID + ")");
                }
                catch (Exception) { return "(connection string not readable)"; }
            }
        }

        /// <summary>
        /// 1.7.5: call once at the very start, before any setting is read. When the exe was renamed (e.g. BalantroTallyConnector2.exe),
        /// .NET looks for "BalantroTallyConnector2.exe.config" and finds nothing; if the standard BalantroTallyConnector.exe.config is
        /// next to the exe, that file is used instead. Returns a note for the log, or null.
        /// </summary>
        public static string UseStandardConfigIfExeRenamed()
        {
            try
            {
                string current = AppDomain.CurrentDomain.SetupInformation.ConfigurationFile;
                if (File.Exists(current)) return null;
                string standard = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, StandardConfigName);
                if (!File.Exists(standard) || string.Equals(Path.GetFullPath(standard), Path.GetFullPath(current), StringComparison.OrdinalIgnoreCase)) return null;
                AppDomain.CurrentDomain.SetData("APP_CONFIG_FILE", standard);
                return "The exe was renamed; the settings are read from " + standard + " (expected " + Path.GetFileName(current) + ").";
            }
            catch (Exception ex) { return "The settings file could not be located: " + ex.Message; }
        }

        public static AppConfig Load()
        {
            var c = new AppConfig();
            if (!File.Exists(c.ConfigFile))
                c.Notes.Add("No settings file was found (" + c.ConfigFile + "): built-in defaults are used. Copy " + StandardConfigName + " of the installation package next to the exe.");
            var a = ConfigurationManager.AppSettings;
            // 1.7.10: the database connection of THIS computer (ProgramData, DPAPI LocalMachine). Never stops the start-up: missing or
            // unusable = asked for after the login. An unusable file has already been moved to the Backup folder by LocalDbConfig.
            var local = LocalDbConfig.Load();
            if (local.State == LocalDbConfig.State.Ok) c.ConnectionString = local.ConnectionString;
            else
            {
                if (local.State == LocalDbConfig.State.Missing && !LocalDbConfig.MigrationDone) c.MigrateFromExeConfig();
                if (c.ConnectionString == "")
                {
                    c.ConnectionMissing = true;   // asked for on screen after the login (Database connection window)
                    if (local.State == LocalDbConfig.State.Unusable)
                    {
                        c.ConnectionUnreadable = true;
                        c.ConnectionUnreadableReason = local.Reason;
                        c.ConnectionBackupFile = local.BackupFile;
                    }
                    else c.ConnectionMissingDetail = local.Reason;
                }
            }
            if (local.State == LocalDbConfig.State.Ok || LocalDbConfig.MigrationDone) c.CleanLegacySection();
            if (c.ConnectionString != "")
            {
                try
                {
                    var b = new SqlConnectionStringBuilder(c.ConnectionString);
                    if (!b.IntegratedSecurity && string.Equals(b.UserID, "sa", StringComparison.OrdinalIgnoreCase))
                        c.Notes.Add("The database connection logs in as 'sa'. Please use the dedicated login balantro_connector (rights on the Balantro tables only).");
                }
                catch (Exception) { }
            }
            c.LoginApiUrl = (a["LoginApiUrl"] ?? "").Trim();
            if (c.LoginApiUrl == "")
            {
                c.LoginApiUrl = DefaultLoginApiUrl;
                c.Notes.Add("LoginApiUrl is not set in the settings file: the central Balantro login " + DefaultLoginApiUrl + " is used.");
            }
            else if (!c.LoginApiUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase) && !c.LoginApiUrl.StartsWith("http://localhost", StringComparison.OrdinalIgnoreCase))
                c.Problems.Add("LoginApiUrl must start with https:// (passwords must not travel unencrypted).");
            c.DbProvisioningUrl = (a["DbProvisioningUrl"] ?? "").Trim();
            if (c.DbProvisioningUrl == "" && c.LoginApiUrl.EndsWith("/emp_sign_in", StringComparison.OrdinalIgnoreCase))
                c.DbProvisioningUrl = c.LoginApiUrl.Substring(0, c.LoginApiUrl.Length - "/emp_sign_in".Length) + "/connector/database-config";
            if (c.DbProvisioningUrl != "" && !c.DbProvisioningUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
                !c.DbProvisioningUrl.StartsWith("http://localhost", StringComparison.OrdinalIgnoreCase))
                c.Problems.Add("DbProvisioningUrl must start with https:// (the database password must not travel unencrypted).");
            var types = (a["AllowedUserTypes"] ?? "DataEntryOperator").Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).Where(x => x != "").ToArray();
            c.Auth.AllowedTypes = types.Length > 0 ? types : new[] { "DataEntryOperator" };
            c.Auth.RequireAssignedClient = Bool(a["RequireAssignedClient"], true);
            // 1.5.2: who may delete a financial year's pulled data (users.type); empty = nobody
            var admins = a["YearDataDeleteUserTypes"];
            c.Auth.AdminTypes = (admins ?? "DataEntryOperator").Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).Where(x => x != "").ToArray();
            // 1.5.2: who may run Full Data Delete (ALL years of a client); empty = nobody
            var full = a["FullDataDeleteUserTypes"];
            c.Auth.FullDeleteTypes = (full ?? "DataEntryOperator").Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).Where(x => x != "").ToArray();
            c.Auth.MaxSession = TimeSpan.FromHours(Num(a["MaxSessionHours"], 8, 1, 24));
            // 1.7.15: idle logout (optional keys; a 1.7.14 .config without them = 120 / 5 minutes); 0 = off
            c.Auth.IdleTimeout = TimeSpan.FromMinutes(Num(a["IdleLogoutMinutes"], 120, 0, 1440));
            c.Auth.IdleWarning = TimeSpan.FromMinutes(Num(a["IdleWarningMinutes"], 5, 0, 60));
            c.TallyHost = string.IsNullOrWhiteSpace(a["TallyHost"]) ? "localhost" : a["TallyHost"].Trim();
            c.TallyPort = (int)Num(a["TallyPort"], 9000, 1, 65535);
            c.SqlCommandTimeoutSeconds = (int)Num(a["SqlCommandTimeoutSeconds"], 600, 30, 7200);
            c.PushBatchSize = (int)Num(a["PushBatchSize"], 50, 1, 200);
            c.UseSavedState = Bool(a["UseSavedState"], true);
            c.DeletedCheckFullEveryHours = Num(a["DeletedCheckFullEveryHours"], 24, 0, 720);
            // 1.7.13 (optional keys; a 1.7.12 .config without them = Report: nothing is left out, the counts are reported)
            c.NonAccountingMode = BalantroConnector.Sync.NonAccountingVouchers.ParseMode(a["NonAccountingVouchers"], c.Notes);
            c.NonAccountingBaseTypes = BalantroConnector.Sync.NonAccountingVouchers.ParseTypes(a["NonAccountingBaseTypes"]);
            c.NonAccountingPostDated = Bool(a["NonAccountingPostDated"], true);
            c.NonAccountingRequireProof = Bool(a["NonAccountingRequireProof"], true);   // 1.7.14 (optional key)
            if (c.NonAccountingMode == BalantroConnector.Sync.NonAccountingVouchers.ModeExclude && c.NonAccountingRequireProof)
                c.Notes.Add("NonAccountingVouchers = Exclude (with proof): vouchers of the base types " + string.Join(", ", c.NonAccountingBaseTypes) +
                            (c.NonAccountingPostDated ? " and post-dated vouchers" : "") + " are removed only when Tally's ledger balances prove that Tally leaves them out.");
            else if (c.NonAccountingMode == BalantroConnector.Sync.NonAccountingVouchers.ModeExclude)
                c.Notes.Add("NonAccountingVouchers = Exclude WITHOUT proof (NonAccountingRequireProof = false): vouchers of the base types " + string.Join(", ", c.NonAccountingBaseTypes) +
                            (c.NonAccountingPostDated ? " and post-dated vouchers" : "") + " are not stored, and stored copies are removed at the next full check, even when Tally counts them.");
            var mode = (a["DailyStockMode"] ?? "Fast").Trim();
            c.DailyStockEveryDay = mode.Equals("EveryDay", StringComparison.OrdinalIgnoreCase);
            if (!c.DailyStockEveryDay && mode != "" && !mode.Equals("Fast", StringComparison.OrdinalIgnoreCase))
                c.Notes.Add("DailyStockMode \"" + mode + "\" is not Fast or EveryDay; Fast is used.");
            c.DailyStockVerifyDays = (int)Num(a["DailyStockVerifyDays"], 3, 0, 50);
            // 1.6.0 (optional key; a 1.5.x .config without it works unchanged)
            var rsd = (a["ReconcileStockDays"] ?? "MonthEnds").Trim();
            c.ReconcileStockAllDays = rsd.Equals("All", StringComparison.OrdinalIgnoreCase);
            if (!c.ReconcileStockAllDays && rsd != "" && !rsd.Equals("MonthEnds", StringComparison.OrdinalIgnoreCase))
                c.Notes.Add("ReconcileStockDays \"" + rsd + "\" is not MonthEnds or All; MonthEnds is used.");
            c.ReconcileMaxItems = (int)Num(a["ReconcileMaxItems"], 50000, 1, 50000);
            if (c.ReconcileMaxItems < 50000) c.Notes.Add("ReconcileMaxItems = " + c.ReconcileMaxItems + " (test value; the approved limit is 50000).");
            c.TallyUtf8 = Bool(a["TallyUtf8"], false);
            c.BulkFromRows = (int)Num(a["BulkSaveFromRows"], 50, 1, 1000000);
            c.VoucherWindow = (long)Num(a["VoucherWindow"], 5000, 100, 100000);
            // 1.7.10: ProtectConnectionString is no longer read: the connection is always encrypted for this computer (LocalDbConfig)
            c.PushAllIncludesLedgers = Bool(a["PushAllIncludesLedgers"], false);
            c.BlockNumberedPushIntoAutomatic = Bool(a["BlockNumberedPushIntoAutomatic"], true);
            c.RequireCompanyRegistry = Bool(a["RequireCompanyRegistry"], true);
            string act = (a["TallyActiveCompanyCheck"] ?? "Block").Trim();
            if (string.Equals(act, "Warn", StringComparison.OrdinalIgnoreCase)) c.TallyActiveCompanyCheck = "Warn";
            else if (string.Equals(act, "Off", StringComparison.OrdinalIgnoreCase)) c.TallyActiveCompanyCheck = "Off";
            else
            {
                if (act != "" && !string.Equals(act, "Block", StringComparison.OrdinalIgnoreCase))
                    c.Notes.Add("TallyActiveCompanyCheck \"" + act + "\" is not Block, Warn or Off: Block is used.");
                c.TallyActiveCompanyCheck = "Block";
            }
            c.CompanyLockLeaseMinutes = (int)Num(a["CompanyLockLeaseMinutes"], 180, 15, 1440);
            c.HistoryYears = (int)Num(a["HistoryYears"], 15, 0, 30);
            return c;
        }

        /// <summary>
        /// 1.7.7: null = a real connection string is there. Otherwise the reason (file name, entry names, which fields still hold a
        /// template placeholder) - never the password or the full connection string.
        /// </summary>
        static string MissingReason(ConnectionStringSettings cs, string file)
        {
            string where = " in " + file + (File.Exists(file) ? "" : " (this file does not exist)");
            string sideFile = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "App.config");
            string hint = File.Exists(sideFile)
                ? " Note: there is an App.config next to the exe. The Connector does not read App.config; it reads only " + Path.GetFileName(file) + "."
                : "";
            if (cs == null)
            {
                var names = new List<string>();
                try
                {
                    foreach (ConnectionStringSettings x in ConfigurationManager.ConnectionStrings)
                        if (!string.Equals(x.Name, "LocalSqlServer", StringComparison.OrdinalIgnoreCase)) names.Add("\"" + x.Name + "\"");   // LocalSqlServer comes from machine.config
                }
                catch (Exception) { }
                return "There is no connection string named \"Balantro\"" + where + "." +
                       (names.Count > 0 ? " Connection strings found: " + string.Join(", ", names) + " - the name must be exactly Balantro." : " The <connectionStrings> section has no entry.") + hint;
            }
            if (string.IsNullOrWhiteSpace(cs.ConnectionString)) return "The \"Balantro\" connection string is empty" + where + "." + hint;
            SqlConnectionStringBuilder b;
            try { b = new SqlConnectionStringBuilder(cs.ConnectionString); }
            catch (Exception) { return null; }   // not parsable: reported as unreadable by the caller (with the parser's message)
            var fields = new List<string>();
            if (IsPlaceholder(b.DataSource)) fields.Add("Data Source / Server");
            if (IsPlaceholder(b.InitialCatalog)) fields.Add("Initial Catalog / Database");
            if (!b.IntegratedSecurity && IsPlaceholder(b.UserID)) fields.Add("User ID");
            if (!b.IntegratedSecurity && IsPlaceholder(b.Password)) fields.Add("Password");
            if (fields.Count > 0)
                return "The \"Balantro\" connection string" + where + " still has the template placeholder (YOUR_...) in: " + string.Join(", ", fields) +
                       ". This is the template as it is distributed, not a configured connection." + hint;
            return null;
        }

        /// <summary>a template placeholder such as YOUR_SQL_SERVER, YOUR_LOGIN, YOUR_PASSWORD (the whole field, not a part of a real value)</summary>
        internal static bool IsPlaceholder(string v)
        {
            v = (v ?? "").Trim();
            if (v.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase)) v = v.Substring(4);
            int comma = v.IndexOf(',');
            if (comma >= 0) v = v.Substring(0, comma);   // "YOUR_SQL_SERVER,1433"
            return v.StartsWith("YOUR_", StringComparison.OrdinalIgnoreCase);
        }

        static bool Bool(string s, bool def)
        {
            if (string.IsNullOrWhiteSpace(s)) return def;
            s = s.Trim().ToLowerInvariant();
            return s == "true" || s == "yes" || s == "1";
        }

        static double Num(string s, double def, double min, double max)
        {
            double v;
            if (string.IsNullOrWhiteSpace(s) || !double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v)) return def;
            return Math.Max(min, Math.Min(max, v));
        }

        /// <summary>
        /// 1.7.10: saves the connection for THIS computer (encrypted, %ProgramData%\BalantroConnector\database.dat) and uses it from now
        /// on. Only called after a successful connection test. The application settings file is not touched. Returns null, or why not.
        /// </summary>
        public string SaveConnectionString(string connectionString)
        {
            var error = LocalDbConfig.Save(connectionString);
            if (error != null) return error;
            ConnectionString = connectionString;
            ConnectionMissing = false;
            ConnectionUnreadable = false;
            ConnectionUnreadableReason = "";
            ConnectionMissingDetail = "";
            ConnectionBackupFile = "";
            return null;
        }

        /// <summary>
        /// 1.7.10: one-time move of a connection that an older version kept in the application settings file (encrypted for THIS
        /// computer, or written there in plain text by an administrator) into the protected store of this computer. A section that
        /// cannot be decrypted here (copied from another computer, 0x8009000B) is never used. Runs at most once per computer.
        /// </summary>
        void MigrateFromExeConfig()
        {
            if (!File.Exists(ConfigFile)) return;   // nothing to look at (e.g. an exe without its .config): try again next time
            ConnectionStringSettings cs;
            try { cs = ConfigurationManager.ConnectionStrings["Balantro"]; }
            catch (Exception ex)
            {
                LocalDbConfig.MarkMigrationDone("not migrated: the old connection in " + ConfigFile + " cannot be read on this computer");
                Notes.Add("The old connection in " + Path.GetFileName(ConfigFile) + " cannot be used on this computer (" + ex.GetBaseException().Message.Trim() +
                          "). It was not used; the connection is entered again after the login.");
                return;
            }
            if (cs == null || MissingReason(cs, ConfigFile) != null)
            {
                LocalDbConfig.MarkMigrationDone("nothing to migrate (placeholder or no entry)");
                return;
            }
            try { new SqlConnectionStringBuilder(cs.ConnectionString); }
            catch (Exception)
            {
                LocalDbConfig.MarkMigrationDone("not migrated: the old connection is not a valid connection string");
                Notes.Add("The old connection in " + Path.GetFileName(ConfigFile) + " is not a valid connection string; it was not used.");
                return;
            }
            var error = LocalDbConfig.Save(cs.ConnectionString);
            ConnectionString = cs.ConnectionString;   // used for this start either way; tested with SELECT 1 before the main window opens
            if (error != null)
            {
                Notes.Add("The connection in " + Path.GetFileName(ConfigFile) + " could not be moved to the protected store of this computer: " + error +
                          " It is used for now and the move is tried again at the next start.");
                return;
            }
            LocalDbConfig.MarkMigrationDone("migrated");
            Notes.Add("The database connection was moved from " + ConfigFile + " to the protected store of this computer (" + LocalDbConfig.FilePath + ").");
            WritePlaceholderSection(false, "the connection was moved to " + LocalDbConfig.FilePath);   // no backup: it may hold the password in plain text
        }

        /// <summary>
        /// 1.7.10: the application settings file must never keep a machine-specific encrypted connection (it would travel with the file).
        /// An encrypted &lt;connectionStrings&gt; section is kept as a backup copy, then replaced by the plain placeholder. A real plain
        /// connection that is still in the file is ignored (the protected store is used) and reported in the log.
        /// </summary>
        void CleanLegacySection()
        {
            try
            {
                if (!File.Exists(ConfigFile)) return;
                var doc = new System.Xml.XmlDocument { PreserveWhitespace = true };
                doc.Load(ConfigFile);
                var sec = doc.DocumentElement == null ? null : doc.DocumentElement.SelectSingleNode("connectionStrings") as System.Xml.XmlElement;
                if (sec == null) return;
                if (sec.HasAttribute("configProtectionProvider") || sec.SelectSingleNode("EncryptedData") != null)
                {
                    WritePlaceholderSection(true, "an encrypted connection (from an older version or another computer) was removed");
                    return;
                }
                var add = sec.SelectSingleNode("add[@name='Balantro']") as System.Xml.XmlElement;
                if (add == null) return;
                SqlConnectionStringBuilder b;
                try { b = new SqlConnectionStringBuilder(add.GetAttribute("connectionString")); }
                catch (Exception) { return; }
                if (!IsPlaceholder(b.DataSource) && !IsPlaceholder(b.Password) && b.DataSource != "")
                    Notes.Add(Path.GetFileName(ConfigFile) + " still contains a database connection; it is ignored (this computer uses " + LocalDbConfig.FilePath +
                              "). To change the connection, use Database settings in the Connector. Remove the password from " + Path.GetFileName(ConfigFile) + ".");
            }
            catch (Exception ex) { Notes.Add("The settings file could not be checked for an old connection (" + ex.Message + ")."); }
        }

        /// <summary>replaces the &lt;connectionStrings&gt; section of the settings file by the plain placeholder (other settings untouched)</summary>
        void WritePlaceholderSection(bool backupFirst, string why)
        {
            try
            {
                string backup = backupFirst ? LocalDbConfig.BackupCopy(ConfigFile, "exe-config-before-cleaning") : "";
                var doc = new System.Xml.XmlDocument { PreserveWhitespace = true };
                doc.Load(ConfigFile);
                var sec = doc.DocumentElement.SelectSingleNode("connectionStrings") as System.Xml.XmlElement;
                if (sec == null) return;
                sec.RemoveAttribute("configProtectionProvider");
                sec.RemoveAll();
                var add = doc.CreateElement("add");
                add.SetAttribute("name", "Balantro");
                add.SetAttribute("connectionString", PlaceholderConnectionString);
                add.SetAttribute("providerName", "System.Data.SqlClient");
                sec.AppendChild(doc.CreateWhitespace("\r\n    "));
                sec.AppendChild(add);
                sec.AppendChild(doc.CreateWhitespace("\r\n  "));
                doc.Save(ConfigFile);
                ConfigurationManager.RefreshSection("connectionStrings");
                FileLog.Write("Settings file " + ConfigFile + ": " + why + "; the placeholder was written." + (backup != "" ? " Backup: " + backup : ""));
            }
            catch (Exception ex)
            {
                // e.g. no write permission in Program Files: harmless, the connection is taken from the protected store
                Notes.Add("The settings file " + ConfigFile + " could not be cleaned (" + ex.Message + "); it is not used for the database connection.");
            }
        }
    }
}
