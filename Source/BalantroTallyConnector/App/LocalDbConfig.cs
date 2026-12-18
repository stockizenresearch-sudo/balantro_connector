using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace BalantroConnector.App
{
    /// <summary>
    /// 1.7.10: the database connection of THIS computer, kept apart from the application settings.
    ///
    /// File: %ProgramData%\BalantroConnector\database.dat (independent of the exe's name and folder). Content:
    ///   BalantroTallyConnector-DbConfig 1
    ///   Machine=PC-NAME          (plain, for diagnosis: "copied from another computer")
    ///   Saved=2026-12-01T10:00:00.0000000Z
    ///   Data=BASE64              (the connection string, encrypted with Windows DPAPI, DataProtectionScope.LocalMachine)
    ///
    /// DPAPI LocalMachine: the key is the Windows machine key of this computer. No key is stored or hard-coded; the fixed
    /// "Purpose" bytes are DPAPI's optional entropy (a label that ties the blob to this use), not a secret. Any Windows
    /// account of THIS computer (the window, or the scheduled /auto-pull account) can use it; another computer cannot.
    /// The password is never written in plain text, never logged and never shown.
    ///
    /// A file that cannot be used (copied from another computer, damaged, edited) is moved to the Backup folder, never
    /// silently used and never deleted; the operator then enters the connection again after the login.
    /// </summary>
    public static class LocalDbConfig
    {
        public enum State { Ok, Missing, Unusable }

        public sealed class LoadResult
        {
            public State State;
            public string ConnectionString = "";
            /// <summary>why the file cannot be used (no password, no connection string)</summary>
            public string Reason = "";
            /// <summary>where an unusable file was kept ("" = not moved)</summary>
            public string BackupFile = "";
            public string SavedOnMachine = "";
        }

        const string Header = "BalantroTallyConnector-DbConfig 1";
        static readonly byte[] Purpose = Encoding.UTF8.GetBytes("Balantro.TallyConnector.DatabaseConnection.v1");
        const int KeepBackups = 10;

        public static string Folder
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "BalantroConnector"); }
        }
        public static string FilePath { get { return Path.Combine(Folder, "database.dat"); } }
        public static string BackupFolder { get { return Path.Combine(Folder, "Backup"); } }
        static string MigratedMarker { get { return Path.Combine(Folder, "migrated-from-exe-config.txt"); } }

        /// <summary>
        /// 1.7.11: a stable identifier of THIS computer for automatic provisioning (dbo.ConnectorMachines on the server), kept in
        /// %ProgramData%\BalantroConnector\machine-id.txt as "GUID COMPUTERNAME". Not a secret. A file copied from another computer
        /// (other name) gets a new GUID, so two PCs never share one. Never throws; "" if it cannot be created.
        /// </summary>
        public static string MachineId
        {
            get
            {
                string path = Path.Combine(Folder, "machine-id.txt");
                try
                {
                    if (File.Exists(path))
                    {
                        var parts = File.ReadAllText(path, Encoding.UTF8).Trim().Split(new[] { ' ' }, 2);
                        Guid g;
                        if (parts.Length == 2 && Guid.TryParseExact(parts[0], "D", out g) &&
                            string.Equals(parts[1].Trim(), Environment.MachineName, StringComparison.OrdinalIgnoreCase))
                            return g.ToString("D");
                    }
                    EnsureFolder();
                    string id = Guid.NewGuid().ToString("D");
                    File.WriteAllText(path, id + " " + Environment.MachineName + "\r\n", new UTF8Encoding(false));
                    return id;
                }
                catch (Exception ex)
                {
                    FileLog.Write("The machine id could not be read or created in " + path + ": " + ex.Message);
                    return "";
                }
            }
        }

        /// <summary>true once the old exe.config connection was looked at for migration on this computer (successful or not)</summary>
        public static bool MigrationDone { get { return File.Exists(MigratedMarker); } }

        public static void MarkMigrationDone(string what)
        {
            try
            {
                EnsureFolder();
                File.WriteAllText(MigratedMarker, DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture) + " " + what + "\r\n", new UTF8Encoding(false));
            }
            catch (Exception ex) { FileLog.Write("The migration marker could not be written (" + ex.Message + ")."); }
        }

        /// <summary>Reads and decrypts the connection of this computer. Never throws.</summary>
        public static LoadResult Load()
        {
            var r = new LoadResult();
            string path = FilePath;
            try
            {
                if (!File.Exists(path))
                {
                    r.State = State.Missing;
                    r.Reason = "No database connection is saved on this computer yet.";
                    return r;
                }
            }
            catch (Exception ex)
            {
                r.State = State.Missing;
                r.Reason = "The folder " + Folder + " cannot be checked (" + ex.Message + ").";
                return r;
            }

            string[] lines;
            try { lines = File.ReadAllLines(path, Encoding.UTF8); }
            catch (UnauthorizedAccessException)
            {
                // not this Windows account's to read (permissions changed by hand): do not move it, it may be fine for others
                r.State = State.Unusable;
                r.Reason = "This Windows account (" + Environment.UserName + ") is not allowed to read " + path + ". Ask an administrator to check the folder permissions.";
                return r;
            }
            catch (Exception ex)
            {
                return Unusable(r, path, "The file " + path + " cannot be read (" + ex.Message + ").", false);
            }

            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (lines.Length == 0 || lines[0].Trim() != Header)
                return Unusable(r, path, "The file " + path + " is not a Connector database file (unknown format or damaged).", false);
            foreach (var line in lines.Skip(1))
            {
                int eq = line.IndexOf('=');
                if (eq > 0) values[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
            }
            string machine;
            values.TryGetValue("Machine", out machine);
            r.SavedOnMachine = machine ?? "";
            bool otherPc = r.SavedOnMachine != "" && !string.Equals(r.SavedOnMachine, Environment.MachineName, StringComparison.OrdinalIgnoreCase);

            string data;
            if (!values.TryGetValue("Data", out data) || data == "")
                return Unusable(r, path, "The file " + path + " has no encrypted connection (damaged).", otherPc);

            byte[] blob;
            try { blob = Convert.FromBase64String(data); }
            catch (FormatException) { return Unusable(r, path, "The encrypted connection in " + path + " is damaged.", otherPc); }

            byte[] plain = null;
            try
            {
                plain = ProtectedData.Unprotect(blob, Purpose, DataProtectionScope.LocalMachine);
                string cs = Encoding.UTF8.GetString(plain);
                var b = new SqlConnectionStringBuilder(cs);   // validates the syntax
                if (string.IsNullOrWhiteSpace(b.DataSource) || string.IsNullOrWhiteSpace(b.InitialCatalog))
                    return Unusable(r, path, "The saved database connection has no server or no database.", otherPc);
                r.State = State.Ok;
                r.ConnectionString = cs;
                return r;
            }
            catch (CryptographicException ex)
            {
                // 0x8009000B "Key not valid for use in specified state" = encrypted on another computer (or the machine key changed)
                string why = otherPc
                    ? "It was saved on the computer \"" + r.SavedOnMachine + "\" and copied to this one. Windows encrypts it for one computer only."
                    : "Windows cannot decrypt it on this computer (the file was copied from another computer, edited, or damaged).";
                return Unusable(r, path, why + " (" + ex.Message.Trim() + " HRESULT 0x" + ex.HResult.ToString("X8", CultureInfo.InvariantCulture) + ")", otherPc);
            }
            catch (Exception ex)
            {
                return Unusable(r, path, "The saved database connection is not valid (" + ex.GetType().Name + ").", otherPc);
            }
            finally
            {
                if (plain != null) Array.Clear(plain, 0, plain.Length);
            }
        }

        static LoadResult Unusable(LoadResult r, string path, string reason, bool otherPc)
        {
            r.State = State.Unusable;
            r.Reason = reason;
            r.ConnectionString = "";
            // keep the original (never deleted), out of the way, so the next start does not try it again (no loop)
            try
            {
                EnsureFolder();
                Directory.CreateDirectory(BackupFolder);
                string target = Path.Combine(BackupFolder, "database-unusable-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) +
                                                           (otherPc ? "-from-" + SafeName(r.SavedOnMachine) : "") + ".dat");
                File.Move(path, target);
                r.BackupFile = target;
                TrimBackups();
            }
            catch (Exception ex)
            {
                r.Reason += " (The file could not be moved to the backup folder: " + ex.Message + ")";
            }
            return r;
        }

        /// <summary>
        /// Encrypts the connection string for THIS computer and saves it (only call after a successful connection test).
        /// Returns null, or why it could not be saved. Never writes the password in plain text.
        /// </summary>
        public static string Save(string connectionString)
        {
            byte[] plain = null, check = null;
            string tmp = FilePath + ".tmp";
            try
            {
                new SqlConnectionStringBuilder(connectionString);   // never save something that is not a connection string
                EnsureFolder();
                plain = Encoding.UTF8.GetBytes(connectionString);
                byte[] enc = ProtectedData.Protect(plain, Purpose, DataProtectionScope.LocalMachine);
                check = ProtectedData.Unprotect(enc, Purpose, DataProtectionScope.LocalMachine);   // round trip before the file is replaced
                if (!check.SequenceEqual(plain)) return "The connection could not be encrypted correctly on this computer (DPAPI check failed). Nothing was saved.";
                var text = Header + "\r\n" +
                           "Machine=" + Environment.MachineName + "\r\n" +
                           "Saved=" + DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture) + "\r\n" +
                           "Data=" + Convert.ToBase64String(enc) + "\r\n";
                File.WriteAllText(tmp, text, new UTF8Encoding(false));
                if (File.Exists(FilePath))
                {
                    try { File.Replace(tmp, FilePath, null); }
                    catch (IOException) { File.Delete(FilePath); File.Move(tmp, FilePath); }
                    catch (PlatformNotSupportedException) { File.Delete(FilePath); File.Move(tmp, FilePath); }
                }
                else File.Move(tmp, FilePath);
                return null;
            }
            catch (UnauthorizedAccessException ex)
            {
                return "The connection could not be saved in " + Folder + ": access denied (" + ex.Message + "). Ask an administrator to give the Users group " +
                       "Modify permission on that folder (see ADMIN-SETUP).";
            }
            catch (Exception ex)
            {
                return "The connection could not be saved in " + Folder + ": " + ex.Message;
            }
            finally
            {
                if (plain != null) Array.Clear(plain, 0, plain.Length);
                if (check != null) Array.Clear(check, 0, check.Length);
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch (Exception) { }
            }
        }

        /// <summary>
        /// Creates %ProgramData%\BalantroConnector with its own permissions (no inheritance): SYSTEM and Administrators Full
        /// control, Users Modify (every operator account of this computer can save and repair the shared connection; accounts
        /// outside Users, e.g. Guests, have no access). Only applied when the folder is created.
        /// </summary>
        static void EnsureFolder()
        {
            string folder = Folder;
            if (Directory.Exists(folder)) return;
            try
            {
                var ds = new DirectorySecurity();
                ds.SetAccessRuleProtection(true, false);
                var inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
                ds.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
                ds.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
                ds.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.Modify, inherit, PropagationFlags.None, AccessControlType.Allow));
                Directory.CreateDirectory(folder, ds);
                FileLog.Write("Created " + folder + " (SYSTEM, Administrators: Full control; Users: Modify).");
            }
            catch (Exception ex)
            {
                FileLog.Write("The permissions of " + folder + " could not be set (" + ex.Message + "); the folder is created with the default ProgramData permissions.");
                Directory.CreateDirectory(folder);
            }
        }

        /// <summary>keeps a copy of a file in the Backup folder (never overwrites); returns the copy's path or ""</summary>
        public static string BackupCopy(string file, string label)
        {
            try
            {
                if (!File.Exists(file)) return "";
                EnsureFolder();
                Directory.CreateDirectory(BackupFolder);
                string target = Path.Combine(BackupFolder, SafeName(label) + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + Path.GetExtension(file));
                if (File.Exists(target)) return target;
                File.Copy(file, target);
                TrimBackups();
                return target;
            }
            catch (Exception ex)
            {
                FileLog.Write("Backup of " + file + " failed: " + ex.Message);
                return "";
            }
        }

        static void TrimBackups()
        {
            try
            {
                var old = new DirectoryInfo(BackupFolder).GetFiles().OrderByDescending(x => x.LastWriteTimeUtc).Skip(KeepBackups).ToList();
                foreach (var file in old) file.Delete();
            }
            catch (Exception) { }
        }

        static string SafeName(string s)
        {
            var sb = new StringBuilder();
            foreach (char ch in s ?? "") sb.Append(char.IsLetterOrDigit(ch) || ch == '-' || ch == '_' || ch == '.' ? ch : '_');
            return sb.Length == 0 ? "unknown" : sb.ToString();
        }
    }
}
