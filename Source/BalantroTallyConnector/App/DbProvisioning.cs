using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using BalantroConnector.Auth;
using BalantroConnector.Sync;
using BalantroConnector.UI;

namespace BalantroConnector.App
{
    /// <summary>
    /// 1.7.11: automatic provisioning of the central database connection. After a successful API login the Connector asks the
    /// Balantro server (POST api/v1/connector/database-config, with the login's bearer token) for the connection of the dedicated
    /// SQL login. The server decides (user type, IP whitelist, computer not blocked / approved) and keeps the password in its
    /// .env only. The answer is checked strictly here, Encrypt and TrustServerCertificate are forced ON, 'sa' is refused, the
    /// connection is tested with SELECT 1, and only then saved for this computer (LocalDbConfig, DPAPI LocalMachine).
    /// The password never appears in a message or in the log.
    /// </summary>
    public static class DbProvisioning
    {
        public sealed class Result
        {
            public bool Ok;
            public string ConnectionString = "";
            /// <summary>plain text for the operator (no password, no connection string)</summary>
            public string UserMessage = "";
            /// <summary>technical reason for the log (no password, no connection string)</summary>
            public string LogDetail = "";
        }

        public static int TimeoutSeconds = 20;

        /// <summary>Asks the server, checks the answer, builds the connection string. Never throws. Nothing is saved here.</summary>
        public static Result Request(AppConfig cfg, AuthSession session)
        {
            string url = cfg.DbProvisioningUrl;
            if (url == "")
                return Fail("The address of the Balantro server for the database setup is not known. Please contact your administrator.",
                            "DbProvisioningUrl is empty and could not be derived from LoginApiUrl.");
            if (session == null || !session.IsValid)
                return Fail("Your login has expired. Please log in again.", "no valid login session");
            string machineId = LocalDbConfig.MachineId;
            if (machineId == "")
                return Fail("The Connector could not prepare this computer (" + LocalDbConfig.Folder + "). Please contact your administrator.",
                            "machine id could not be created");

            string body = MiniJson.Object(new Dictionary<string, string>
            {
                { "machine_id", machineId }, { "machine_name", Environment.MachineName }, { "connector_version", Connector.ConnectorVersion },
            });
            int status;
            string answer;
            try { answer = Post(url, session.Token, body, out status); }
            catch (WebException ex)
            {
                return Fail("The Balantro server could not be reached. Check the internet / VPN connection, then click Retry.",
                            "POST " + url + " failed: " + ex.Status + " " + ex.Message);
            }
            catch (Exception ex)
            {
                return Fail("The Balantro server could not be reached. Check the internet / VPN connection, then click Retry.",
                            "POST " + url + " failed: " + ex.GetType().Name + " " + ex.Message);
            }

            object json;
            try { json = MiniJson.Parse(answer); }
            catch (Exception)
            {
                return Fail("The Balantro server gave an unexpected answer. Please try again later or contact your administrator.",
                            "HTTP " + status + ", answer is not JSON (" + Math.Min(answer.Length, 9999) + " characters)");
            }
            if (status != 200)
            {
                string code = MiniJson.Text(json, "code"), error = MiniJson.Text(json, "error");
                if (error == "") error = MiniJson.Text(json, "message");
                string user;
                if (status == 401) user = "Your login has expired. Please close the Connector and log in again.";
                else if (status == 429) user = "Too many attempts. Please wait one minute, then click Retry.";
                else if (status == 404) user = "The Balantro server does not offer the automatic database setup yet. Please contact your administrator.";
                else user = error != "" ? error : "The Balantro server refused the database setup (HTTP " + status + "). Please contact your administrator.";
                return Fail(user, "HTTP " + status + " code=" + (code == "" ? "-" : code) + " " + Short(error));
            }

            var data = MiniJson.Obj(json, "data");
            if (data == null) return Invalid("no 'data' object");
            string server = MiniJson.Text(data, "server").Trim();
            string portText = MiniJson.Text(data, "port").Trim();
            string database = MiniJson.Text(data, "database").Trim();
            string username = MiniJson.Text(data, "username").Trim();
            string password = MiniJson.Text(data, "password");
            int port;
            if (server == "" || server.Length > 253 || server.IndexOfAny(new[] { ';', '=', '"', '\'', ' ', '\t', '\r', '\n' }) >= 0) return Invalid("server missing or not a host name / IP");
            if (!int.TryParse(portText, NumberStyles.Integer, CultureInfo.InvariantCulture, out port) || port < 1 || port > 65535) return Invalid("port missing or out of range");
            string host, splitPort, splitError;
            if (!DbSettingsForm.SplitServer(server, port.ToString(CultureInfo.InvariantCulture), out host, out splitPort, out splitError) || host == "")
                return Invalid("server and port do not agree (" + (splitError ?? "empty host") + ")");
            if (database == "" || database.Length > 128) return Invalid("database missing");
            if (username == "" || username.Length > 128) return Invalid("username missing");
            if (string.Equals(username, "sa", StringComparison.OrdinalIgnoreCase)) return Invalid("the server offered the 'sa' login; refused (dedicated login required)");
            if (password == "") return Invalid("password missing");
            string encrypt = MiniJson.Text(data, "encrypt").Trim().ToLowerInvariant();
            if (encrypt == "false" || encrypt == "0")
                FileLog.Write("Provisioning: the server answered encrypt=false; ignored, Encrypt=True is always used.");

            var b = new SqlConnectionStringBuilder
            {
                DataSource = "tcp:" + host + "," + splitPort,   // host and port separately: never "host,1433,1433"
                InitialCatalog = database,
                IntegratedSecurity = false,
                UserID = username,
                Password = password,
                Encrypt = true,                                  // business rule 1.7.8: always encrypted
                TrustServerCertificate = true,                   // business rule 1.7.8: no certificate questions for operators
                ConnectTimeout = 30,
                ApplicationName = "BalantroTallyConnector",
            };
            return new Result
            {
                Ok = true, ConnectionString = b.ConnectionString,
                LogDetail = "received " + database + " on tcp:" + host + "," + splitPort + " (SQL login " + username + ") for machine " + machineId,
            };
        }

