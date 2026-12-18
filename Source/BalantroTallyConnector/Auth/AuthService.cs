using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;

namespace BalantroConnector.Auth
{
    /// <summary>The logged-in Balantro user. The password is never kept; the token only in memory.</summary>
    public sealed class AuthSession
    {
        public long UserId;
        public string Email = "", Name = "", Type = "";
        public int Role;
        internal string Token = "";
        /// <summary>
        /// 1.7.15: the end of the connector session = login time + MaxSessionHours (.config). Until 1.7.14 it was also cut to the
        /// API token's own expiry (expires_in / JWT "exp" = the website's JWT_TTL, 60 minutes by default), so a Data Entry Operator
        /// who was working was asked to log in again 60 minutes after logging in. The token is used only right after the login
        /// (database provisioning); every action is authorised by RequireLogin against the users table. Inactivity is handled
        /// separately (IdleTracker: 120 minutes without mouse or keyboard input).
        /// </summary>
        public DateTime LoggedInUtc, ExpiresUtc;
        /// <summary>1.7.15: when the API token itself expires (only for API calls made with it; it no longer ends the session)</summary>
        public DateTime TokenExpiresUtc;

        public bool IsValid { get { return UserId > 0 && Token != "" && DateTime.UtcNow < ExpiresUtc; } }

        public override string ToString() { return Name + " <" + Email + "> (" + Type + ", user id " + UserId + ")"; }

        /// <summary>For tests only: a session as the login API would return it.</summary>
        public static AuthSession ForTest(long userId, string email, string type, TimeSpan validFor)
        {
            return new AuthSession { UserId = userId, Email = email, Name = email, Type = type, Token = "test", LoggedInUtc = DateTime.UtcNow, ExpiresUtc = DateTime.UtcNow + validFor,
                                     TokenExpiresUtc = DateTime.UtcNow + validFor };
        }
    }

    public sealed class AuthException : Exception
    {
        public AuthException(string message) : base(message) { }
    }

    /// <summary>What the connector requires of the logged-in user (from the .config file).</summary>
    public sealed class AuthPolicy
    {
        /// <summary>users.type values allowed to use the connector (default: DataEntryOperator only)</summary>
        public string[] AllowedTypes = { "DataEntryOperator" };
        /// <summary>the operator must be assigned to the client (clients_data_entry_operators)</summary>
        public bool RequireAssignedClient = true;
        /// <summary>the longest a login stays valid (1.7.15: no longer cut to the API token's expiry)</summary>
        public TimeSpan MaxSession = TimeSpan.FromHours(8);
        /// <summary>1.7.15: log out after this long without mouse / keyboard input in the connector (IdleLogoutMinutes; zero = never)</summary>
        public TimeSpan IdleTimeout = TimeSpan.FromMinutes(120);
        /// <summary>1.7.15: the warning before the idle logout (IdleWarningMinutes)</summary>
        public TimeSpan IdleWarning = TimeSpan.FromMinutes(5);

