using System;
using System.Collections.Generic;
using System.IO;
using System.Xml.Serialization;

namespace TallySync
{
    /// <summary>
    /// Where the last fetch of one company stopped. Pass the values from your SQL tables
    /// (MAX(AlterID) and MAX(MasterID) of what you have loaded); the local file is only a fallback.
    ///
    /// Masters and vouchers have separate counters in Tally, so each has its own pair.
    /// </summary>
    [Serializable]
    public sealed class SyncPoint
    {
        public string CompanyGUID = "";
        public string CompanyName = "";
        /// <summary>masters with AlterID above this are fetched (0 = everything)</summary>
        public long MasterAlterID;
        /// <summary>masters with MasterID above this are "New", others "Changed"</summary>
        public long MasterMaxID;
        public long VoucherAlterID;
        public long VoucherMaxID;
        public DateTime? MastersFetchedOn;
        public DateTime? VouchersFetchedOn;

        public SyncPoint Copy() { return (SyncPoint)MemberwiseClone(); }

        public override string ToString()
        {
            return "Masters to AlterID " + MasterAlterID + ", vouchers to AlterID " + VoucherAlterID;
        }
    }

    /// <summary>Saves sync points in an XML file (one entry per company GUID).</summary>
    public sealed class SyncPointFile
    {
        readonly string path;
        static readonly object mu = new object();

        public SyncPointFile(string path) { this.path = path; }

        public string Path { get { return path; } }

        List<SyncPoint> ReadAll()
        {
            if (!File.Exists(path)) return new List<SyncPoint>();
            try
            {
                using (var f = File.OpenRead(path))
                    return (List<SyncPoint>)new XmlSerializer(typeof(List<SyncPoint>)).Deserialize(f) ?? new List<SyncPoint>();
            }
            catch (Exception ex)
            {
                throw new TallySyncException("The sync point file " + path + " cannot be read: " + ex.Message);
            }
        }

        /// <summary>The saved sync point, or a new one (fetch everything) if the company was never fetched.</summary>
        public SyncPoint Load(string companyGuid, string companyName)
        {
            lock (mu)
            {
                foreach (var s in ReadAll())
                    if (Util.EqualFold(s.CompanyGUID, companyGuid)) return s;
                return new SyncPoint { CompanyGUID = companyGuid, CompanyName = companyName };
            }
        }

        public void Save(SyncPoint sp)
        {
            lock (mu)
            {
                var all = ReadAll();
                all.RemoveAll(s => Util.EqualFold(s.CompanyGUID, sp.CompanyGUID));
                all.Add(sp);
                string dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path));
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                string tmp = path + ".tmp";
                using (var f = File.Create(tmp))
                    new XmlSerializer(typeof(List<SyncPoint>)).Serialize(f, all);
                if (File.Exists(path)) File.Delete(path);
                File.Move(tmp, path);
            }
        }
    }
}