        /// <summary>
        /// Request, then SELECT 1 against the received connection, then save it for this computer. Nothing is saved unless the
        /// test succeeds. Never throws. On success cfg uses the new connection at once.
        /// </summary>
        public static Result ProvisionAndTest(AppConfig cfg, AuthSession session)
        {
            Result r;
            try { r = Request(cfg, session); }
            catch (Exception ex) { r = Fail("The database setup failed unexpectedly. Please click Retry or contact your administrator.", "unexpected: " + ex.GetType().Name + " " + ex.Message); }
            if (!r.Ok) { FileLog.Write("Database provisioning failed: " + r.LogDetail); return r; }

            int number;
            string error = DbStartupCheck.Test(r.ConnectionString, out number);
            if (error != null)
            {
                string label = Label(r.ConnectionString);
                FileLog.Write("Database provisioning: the received connection (" + label + ") does not work from this computer: " + error.Replace("\r\n", " "));
                return new Result
                {
                    UserMessage = "The connection to the central Balantro database could not be made from this computer.\r\n\r\n" + error,
                    LogDetail = "SELECT 1 failed (SQL error " + number + ") for " + label,
                };
            }
            var saveError = cfg.SaveConnectionString(r.ConnectionString);
            if (saveError != null)
            {
                // it works: use it for this session; it is provisioned again at the next start
                cfg.ConnectionString = r.ConnectionString;
                cfg.ConnectionMissing = false;
                cfg.ConnectionUnreadable = false;
                FileLog.Write("Database provisioning: connection works but could not be saved for this computer (" + saveError + "). Used for this session only.");
            }
            else FileLog.Write("Database connection provisioned and saved for this computer (" + cfg.ConnectionStore + "): " + r.LogDetail);
            r.ConnectionString = "";   // the caller uses cfg.ConnectionString
            return r;
        }

        /// <summary>SQL errors that mean "the saved credentials or database are no longer valid" (e.g. the password was changed on the server)</summary>
        public static bool IsCredentialProblem(int sqlNumber)
        {
            return sqlNumber == 18456 || sqlNumber == 18486 || sqlNumber == 18487 || sqlNumber == 18488 || sqlNumber == 4060;
        }

        static string Post(string url, string token, string body, out int status)
        {
            if (url.StartsWith("https:", StringComparison.OrdinalIgnoreCase))
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "POST";
            req.ContentType = "application/json";
            req.Accept = "application/json";
            req.Headers[HttpRequestHeader.Authorization] = "Bearer " + token;
            req.Headers[HttpRequestHeader.CacheControl] = "no-store";
            req.Timeout = req.ReadWriteTimeout = TimeoutSeconds * 1000;
            req.UserAgent = "BalantroTallyConnector/" + Connector.ConnectorVersion;
            req.AllowAutoRedirect = false;   // never follow a redirect with the bearer token
            var bytes = Encoding.UTF8.GetBytes(body);
            req.ContentLength = bytes.Length;
            using (var st = req.GetRequestStream()) st.Write(bytes, 0, bytes.Length);
            try
            {
                using (var resp = (HttpWebResponse)req.GetResponse())
                {
                    status = (int)resp.StatusCode;
                    return Read(resp);
                }
            }
            catch (WebException ex)
            {
                var resp = ex.Response as HttpWebResponse;
                if (resp == null) throw;
                using (resp)
                {
                    status = (int)resp.StatusCode;
                    return Read(resp);
                }
            }
        }

        static string Read(HttpWebResponse r)
        {
            using (var s = r.GetResponseStream())
            {
                if (s == null) return "";
                using (var rd = new StreamReader(s, Encoding.UTF8)) return rd.ReadToEnd();
            }
        }

        static Result Fail(string user, string log) { return new Result { UserMessage = user, LogDetail = log }; }

        static Result Invalid(string why)
        {
            return Fail("The Balantro server sent an incomplete or invalid database setup. Please contact your administrator.", "invalid provisioning answer: " + why);
        }

        static string Short(string s) { s = (s ?? "").Replace("\r", " ").Replace("\n", " "); return s.Length > 300 ? s.Substring(0, 300) + "..." : s; }

        static string Label(string cs)
        {
            try { var b = new SqlConnectionStringBuilder(cs); return b.InitialCatalog + " on " + b.DataSource + " (SQL login " + b.UserID + ")"; }
            catch (Exception) { return "(not readable)"; }
        }
    }
}
