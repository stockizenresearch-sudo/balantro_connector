using System;
using BalantroConnector.Auth;

/// <summary>1.7.15: how long a connector login lasts after logging in to the (simulated) login API - run on 1.7.14 and 1.7.15.</summary>
public static class Probe1715
{
    public static string Run(int port)
    {
        var u = new AuthService("http://localhost:" + port + "/api/v1/emp_sign_in", new AuthPolicy()).Login("deo@demo.test", "Demo@123");
        return "session valid for " + Math.Round((u.ExpiresUtc - u.LoggedInUtc).TotalMinutes) + " minutes after login (MaxSessionHours default 8 = 480; the API token: expires_in 3600)";
    }
}
