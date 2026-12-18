# Balantro Tally Connector 1.5.2

A Windows program, written in C# 5 for .NET Framework 4.8 since 1.7.10 (Visual Studio 2019 or newer), that:

- **pulls** from TallyPrime into the Balantro SQL Server tables: GroupMaster, LedgerMaster, LedgerOpClBalance, VchHistory, StockItemMaster, DailyStock, YearMaster and users.
- **pushes** portal entries with status `saved` into TallyPrime: ledgers, Sales, Purchase, Credit Notes, Debit Notes, Journal and bank lines (Payment, Receipt, Contra).

It works directly on the existing **Balantro** database; no other database is created. Users log in with their Balantro account through the existing login API (`api/v1/emp_sign_in`). **Only Data Entry Operators** can use it, and no pull or push runs without a valid login. Application settings are in `BalantroTallyConnector.exe.config` (the same on every PC), so no code change is needed. Since 1.7.10 the database connection is kept per PC, encrypted, in `%ProgramData%\BalantroConnector\database.dat` (see `tools\ADMIN-SETUP.md`). Since 1.7.11 operators never enter it: after the first login it is provisioned automatically from the Balantro server (`api/v1/connector/database-config`); Database settings are for Windows administrators only (Run as administrator / `/database-settings`).

It replaces the old connector (WindowsFormsApplication1) and keeps all of its pull and push functions. There are no NuGet packages, no third-party libraries and no ODBC. It talks to Tally only through Tally's XML interface on port 9000.

