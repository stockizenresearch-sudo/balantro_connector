# Testing on your PC (real login API, real TallyPrime, the Balantro database)

This is the test that has **not** been done yet. The connector now works on the Balantro database itself. To rehearse safely:
- Use the **demo Tally company** and the **optional demo client** (step 0.4). Its rows live only under its own client id, and `sql\05-remove-demo-client.sql` removes them afterwards.
- Never push demo entries into a live Tally company.
- Take a database backup before step 0.3.

Fill in the "Test checklist" sheet of `Balantro-Connector-Sample-Data.xlsx` as you go. Send it back with screenshots of anything that differs, the `03-check-results.sql` grids (CSV), and the day's log file (tab 5 > Open log folder).

## 0. Prepare
1. **Demo company in Tally.** Follow `demo-tally-company\Read me first.txt`: create the company, import the masters and the 3 voucher files.
2. **The .config file.** In `BalantroTallyConnector.exe.config`:
   - set the `Balantro` connection string. Use a SQL login with rights on the Balantro tables only, or Windows login; not `sa`.
   - check `LoginApiUrl`
   - check `TallyHost` / `TallyPort`
3. **Optional database additions** (recommended): run `sql\01-balantro-connector-additions.sql` in SSMS after a backup. Without it, push runs in basic mode (see README, "Database").
4. **Demo client** (optional, for rehearsal):
   - Start the connector and log in.
   - Tab 1: click **Test Tally** and copy the GUID of the demo company.
   - In `sql\04-optional-demo-client.sql`, set `@CompanyGuid` and `@OperatorEmail` (the Data Entry Operator who will test), then run it.

## 1. Login and settings
| Step | Expected |
|---|---|
| Start with the connection string still `YOUR_SQL_SERVER` | The connector does not start and says what to set in the .config file |
| Start again (after setting it) | The login window. In the .config file the `<connectionStrings>` section is now encrypted (`<EncryptedData>`), if `ProtectConnectionString` = true. |
| Log in with a wrong password | "Invalid email or password"; the main window does not open |
| Log in as a Manager / Supervisor / SuperAdmin | Refused: "Only DataEntryOperator users can use the connector" |
| Log in from a PC whose IP is not whitelisted | The API's message "Access denied. Your IP address is not whitelisted." |
| Log in as the Data Entry Operator | Main window. The top bar shows the name, the type and how long the login is valid. |
| Tab 1: **Test database** | "All tables and columns the connector uses are present" (or the notes about the optional columns if step 0.3 was skipped) |
| Connect to a company whose client is **not** assigned to this operator | Refused: "... is not assigned to this client" |
| Connect to the demo company, choose **2023-2024** | "Balantro client: Demo Pumps & Spares Pvt Ltd (CONNECTOR TEST)"; the year is chosen |
| In SSMS set the operator's `users.is_active = 0`, then click **Pull Masters** | Refused ("not active"); nothing pulled. Set it back to 1. |
| Wait until the login expires (about 1 hour), then click any pull or push button | The login window asks for the password again; after it, the action runs |
| **Log out** | Back to the login window |

## 2. Pull (demo company)
| Step | Expected |
|---|---|
| **Pull Masters** | 89 ledgers, 14 stock items. Run it again: 0 added, 0 changed. |
| **Pull Vouchers** 2023-2024, 2024-2025, 2025-2026 | Vouchers saved: 1,534 / 1,764 / 1,642. **"Ledgers not matching Tally" = 0** each time. |
| Pull Vouchers again (nothing changed in Tally) | 0 saved, 0 removed |
| `03-check-results.sql` | C5: no rows. C6: `closing_from_lines` = `tally_closing` = Trial Balance of Expected-Figures.xlsx. |
| **Pull Daily Stock** 2025-2026 | 366 days. Compare 3 dates with Tally's Stock Summary, and note the sign of the values. |
| Alter one voucher, delete one voucher in Tally, Pull Vouchers of that year | 1 saved, 1 removed, 0 not matching |

## 3. Push (into the DEMO company only)
| Step | Expected |
|---|---|
| Choose 2025-2026, tab 3, **Push All** | As on the "Portal entries" sheet: 15 synced, 4 failed (with 01 run) or left `saved` (basic mode), each with its reason |
| Tally Day Book 20-3-2026 | The 13 vouchers of the "Expected Tally vouchers" sheet |
| Push All again | Nothing sent; the Day Book is unchanged |
| Fix BAL/DEMO/S/0004 (party "Om Sai Hardware Stores"), then Retry (with 01) or Push again (basic mode) | Synced |
| **Lost result:** set `status = 'saved'` again for BAL/DEMO/S/0001, KPI/2526/0912 and UTR-DEMO-1, then Push All | Synced again **without** a second voucher in Tally. This is the most important push test. |
| Pull Vouchers 2025-2026 | The pushed vouchers come back; 0 not matching |
| Tab 5 (with 01) | Every run is listed with the logged-in user |

## 4. Clean up
Run `sql\05-remove-demo-client.sql`. It removes only the demo client (short_name `DEMOCONN`) and its rows, and stops if it does not find exactly one.

## 5. A real client (only after steps 1–3 pass)
- Choose a client assigned to the operator.
- Run Pull Masters and Pull Vouchers for the current year.
- Check "Ledgers not matching Tally" and compare a few reports on the website with Tally.
- Push only after you have checked the pull results.

## 6. Version 1.3 checks (keep 1.2 as the backup until these pass)

Keep the 1.2 folder as it is. Put 1.3 in its own folder (its .config file asks for the database connection once; or copy the `<connectionStrings>` section from the 1.2 .config file).

| Step | Expected |
|---|---|
| Demo company, tab 2, **Pull All** for a year (first run on this PC) | Log: `Daily stock ...: every day is worked out again (no saved state ...)`, then `Days asked from Tally: N` where N = days with vouchers + 1, and `Days checked against Tally: 3` **without a warning** |
| **Pull All** again, nothing changed | Log: `no voucher changed since the last run`, `Days asked from Tally: 0`, `Deleted check: Tally has X vouchers ... the same as known`. If instead it says `counts differ (Tally ?, ...)` every time, your Tally does not answer the count request: results are still correct, only slower - please send me the log. |
| SQL: `SELECT stockDate, decStockVelue FROM DailyStock WHERE iPartyId = <client> AND iYearId = <year> ORDER BY stockDate` - save the result | |
| Tick **Full check**, Pull Daily Stock (366 requests, as 1.2), run the same SQL | **Exactly the same values** as before |
| In Tally: edit an older sales invoice with items (change a quantity); Pull All | Log: `changes from <that date>`; the DailyStock values from that date on are those of Tally's Stock Summary (check 2–3 dates in Tally) |
| In Tally: delete one voucher and create a new one in the same year (the count stays the same); Pull All | Log: `counts differ ... full check`, `1 removed`; VchHistory has the new voucher and not the deleted one; `Ledgers not matching Tally: 0` |
| In Tally: change a voucher's date to an earlier date; Pull All | VchHistory has the new date; DailyStock recalculated from the earlier date |
| Push All with 20–40 entries | Same results as 1.2 (Synced / Failed with the same reasons); compare the time in the log with 1.2 |
| Tab 4 in basic mode | No error |
| Compare with 1.2: after the steps above, run 1.2 **Pull All** on the same company and year | 1.2 reports `Vouchers saved: 0, removed: 0` and the DailyStock SQL gives the same values |
