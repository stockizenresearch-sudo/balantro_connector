using System;
using System.Data.SqlClient;

namespace BalantroConnector.App
{
    /// <summary>
    /// Plain-language hints for the usual SQL Server connection errors (1.7.6: written for a REMOTE central SQL Server).
    /// Uses only the exception (SQL error number and message); the connection string and its password are never included.
    /// </summary>
    public static class SqlHelp
    {
        public static string Explain(Exception ex)
        {
            if (ex == null) return "";
            var baseEx = ex.GetBaseException();
            string msg = baseEx.Message;
            var sql = ex as SqlException ?? baseEx as SqlException;
            if (sql == null) return msg;   // not a SQL Server error (Tally, files, ...): the message as it is
            if (IsCertificateProblem(msg))
                // 1.7.8: the standard setting is TrustServerCertificate=True, so this appears only when a saved connection still has Trust = off
                return msg + "\r\n\r\nThe SQL Server's certificate was not accepted. The connection for this computer was saved with an older setting that checks the certificate. " +
                       "Ask the administrator to open Database settings, click \"Show advanced connection settings\", tick \"Trust server certificate\" " +
                       "(the standard setting since version 1.7.8) and Save. Encryption stays on.";
            switch (sql.Number)
            {
                case 11001:
                case 11004:
                    return msg + "\r\n\r\nThe SQL Server host name was not found (DNS). Check the Server name in Database settings, or use the server's IP address. " +
                           "If the server is reached through a VPN, connect the VPN first.";
                case 10060:
                    return msg + "\r\n\r\nNo answer from the SQL Server on that address and port (host unreachable or port blocked). Check:\r\n" +
                           "- Server and Port in Database settings (port 1433 unless the administrator set another one)\r\n" +
                           "- the VPN is connected, or this computer's public IP is on the server firewall's allow-list for that port\r\n" +
                           "- the SQL Server computer is running and the Windows firewall on it allows the port";
                case 10061:
                    return msg + "\r\n\r\nThe server was reached, but nothing accepts connections on that port. The SQL Server service may be stopped, TCP/IP may be " +
                           "disabled (SQL Server Configuration Manager > Protocols > TCP/IP), or it listens on another port.";
                case 2:
                case 53:
                case 40:
                case 26:
                case -1:
                    return msg + "\r\n\r\nThe SQL Server could not be reached. Check:\r\n" +
                           "- Server = the central SQL Server's host name or IP address, Port = its TCP port (e.g. 1433)\r\n" +
                           "- the VPN is connected, or this computer is on the server firewall's allow-list\r\n" +
                           "- on the server: SQL Server service running, TCP/IP enabled, remote connections allowed, firewall rule for the port\r\n" +
                           "- a named instance without a port also needs the SQL Server Browser service (UDP 1434); prefer a fixed port";
                case -2:
                    return msg + "\r\n\r\n" + Timeout;
                case 18456:
                    return msg + "\r\n\r\nLogin failed: the SQL user name or password is wrong, the login is disabled, or the server accepts only Windows logins " +
                           "(server Properties > Security > SQL Server and Windows Authentication mode). This is the DATABASE login, not your Balantro login.";
                case 18452:
                    return msg + "\r\n\r\nWindows login is not possible from this computer to that server. Use a SQL Server login.";
                case 18486:
                case 18487:
                case 18488:
                    return msg + "\r\n\r\nThe SQL login is locked or its password has expired or must be changed. Ask the administrator.";
                case 4060:
                    return msg + "\r\n\r\nThe database is not available to this login: the database name is wrong, the database is offline, or the login has no user in it.";
                case 4064:
                    return msg + "\r\n\r\nThe login's default database is not available. Ask the administrator to set its default database to the Balantro database.";
                case 233:
                case 10054:
                case 20:
                    return msg + "\r\n\r\nThe server closed the connection while connecting. Common causes: a TLS / encryption mismatch with the server, the server " +
                           "refusing the encryption setting, or a firewall / VPN interrupting the connection.";
                default:
                    return msg + " (SQL error " + sql.Number + ")";
            }
        }

        const string Timeout = "The connection timed out. The SQL Server is too slow to answer or the network is blocking it (VPN / firewall). " +
                               "Check the network, then Retry. If the server is far away, a longer timeout (Connect Timeout) can help.";

        static bool IsCertificateProblem(string msg)
        {
            return msg.IndexOf("certificate", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   msg.IndexOf("SSL Provider", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   msg.IndexOf("target principal name", StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }
}
