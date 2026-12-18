using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace BalantroConnector.App
{
    /// <summary>
    /// 1.7.0 (M-05): the login of the dedicated Data Entry Operator SERVICE account used by the headless auto pull, kept in
    /// %LOCALAPPDATA%\BalantroConnector\service-login.dat of the Windows account the scheduled task runs as, encrypted with
    /// Windows DPAPI (CurrentUser): only that Windows account on that computer can read it. Saved only by /save-service-login
    /// after a successful login. The interactive window never uses it and still asks every user to log in.
    /// </summary>
    static class ServiceLogin
    {
        static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Balantro.TallyConnector.ServiceLogin.v1");
        static string FilePath { get { return Path.Combine(Settings.Folder, "service-login.dat"); } }

        public sealed class Creds { public string Email = "", Password = ""; }

        public static void Save(string email, string password)
        {
            var plain = Encoding.UTF8.GetBytes(email + "\n" + password);
            var enc = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);
            Array.Clear(plain, 0, plain.Length);
            var tmp = FilePath + ".tmp";
            File.WriteAllBytes(tmp, enc);
            if (File.Exists(FilePath)) File.Delete(FilePath);
            File.Move(tmp, FilePath);
        }

        public static Creds Load()
        {
            try
            {
                if (!File.Exists(FilePath)) return null;
                var plain = ProtectedData.Unprotect(File.ReadAllBytes(FilePath), Entropy, DataProtectionScope.CurrentUser);
                string s = Encoding.UTF8.GetString(plain);
                Array.Clear(plain, 0, plain.Length);
                int i = s.IndexOf('\n');
                if (i <= 0) return null;
                return new Creds { Email = s.Substring(0, i), Password = s.Substring(i + 1) };
            }
            catch (CryptographicException) { return null; }   // another Windows account or computer: not readable
        }

        public static bool Remove()
        {
            if (!File.Exists(FilePath)) return false;
            File.Delete(FilePath);
            return true;
        }
    }
}
