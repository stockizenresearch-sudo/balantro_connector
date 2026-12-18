# Balantro Tally Connector 1.7.19 (based on 1.7.18)

## Problem

3A Industries (client 20275): Push All failed for all 233 Sales entries with

> `Ledger 'Sales 18%' does not exist in Tally.`

The ledger exists in TallyPrime, in the open and matching company (GUID 34433016-…), under Sales Accounts. In the TallyPrime
Group Summary it is shown as **`SALES  18%`**.

## 1. Where the error comes from: the Connector itself, before anything is sent to Tally

The message is created by the Connector. **No XML request was sent to Tally for any of the 233 entries, and Tally gave no
answer.**

- **File:** `Engine/Push/VoucherPush.cs`.
- **Method:** `TallySyncService.Assemble(...)`, which checks every row of a voucher before any voucher XML is built.
- **Code in 1.7.18:**
  - line 273 (ledger lines): `if (lk.Ledger(l.Ledger) == null) return "Ledger '" + l.Ledger + "' does not exist in Tally.";`
  - line 300 (ledger of the items in With Item invoices): same check;
  - line 261 (party ledger): the "Party ledger … does not exist" variant.
- **What it checks against:** `lk` is a `TallyLookups`, read from Tally once per push by `LoadLookups`
  (`Engine/Push/TallyLookups.cs`, line 147). It is a Ledger collection request (`Name, LanguageName, Parent, GUID, MasterID,
  …`) for **the open company only**: `co.Name`, the company checked by GUID.
- **How names are stored:** every name and alias Tally returns goes into
  `Dictionary<string, LedgerInfo>(StringComparer.OrdinalIgnoreCase)`, via `TallyClient.AllNames()` → `Util.Clean()`, which
  **only trims the ends** (`Engine/Tally/TallyClient.cs` 412–429, `Engine/Core/Util.cs` 15–27).
- **How names are looked up:** `TallyLookups.Ledger(name)` (lines 36–40) does `Ledgers.TryGetValue(name.Trim())`.

So the check ignores upper / lower case and spaces at the ends, but **every character inside the name, including each space,
must be the same**.

When the check fails, `Assemble` returns the message, the entry is marked Failed, and the website gets the reason. The log
confirms nothing reached Tally: the push took 19 s with `0 created, 0 already in Tally, 233 failed`, and every entry shows
`Tally Voucher No: N/A`.

## 2. Where the ledger name comes from (database → push line)

The tables and columns below come from `Store/SqlStore.cs` (line 818) and `Sync/PushSync.cs` (`Invoice`, lines 657–777),
checked against the schema script.

| Data | SQL Server table . column |
|---|---|
| Sales ledger of an entry without items, standard GST | `sales_transactions.sales_ledger_name`, or `sales_transactions.sales_ledger` when that is empty (PushSync line 668) |
| Ledger of the items (With Item) | the same value, sent as the items' accounting allocation |
| Sales ledger of rate-wise ("custom") GST rows | `SalesCustomGst.ledger_name` (one line per ledger and rate since 1.7.18) |
| GST ledgers | `sales_transactions.cgst_ledger_name` / `sgst_ledger_name` / `igst_ledger_name`, or `SalesCustomGst.cgst/sgst/igst_ledger_name` |
| Where the website takes the names from | `LedgerMaster.strCustomerName` (ledgers pulled from Tally: `iLedgerId`, `strGUID`, `strParents`, `iPartyId`) and `ledgers.Name` (ledgers created on the website: `id`, `Parent`, `IsActive`, `iPartyId`); see `Ledger::getLedgerById / getLedgerByName` on the website |

The Connector copies the stored text into the push line **unchanged** (only the ends are trimmed). There is no ledger-id or
GUID lookup on the Connector side: the Tally ledger is identified by **name or alias** within the open company.

**How the website matches names:** `Ledger::getLedgerByName` on the website ignores **all** spaces and quotes and upper /
lower case. So the website accepts "Sales 18%" for a Tally ledger "SALES  18%", while the Connector (1.7.18) does not.

## 3. Why Tally shows `SALES  18%` while the Connector says `Sales 18%` does not exist

- **Not upper / lower case.** The Connector's dictionary ignores case. Tested: `'PURCHASE GST 18%'` finds `'Purchase GST 18%'`
  on 1.7.18 and 1.7.19 (E11).
- **Not spaces at the ends.** Both sides are trimmed.
- **Not company selection or another year.** The lookups are read for the company that passed the GUID check, and the
  Ledger collection is not limited to a year.
- **Not a parser problem.** Ledger names are read from the `NAME` attribute / `NAME.LIST` with their inner spaces intact
  (tested, U10).
