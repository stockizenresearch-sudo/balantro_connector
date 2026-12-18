# Test report - Balantro Tally Connector 1.4

Date: 4 November 2026. Version 1.3 = version 1.2 made faster (see `PERFORMANCE-1.3.md` for the before-and-after times). Version 1.2 was not changed and was kept as the backup; it was only built again, unchanged, to run the comparison.

## Summary

| Area | Tested? | Result |
|---|---|---|
| Compiles as C# 5 for .NET Framework 4.5 (AnyCPU, Release) | Yes | OK, no warnings |
| All 1.2 tests (login, login gate, pull, push, duplicates, failures) against the simulated Tally, simulated login API and in-memory database, **run on 1.3** | Yes | **91 of 91 passed** (90 + large-year B1) |
| New 1.3 tests: after each kind of change in Tally, 1.3 must store exactly what a fresh 1.2-way pull stores | Yes | **22 of 22 passed** (below) |
| Same steps run with the real 1.2 code and with 1.3, everything stored compared | Yes | **Byte-for-byte identical** for a large company (3,000 vouchers a year, 22,285 stored lines) and a small one |
| The real Balantro login API, the exe on Windows, the .config file / DPAPI | **No** (no Windows, no internet access to balantro.com here) | Not tested |
| `SqlStore.cs` on **SQL Server**, including the new bulk statements (ledgers, stock items, daily stock) and their fall-back | **No**: there is no SQL Server here | Not tested. Reviewed by hand: one transaction each, parameters only, row counts checked inside the transaction (a mismatch rolls back and the 1.2 row-by-row save is used, with a note in the log). |
| Real **TallyPrime**: in particular the new voucher count request (TDL `$$NumItems`) and the `$AlterID > n` filter on Stock items / Units / Godowns | **No** | Not tested. If Tally does not answer the count, the connector does the full check every time (tested: T12). See `TESTING.md` step 6. |

