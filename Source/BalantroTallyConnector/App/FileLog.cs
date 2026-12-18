using System;
using System.IO;
using System.Text;

namespace BalantroConnector.App
{
    /// <summary>One text file per day in %LOCALAPPDATA%\BalantroConnector\Logs. Files older than 90 days are removed.</summary>
    public static class FileLog
    {
        static readonly object mu = new object();

        public static string Folder
        {
            get
            {
                var f = Path.Combine(Settings.Folder, "Logs");
                Directory.CreateDirectory(f);
                return f;
            }
        }

        public static string Today { get { return Path.Combine(Folder, "connector-" + DateTime.Today.ToString("yyyy-MM-dd") + ".log"); } }

        public static void Write(string line)
        {
            try
            {
                lock (mu) File.AppendAllText(Today, DateTime.Now.ToString("yyyy-MM-dd ") + line + Environment.NewLine, Encoding.UTF8);
            }
            catch { }
        }

        public static void Cleanup()
        {
            try
            {
                foreach (var f in Directory.GetFiles(Folder, "connector-*.log"))
                    if (File.GetLastWriteTime(f) < DateTime.Today.AddDays(-90)) File.Delete(f);
            }
            catch { }
        }
    }
}