- **Not a stale cache.** The lookups are read fresh at each push.
- **Not voucher building.** The name is not changed on the way, and the failure happens before any XML exists.
- **What remains:** the two names differ **inside**. TallyPrime's Group Summary shows the ledger as `SALES  18%`, with a
  visibly wider gap than a single space: **two spaces** (or another white-space character such as a non-breaking space).
  The website text is `Sales 18%` with one. A dictionary lookup treats `SALES␣␣18%` and `Sales␣18%` as different keys, hence
  "does not exist".

Reproduced on the old code against the simulated Tally: a Tally ledger `SALES  18%` and an entry with `Sales 18%` give
exactly `Ledger 'Sales 18%' does not exist in Tally.` (`verification\Before1719-on-1718.txt`, E1).

**To confirm on your data** (read-only, nothing is changed), run `Source\sql\19-ledger-name-spacing-readonly.sql` in SSMS. It
shows the stored names of the failed entries and of the ledger in `LedgerMaster` / `ledgers`, with each space as `·`, the
byte length and the hex bytes. If it shows a difference that is **not** white space (another letter, symbol or character),
1.7.19 will still, correctly, report the ledger as missing, and the name must be corrected on the website.

**Second risk found in 1.7.18 (Ledgers button).** If a ledger `Sales 18%` created on the website (`ledgers`, `IsActive = 1`)
was pushed with the **Ledgers** button, 1.7.18 did not recognise `SALES  18%` as existing. It would have asked Tally to create
a **second ledger** `Sales 18%`. On the simulated Tally it did (`Before1719-on-1718.txt` E12: 2 ledgers). 1.7.19 reports it
as already in Tally.

## 4. The fix (1.7.19)

**Files changed:**
- `Engine/Push/TallyLookups.cs`
- `Engine/Push/VoucherPush.cs`
- `Properties/AssemblyInfo.cs` (1.7.19.0)

**New files:**
- `tests-mock/Test1719.cs`
- `sql/19-ledger-name-spacing-readonly.sql`

Full diff: `CHANGES-1.7.18-to-1.7.19.diff`.

**How a name from Balantro is now looked up**, still only among the ledgers of the open, GUID-checked company:

1. **Exact match:** the same name or alias, ignoring upper / lower case and spaces at the ends. This is **exactly the 1.7.18
   rule, and the name is sent exactly as before**, so working customers see no change.
2. **Otherwise, one Tally ledger whose name or alias differs only in upper / lower case or white space.** White space here
   means ordinary and non-breaking spaces, tabs and zero-width characters, anywhere in the name; every other character must
   be identical. That ledger is used, and the voucher is sent with **Tally's own name** (its primary name, also when an alias
   matched). This is what the XML then carries:
   - `<LEDGERNAME>SALES  18%</LEDGERNAME>` in ledger lines;
   - the same in the items' `ACCOUNTINGALLOCATIONS`;
   - the Tally party name in `PARTYLEDGERNAME`.

   The read-back check compares with the same name.
3. **Two or more *different* Tally ledgers match in step 2** (for example `Discount 5%` and `Discount  5%` both exist): nothing
   is chosen. The entry fails with a message naming both ledgers. A ledger is never guessed, created or swapped for another.
4. **No match at all:** the same message as before (`Ledger '…' does not exist in Tally.`), so the website and Failed
   Entries texts are unchanged.

**Also corrected by the same lookup** (they all use `TallyLookups.Ledger`):
- **Ledgers button:** a website ledger whose name differs from the Tally ledger only in case or spaces is reported "already
  exists in Tally" instead of being created twice. The existing "same name under another group" conflict rule still applies.
- The Bank Name / Contra checks and Confirm from Tally.

**Log (activity log and log file):** each name is written once per push. For example:

```
Ledger lookup: 'Sales 18%' from Balantro (Sales·18%) is the ledger 'SALES  18%' (SALES··18%) in Tally company "3A INDUSTRIES - …",
GUID …, master id …, group 'Sales Accounts'. The names differ only in upper / lower case or spaces; the entry is sent to Tally with Tally's name.
```

The log also records a missing name (with the company and the number of names read) and an ambiguous name. No password or
connection details are logged.

**Unchanged:**
- amounts, GST, round-off, signs for Sales / Purchase / Credit Note / Debit Note, and the 1.7.18 grouping per ledger and
  rate;
- voucher numbers, duplicate protection, retries, and the website contract;
- the database: no schema change, nothing written apart from the usual push results.