**What the new tests prove (simulated Tally):** with the saved state, voucher counts and "only days that can change", the Balantro tables end up exactly as with the 1.2 method after: an older invoice edited, an older voucher deleted (without Tally's AltVchId changing), one voucher deleted and one added so that **the count stays the same**, a voucher moved to an earlier date, a stock item changed, DailyStock rows changed or deleted in the database by someone else, damaged state files, a change no AlterID shows (caught by the sample check, then every day asked again), a random voucher of another year edited, and a Tally that does not answer the count request at all.

**What they do not prove:** that real TallyPrime answers the count request and the filters in the same format, that SQL Server accepts the bulk statements, and real timings on your PC. Those need `TESTING.md` step 6.

## The simulated Tally

`mocktally` (source in `tests-mock\mocktally-main.go`) imitates TallyPrime's XML interface:
- Company "Shah Traders Pvt Ltd": books from April 2022, about 300 vouchers a year with item invoices, cancelled and optional vouchers, bill-wise parties and sub-groups.
- Closing balances worked out the way Tally does: balance-sheet ledgers carry forward, revenue ledgers start at 0 each year.
- Imports of ledgers and vouchers, with Tally-style errors.
- The Stock Summary report.
- Endpoints that edit, delete or add a voucher or edit a ledger, the way a Tally user would.

It ran twice:
- On port 9000, keeping the imported REMOTEID as the voucher GUID. This is how TallyPrime is expected to behave; your test will confirm it.
- On port 9001, not keeping it. This is the worst case for duplicate protection.

In 1.3 the simulated Tally also answers the voucher count request (or, started with `-no-count`, answers it like a Tally that does not support it) and has test endpoints that delete + add a voucher (same count), move a voucher to another date, and change a stock item with and without a new AlterID.

## 1.3 results: fast pull compared with the 1.2 way (verbatim)

The reference in every check is a **new empty database pulled the 1.2 way at that moment** (every day asked from Tally, full deleted check, balances read from Tally). "rows compared" = VchHistory lines + LedgerOpClBalance rows + DailyStock rows of the year.

```
== T11 Version 1.3 fast pull compared with the 1.2 way (simulated Tally on port 9003, state folder /tmp/btc-state-test-6a946a0f6df14eea9357b19d0b2f8594)
PASS T11.1  First 1.3 pull of 2024-2025 (no saved state yet): VchHistory, LedgerOpClBalance and DailyStock identical to a fresh 1.2-way pull   [6266 rows compared; 366 Stock Summary requests (1.2: 366); Groups added=0, Groups changed=0, Ledgers added=0, Ledgers changed=0, Ledger balances saved=43, Vouchers saved=1679, Voucher lines saved=5857, Cancelled/optional (not stored)=21, Vouchers removed (deleted in Tally)=0, Running balances updated (ledgers)=43, Ledgers matching Tally=42, Ledgers not matching Tally=0 || Days asked from Tally=364, Days checked against Tally=2, Days saved=366]
PASS T11.2  Nothing changed in Tally: VchHistory, LedgerOpClBalance and DailyStock identical to a fresh 1.2-way pull   [6266 rows compared; 3 Stock Summary requests (1.2: 366); Groups added=0, Groups changed=0, Ledgers added=0, Ledgers changed=0, Ledger balances kept (unchanged)=43, Vouchers removed (deleted in Tally)=0, Ledgers matching Tally=42, Ledgers not matching Tally=0 || Days asked from Tally=0, Days checked against Tally=3, Days saved=0]
     mock: edited a1b2c3d4-00000d96 2024-04-19 Sales GST GT/666 (+1 MS Pipe 1in)
PASS T11.3  Older sales invoice edited (+1 unit): VchHistory, LedgerOpClBalance and DailyStock identical to a fresh 1.2-way pull   [6266 rows compared; 347 Stock Summary requests (1.2: 366); Groups added=0, Groups changed=0, Ledgers added=0, Ledgers changed=0, Ledger balances saved=43, Vouchers saved=1, Voucher lines saved=5, Vouchers removed (deleted in Tally)=0, Running balances updated (ledgers)=4, Ledgers matching Tally=42, Ledgers not matching Tally=0 || Days asked from Tally=345, Days checked against Tally=2, Days saved=347]
     mock: deleted a1b2c3d4-00001379 2025-03-07 Receipt 965
PASS T11.4  Older voucher deleted (Tally's AltVchId does not change): VchHistory, LedgerOpClBalance and DailyStock identical to a fresh 1.2-way pull   [6264 rows compared; 25 Stock Summary requests (1.2: 366); Groups added=0, Groups changed=0, Ledgers added=0, Ledgers changed=0, Ledger balances kept (unchanged)=43, Vouchers removed (deleted in Tally)=1, Ledger balances saved=43, Running balances updated (ledgers)=2, Ledgers matching Tally=42, Ledgers not matching Tally=0 || Days asked from Tally=24, Days checked against Tally=1, Days saved=0]
     mock: deleted a1b2c3d4-00000ed9 2024-06-25, added a1b2c3d4-00001e85 2024-11-20 Sales GST
PASS T11.5  One voucher deleted and one added: the voucher count stays the same: VchHistory, LedgerOpClBalance and DailyStock identical to a fresh 1.2-way pull   [6264 rows compared; 280 Stock Summary requests (1.2: 366); Groups added=0, Groups changed=0, Ledgers added=0, Ledgers changed=0, Ledger balances saved=43, Vouchers saved=1, Voucher lines saved=5, Vouchers removed (deleted in Tally)=1, Running balances updated (ledgers)=6, Ledgers matching Tally=42, Ledgers not matching Tally=0 || Days asked from Tally=278, Days checked against Tally=2, Days saved=280]
     mock: moved a1b2c3d4-00000efd Sales from 2024-07-05 to 2024-04-03
PASS T11.6  Voucher moved to an earlier date: VchHistory, LedgerOpClBalance and DailyStock identical to a fresh 1.2-way pull   [6264 rows compared; 363 Stock Summary requests (1.2: 366); Groups added=0, Groups changed=0, Ledgers added=0, Ledgers changed=0, Ledger balances saved=43, Vouchers saved=1, Voucher lines saved=5, Vouchers removed (deleted in Tally)=0, Running balances updated (ledgers)=4, Ledgers matching Tally=42, Ledgers not matching Tally=0 || Days asked from Tally=361, Days checked against Tally=2, Days saved=93]
     mock: item MS Pipe 1in opening value now 2000000
PASS T11.7  Stock item master changed (opening value): VchHistory, LedgerOpClBalance and DailyStock identical to a fresh 1.2-way pull   [6264 rows compared; 366 Stock Summary requests (1.2: 366); Groups added=0, Groups changed=0, Ledgers added=0, Ledgers changed=0, Ledger balances saved=43, Vouchers removed (deleted in Tally)=0, Running balances updated (ledgers)=1, Ledgers matching Tally=42, Ledgers not matching Tally=0 || Days asked from Tally=364, Days checked against Tally=2, Days saved=366]
PASS T11.8  A DailyStock row changed in the database outside the connector: VchHistory, LedgerOpClBalance and DailyStock identical to a fresh 1.2-way pull   [6264 rows compared; 366 Stock Summary requests (1.2: 366); Groups added=0, Groups changed=0, Ledgers added=0, Ledgers changed=0, Ledger balances kept (unchanged)=43, Vouchers removed (deleted in Tally)=0, Ledgers matching Tally=42, Ledgers not matching Tally=0 || Days asked from Tally=364, Days checked against Tally=2, Days saved=1]
PASS T11.9  A DailyStock row deleted in the database: VchHistory, LedgerOpClBalance and DailyStock identical to a fresh 1.2-way pull   [6264 rows compared; 366 Stock Summary requests (1.2: 366); Groups added=0, Groups changed=0, Ledgers added=0, Ledgers changed=0, Ledger balances kept (unchanged)=43, Vouchers removed (deleted in Tally)=0, Ledgers matching Tally=42, Ledgers not matching Tally=0 || Days asked from Tally=364, Days checked against Tally=2, Days saved=1]
PASS T11.10  Saved state files damaged: VchHistory, LedgerOpClBalance and DailyStock identical to a fresh 1.2-way pull   [6264 rows compared; 366 Stock Summary requests (1.2: 366); Groups added=0, Groups changed=0, Ledgers added=0, Ledgers changed=0, Ledger balances saved=43, Vouchers removed (deleted in Tally)=0, Ledgers matching Tally=42, Ledgers not matching Tally=0 || Days asked from Tally=364, Days checked against Tally=2, Days saved=0]
     mock: item changed without a new AlterID
PASS T11.11  Tally changed in a way no AlterID shows (simulated): the daily stock sample check finds it and every day is asked again: DailyStock identical to a fresh 1.2-way pull   [366 rows compared; 367 Stock Summary requests (1.2: 366); Groups added=0, Groups changed=0, Ledgers added=0, Ledgers changed=0, Ledger balances kept (unchanged)=43, Vouchers removed (deleted in Tally)=0, Ledgers matching Tally=42, Ledgers not matching Tally=0 || Days asked from Tally=0, Days checked against Tally=3, Days saved=366 | warnings: Daily stock check: 30-06-2024 is 5424328.33 in Tally, not 5363995.00. Every day of 2024-2025 is asked from Tally again.]
PASS T11.11b  ...and when the regular full check is due (DeletedCheckFullEveryHours) everything is read again: VchHistory, LedgerOpClBalance and DailyStock identical to a fresh 1.2-way pull   [6264 rows compared; 366 Stock Summary requests (1.2: 366); Groups added=0, Groups changed=0, Ledgers added=0, Ledgers changed=0, Ledger balances saved=43, Vouchers removed (deleted in Tally)=0, Running balances updated (ledgers)=1, Ledgers matching Tally=42, Ledgers not matching Tally=0 || Days asked from Tally=364, Days checked against Tally=2, Days saved=0]
PASS T11.12  Settings ForceFullCheck (screen: Full check): VchHistory, LedgerOpClBalance and DailyStock identical to a fresh 1.2-way pull   [6264 rows compared; 366 Stock Summary requests (1.2: 366); Groups added=0, Groups changed=0, Ledgers added=0, Ledgers changed=0, Ledger balances saved=43, Vouchers removed (deleted in Tally)=0, Ledgers matching Tally=42, Ledgers not matching Tally=0 || Days saved=366]
     mock: edited a1b2c3d4-0000176d Sales GST GT/1112
PASS T11.13  A voucher of any year edited (random), all years pulled again: VchHistory, LedgerOpClBalance and DailyStock identical to a fresh 1.2-way pull   [6264 rows compared; 366 Stock Summary requests (1.2: 366); Groups added=0, Groups changed=0, Ledgers added=0, Ledgers changed=0, Ledger balances saved=43, Vouchers saved=0, Voucher lines saved=0, Vouchers removed (deleted in Tally)=0, Ledgers matching Tally=42, Ledgers not matching Tally=0 || Days asked from Tally=364, Days checked against Tally=2, Days saved=0]
     mock: deleted a1b2c3d4-00000de2 2024-05-06 Receipt 680
PASS T11.14  Pull All after a delete: identical to a fresh 1.2-way pull   [ Stock items added=0, Stock items changed=1, Groups added=0, Groups changed=0, Ledgers added=0, Ledgers changed=0, Ledger balances kept (unchanged)=43, Vouchers removed (deleted in Tally)=1, Ledger balances saved=43, Running balances updated (ledgers)=2, Ledgers matching Tally=42, Ledgers not matching Tally=0, Days asked from Tally=328, Days checked against Tally=2, Days saved=0]
== T12 Tally that does not answer the voucher count (port 9004, -no-count)
PASS T12.1  First pull: VchHistory, LedgerOpClBalance and DailyStock identical to a fresh 1.2-way pull   [6266 rows compared; 366 Stock Summary requests (1.2: 366); Groups added=0, Groups changed=0, Ledgers added=0, Ledgers changed=0, Ledger balances saved=43, Vouchers saved=1679, Voucher lines saved=5857, Cancelled/optional (not stored)=21, Vouchers removed (deleted in Tally)=0, Running balances updated (ledgers)=43, Ledgers matching Tally=42, Ledgers not matching Tally=0 || Days asked from Tally=364, Days checked against Tally=2, Days saved=366]
     mock: deleted a1b2c3d4-00000f2a 2024-07-16 Purchase 632
PASS T12.2  Older voucher deleted, no count available: VchHistory, LedgerOpClBalance and DailyStock identical to a fresh 1.2-way pull   [6261 rows compared; 259 Stock Summary requests (1.2: 366); Groups added=0, Groups changed=0, Ledgers added=0, Ledgers changed=0, Ledger balances saved=43, Vouchers removed (deleted in Tally)=1, Running balances updated (ledgers)=4, Ledgers matching Tally=42, Ledgers not matching Tally=0 || Days asked from Tally=258, Days checked against Tally=1, Days saved=259]
     mock: deleted a1b2c3d4-00000e04 2024-05-14, added a1b2c3d4-00001e85 2024-11-20 Purchase
PASS T12.3  Delete + add, no count available: VchHistory, LedgerOpClBalance and DailyStock identical to a fresh 1.2-way pull   [6263 rows compared; 322 Stock Summary requests (1.2: 366); Groups added=0, Groups changed=0, Ledgers added=0, Ledgers changed=0, Ledger balances saved=43, Vouchers saved=1, Voucher lines saved=4, Vouchers removed (deleted in Tally)=1, Running balances updated (ledgers)=6, Ledgers matching Tally=42, Ledgers not matching Tally=0 || Days asked from Tally=320, Days checked against Tally=2, Days saved=132]
== T13 Options kept from 1.2
PASS T13.1  DailyStockMode = EveryDay asks Tally for every day (as 1.2)   [366 requests]
PASS T13.2  'Daily stock only from' a date asks every day from that date (as 1.2)   [31 requests]
PASS T13.3  ...and the rows are still identical to a fresh 1.2-way pull
PASS T13.4  Fast run after a 'from date' run: VchHistory, LedgerOpClBalance and DailyStock identical to a fresh 1.2-way pull   [6262 rows compared; 366 Stock Summary requests (1.2: 366); Groups added=0, Groups changed=0, Ledgers added=0, Ledgers changed=0, Ledger balances saved=43, Vouchers removed (deleted in Tally)=0, Ledgers matching Tally=42, Ledgers not matching Tally=0 || Days asked from Tally=364, Days checked against Tally=2, Days saved=0]

RESULT: 22 passed, 0 failed
```

## Comparison with the real 1.2 code

`Bench` (large company, 3,000 vouchers a year) and `SmallBench` (10 vouchers a year) were run once with the unchanged 1.2 source and once with 1.3, against the same simulated Tally: pull masters, pull vouchers, daily stock, one voucher edited and one deleted in Tally, Pull All, Push All of 169 / 39 portal entries, push again, pull the pushed vouchers back. Afterwards everything stored was written out (YearMaster, LedgerMaster, GroupMaster, StockItemMaster, LedgerOpClBalance, VchHistory with running balances and AlterIDs, DailyStock, the push status and error of every entry):

| Company | Lines written out | 1.2 vs 1.3 |
|---|---:|---|
| Large | 22,285 | identical (`cmp`: no difference) |
| Small | 1,136 | identical |

## 1.4.1: a refused push keeps status 'saved'

Date: 5 November 2026. Change: when Tally refuses an entry (or it is not sent because of a check), the connector no longer
sets `status = 'Failed'`. The entry keeps `saved`, so the portal still lists it in Transaction Management (view / edit), and
the next Push sends it again. The reason is still written to `sync_error` (with `pushed_on`, `push_attempts`) and listed on
tab 4. Tab 4 also still lists rows that 1.4.0 marked `Failed`; `sql/06-failed-back-to-saved.sql` puts those back to `saved`.

The tests that expected `Failed` now expect `saved` + a reason (T9.6, T9.8, T9.12, T10.2, T14.2). Results:

```
final-14.txt:RESULT: 7 passed, 0 failed
final-mock-tests.txt:RESULT: 90 passed, 0 failed
final-13.txt:RESULT: 22 passed, 0 failed
final-edu.txt:RESULT: 3 passed, 0 failed
```

Stored data compared with 1.4.0 on the same day (large company, 3,000 vouchers a year, and the small company): identical
except the 3 refused entries, whose status is `saved` instead of `Failed` (same reason text). Nothing is sent twice:
"Pushing again sends nothing" (T9.14) and "lost result: not created twice" (T10.2) still pass.
Not tested: SQL Server (the `06` script was reviewed by hand only), real TallyPrime, Windows.

## 1.4: sales invoice discount and Other Charges (verbatim)

1.4 sends the discount % of a sales invoice line (Tally item discount) and the invoice's Other Charges (Freight, Packing ...)
as their own ledger lines. Both come from the portal's Sales Invoice (Client Login) / FM manual invoice and need
`sql/balantro-sales-invoice.sql` on the database; without it push works as 1.3.1. Simulated Tally on port 9010.

```
PASS T14.1  Discount 10%: item amount 4,320 (12 x 400 less 10%) and Discount 10 on the item line   [err='' amount=4320 discount=10]
PASS T14.2  Other Charges: Freight Inward 500 as its own ledger line on the sales side   [amount=500]
PASS T14.3  Debit and credit totals match (party 5,688 = items + charges + CGST + SGST + round-off)   [sum=0.0]
PASS T14.4  A total that does not match the lines is refused before Tally (same check as before)   [Debit and credit do not match: the amounts add up to -12.00 instead of 0 (debit is negative, credit positive).]
PASS T14.5  Without the new columns: same as 1.3.1 (amount = qty x rate, no discount)   [err='' amount=4800]
PASS T14.6  XML: item line has <DISCOUNT>10</DISCOUNT> and amount 4320
PASS T14.7  XML: Freight Inward ledger line with amount 500
RESULT: 7 passed, 0 failed
```

All earlier tests were run again on 1.4: 90 + B1 + 22 + 3 (Educational mode) passed. The 1.2 and 1.4 dumps of the large
and small benchmark runs (pull + push against the same simulated Tally data) are identical.


## 1.3.1: Tally in Educational mode (verbatim)

1.3.1 adds an explanation to Tally's misleading "Voucher date is missing" error, and fixes the crash "id is neither a DataColumn..." on tab 5 in basic mode. The simulated Tally was started with `-edu` (only the 1st, 2nd and 31st accepted, with Tally's exact message). All tests above were run again on 1.3.1: 90 + B1 + 22 passed; 1.2 vs 1.3.1 dumps still identical.