> **1.5.2 (two data deletion options) - SOURCE ONLY, NOT YET COMPILED OR TESTED.** Test with `DELETE-TEST-1.5.2.md`.
> Two separate actions on tab 1, both deleting only from the Balantro database (never from Tally), both administrators only:
> - **Option 1, "Delete Financial Year Data (this year only)"**, described below.
> - **Option 2, "Full Data Delete (ALL years)"**, in its own red DANGER box. It deletes the VchHistory, LedgerOpClBalance
>   and DailyStock rows of the connected client in **every** year (`WHERE iPartyId = client`) and resets every YearMaster
>   checkpoint of the client to 0 (rows kept). Masters, FM entries, BalanceSheetData / PandLAccount / ClosingStock and
>   other clients are not touched. Only `FullDataDeleteUserTypes` (1.5.2.2 default DataEntryOperator; set SuperAdmin later to restrict). The preview lists every year.
>   You type `FULL DELETE` and the Tally company name, then answer a last question that defaults to No. One transaction
>   with count, years and checkpoint checks and rollback. Every attempt goes to ClearDataLog (iYearId 0).
>   Check script `sql/09-full-delete-check.sql`.
>   This restores the original "Clear All Year Data" (`usp_ClearPartyAllData`) without its deletion of masters and
>   YearMaster rows.
>
> **Option 1 in detail:**
> Tab 1, **Delete Financial Year Data...**: removes what the connector pulled for ONE client and ONE year from the
> Balantro database (VchHistory, LedgerOpClBalance and DailyStock rows with that iPartyId and iYearId), and resets that
> year's `YearMaster.iVchAlterID` to 0. The row, its id and its stock values are kept, so the year can be pulled again.
> - **Who:** `users.type` in `YearDataDeleteUserTypes` (1.5.2.2 default `DataEntryOperator` for the testing phase; set
>   `SuperAdmin` to restrict later), re-read from the database. A Data Entry Operator must be assigned to the client
>   (also when `RequireAssignedClient = false`). Only a type listed for deletion but not in `AllowedUserTypes` (e.g.
>   SuperAdmin) may log in without a client assignment.
> - **Audit table required:** both deletions refuse to start when `dbo.ClearDataLog` cannot be written; Connect shows a
>   note. Create or repair it with `sql/10-clear-data-log.sql`.
> - **Preview, then the year typed exactly, then one SQL transaction** (`XACT_ABORT`, no TRUNCATE). It re-checks the counts
>   and the checkpoint against the preview, checks each deleted row count, and rolls back on any difference or error.
>   It refuses when a foreign key or trigger is found on those tables or when the audit table is missing.
> - **Never touched:** other years, other clients, masters, FM entries, BalanceSheetData / PandLAccount / ClosingStock
>   (counted in the preview only) and Tally. Never run by Connect or a pull.
> - **Audit:** every attempt (SUCCESS / FAILED / REFUSED / CANCELLED) goes to `ClearDataLog` (the old connector's table),
>   plus the run log and log file. Check script: `sql/08-year-delete-check.sql`. (`Sync/YearDelete.cs`, `Store/SqlStore.cs`, `UI/MainForm.cs`)
> - The old connector's "Clear Current Year Data" (`usp_ClearPartyYearData`) is not used: it deleted the YearMaster row,
>   reported success even when it deleted nothing, and wrote its log outside the transaction.

> **1.5.1 (multi-year Financial Year) - SOURCE ONLY, NOT YET COMPILED OR TESTED.** Test with `MULTIYEAR-TEST-1.5.1.md`.
> 1. **Historical years are found in Tally.** On Connect the log shows `BOOKSFROM` / `STARTINGFROM` as Tally sent them. The
>    existing voucher-count request then checks the `HistoryYears` (default 15) years before Tally's start date. The first
>    year with vouchers becomes the start of the Financial Year list and of the "first year" rule. This only reads Tally.
>    (`Sync/Connector.cs` `DiscoverYears`, `BooksOf`; `Engine/Tally/TallyClient.cs`)
> 2. **Every year from that start to today can be chosen.** A YearMaster row is still created only by **Use this year**,
>    with its own `iVchAlterID` starting at 0. Existing rows and checkpoints are never changed by Connect.
> 3. **Saved opening balances are protected.** When Tally gives a different opening for a ledger of a year already saved,
>    the saved value is kept and the difference is reported (log, run report, run log: `Opening` / `Held - needs confirmation`).
>    A dialog lists them, and they are saved only after the operator types `SAVE OPENINGS`. They are saved by pulling the
>    year again, and only if the saved and Tally values are still exactly the ones shown. (`Sync/VoucherSync.cs`, `UI/MainForm.cs`)
> 4. New .config key `HistoryYears`; read-only check script `sql/07-multiyear-check.sql`; version 1.5.1.0.

> **1.5.0 (Phase 4) - SOURCE ONLY, NOT YET COMPILED.** There is no `BalantroTallyConnector.exe` in this package: build it from `Source\`
> (see `BUILD.md`), then run `PHASE4-TALLY-TEST.md` against a **test company**. The changes from 1.4.1 are small:
> 1. **A failed entry is not sent again by a normal Push.** It is sent again only after an explicit retry: tab 4
>    "Retry", or "Retry" on the website's FM -> **Tally Sync** page, which writes `Retry requested ...` into `sync_error`.
>    1.4.1 re-sent every failed entry with each Push. (`Store/SqlStore.cs`, `Filter`)
> 2. **Push All no longer creates ledgers in Tally.** Ledgers made in the portal are created only with the **Ledgers**
>    button, as an explicit decision. Vouchers that need such a ledger are refused with "Ledger ... does not exist in Tally"
>    until then. `PushAllIncludesLedgers = true` in the .config file restores 1.4.1. (`Sync/PushSync.cs`, `App/AppConfig.cs`, `UI/MainForm.cs`)
> 3. Version 1.5.0.0. The simulated store (`tests-mock/MemoryStore.cs`) follows rule 1.
> Nothing else changed: pull, the push rules (Dr/Cr, GST, items, bank, journal), the REMOTEID duplicate guard, read-back
> confirmation and the database are as in 1.4.1. The website's Tally Sync page reads what the connector writes.

> **Version 1.3 = 1.2 made faster** (see "Version 1.3: what is faster and why it stays exact" below and `PERFORMANCE-1.3.md`). Nothing was removed; every 1.2 function, rule and screen is unchanged, and `DailyStockMode = EveryDay` / `UseSavedState = false` in the .config file make it work exactly as 1.2.

> **Status: built, tested only against simulated systems.** The exe compiles. The login, pull and push logic passed 91 + 22 tests against a simulated Tally and a simulated login API, with an in-memory database. It has **not** been run on Windows, against real TallyPrime, the real login API or SQL Server here. Do that on your PC with the demo company: follow `TESTING.md`. See `TEST-REPORT.md` for exactly what was and was not tested.

## Safety rules built into the program

| Rule | How |
|---|---|
| Company check (1.7.1) | Before Connect and before every Pull and Push (including approved retries and confirmations, and the automatic pull), the Connector itself compares the company open in Tally with the company registered for the client: exactly one open company with that name, no open copy with the same GUID, a GUID reported by Tally, and that GUID equal to the registry GUID (`TallyCompanyRegistry.company_guid`, when script 23 is installed) and to `users.guid`. Anything but MATCH refuses the action before anything else is read from Tally or written to Balantro (not even the run log). The registered GUID is never changed and no company is registered automatically. |
| Login required | The window opens only after a successful API login, and every pull, push and screen query checks the login again. See "Login" below. |
| Full Data Delete (1.5.2) | Only `FullDataDeleteUserTypes` (default DataEntryOperator, assigned to the client); separate button and window; preview of every year; `FULL DELETE` + the company name typed, then a No-default question; one transaction with checks and rollback; only VchHistory / LedgerOpClBalance / DailyStock of one client; YearMaster rows kept (checkpoints 0); masters and FM entries kept; every attempt in ClearDataLog. Never automatic. |
| Year data deletion (1.5.2) | Only `YearDataDeleteUserTypes` (default DataEntryOperator, assigned to the client); preview, the year typed exactly, one transaction with count checks and rollback; only VchHistory / LedgerOpClBalance / DailyStock of one client and year; YearMaster row kept (checkpoint reset to 0); every attempt in ClearDataLog. Never automatic. |
| Credentials | The password is sent only to the login API (HTTPS) and is never stored. The SQL connection is kept encrypted for each computer (1.7.10: DPAPI LocalMachine in `%ProgramData%\BalantroConnector\database.dat`, never in the .config file). A note appears if it logs in as `sa`. |
| SQL | Every statement uses parameters, and every write runs in a transaction. Only the tables listed above (plus the push columns of the portal tables and the two log tables) are written. |
| Year-wise voucher AlterID | `YearMaster.iVchAlterID` of the chosen year moves forward only after the vouchers up to that point are saved. It never moves past a voucher that could not be saved. |
| No duplicates | Pull replaces a voucher's rows by its Tally GUID (delete and insert in one transaction). Push gives every entry a fixed REMOTEID and searches Tally for it before sending. |
| Success only when Tally confirms | After sending, Tally is read back. Only entries found there become `Synced`. Everything else keeps `saved` (stays in the portal's TM list, editable) with the reason in `sync_error`. |
| Tally data | Push only creates entries. Nothing in Tally is altered or deleted. |
| Manual stock | When `users.isStockManagement = 1`, DailyStock is not generated and the YearMaster stock values are not touched (except by the "Save for this year" button). |
| Website-owned columns | `LedgerMaster.CGSTLedgerId / SGSTLedgerId / IGSTLedgerId` and `StockItemMaster` GST ids are never written. |

## Login

1. The connector opens with a login window. The email and password are sent to `LoginApiUrl` (default `https://balantro.com/api/v1/emp_sign_in`), the API the old connector used. The API's own checks apply: password, demo account, IP whitelist, staff only.
2. The connector then accepts only the user types in `AllowedUserTypes` (default `DataEntryOperator`). A Manager, Supervisor, SuperAdmin or client is refused, even though the API lets some of them in.
3. The login lasts as long as the API's token (`expires_in`, about 1 hour by default), and never longer than `MaxSessionHours`. When it expires, the next action asks for the password again.
4. **Before every action** (connect, choose year, each pull, each push, retry, mark, the Failed and History screens), the connector checks:
   - the login has not expired
   - in `users`, the user still exists, is active and has an allowed type
   - with `RequireAssignedClient = true` (the default), the user is assigned to that client in `clients_data_entry_operators`, the same table the website uses

   If any check fails, nothing is read from Tally and nothing is written to the database, not even the run log.
5. Each run in the run log records the user (`api_user_id`, `api_user_email`). **Log out** returns to the login window.

## Configuration file

`BalantroTallyConnector.exe.config`, next to the exe. Edit it with Notepad (tab 1 has an "Open the .config file" button), then start the connector again.

| Setting | Default | Meaning |
|---|---|---|
| connectionStrings `Balantro` | placeholder | 1.7.10: a placeholder only. The real connection is entered on each PC after the first login and kept encrypted in `%ProgramData%\BalantroConnector\database.dat`. |
| `LoginApiUrl` | `https://balantro.com/api/v1/emp_sign_in` | Must be https (http only for localhost tests) |
| `AllowedUserTypes` | `DataEntryOperator` | `users.type` values allowed to log in, comma separated |
| `RequireAssignedClient` | `true` | Operators can work only on clients assigned to them |
| `MaxSessionHours` | `8` | Upper limit for one login |
| `TallyHost`, `TallyPort` | `localhost`, `9000` | Where TallyPrime listens |
| `SqlCommandTimeoutSeconds`, `PushBatchSize`, `VoucherWindow` | 600, 25, 5000 | Tuning |
| `ProtectConnectionString` | `true` | 1.7.10: no longer used (kept for compatibility). The connection is always encrypted per PC; this file is never encrypted. |

**Database connection on screen:**
- At the first start on a PC (after the login), the connector opens the **Database connection** window once.
- Later, open it from tab 1 > **Database connection...**.
- Enter the same server, port and database as the website: `DB_HOST`, `DB_PORT` and `DB_DATABASE` in Laravel's `.env`. For example: Server `127.0.0.1`, Port `1433`, Database `Balantro`.
- **Test connection** checks that the Balantro tables are there. **Save** (only after a successful test) keeps the connection encrypted for this PC in `%ProgramData%\BalantroConnector\database.dat`.
- Server is the host name or IP, **not** the SQL Server version number (such as 16.0.1210.3).

The connector does not start until the login URL is set; it lists what is missing.

## Database

The connector uses the existing Balantro tables directly. Pull and push need **no** database change.

`sql\01-balantro-connector-additions.sql` is optional but recommended. It only adds:
- the push result columns: `tally_guid`, `tally_master_id`, `tally_vch_no`, `sync_error`, `pushed_on`, `push_attempts`
- the run log tables
- two VchHistory indexes

**Without it, push works as the old connector did:**
- confirmed entries become `Synced`
- a failed entry keeps `status = 'saved'`, and its reason is shown on screen and in the log file
- the Failed screen and the database run log are empty

**With it:**
- failed entries keep `status = 'saved'` and get the reason in `sync_error` (listed on the Failed screen)
- re-sent entries also get the date-and-amounts duplicate check
- every run is logged in the database with its user

Take a backup before running it. Tab 1 > **Test database** shows what is present.

## The screen

**Top bar:** the logged-in user, how long the login is valid, and **Log out**.

**1. Connection**
- **Tally:** the host and port come from the .config file. **Test Tally** lists the open companies with their GUIDs.
- **Database:** shows the database from the .config file. **Test database** reports any missing table or column. **Open the .config file** opens it in Notepad.
- **Company:** pick the company, then click **Connect**. The company is matched to the Balantro client whose `users.guid` equals the Tally company GUID.
- **1.7.3 screen:** the Connection screen is a dashboard that fits a 1280 x 720 screen without scrolling. It has:
  - **TallyPrime** and **Balantro** status cards;
  - **Company Verification**, with plain-language results:
    - green "Correct company verified. You can continue.";
    - amber "Company ID matches, but company names differ." (Pull / Push then ask for confirmation each time);
    - red "Wrong company detected. Pull and Push are blocked.";
    - orange "Tally is not available. Please open TallyPrime and try again.";

    plus **Copy ID** (copies the exact company ID) and **Refresh company**;
  - **Tally Company**: choose the company and click **Connect**;
  - **Financial Year**: choose the year and click **Use this year**;
  - **Go to** buttons;
  - a **Data Cleanup & Maintenance...** button. It opens a separate window with the two delete options; each still uses its own preview and typed confirmation.

  The activity log opens with **Show activity log** in the status bar.
- **Financial year:** pick the year, then click **Use this year**. This creates the YearMaster row if it does not exist.

**2. Pull from Tally**

| Button | What it does |
|---|---|
| Pull Masters | Groups (all, any depth), then new and changed ledgers and stock items. Tick **Full refresh** to read all of them again. |
| Pull Vouchers | The vouchers of the chosen year. See "How the voucher pull works" below. |
| Pull Daily Stock | The closing stock value of every day of the year, from Tally's Stock Summary, as the old connector did. Tick **only from** to continue from a date. |
| Pull All | Stock items, vouchers (which include masters), then daily stock |
| Recalculate running balances | Rebuilds `decRunningBalance` for the whole year. This is a repair button; nothing is read from Tally. |
| Save for this year | Hand-entered opening and closing stock (only when `isStockManagement = 1`). It is stored multiplied by -1, like the old connector. |

The grid lists the counts, the warnings, and every voucher that failed or was removed.

**3. Push to Tally**
- One button per kind: **Ledgers**, **Sales**, **Purchase**, **Credit Notes**, **Debit Notes**, **JV**, **Bank**.
- **Push All** sends ledgers first, then the vouchers.
- A table shows how many entries are waiting and how many have failed.
- Only entries dated inside the chosen year are sent.

**4. Failed / Retry**
- Lists every entry whose last push failed, with the reason (status still `saved`; it is also sent again by the next normal Push).
- **Retry selected kind** or **Retry all failed** sends them again.
- **Mark selected as already in Tally** is a manual decision after you have checked in Tally. It sends nothing.

**5. Logs / History**
- Every run, with its summary and items, from `TallyConnectorRun` and `TallyConnectorRunItem`.
- **Open log folder** opens the daily text logs in `%LOCALAPPDATA%\BalantroConnector\Logs`. They are kept for 90 days.

**Stop** cancels after the current step. What was saved stays saved, and the next run continues from there.

## How the voucher pull works (one financial year)

1. Groups and ledgers are synced first (changes only), so every ledger used by a voucher is in LedgerMaster.
2. **LedgerOpClBalance** for the year is replaced:
   - Balance-sheet ledgers open at Tally's closing balance on the day before the year starts.
   - In the first year, they open at the master opening balance.
   - Revenue ledgers open at 0.
   - The closing balance is Tally's closing balance at the year end.
3. Vouchers dated in the year whose AlterID is above `YearMaster.iVchAlterID` are read in parts.
   - Each part is saved in one transaction: the old VchHistory rows with the same voucher GUID are deleted, and the new lines are inserted.
   - Then `iVchAlterID` moves to the end of that part.
4. If a voucher cannot be saved (a ledger it uses is not in LedgerMaster):
   - It is listed as failed and its old rows are kept.
   - `iVchAlterID` stops just before it, so the next run reads it again.
5. Vouchers that are deleted, cancelled, made optional, or moved to another year in Tally are removed from VchHistory for this year. As a safeguard, nothing is removed when Tally returns no vouchers at all for the year.
6. `decRunningBalance` is recalculated for every ledger touched. It is the year opening plus all lines so far, in date order and then row order. Debit is negative.
7. **Check against Tally:** for each ledger, opening plus this year's lines must equal Tally's closing balance. Ledgers that differ are listed. "Profit & Loss A/c" is left out, because Tally computes it.

VchHistory rows, as before:
- One row per ledger line.
- `trnAccount` = the line's ledger.
- `DRAmount` is the amount when it is 0 or less, otherwise `CRAmount`.
- `strVchDate` is like `1-Apr-25`.
- `vchNo` is the voucher number, or the reference when the number is empty.
- `PartyGUID` = company GUID.
- `strGUID` = voucher GUID.
- `iAlterId` = the voucher's own AlterID.

## Version 1.3: what is faster and why it stays exact

Measured on the user's log of 3–4 Nov 2026: Pull Daily Stock asked Tally 366 times (one Stock Summary per day) and took 5–6 s of every Pull All, even for a company with 6 vouchers. Pull Vouchers re-read all balances and the full voucher list every run. Push All read the ledgers, groups and voucher types of Tally again for every kind.

| What | 1.2 | 1.3 | Why the result is the same |
|---|---|---|---|
| **Daily stock** | every day of the year asked from Tally (366 requests) | Tally is asked only for the day before the year and for days that **have vouchers**, and after the first run only from the **earliest day a voucher was added, edited, deleted or moved**. Other days take the value of the day before. | The closing stock of a day depends only on the vouchers dated up to that day and the stock masters. A day without vouchers cannot differ from the day before. |
| ...change detection | – | vouchers with AlterID above the last run; voucher count of the year and of earlier years; on any count difference the whole voucher list of the year is compared (so a delete + add with the same count is found by the GUIDs); stock items, units and godowns (AlterID and count) | any change in earlier years or in the stock masters = all voucher days again |
| ...safety checks | – | every run asks Tally for 3 more days it did not need (`DailyStockVerifyDays`) and compares; **any difference = every day of the year asked again, as 1.2**, with a warning in the log. The DailyStock rows in the database must equal what this computer wrote last time, otherwise all voucher days are asked again. At least every 24 h all voucher days are asked again. | |
| ...writing | one transaction per day | only days whose value changed, in one transaction (bulk) | |
| **Pull Vouchers** | ledger balances and full voucher list read every run | when Tally's voucher and master counters (AltVchId, AltMstId), the voucher count of earlier years and the stored rows are unchanged, the balances in LedgerOpClBalance are kept; the deleted check compares Tally's voucher count of the year with the known vouchers and reads the full list only when they differ, and at least every 24 h (`DeletedCheckFullEveryHours`) | A voucher added or edited raises its AlterID (read as in 1.2). A delete lowers the count. A delete + add keeps the count but adds a new GUID to the known list, so the counts differ and the full list is compared. Balances are re-read whenever anything is removed. |
| **Push All** | Tally's ledgers, groups, voucher types and stock items read again for every kind; the month's vouchers read again for each duplicate check | read once per Push All, kept up to date with what this run created; 50 vouchers per Import (`PushBatchSize`) | Every entry is still checked against Tally before sending (REMOTEID / number / date + amounts) and read back after; only confirmed entries are Synced. |
| **Masters** | one SQL statement per row | from 50 rows one bulk statement in one transaction; if it fails it is rolled back and saved row by row as 1.2 (noted in the log) | |

**Saved state.** What a run knew is kept in `%LOCALAPPDATA%\BalantroConnector\State` (one small file per company, year and kind), written only after a run completed without errors. It is only a shortcut: when it is missing, damaged, from another company/year, older than the database (YearMaster.iVchAlterID differs) or anything does not add up, the connector does the full 1.2 work and writes a new one. A second PC has its own state and simply does the full work once. The tick box **"Full check (ignore saved state, work as 1.2)"** on tab 2 forces the full work for one run.

**The voucher count request** uses a small TDL inside the request (a Company collection with `$$NumItems` of a Voucher collection). If a Tally release does not answer it, the connector notices (no number comes back) and simply does the full check every time - slower, never wrong. It has been tested only against the simulated Tally: please check once on your PC (`TESTING.md` step 6).

New settings in the .config file: `UseSavedState`, `DeletedCheckFullEveryHours`, `DailyStockMode` (Fast / EveryDay), `DailyStockVerifyDays`, `BulkSaveFromRows`, `TallyUtf8` (default false, untested on real Tally), and `PushBatchSize` is now 50.

**1.4.1:** a push that Tally refuses **no longer sets status `Failed`**. The entry keeps `saved`, so it stays in the portal's Transaction Management list where it can be viewed and edited, and the next Push sends it again (it can never be created twice). The reason is still saved in `sync_error` and shown on tab 4. Entries that 1.4.0 already marked `Failed` are still listed on tab 4; `sql/06-failed-back-to-saved.sql` (optional, after a backup) puts them back to `saved`. Upgrade: replace `BalantroTallyConnector.exe` only.

**1.4:** sales invoices made in the portal (Client Login -> Sales Invoice, and FM manual invoice) can have a **discount % per item** (sent to Tally as the item discount) and **Other Charges** such as Freight or Packing (sent as their own ledger lines, with their GST). Needs `database/sql/balantro-sales-invoice.sql` on the database; without it push works as before. To upgrade from 1.3.1: close the connector, replace `BalantroTallyConnector.exe` only and keep your own `BalantroTallyConnector.exe.config`.

**1.3.1:** the push error "Voucher date is missing" now carries an explanation (the date was sent; Tally in Educational mode accepts only the 1st, 2nd and 31st of a month), and tab 5 no longer shows "id is neither a DataColumn..." in basic mode.

Also fixed in 1.3 (from the log): the Failed tab no longer crashes with "kind is neither a DataColumn..." when the database has no push status columns; tab changes after the login expired write one note instead of an error on every refresh.

## How push builds each voucher (same rules as the old connector)

| Kind | Lines |
|---|---|
| Sales | **Party** Dr `total_amount`.<br>**Items** (qty × rate) with `sales_ledger_name`. With no items, `sales_ledger_name` Cr `amount`. In custom GST mode, the SalesCustomGst `ledger_name`/`amount` rows instead.<br>**Taxes** from the header (standard) or the custom rows.<br>**Round-off** as stored.<br>Voucher number = `invoice_no`. |
| Purchase | The mirror image of Sales. The supplier's `invoice_no` goes into **Reference** and the bill reference (the old code used the fixed `REF001`), so two suppliers with the same bill number cannot be confused. |
| Credit Note | Party Cr, sales ledger Dr `taxable_amount`, taxes Dr. `against_invoice` becomes an *Agst Ref* bill. |
| Debit Note | Party Dr, purchase ledger Cr, taxes Cr |
| Journal | `dr` lines debit (`debit`), the others credit (`credit`). Reference = `journal_no`. |
| Bank | **Receipt:** bank Dr, ledger Cr.<br>**Payment:** ledger Dr, bank Cr.<br>**Contra:** a `Credit` line debits the bank; otherwise the bank is credited.<br>The cheque number is added to the narration. |
| Ledgers | From `ledgers` where `IsActive = 1`. Bill-wise is on for Sundry Debtors/Creditors.<br>On success: `IsActive = 0` and the row is kept (the old code deleted it).<br>A ledger already in Tally counts as done. |

Checks before sending (the entry is not sent; it keeps `saved` and gets the reason):
- the date is in the books
- the voucher type, every ledger and every stock item exist in Tally
- debit equals credit

**Results written to the portal tables:**
- `status` = `Synced` on success; on failure it stays `saved` (never `Failed` since 1.4.1)
- `tally_guid`, `tally_master_id`, `tally_vch_no`
- `sync_error`
- `pushed_on`
- `push_attempts`

The bulk upload counters (`synced`, `saved`) are recounted.

**Never twice:**
- Before sending, each entry is looked up in Tally by its REMOTEID (`companyGUID-TS-SAL-12`).
- An entry that was sent before (`push_attempts > 0`) is also looked up by type, date and amounts.
- A match that cannot be proven to be this entry is not created again. It is left `saved` with the reason so a person can check it.

## Assumptions (Q1–Q10 of the review, defaults used because they were not answered)

1. The running balance is cumulative from the year opening, as in your production data. The RAR code wrote opening + line only.
2. XML only; no Tally ODBC DSN is needed.
3. The financial year is chosen in the connector.
4. There is no balantro.com login inside the connector.
5. The push result columns and the run log tables are optional: `sql\01-balantro-connector-additions.sql`.
6. DailyStock uses the Stock Summary of every day, like the old connector, and can be continued from a date.
7. A pushed portal ledger is kept with `IsActive = 0` (not deleted).
8. Vouchers deleted in Tally are removed from VchHistory.
9. The purchase bill reference is `invoice_no`.
10. The connector works on the Balantro database (changed at your request of 3-11-2026; the separate test database is gone). To rehearse, use the optional demo client with the demo Tally company.

**To confirm on a real multi-year client:**
- the opening rule above for LedgerOpClBalance
- the sign of DailyStock values, which are summed exactly as Tally exports them, like the old code

## Differences from the old connector (defects D1–D12 of the review)

| Old | New |
|---|---|
| Only `EXCEPTIONS` was checked after a push; a failed batch could still mark rows Synced | Each entry is confirmed by reading Tally back |
| Partly created batches were retried in full and duplicated | REMOTEID lookup before sending; unconfirmed entries are never resent blindly |
| Bank rows were marked before the date check | Rows outside the year are not sent and keep their status |
| AlterID was saved before the bulk copy | AlterID is saved only after the rows are committed |
| A missing ledger left an unbalanced voucher in VchHistory | The voucher is not saved, and the AlterID waits for it |
| Vouchers deleted in Tally stayed | Removed |
| Running balance = opening + this line | Cumulative and recalculated |
| `&` was encoded twice | Encoded once |
| Purchase bill reference `REF001` | `invoice_no` |
| Groups were matched by name (debtors ended in group 0) | Matched by Tally GUID, any depth |
| SQL was built from strings | Parameters everywhere |
| Expired after 2027; `sa` password in App.config | No expiry; the connection string is encrypted per Windows user |

## Not included (as agreed)

- Laravel or website changes, and Laravel APIs.
- Stock item push (items are created by hand in Tally).

## Files

| Folder | Contents |
|---|---|
| `BalantroTallyConnector.sln`, `BalantroTallyConnector\` | Full source |
| `BalantroTallyConnector\Engine\` | Tally XML client and pull/push engine (from TallySync 1.0) |
| `BalantroTallyConnector\Store\` | `IStore` and the SQL Server implementation (`SqlStore.cs`) |
| `BalantroTallyConnector\Sync\` | Pull (`Connector.cs`, `VoucherSync.cs`, `StockSync.cs`), push (`PushSync.cs`), 1.3 saved state (`SyncState.cs`) |
| `BalantroTallyConnector\Auth\` | Login API client (`AuthService.cs`), session and policy, small JSON reader |
| `BalantroTallyConnector\UI`, `App` | Login window, main window, `.config` settings (`AppConfig.cs`), log files |
| `sql\` | 01 optional additions and 02 their rollback; 03 read-only result checks; 04 optional demo client with demo entries, and 05 its removal |
| `demo-tally-company\` | The fictional demo company: masters and 3 years of vouchers, plus the expected figures |
| `tests-mock\` | The tests that were run here: in-memory store, test runners (`TestRunner.cs` 1.2 tests, `Test13.cs` 1.3 comparison tests), benchmarks (`Bench.cs`, `SmallBench.cs`) and the simulated Tally source |
| `BUILD.md`, `TESTING.md`, `TEST-REPORT.md`, `PERFORMANCE-1.3.md` | Build steps, the test plan for your PC (1.3: step 6), what was tested here, and the 1.2 vs 1.3 times |

**Security reminder:** the old App.config contains the production SQL Server address and the `sa` password in plain text. Please change that password and close port 1433 to the internet if you have not done so already.