        public bool TypeAllowed(string type)
        {
            return AllowedTypes.Any(t => string.Equals(t.Trim(), (type ?? "").Trim(), StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// 1.5.2: users.type values that may delete a financial year's pulled data. 1.5.2.2 default: DataEntryOperator
        /// (development/testing phase; set YearDataDeleteUserTypes = SuperAdmin in the .config to restrict it later).
        /// Empty = nobody can delete. Being in this list never removes the client-assignment check for normal connector
        /// users (AllowedTypes); see ExemptFromAssignment.
        /// </summary>
        public string[] AdminTypes = { "DataEntryOperator" };

        public bool IsAdmin(string type)
        {
            return AdminTypes.Any(t => t.Trim() != "" && string.Equals(t.Trim(), (type ?? "").Trim(), StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>A type in either deletion list.</summary>
        public bool IsAnyAdmin(string type) { return IsAdmin(type) || IsFullDeleteAdmin(type); }

        /// <summary>
        /// 1.5.2.2: only an administrator type that is NOT a normal connector type (for example SuperAdmin when it is listed
        /// only in a deletion list) is exempt from the client assignment. A DataEntryOperator always needs the assignment,
        /// for every action including both deletions.
        /// </summary>
        public bool ExemptFromAssignment(string type) { return IsAnyAdmin(type) && !TypeAllowed(type); }

        /// <summary>1.5.2: users.type values that may run Full Data Delete (all years of a client). 1.5.2.2 default: DataEntryOperator.</summary>
        public string[] FullDeleteTypes = { "DataEntryOperator" };

        public bool IsFullDeleteAdmin(string type)
        {
            return FullDeleteTypes.Any(t => t.Trim() != "" && string.Equals(t.Trim(), (type ?? "").Trim(), StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>1.5.2: may log in = an allowed type or an admin type (either deletion list).</summary>
        public bool CanLogIn(string type) { return TypeAllowed(type) || IsAdmin(type) || IsFullDeleteAdmin(type); }

        /// <summary>The text of the refusal when a type may not log in.</summary>
        public string WhoMayLogIn()
        {
            return "Only " + string.Join(" / ", AllowedTypes) + " users can use the connector" +
                   (ExtraLoginTypes().Any() ? " (and " + string.Join(" / ", ExtraLoginTypes()) + " administrators)" : "");
        }

        /// <summary>Deletion-list types that are not normal connector types (they may log in only because of a deletion list).</summary>
        string[] ExtraLoginTypes()
        {
            return AdminTypes.Concat(FullDeleteTypes).Where(t => t.Trim() != "" && !TypeAllowed(t)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }
    }

    /// <summary>Login through the Balantro API (api/v1/emp_sign_in), the same call the old connector made.</summary>
    public sealed class AuthService
    {
        readonly string url;
        readonly AuthPolicy policy;
        public int TimeoutSeconds = 20;

        public AuthService(string loginUrl, AuthPolicy policy)
        {
            if (string.IsNullOrWhiteSpace(loginUrl)) throw new AuthException("LoginApiUrl is not set in BalantroTallyConnector.exe.config.");
            url = loginUrl.Trim();
            this.policy = policy;
        }

        public AuthSession Login(string email, string password)
        {
            email = (email ?? "").Trim();
            if (email == "" || string.IsNullOrEmpty(password)) throw new AuthException("Enter your email and password.");
            if (url.StartsWith("https:", StringComparison.OrdinalIgnoreCase))
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;   // .NET 4.5 does not offer TLS 1.2 by default

            string body = MiniJson.Object(new Dictionary<string, string> { { "email", email }, { "password", password } });
            int status;
            string answer = Post(body, out status);
            object json;
            try { json = MiniJson.Parse(answer); }
            catch (Exception) { throw new AuthException("The login server gave an answer that is not JSON (HTTP " + status + "). Check LoginApiUrl in the .config file."); }

            if (status != 200)
            {
                string msg = MiniJson.Text(json, "error");
                if (msg == "") msg = MiniJson.Text(json, "errors");
                if (msg == "") msg = MiniJson.Text(json, "message");
                throw new AuthException(msg != "" ? msg : "Login refused (HTTP " + status + ").");
            }
            var user = MiniJson.Obj(json, "user");
            string token = MiniJson.Text(json, "token");
            if (user == null || token == "" || !string.Equals(MiniJson.Text(json, "message"), "Login successful", StringComparison.OrdinalIgnoreCase))
                throw new AuthException("The login server did not confirm the login.");
            var s = new AuthSession
            {
                UserId = MiniJson.Long(user, "id"), Email = MiniJson.Text(user, "email"), Name = MiniJson.Text(user, "name"),
                Type = MiniJson.Text(user, "type"), Role = (int)MiniJson.Long(user, "role"), Token = token, LoggedInUtc = DateTime.UtcNow,
            };
            if (s.UserId <= 0) throw new AuthException("The login server did not return the user id.");
            if (!string.Equals(s.Email, email, StringComparison.OrdinalIgnoreCase)) throw new AuthException("The login server returned a different user.");
            if (!policy.CanLogIn(s.Type))
                throw new AuthException(policy.WhoMayLogIn() + ". You are logged in as '" + (s.Type == "" ? "unknown" : s.Type) + "'.");

            // 1.7.15: the session lasts MaxSession; the token's own expiry (expires_in or the JWT "exp") is kept apart and no longer
            // ends the session (it was the website's JWT_TTL - 60 minutes by default - and logged out operators who were working)
            s.ExpiresUtc = s.LoggedInUtc + policy.MaxSession;
            var tokenExp = s.ExpiresUtc;
            long sec = MiniJson.Long(json, "expires_in");
            if (sec > 0 && s.LoggedInUtc.AddSeconds(sec) < tokenExp) tokenExp = s.LoggedInUtc.AddSeconds(sec);
            var jwt = JwtExpiry(token);
            if (jwt.HasValue && jwt.Value < tokenExp) tokenExp = jwt.Value;
            s.TokenExpiresUtc = tokenExp;
            if (!s.IsValid) throw new AuthException("The login has already expired. Check the clock of this computer.");
            if (jwt.HasValue && jwt.Value <= s.LoggedInUtc) throw new AuthException("The login has already expired. Check the clock of this computer.");
            return s;
        }

        string Post(string body, out int status)
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "POST";
            req.ContentType = "application/json";
            req.Accept = "application/json";
            req.Timeout = req.ReadWriteTimeout = TimeoutSeconds * 1000;
            req.UserAgent = "BalantroTallyConnector/1.1";
            var bytes = Encoding.UTF8.GetBytes(body);
            try
            {
                req.ContentLength = bytes.Length;
                using (var st = req.GetRequestStream()) st.Write(bytes, 0, bytes.Length);
                using (var resp = (HttpWebResponse)req.GetResponse())
                {
                    status = (int)resp.StatusCode;
                    return Read(resp);
                }
            }
            catch (WebException ex)
            {
                var resp = ex.Response as HttpWebResponse;
                if (resp == null)
                    throw new AuthException("Cannot reach the login server (" + url + "): " + ex.Message + " Check the internet connection and LoginApiUrl.");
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

        /// <summary>The "exp" claim of a JWT (not verified here: the server verifies the token; this only stops a stale session early).</summary>
        static DateTime? JwtExpiry(string token)
        {
            try
            {
                var parts = token.Split('.');
                if (parts.Length != 3) return null;
                string p = parts[1].Replace('-', '+').Replace('_', '/');
                p = p.PadRight(p.Length + (4 - p.Length % 4) % 4, '=');
                var json = MiniJson.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(p)));
                long exp = MiniJson.Long(json, "exp");
                if (exp <= 0) return null;
                return new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(exp);
            }
            catch (Exception) { return null; }
        }
    }
}