```
== T14 Tally in Educational mode (simulated, port 9005, -edu): only the 1st, 2nd and 31st are accepted
PASS T14.1  Entries dated 10-09-2025 fail with Tally's message plus the connector's explanation (date sent, Educational mode)   [11 entries; e.g. Voucher date is missing for: 'Sales' voucher DEMO/S/001.  Verify the data, resolve errors (if any) and retry Split. [Connector: the date 10-09-2025 was sent. Tally gives this message when it refuses the date: in Educational (unlicensed) mode Tally accepts only the 1st, 2nd and 31st of a month; also check that the date is inside the company's books period.]]
PASS T14.2  None of them is marked Synced
PASS T14.3  The same entry dated 01-09-2025 is accepted (Retry failed)   [Sales synced=1, Sales failed=4]

RESULT: 3 passed, 0 failed
```

## 1.2 tests run on 1.3 (verbatim)

```
== T0 Login (simulated Balantro login API /api/v1/emp_sign_in)
PASS T0.1  Data Entry Operator logs in through the API   [Test DataEntryOperator <deo@demo.test> (DataEntryOperator, user id 501), until 08:31 UTC]
PASS T0.2  Wrong password is refused with the API's message   [Invalid email or password]
PASS T0.3  A Manager (accepted by the API) is refused by the connector: Data Entry Operators only   [Only DataEntryOperator users can use the connector. You are logged in as 'Manager'.]
PASS T0.4  IP not whitelisted: the API's message is shown   [Access denied. Your IP address is not whitelisted.]
PASS T0.5  A password with quotes and backslashes is sent correctly (JSON escaped; the old code broke here)
PASS T0.6  Empty email or password is not sent   [Enter your email and password.]
PASS T0.7  Login server unreachable: clear message   [Cannot reach the login server (http://localhost:9555/api/v1/emp_sign_in): Connection refused 127.0.0.1:9555 (localhost:9555) Check the internet connection and LoginApiUrl.]
PASS T0.8  No login, no connector   [Log in first.]
PASS T0.9  Expired login: Tally is not even asked for its companies   [Your login has expired (04-11-2026 07:31). Log in again.]
PASS T0.10  Expired login: Pull Masters, Pull Vouchers and Push All are refused and nothing is written (not even the run log)   [Your login has expired (04-11-2026 07:31). Log in again.]
PASS T0.11  An operator not assigned to this client cannot open it   [other@demo.test is not assigned to this client in Balantro (clients_data_entry_operators). Ask an administrator to assign the client.]
PASS T0.12  ...nor pull or push for it (checked again in every run)   [other@demo.test is not assigned to this client in Balantro (clients_data_entry_operators). Ask an administrator to assign the client.]
PASS T0.13  Operator deactivated in Balantro after logging in: the next run is refused   [Your user (deo@demo.test) is not active in Balantro.]
PASS T0.14  Operator's type changed in Balantro: refused   [Only DataEntryOperator users can use the connector (deo@demo.test is Manager).]
PASS T0.15  Valid login, active and assigned: the run goes ahead and its log names the user   [Done - Groups added: 29, Groups changed: 0, Ledgers added: 43, Ledgers changed: 0, Stock items added: 12, Stock items changed: 0]
Balantro Tally Connector - MOCK test run 2026-11-04 07:31
Simulated Tally (mocktally) on port 9000 with -keep-remoteid, and on port 9001 without; in-memory store.
These results say nothing about real TallyPrime or SQL Server; see the real-environment checklist.

== T1 Connection
PASS T1.1  Tally company is matched to the Balantro client by GUID   [Shah Traders (demo client)]
PASS T1.2  A company with no client is refused and nothing is written   [No Balantro client has the GUID of "શ્રી ગણેશ એન્ટરપ્રાઇઝ" (e5f6a7b8-0000-4c1e-9f00-000000000002). Set users.guid of the client to this GUID first (nothing was changed).]
PASS T1.3  Tally not running: clear error   [Cannot reach Tally at http://localhost:9555: Connection refused 127.0.0.1:9555 (localhost:9555)]
== T2 Financial years
PASS T2.1  Years from books beginning to today   [2026-2027 2025-2026 2024-2025 2023-2024 2022-2023]
PASS T2.2  Choosing a year creates its YearMaster row with iVchAlterID 0
PASS T2.3  Choosing it again does not add a second row
== T3 Pull masters
     Groups added=28, Groups changed=1, Ledgers added=43, Ledgers changed=0, Stock items added=12, Stock items changed=0
PASS T3.1  Pull masters completes
PASS T3.2  One GroupMaster row per Tally group   [29 vs 29]
PASS T3.3  Old GroupMaster row without GUID is adopted (same id, now with the GUID)
PASS T3.4  Sub-group parent ids (Surat Debtors -> Sundry Debtors -> Current Assets -> primary 0)
PASS T3.5  IsRevenue set for revenue groups only
PASS T3.6  One LedgerMaster row per Tally ledger   [43 vs 43]
PASS T3.7  Ledger group levels: primary / sub / sub-to-sub   [Current Assets / Sundry Debtors / Surat Debtors]
PASS T3.8  Two-level ledger: sub-to-sub is 0
PASS T3.9  users.iLedgerAlterID saved   [200 vs 200]
PASS T3.10  Every ledger has the company GUID / its own GUID
PASS T3.11  Second pull with no change in Tally changes nothing   [Groups added=0, Groups changed=0, Ledgers added=0, Ledgers changed=0, Stock items added=0, Stock items changed=0]
     mock: edited ledger Shree Krishna Traders
PASS T3.12  Ledger edited in Tally: only that ledger is read again (incremental)   [Groups added=0, Groups changed=0, Ledgers added=0, Ledgers changed=0, Stock items added=0, Stock items changed=0]
PASS T3.13  Stock items saved   [12]
== T4 Pull vouchers 2024-2025
     Groups added=0, Groups changed=0, Ledgers added=0, Ledgers changed=0, Ledger balances saved=43, Vouchers saved=1679, Voucher lines saved=5857, Cancelled/optional (not stored)=21, Vouchers removed (deleted in Tally)=0, Running balances updated (ledgers)=43, Ledgers matching Tally=42, Ledgers not matching Tally=0
PASS T4.1  Pull vouchers completes
PASS T4.2  YearMaster.iVchAlterID moved to Tally's counter   [7896 vs 7896]
PASS T4.3  Every voucher of the year stored once   [1679 vs 1679]
PASS T4.4  Every ledger line stored once   [5857 vs 5857]
PASS T4.5  Each voucher balances (DR + CR = 0)
PASS T4.6  Signs: DRAmount <= 0, CRAmount >= 0
PASS T4.7  Date text like 1-Apr-24   [1-Apr-24]
PASS T4.8  All years outside 2024-2025 untouched
PASS T4.9  No running balance left empty
PASS T4.10  Connector's own check: every ledger adds up to Tally's closing   [match 42, differ 0]
PASS T4.11  Independent check: last running balance of each ledger = Tally closing on 31-Mar-2025   [35 ledgers match]
PASS T4.12  LedgerOpClBalance: revenue ledgers open at 0, balance-sheet ledgers carry forward   [Sales open 0, HDFC open -36549930.00]
PASS T4.13  Second pull with no change: nothing saved, nothing removed   [Groups added=0, Groups changed=0, Ledgers added=0, Ledgers changed=0, Ledger balances saved=43, Vouchers removed (deleted in Tally)=0, Ledgers matching Tally=42, Ledgers not matching Tally=0]
== T5 Incremental: all years, then edit, delete and add in Tally
PASS T5.1  Pull vouchers 2026-2027   [Groups added=0, Groups changed=0, Ledgers added=0, Ledgers changed=0, Ledger balances saved=43, Vouchers saved=993, Voucher lines saved=3516, Cancelled/optional (not stored)=19, Vouchers removed (deleted in Tally)=0, Running balances updated (ledgers)=43, Ledgers matching Tally=42, Ledgers not matching Tally=0]
PASS T5.1  Pull vouchers 2025-2026   [Groups added=0, Groups changed=0, Ledgers added=0, Ledgers changed=0, Ledger balances saved=43, Vouchers saved=1677, Voucher lines saved=5984, Cancelled/optional (not stored)=23, Vouchers removed (deleted in Tally)=0, Running balances updated (ledgers)=43, Ledgers matching Tally=42, Ledgers not matching Tally=0]
PASS T5.1  Pull vouchers 2023-2024   [Groups added=0, Groups changed=0, Ledgers added=0, Ledgers changed=0, Ledger balances saved=43, Vouchers saved=1675, Voucher lines saved=5931, Cancelled/optional (not stored)=25, Vouchers removed (deleted in Tally)=0, Running balances updated (ledgers)=43, Ledgers matching Tally=42, Ledgers not matching Tally=0]
PASS T5.1  Pull vouchers 2022-2023   [Groups added=0, Groups changed=0, Ledgers added=0, Ledgers changed=0, Ledger balances saved=43, Vouchers saved=1681, Voucher lines saved=5937, Cancelled/optional (not stored)=19, Vouchers removed (deleted in Tally)=0, Running balances updated (ledgers)=43, Ledgers matching Tally=42, Ledgers not matching Tally=0]
     mock: edited a1b2c3d4-00000ecb Sales GST GT/711
PASS T5.2  Voucher edited in Tally: exactly that voucher is read again   [saved 1]
PASS T5.3  ...and replaced, not duplicated
     mock: deleted a1b2c3d4-0000019b 2022-06-30 Receipt 92
PASS T5.4  Voucher deleted in Tally is removed from VchHistory   [Groups added=0, Groups changed=0, Ledgers added=0, Ledgers changed=0, Ledger balances saved=43, Vouchers removed (deleted in Tally)=1, Running balances updated (ledgers)=2, Ledgers matching Tally=42, Ledgers not matching Tally=0]
PASS T5.5  Balances still add up after the delete
     mock: added a1b2c3d4-00001e85
PASS T5.6  Voucher added in Tally is read (only that one)   [Groups added=0, Groups changed=0, Ledgers added=0, Ledgers changed=0, Ledger balances saved=43, Vouchers saved=1, Voucher lines saved=5, Vouchers removed (deleted in Tally)=0, Running balances updated (ledgers)=6, Ledgers matching Tally=42, Ledgers not matching Tally=0]
== T6 Failure: a ledger missing in LedgerMaster
     Groups added=0, Groups changed=0, Ledgers added=0, Ledgers changed=0, Ledger balances saved=42, Vouchers saved=1642, Voucher lines saved=5865, Cancelled/optional (not stored)=25, Vouchers failed=33, Running balances updated (ledgers)=34 | errors: Some vouchers could not be saved (see the list). YearMaster.iVchAlterID is kept at 1915 so they are read again on the next run. Fix the cause (usually pull masters) and run Pull Vouchers again.
PASS T6.1  The run reports the failure
PASS T6.2  YearMaster.iVchAlterID stops just before the first failed voucher (never past it)   [1915 vs 1915]
PASS T6.3  Failed vouchers are not stored
PASS T6.4  Full master pull matches the old row by name and gives it its GUID (same id, no second row)   [Groups added=0, Groups changed=0, Ledgers added=0, Ledgers changed=7, Stock items added=0, Stock items changed=2]
PASS T6.5  Next run completes the year without duplicates   [Groups added=0, Groups changed=0, Ledgers added=0, Ledgers changed=0, Ledger balances saved=43, Vouchers saved=1544, Voucher lines saved=5491, Cancelled/optional (not stored)=25, Vouchers removed (deleted in Tally)=0, Running balances updated (ledgers)=35, Ledgers matching Tally=42, Ledgers not matching Tally=0]
== T7 Failure: database error while saving
PASS T7.1  Database error: run fails, AlterID not advanced, nothing stored   [Simulated SQL error (transaction rolled back)]
PASS T7.2  Next run loads the year completely   [Groups added=0, Groups changed=0, Ledgers added=0, Ledgers changed=0, Ledger balances saved=43, Vouchers saved=1680, Voucher lines saved=5935, Cancelled/optional (not stored)=19, Vouchers removed (deleted in Tally)=0, Running balances updated (ledgers)=35, Ledgers matching Tally=42, Ledgers not matching Tally=0]
PASS T7.3  Running balances left empty by a stopped run are filled next time
== T8 Daily stock
PASS T8.1  One row per day from 31-Mar-2024 to 31-Mar-2025   [366 rows]
PASS T8.2  Values come from the Stock Summary (not all equal, not zero)
PASS T8.3  Value of a day = total of that day's Stock Summary   [5754930.00]
PASS T8.4  Restart from a date saves only those days, no duplicates   [Days saved=31]
PASS T8.5  Client with hand-entered stock: daily stock not generated, YearMaster stock untouched
PASS T8.6  Hand-entered stock saved with the old sign convention (x -1)
== T9 Push (demo portal entries -> simulated Tally)
     Ledgers synced=2, Ledgers failed=1, Sales outside 2025-2026 (not sent)=1, Sales synced=3, Sales failed=2, Purchase synced=2, Credit Notes synced=1, Debit Notes synced=1, Journal (JV) synced=1, Bank (Payment / Receipt / Contra) failed=1, Bank (Payment / Receipt / Contra) synced=3
     LED LED-2 Synced: Already in Tally: Ledger 'Cash' already exists in Tally.
     LED LED-3 Failed: Group 'No Such Group' does not exist in Tally.
     SAL SAL-4 Failed: Debit and credit do not match: the amounts add up to -20.00 instead of 0 (debit is negative, credit positive).
     SAL SAL-6 Failed: Party ledger 'Unknown Party Ltd' does not exist in Tally.
     BNK BNK-4 Failed: vch_type 'Transfer' is not Payment, Receipt or Contra.
PASS T9.1  New ledger created; existing one recognised; bad group fails
PASS T9.2  Exactly one ledger added in Tally   [43 -> 44]
PASS T9.3  Sales with items + taxes + round-off synced
PASS T9.4  Sales without items (standard GST) synced
PASS T9.5  Sales with custom GST rows synced
PASS T9.6  Unbalanced sales fails with the reason, nothing sent   [Debit and credit do not match: the amounts add up to -20.00 instead of 0 (debit is negative, credit positive).]
PASS T9.7  Entry dated outside the chosen year is not sent (stays saved)
PASS T9.8  Unknown party ledger fails with the reason   [Party ledger 'Unknown Party Ltd' does not exist in Tally.]
PASS T9.9  Two purchase bills with the same number and date from different suppliers are both created
PASS T9.10  Credit note (against invoice) and debit note synced
PASS T9.11  Journal synced
PASS T9.12  Bank receipt, payment and contra synced; unknown vch_type fails
PASS T9.13  Tally has exactly one new voucher per synced entry   [7812 + 11 -> 7823]
PASS T9.14  Pushing again sends nothing (Synced rows are never sent again)   [Sales outside 2025-2026 (not sent)=1]
PASS T9.15  Retry failed: the corrected entry is synced   [Sales failed=1, Sales synced=1]
PASS T9.16  Lost result: sent again, found in Tally by REMOTEID, marked Synced, NOT created twice   [Sales outside 2025-2026 (not sent)=1, Sales synced=1, Purchase synced=1, Bank (Payment / Receipt / Contra) synced=1]
PASS T9.17  Mark as already in Tally (user decision) sets Synced without sending
PASS T9.18  Pushed vouchers come back in the next pull and balances still add up   [Groups added=0, Groups changed=0, Ledgers added=1, Ledgers changed=0, Ledger balances saved=44, Vouchers saved=12, Voucher lines saved=45, Vouchers removed (deleted in Tally)=0, Running balances updated (ledgers)=18, Ledgers matching Tally=43, Ledgers not matching Tally=0]
== T10 Duplicate safety when Tally does not keep the REMOTEID (second simulated Tally)
PASS T10.1  Push works the same   [11 synced]
     SAL SAL-1 Failed: Not created: Already in Tally: Sales DEMO/S/001 dated 10-09-2025. It could not be confirmed as this entry (entered in Tally by hand, or an earlier push). Check Tally: if it is this entry, use 'Mark as already in Tally' on the Failed screen; otherwise correct the entry on the portal.
     PUR PUR-1 Failed: Not created: Tally already has a Purchase dated 10-09-2025 with the same ledgers and amounts (number A7816). It could not be confirmed as this entry (entered in Tally by hand, or an earlier push). Check Tally: if it is this entry, use 'Mark as already in Tally' on the Failed screen; otherwise correct the entry on the portal.
     BNK BNK-1 Failed: Not created: Tally already has a Receipt dated 10-09-2025 with the same ledgers and amounts (number A7821). It could not be confirmed as this entry (entered in Tally by hand, or an earlier push). Check Tally: if it is this entry, use 'Mark as already in Tally' on the Failed screen; otherwise correct the entry on the portal.
PASS T10.2  Lost result: NOT created twice (numbered sales found by number; purchase and bank by date + amounts); left Failed for a person to check   [count 7823 vs 7823]

RESULT: 90 passed, 0 failed

Large-year run (simulated Tally with ~7,000 vouchers in 2024-25, saved in several parts):
PASS B1  Large year saved in 3 parts, every ledger matches Tally (2.5 s)   [Groups added=29, Groups changed=0, Ledgers added=43, Ledgers changed=0, Ledger balances saved=43, Vouchers saved=6919, Voucher lines saved=24475, Cancelled/optional (not stored)=81, Vouchers removed (deleted in Tally)=0, Running balances updated (ledgers)=43, Ledgers matching Tally=42, Ledgers not matching Tally=0]
```

