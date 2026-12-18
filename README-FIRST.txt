Balantro Tally Connector 1.7.19 (based on 1.7.18) - fixes "Ledger 'Sales 18%' does not exist in Tally" when Tally's ledger
differs only in upper / lower case or spaces (3A Industries: Tally "SALES  18%" with two spaces, website "Sales 18%").

1. Read CHANGE-SUMMARY-1.7.19.md: where the error came from (in the Connector, before anything was sent to Tally), the
   database tables and columns, why the names did not match, the fix, side effects, tests, install / check / rollback.
2. Optional but recommended: run Source\sql\19-ledger-name-spacing-readonly.sql (SELECT only) to see the exact stored names.
3. Install on one PC first (take a TallyPrime backup), push Sales, check the "Ledger lookup:" line in the activity log.

Run\           the program (exe 1.7.19.0; .exe.config with placeholders only - keep your own .exe.config / database.dat)
Source\        complete source + tests-mock (Test1719.cs) + sql\19-ledger-name-spacing-readonly.sql
verification\  Test1719 on 1.7.19 (38/0), the same checks on 1.7.18 (reproduces the error), earlier suites 1.7.18 vs 1.7.19
CHANGES-1.7.18-to-1.7.19.diff

No database change, no configuration change. A ledger is never created, renamed or chosen when two Tally ledgers could match.
Tested against a simulated Tally only - not TallyPrime, not the production SQL Server.
