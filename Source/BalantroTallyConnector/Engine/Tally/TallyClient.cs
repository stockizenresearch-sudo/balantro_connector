using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;

namespace TallySync
{
    /// <summary>A company open in TallyPrime with its change counters.</summary>
    public sealed class TallyCompany
    {
        public string Name = "";
        public string GUID = "";
        public DateTime? BooksFrom;
        public DateTime? StartingFrom;
        /// <summary>1.5.1: BOOKSFROM and STARTINGFROM exactly as Tally sent them (for the log; "" = not sent)</summary>
        public string BooksFromRaw = "", StartingFromRaw = "";
        /// <summary>highest AlterID given to any master so far</summary>
        public long AltMstId;
        /// <summary>highest AlterID given to any voucher so far</summary>
        public long AltVchId;
        public override string ToString() { return Name; }
    }

    /// <summary>Tally's answer to an import (create) request.</summary>
    public sealed class ImportResult
    {
        public int Created, Altered, Combined, Ignored, Errors, Exceptions;
        public List<string> LineErrors = new List<string>();

        public bool Clean() { return Errors == 0 && Exceptions == 0 && LineErrors.Count == 0; }

        public string ErrorText()
        {
            if (LineErrors.Count > 0) return string.Join(" | ", LineErrors);
            if (Errors > 0 || Exceptions > 0) return "Tally reported " + (Errors + Exceptions) + " error(s) without details";
            return "";
        }
    }

    /// <summary>
    /// Talks to TallyPrime's HTTP port (XML over HTTP). Tally handles one request at a time,
    /// so all calls are serialised. Large answers are written to a temporary file and read as a stream.
    /// </summary>
    public sealed class TallyClient
    {
        readonly object mu = new object();

        public string Host = "localhost";
        public int Port = 9000;
        /// <summary>UTF-16 (default) keeps Indian-language names intact. Set true only if your Tally needs UTF-8.</summary>
        public bool Utf8;
        /// <summary>How long one request may take (large companies: several minutes).</summary>
        public int TimeoutMinutes = 15;

        public TallyClient() { }

        public TallyClient(string host, int port)
        {
            Host = string.IsNullOrEmpty(host) ? "localhost" : host;
            Port = port <= 0 ? 9000 : port;
        }

        public string Url { get { return "http://" + Host + ":" + Port; } }

        // ------------------------------------------------------------ transport

        /// <summary>Sends a request; returns the path of a temp file holding the answer (caller deletes it).</summary>
        public string PostRaw(CancellationToken ct, string body)
        {
            lock (mu)
            {
                ct.ThrowIfCancellationRequested();
                byte[] payload = Utf8 ? new UTF8Encoding(false).GetBytes(body) : new UnicodeEncoding(false, false).GetBytes(body);
                var req = (HttpWebRequest)WebRequest.Create(Url);
                req.Method = "POST";
                req.ContentType = Utf8 ? "text/xml; charset=utf-8" : "text/xml; charset=utf-16";
                req.Proxy = null;
                req.KeepAlive = false;
                req.Timeout = TimeoutMinutes * 60 * 1000;
                req.ReadWriteTimeout = TimeoutMinutes * 60 * 1000;
                req.ServicePoint.Expect100Continue = false;
                req.ContentLength = payload.Length;
                string tmp = null;
                using (ct.Register(() => { try { req.Abort(); } catch { } }))
                {
                    try
                    {
                        using (var rs = req.GetRequestStream()) rs.Write(payload, 0, payload.Length);
                        using (var resp = (HttpWebResponse)req.GetResponse())
                        {
                            tmp = Path.Combine(Path.GetTempPath(), "tallysync-" + Guid.NewGuid().ToString("N") + ".xml");
                            using (var f = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16))
                            using (var s = resp.GetResponseStream())
                                s.CopyTo(f, 1 << 16);
                        }
                        return tmp;
                    }
                    catch (WebException ex)
                    {
                        TryDelete(tmp);
                        ct.ThrowIfCancellationRequested();
                        var hr = ex.Response as HttpWebResponse;
                        if (hr != null) throw new Exception("Tally answered HTTP " + (int)hr.StatusCode);
                        string why = ex.Status == WebExceptionStatus.ConnectFailure
                            ? "connection refused. Is TallyPrime open, with Connectivity > 'TallyPrime acts as' = Server or Both, on this port?"
                            : ex.Status == WebExceptionStatus.Timeout ? "no answer in time" : ex.Message;
                        throw new TallyOfflineException("Cannot reach Tally at " + Url + ": " + why);
                    }
                    catch (IOException ex)
                    {
                        TryDelete(tmp);
                        ct.ThrowIfCancellationRequested();
                        throw new Exception("Reading Tally's answer failed: " + ex.Message);
                    }
                }
            }
        }