## Notes from testing

- **T6 (missing ledger)** first showed that a LedgerMaster row deleted by hand leaves VchHistory rows of other years pointing at the old id. The connector's "check against Tally" caught it, as it should. The test was changed to blank the row's GUID instead (as rows from the old connector can be). That case is handled: the row is matched by name and keeps its id.
- **Duplicate safety in the worst case (T10):** when Tally does not keep the REMOTEID, an entry whose result was lost is still not created twice:
  - numbered sales are recognised by type, number and date
  - purchases and bank entries are recognised by type, date and amounts
  
  It is left `Failed` for a person to confirm with "Mark as already in Tally".
- Real TallyPrime is expected to keep the REMOTEID. Step 5 "Lost result" of `TESTING.md` checks this.

- **1.3, T11.11:** a change that no AlterID shows (only possible in the simulation) was caught by the daily-stock sample check, and every day was then asked again. Ledger balances are re-read from Tally at least every 24 h (`DeletedCheckFullEveryHours`, T11.11b); in real Tally every master change raises AltMstId, which makes the next pull read them at once.
- **1.3, first version of the tests** found that the simulated Tally did not answer the count request (the company name arrives XML-escaped). The connector then did the full check every time and the results were still correct - which is the intended fall-back. The simulation was fixed; T12 keeps testing the fall-back.
