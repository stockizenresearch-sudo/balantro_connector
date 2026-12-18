using System;
using System.Security.Principal;

namespace BalantroConnector.App
{
    /// <summary>
    /// 1.7.11: Database settings are a maintenance tool for administrators, not part of the operator workflow. They are available
    /// only when the Connector runs ELEVATED as a Windows administrator of this PC ("Run as administrator"; with UAC a normal start
    /// of an administrator account is not elevated). Operators never see them.
    /// </summary>
    public static class AdminAccess
    {
        public static bool IsElevatedAdministrator
        {
            get
            {
                try
                {
                    using (var id = WindowsIdentity.GetCurrent())
                        return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
                }
                catch (Exception) { return false; }
            }
        }

        public const string HowTo = "Database settings are for administrators only: right-click BalantroTallyConnector.exe > Run as administrator " +
                                    "(or start it with /database-settings as administrator).";
    }
}