**Possible side effects and limits:**
- **Spaces are ignored entirely.** A name differing only in spaces now resolves to the ledger, for example `Sales 18 %` or
  even `Sal es 18%` → `SALES 18%`, but only when exactly one Tally ledger matches. This is the same rule the website already
  uses to match ledger names (it is stricter: quotes are not ignored).
- **One invoice with two spellings of the same ledger** (for example one rate-wise row "Sales 18%" and another
  "SALES  18%"): both rows reach the same Tally ledger but as two lines of that ledger at the same rate, not one. Totals are
  correct. This only happens when one invoice mixes spellings.
- **Not tested with TallyPrime.** Whether TallyPrime's own import would accept `Sales 18%` for `SALES  18%` was not tested
  and does not matter: 1.7.19 sends Tally's exact name.

## 5. Tests (`verification\`)

All runs use the simulated Tally (`mocktally`, `mocktally17`) and the in-memory store on Linux / .NET 8, the same method as
the earlier releases. They are **not** TallyPrime or SQL Server.

### Test1719 on 1.7.19: **38 passed, 0 failed** (`Test1719-on-1719.txt`)

**Unit tests (U):**
- exact name; case only; `Sales 18%` → `SALES  18%`;
- spaces at the ends; non-breaking space; tab and zero-width space;
- alias, exact and with a space (the primary name is sent);
- missing ledger;
- two similar ledgers, exact names picked; the ambiguous name refused with both ledgers named;
- `Sales 18 % Export` stays apart from `SALES  18%`; a different character (`-`) is never ignored;
- same name in two companies;
- XML names keep inner spaces; a nameless ledger is skipped; an empty or cut-off answer never produces a wrong match.

**End to end (E)**, where the simulated Tally has `SALES  18%`, `Discount 5%` and `Discount  5%`:
- Sales, standard GST: Synced, line on `SALES  18%`;
- Sales, rate-wise GST with a non-breaking space: one line of 15,000;
- Sales With Item;
- missing `Sales 28%`: same message as before, nothing sent;
- ambiguous `Discount   5%`: refused, nothing sent;
- ledger of another company only: refused;
- party `Patel  &  Sons` → `Patel & Sons`;
- exact names unchanged;
- Purchase (`purchase  gst  18%`), Credit Note, Debit Note (case only);
- Ledgers button: no second ledger; no ledger created by voucher pushes.

**Log (L):** one line per resolved, missing and ambiguous name, with company, GUID, group and the spaces shown; no secrets.

### The same end-to-end checks on 1.7.18 (`Before1719-on-1718.txt`): 6 passed, 12 failed

1.7.18 reproduces the reported message. It also creates the duplicate ledger with the Ledgers button.

### Earlier suites, 1.7.18 vs 1.7.19 (`regression-1.7.18-vs-1.7.19.txt`)

TestRunner, Test13, Test13 (educational mode), Test14, Test171, Test1714, Test1716, Test1717 and Test1718 give **identical
results check by check** on both versions. Test1717 is 26/0 and Test1718 10/0; the older suites' pre-existing failures are
the same in both.

**Build:**
- C# 5, Release, AnyCPU prefer 32-bit, against the .NET Framework 4.8 reference assemblies;
- 0 errors and 1 warning (CS0649, the same as 1.7.18);
- the unchanged 1.7.18 source built the same way gives an exe of exactly the same size as the 1.7.18 you have.

**NOT TESTED:**
- real TallyPrime, the production SQL Server, and the Windows user interface;
- no Push was run against your company.

## 6. Install, check, rollback

**Before installing:**
1. Run `Source\sql\19-ledger-name-spacing-readonly.sql` (read only) to see the exact stored names.
2. Take a TallyPrime data backup of the company.

**Install:**
1. Close the Connector.
2. Back up `BalantroTallyConnector.exe` and `.pdb`.
3. Copy `Run\BalantroTallyConnector.exe` and `.pdb` and keep your own `.exe.config` (or `database.dat`). Check
   `Run\SHA256SUMS.txt`.
4. Start the Connector: the title shows **v1.7.19**.

**Check:**
1. Push Sales.
2. In **Show activity log**, look for `Ledger lookup: 'Sales 18%' from Balantro (Sales·18%) is the ledger 'SALES  18%' (SALES··18%) …`.
3. The entries should then be created in Tally on `SALES  18%`.

If any line says the name matches more than one Tally ledger, or is still missing, correct the ledger on the website. Do not
create another ledger.

**Rollback:** put the 1.7.18 exe and pdb back. Vouchers already created stay in Tally (normal vouchers on the existing
ledger). There is no database or configuration change to undo.

**Alternative without the new version:** rename the Tally ledger to the single-space spelling, or change the website ledger
name to Tally's exact spelling. 1.7.19 makes this unnecessary and never changes either one.