        /// <summary>Posts an export request and calls fn for every object inside &lt;COLLECTION&gt;.</summary>
        public void Stream(CancellationToken ct, string body, Action<Node> fn)
        {
            string path = PostRaw(ct, body);
            try
            {
                CheckTallyError(path);
                using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16))
                {
                    TallyXml.StreamObjects(f, "COLLECTION", n =>
                    {
                        ct.ThrowIfCancellationRequested();
                        fn(n);
                    });
                }
            }
            finally { TryDelete(path); }
        }

        /// <summary>Posts a request and parses the whole (small) answer.</summary>
        public Node Document(CancellationToken ct, string body)
        {
            string path = PostRaw(ct, body);
            try
            {
                CheckTallyError(path);
                using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                    return TallyXml.ParseDocument(f);
            }
            finally { TryDelete(path); }
        }

        static void TryDelete(string path)
        {
            if (path == null) return;
            try { File.Delete(path); } catch { }
        }

        /// <summary>Turns Tally's error envelopes into exceptions.</summary>
        static void CheckTallyError(string path)
        {
            string s;
            using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var r = TallyXml.OpenText(f))
            {
                var buf = new char[8192];
                int n = 0;
                while (n < buf.Length)
                {
                    int k = r.Read(buf, n, buf.Length - n);
                    if (k <= 0) break;
                    n += k;
                }
                s = new string(buf, 0, n);
            }
            int i = s.ToUpperInvariant().IndexOf("<LINEERROR>", StringComparison.Ordinal);
            if (i >= 0)
            {
                string rest = s.Substring(i + 11);
                int j = rest.ToUpperInvariant().IndexOf("</LINEERROR>", StringComparison.Ordinal);
                if (j >= 0) rest = rest.Substring(0, j);
                throw new TallySyncException("Tally: " + Util.Clean(rest));
            }
            if (s.Contains("Unknown Request")) throw new TallySyncException("Tally did not understand the request: " + Util.Clean(s));
        }

        // ------------------------------------------------------------ request builders

        const string CollName = "TSyncColl";

        /// <summary>An export of a TDL collection, with an optional filter formula and period.</summary>
        public static string CollectionRequest(string company, string type, string fetch, string filter, DateTime? from, DateTime? to)
        {
            var b = new StringBuilder();
            b.Append("<ENVELOPE><HEADER><VERSION>1</VERSION><TALLYREQUEST>Export</TALLYREQUEST><TYPE>Collection</TYPE><ID>");
            b.Append(CollName);
            b.Append("</ID></HEADER><BODY><DESC><STATICVARIABLES><SVEXPORTFORMAT>$$SysName:XML</SVEXPORTFORMAT>");
            if (!string.IsNullOrEmpty(company)) b.Append("<SVCURRENTCOMPANY>" + Util.Esc(company) + "</SVCURRENTCOMPANY>");
            if (from.HasValue) b.Append("<SVFROMDATE TYPE=\"Date\">" + Util.TallyDate(from.Value) + "</SVFROMDATE>");
            if (to.HasValue) b.Append("<SVTODATE TYPE=\"Date\">" + Util.TallyDate(to.Value) + "</SVTODATE>");
            b.Append("</STATICVARIABLES><TDL><TDLMESSAGE><COLLECTION NAME=\"" + CollName + "\" ISMODIFY=\"No\" ISFIXED=\"No\" ISINITIALIZE=\"No\" ISOPTION=\"No\" ISINTERNAL=\"No\">");
            b.Append("<TYPE>" + Util.Esc(type) + "</TYPE><FETCH>" + Util.Esc(fetch) + "</FETCH>");
            if (!string.IsNullOrEmpty(filter)) b.Append("<FILTER>TSyncFilter</FILTER>");
            b.Append("</COLLECTION>");
            if (!string.IsNullOrEmpty(filter)) b.Append("<SYSTEM TYPE=\"Formulae\" NAME=\"TSyncFilter\">" + Util.Esc(filter) + "</SYSTEM>");
            b.Append("</TDLMESSAGE></TDL></DESC></BODY></ENVELOPE>");
            return b.ToString();
        }

        /// <summary>
        /// Balantro connector: asks Tally for the NUMBER of vouchers dated in the period (all types, cancelled and optional
        /// included), without sending the vouchers themselves. Answer: one COMPANY object with TSCOUNT.
        /// </summary>
        public static string VoucherCountRequest(string company, DateTime from, DateTime to)
        {
            var b = new StringBuilder();
            b.Append("<ENVELOPE><HEADER><VERSION>1</VERSION><TALLYREQUEST>Export</TALLYREQUEST><TYPE>Collection</TYPE><ID>TSyncCountColl</ID></HEADER>");
            b.Append("<BODY><DESC><STATICVARIABLES><SVEXPORTFORMAT>$$SysName:XML</SVEXPORTFORMAT>");
            if (!string.IsNullOrEmpty(company)) b.Append("<SVCURRENTCOMPANY>" + Util.Esc(company) + "</SVCURRENTCOMPANY>");
            b.Append("<SVFROMDATE TYPE=\"Date\">" + Util.TallyDate(from) + "</SVFROMDATE><SVTODATE TYPE=\"Date\">" + Util.TallyDate(to) + "</SVTODATE>");
            b.Append("</STATICVARIABLES><TDL><TDLMESSAGE>");
            b.Append("<COLLECTION NAME=\"TSyncCountColl\" ISMODIFY=\"No\"><TYPE>Company</TYPE><FILTER>TSyncCountCo</FILTER>" +
                     "<NATIVEMETHOD>Name</NATIVEMETHOD><METHOD>TSCount : $$NumItems:TSyncCountVch</METHOD></COLLECTION>");
            b.Append("<COLLECTION NAME=\"TSyncCountVch\" ISMODIFY=\"No\"><TYPE>Voucher</TYPE><FETCH>AlterID</FETCH>" +
                     "<FILTER>TSyncCountDate</FILTER></COLLECTION>");
            b.Append("<SYSTEM TYPE=\"Formulae\" NAME=\"TSyncCountCo\">$Name = " + Util.Esc(Util.TdlQuote(company)) + "</SYSTEM>");
            b.Append("<SYSTEM TYPE=\"Formulae\" NAME=\"TSyncCountDate\">$Date &gt;= $$Date:\"" + from.ToString("d-MMM-yyyy", Util.Inv) +
                     "\" AND $Date &lt;= $$Date:\"" + to.ToString("d-MMM-yyyy", Util.Inv) + "\"</SYSTEM>");
            b.Append("</TDLMESSAGE></TDL></DESC></BODY></ENVELOPE>");
            return b.ToString();
        }

        /// <summary>The voucher count of VoucherCountRequest, or null when Tally did not give one (then the caller does the full check).</summary>
        public long? VoucherCount(CancellationToken ct, string company, DateTime from, DateTime to)
        {
            long? n = null;
            try
            {
                Stream(ct, VoucherCountRequest(company, from, to), node =>
                {
                    string v = node.Val("TSCOUNT");
                    long x;
                    if (v != "" && long.TryParse(Util.LeadingNumber(v), out x)) n = x;
                });
            }
            catch (OperationCanceledException) { throw; }
            catch (TallyOfflineException) { throw; }
            catch (Exception) { return null; }
            return n;
        }

        /// <summary>An export of one of Tally's own reports (for example "Bills Receivable").</summary>
        public static string ReportRequest(string company, string report, DateTime? from, DateTime? to)
        {
            var b = new StringBuilder();
            b.Append("<ENVELOPE><HEADER><VERSION>1</VERSION><TALLYREQUEST>Export</TALLYREQUEST><TYPE>Data</TYPE><ID>" + Util.Esc(report) + "</ID></HEADER>");
            b.Append("<BODY><DESC><STATICVARIABLES><SVEXPORTFORMAT>$$SysName:XML</SVEXPORTFORMAT>");
            if (!string.IsNullOrEmpty(company)) b.Append("<SVCURRENTCOMPANY>" + Util.Esc(company) + "</SVCURRENTCOMPANY>");
            if (from.HasValue) b.Append("<SVFROMDATE TYPE=\"Date\">" + Util.TallyDate(from.Value) + "</SVFROMDATE>");
            if (to.HasValue) b.Append("<SVTODATE TYPE=\"Date\">" + Util.TallyDate(to.Value) + "</SVTODATE>");
            b.Append("</STATICVARIABLES></DESC></BODY></ENVELOPE>");
            return b.ToString();
        }

        public static string ImportRequest(string company, string report, string objects)
        {
            var b = new StringBuilder();
            b.Append("<ENVELOPE><HEADER><TALLYREQUEST>Import Data</TALLYREQUEST></HEADER><BODY><IMPORTDATA><REQUESTDESC><REPORTNAME>");
            b.Append(report);
            b.Append("</REPORTNAME><STATICVARIABLES><SVCURRENTCOMPANY>" + Util.Esc(company) + "</SVCURRENTCOMPANY></STATICVARIABLES>");
            b.Append("</REQUESTDESC><REQUESTDATA><TALLYMESSAGE xmlns:UDF=\"TallyUDF\">");
            b.Append(objects);
            b.Append("</TALLYMESSAGE></REQUESTDATA></IMPORTDATA></BODY></ENVELOPE>");
            return b.ToString();
        }

        // ------------------------------------------------------------ companies

        const string CompanyFetch = "Name, GUID, BooksFrom, StartingFrom, AltMstId, AltVchId";

        static TallyCompany CompanyFrom(Node n)
        {
            return new TallyCompany
            {
                Name = ObjName(n), GUID = n.Val("GUID"), BooksFrom = Util.ParseDate(n.Val("BOOKSFROM")),
                StartingFrom = Util.ParseDate(n.Val("STARTINGFROM")),
                BooksFromRaw = n.Val("BOOKSFROM"), StartingFromRaw = n.Val("STARTINGFROM"),
                AltMstId = Util.Atoi64(n.Val("ALTMSTID")), AltVchId = Util.Atoi64(n.Val("ALTVCHID")),
            };
        }

        /// <summary>Companies currently open in Tally.</summary>
        public List<TallyCompany> Companies(CancellationToken ct)
        {
            var o = new List<TallyCompany>();
            Stream(ct, CollectionRequest("", "Company", CompanyFetch, "", null, null), n =>
            {
                var c = CompanyFrom(n);
                if (c.Name != "") o.Add(c);
            });
            return o;
        }

        /// <summary>
        /// 1.7.12: asks TallyPrime which of the loaded companies is its CURRENT (selected) company. No SVCURRENTCOMPANY is sent,
        /// so ##SVCurrentCompany is TallyPrime's own current company; each loaded company answers TSACTIVE = Yes / No.
        /// Read-only, one small request.
        /// </summary>
        public static string ActiveCompanyRequest()
        {
            var b = new StringBuilder();
            b.Append("<ENVELOPE><HEADER><VERSION>1</VERSION><TALLYREQUEST>Export</TALLYREQUEST><TYPE>Collection</TYPE><ID>TSyncActiveColl</ID></HEADER>");
            b.Append("<BODY><DESC><STATICVARIABLES><SVEXPORTFORMAT>$$SysName:XML</SVEXPORTFORMAT></STATICVARIABLES><TDL><TDLMESSAGE>");
            b.Append("<COLLECTION NAME=\"TSyncActiveColl\" ISMODIFY=\"No\"><TYPE>Company</TYPE><NATIVEMETHOD>Name</NATIVEMETHOD><NATIVEMETHOD>GUID</NATIVEMETHOD>" +
                     "<METHOD>TSActive : $$IsEqual:$Name:##SVCurrentCompany</METHOD></COLLECTION>");
            b.Append("</TDLMESSAGE></TDL></DESC></BODY></ENVELOPE>");
            return b.ToString();
        }

        /// <summary>
        /// 1.7.12: the name of TallyPrime's current (selected) company, or null when TallyPrime does not say (no company marked, more
        /// than one marked, or the request is not understood). Throws TallyOfflineException when Tally cannot be reached.
        /// </summary>
        public string ActiveCompanyName(CancellationToken ct)
        {
            var marked = new List<string>();
            try
            {
                Stream(ct, ActiveCompanyRequest(), n =>
                {
                    string name = ObjName(n);
                    string flag = n.Val("TSACTIVE").Trim();
                    if (name != "" && (Util.EqualFold(flag, "Yes") || flag == "1" || Util.EqualFold(flag, "True"))) marked.Add(name);
                });
            }
            catch (OperationCanceledException) { throw; }
            catch (TallyOfflineException) { throw; }
            catch (Exception) { return null; }
            return marked.Count == 1 ? marked[0] : null;
        }

        /// <summary>One company with its current change counters (a very small request).</summary>
        public TallyCompany Company(CancellationToken ct, string name)
        {
            TallyCompany found = null;
            Stream(ct, CollectionRequest(name, "Company", CompanyFetch, "$Name = " + Util.TdlQuote(name), null, null), n =>
            {
                if (Util.EqualFold(ObjName(n), name)) found = CompanyFrom(n);
            });
            if (found == null) throw new TallySyncException("Company \"" + name + "\" is not open in Tally.");
            return found;
        }

        // ------------------------------------------------------------ import

        /// <summary>Sends objects to Tally and reads the created / error counts.</summary>
        public ImportResult Import(CancellationToken ct, string body)
        {
            var r = new ImportResult();
            string path = PostRaw(ct, body);
            try
            {
                Node doc;
                try
                {
                    using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                        doc = TallyXml.ParseDocument(f);
                }
                catch (Exception ex) { throw new Exception("Unreadable answer from Tally: " + ex.Message); }
                bool found = false;
                Action<Node> walk = null;
                walk = n =>
                {
                    int v = (int)Util.Atoi64(n.Text);
                    switch (n.Name.ToUpperInvariant())
                    {
                        case "CREATED": r.Created = v; found = true; break;
                        case "ALTERED": r.Altered = v; break;
                        case "COMBINED": r.Combined = v; break;
                        case "IGNORED": r.Ignored = v; break;
                        case "ERRORS": r.Errors = v; found = true; break;
                        case "EXCEPTIONS": r.Exceptions = v; break;
                        case "LINEERROR":
                            var t = Util.Clean(n.Text);
                            if (t != "") r.LineErrors.Add(t);
                            break;
                    }
                    foreach (var k in n.Kids) walk(k);
                };
                walk(doc);
                if (!found && r.LineErrors.Count == 0) r.LineErrors.Add("Tally's answer had no import result");
                return r;
            }
            finally { TryDelete(path); }
        }

        // ------------------------------------------------------------ helpers

        /// <summary>The object's name: NAME attribute, NAME field or first entry of NAME.LIST.</summary>
        public static string ObjName(Node n)
        {
            var v = n.Attr("NAME");
            if (v != "") return v;
            v = n.Val("NAME");
            if (v != "") return v;
            foreach (var l in n.List("NAME"))
                if (l.Kids.Count > 0) return Util.Clean(l.Kids[0].Text);
            return "";
        }

        /// <summary>All names of an object: its name and its aliases (LANGUAGENAME.LIST / NAME.LIST).</summary>
        public static List<string> AllNames(Node n)
        {
            var o = new List<string>();
            Action<string> add = s =>
            {
                s = Util.Clean(s);
                if (s == "") return;
                foreach (var x in o) if (Util.EqualFold(x, s)) return;
                o.Add(s);
            };
            add(ObjName(n));
            foreach (var lang in n.List("LANGUAGENAME"))
                foreach (var nl in lang.List("NAME"))
                    foreach (var k in nl.Kids) add(k.Text);
            foreach (var nl in n.List("NAME"))
                foreach (var k in nl.Kids) add(k.Text);
            return o;
        }
    }
}
