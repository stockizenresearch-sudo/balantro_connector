Mock tests (not part of the Visual Studio solution):
- MemoryStore.cs   in-memory Balantro tables
- TestRunner.cs    the 1.2 tests (91), run unchanged on 1.3
- Test13.cs        the 1.3 tests (22): after each kind of change in Tally, 1.3 must store exactly what a fresh 1.2-way pull stores
- Bench.cs, SmallBench.cs  the timing runs of PERFORMANCE-1.3.md (the same files were run with the 1.2 source)
- mocktally-main.go  simulated Tally + simulated login API (Go). Flags: -per-year, -keep-remoteid, -no-count, -delay-ms, -kb-us, -port
They do not test real TallyPrime, the real login API or SQL Server.

Test14.cs (1.4): sales invoice discount % and Other Charges - mapping, totals and the XML sent to Tally. Run: Test14.Run(port of a simulated Tally).

1.7.0: MemoryPushHistory.cs (the push history of script 21 in memory; WebsiteRequest / WebsiteApprove do what the website does).
TestRunner T9.15a-d, T9.17a-b, T9.19a-d and Test13 T14.3 test the approved-retry and Confirm from Tally flow. NOT RUN: no C# compiler
was available where 1.7.0 was written; build and run them on Windows (Visual Studio / csc) with mocktally-main.go.

1.7.1: Test171.cs (Tally Company Information / company check before Pull and Push) and MemoryCompanyStore.cs (the company registry
of script 23 in memory; off by default, so the older tests are unchanged). mocktally-main.go has three test-only switches for the
company list: /mock/companyguid?guid=X (company 0 reports GUID X; empty = no GUID; reset=1 = back to normal), /mock/duplicateopen?on=1
(a second open company with the same name) and /mock/twinopen?on=1 (an open copy with the same GUID). Run: Test171.Run(port) against
"mocktally -port N -per-year 60". NOT RUN: no C# compiler was available where 1.7.1 was written.

1.7.14: Test1714.cs (non-accounting vouchers decided by Tally's ledger balances; 37 checks) and Bench1714.cs (Off / Report / Exclude
on a large year). mocktally-main.go has /mock/addspecial?kind=so|po|socustom|receiptorder|dnposting|pdcounted|pdnot|journal&date=YYYYMMDD
[&amt=rupees][&like=GUID] and /mock/setvch?guid=X[&nonacc=0|1][&postdated=0|1][&alter=1][&delete=1]; vouchers marked non-accounting are
left out of the simulated Tally's ledger balances and stock, like Tally does for orders. Run: Test1714.Run(port) against
"mocktally -port N -per-year 300"; Bench1714.Run(port, 100) against "mocktally -port N -per-year 20000 -delay-ms 20 -kb-us 60".
RUN on 08-12-2026 (Linux, .NET 8 runtime, Roslyn build of this source; see verification\ of the 1.7.14 package): 37 passed, 0 failed.
The older suites were run on 1.7.13 and 1.7.14 with the same simulated Tally: identical results (their pre-existing failures are the
same in both versions; see verification\TEST-RESULTS-1.7.14.md).
