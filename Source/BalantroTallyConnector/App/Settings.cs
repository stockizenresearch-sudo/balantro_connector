using System;
using System.IO;
using System.Xml.Serialization;

namespace BalantroConnector.App
{
    /// <summary>
    /// What the window remembers for this Windows user (%LOCALAPPDATA%\BalantroConnector\settings.xml):
    /// last company, year and login email. No password and no connection string is ever kept here;
    /// the connector's settings are in BalantroTallyConnector.exe.config.
    /// </summary>
    [Serializable]
    public sealed class Settings
    {
        public string LastCompany = "";
        public string LastYear = "";
        public string LastEmail = "";

        public static string Folder
        {
            get
            {
                var f = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BalantroConnector");
                Directory.CreateDirectory(f);
                return f;
            }
        }

        static string FilePath { get { return Path.Combine(Folder, "settings.xml"); } }

        public static Settings Load()
        {
            try
            {
                if (File.Exists(FilePath))
                    using (var f = File.OpenRead(FilePath)) return (Settings)new XmlSerializer(typeof(Settings)).Deserialize(f) ?? new Settings();
            }
            catch { }
            return new Settings();
        }

        public void Save()
        {
            var tmp = FilePath + ".tmp";
            using (var f = File.Create(tmp)) new XmlSerializer(typeof(Settings)).Serialize(f, this);
            if (File.Exists(FilePath)) File.Delete(FilePath);
            File.Move(tmp, FilePath);
        }
    }
}
