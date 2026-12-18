using System;
using BalantroConnector.Sync;

namespace BalantroConnector.App
{
    /// <summary>1.7.0: the settings of a Connector from BalantroTallyConnector.exe.config, shared by the window and the headless auto pull.</summary>
    static class ConnectorSetup
    {
        public static void Configure(Connector c, AppConfig cfg, string stateFolder)
        {
            c.Tally.PushBatchSize = cfg.PushBatchSize;
            c.Tally.VoucherWindow = cfg.VoucherWindow;
            c.Tally.Tally.Utf8 = cfg.TallyUtf8;
            c.UseSavedState = cfg.UseSavedState;
            c.PushAllIncludesLedgers = cfg.PushAllIncludesLedgers;
            c.BlockNumberedPushIntoAutomatic = cfg.BlockNumberedPushIntoAutomatic;
            c.RequireCompanyRegistry = cfg.RequireCompanyRegistry;
            c.CompanyLockLeaseMinutes = cfg.CompanyLockLeaseMinutes;
            c.HistoryYears = cfg.HistoryYears;
            c.StateFolder = stateFolder;
            c.FullCheckHours = cfg.DeletedCheckFullEveryHours;
            c.NonAccountingMode = cfg.NonAccountingMode;              // 1.7.13
            c.NonAccountingTypes = cfg.NonAccountingBaseTypes;
            c.NonAccountingPostDated = cfg.NonAccountingPostDated;
            c.NonAccountingRequireProof = cfg.NonAccountingRequireProof;   // 1.7.14
            try { c.SettingsFile = cfg.ConfigFile; } catch (Exception) { c.SettingsFile = ""; }
            c.DailyStockEveryDay = cfg.DailyStockEveryDay;
            c.StockVerifyDays = cfg.DailyStockVerifyDays;
            c.ReconcileStockAllDays = cfg.ReconcileStockAllDays;
            c.ReconcileItemLimit = cfg.ReconcileMaxItems;
        }
    }
}
