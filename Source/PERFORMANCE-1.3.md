# Version 1.3 - performance before and after

Date: 4 November 2026. Version 1.2 (the backup, unchanged) and version 1.3 were run through **the same steps against the same simulated Tally**, and everything each one wrote to the (in-memory) Balantro tables was compared row by row.

## 1. What your log showed (3 and 4 November 2026)

| Operation | Time in your log | What took the time |
|---|---|---|
| Pull Daily Stock | 5–6 s, about 90% of every Pull All | 366 "Stock Summary" requests, one per day, although the company has only a few vouchers in the year |
| Pull Vouchers | under 1 s | ledger balances and the full voucher list read from Tally every run |
| Push All | about 5 s for about 40 entries | Tally's ledgers, groups and voucher types read again for every kind; the month's vouchers read again for every duplicate check |
| Failed tab | error "kind is neither a DataColumn nor a DataRelation" | basic database mode returns an information table without a "kind" column (fixed) |
| Tab changes after the login expired | one error per refresh | fixed: one note, and Pull/Push still ask for the login |

The simulated Tally below charges 20 ms per request plus 60 µs per KB of answer, which is close to what your log shows (366 Stock Summary requests in 5–6 s ≈ 15 ms each). Real times on your PC will differ; the **number of Tally requests** is the part that carries over.

## 2. Results

### Large company (3,000 vouchers a year, 43 ledgers)

| Step | 1.2 time | 1.3 time | Result | Tally requests 1.2 → 1.3 | of which Stock Summary | Data from Tally 1.2 → 1.3 |
|---|---:|---:|---:|---|---|---|
| P1 Pull Masters (first) | 0.29 s | 0.29 s | ≈ same | 9 → 9 | 0 → 0 | 56 KB → 56 KB |
| P2 Pull Masters (again, nothing changed) | 0.12 s | 0.12 s | ≈ same | 5 → 5 | 0 → 0 | 10 KB → 10 KB |
| P3 Pull Vouchers 2024-25 (first load) | 1.83 s | 2.19 s | 20% slower | 12 → 13 | 0 → 0 | 7.2 MB → 7.2 MB |
| P4 Pull Vouchers 2024-25 (again, nothing changed) | 0.51 s | 0.21 s | 2.4× faster | 8 → 7 | 0 → 0 | 1.3 MB → 10 KB |
| P5 Pull Daily Stock 2024-25 (first) | 9.27 s | 9.54 s | ≈ same | 367 → 372 | 366 → 366 | 0.9 MB → 2.1 MB |
| P6 Pull Vouchers 2024-25 (1 edited + 1 deleted in Tally) | 0.42 s | 0.47 s | 12% slower | 10 → 12 | 0 → 0 | 1.3 MB → 1.3 MB |
| P7 Pull Daily Stock 2024-25 (after that change) | 9.02 s | 4.89 s | 1.8× faster | 367 → 189 | 366 → 181 | 0.9 MB → 1.7 MB |
| P8 Pull All 2024-25 (nothing changed) | 9.33 s | 0.40 s | 23.3× faster | 375 → 16 | 366 → 3 | 2.2 MB → 25 KB |
| U1 Push All 2025-26 (19 demo entries + 150 sales) | 2.41 s | 1.54 s | 1.6× faster | 87 → 56 | 0 → 0 | 1.6 MB → 0.5 MB |
| U2 Push All again (nothing to send) | 0.02 s | 0.15 s | +0.13 s (note 4) | 1 → 6 | 0 → 0 | 0 KB → 42 KB |
| P9 Pull Vouchers 2025-26 (pushed vouchers come back) | 1.40 s | 1.49 s | 6% slower | 14 → 15 | 0 → 0 | 7.6 MB → 7.6 MB |

### Small company (10 vouchers a year, like the one in your log)

| Step | 1.2 time | 1.3 time | Result | Tally requests 1.2 → 1.3 | of which Stock Summary | Data from Tally 1.2 → 1.3 |
|---|---:|---:|---:|---|---|---|
| S1 Pull Masters (first) | 0.28 s | 0.29 s | ≈ same | 9 → 9 | 0 → 0 | 56 KB → 56 KB |
| S2 Pull Vouchers 2024-25 (first) | 0.31 s | 0.34 s | 10% slower | 10 → 11 | 0 → 0 | 88 KB → 89 KB |
| S3 Pull Daily Stock 2024-25 (first) | 8.22 s | 0.49 s | 16.8× faster | 367 → 20 | 366 → 14 | 0.8 MB → 44 KB |
| S4 Pull All 2024-25 (nothing changed) | 8.36 s | 0.40 s | 20.9× faster | 375 → 16 | 366 → 3 | 0.9 MB → 25 KB |
| S5 Pull All 2024-25 (1 voucher edited in Tally) | 8.38 s | 0.72 s | 11.6× faster | 377 → 29 | 366 → 11 | 0.9 MB → 98 KB |
| S6 Pull All 2024-25 (1 voucher deleted in Tally) | 8.36 s | 0.50 s | 16.7× faster | 375 → 21 | 366 → 4 | 0.9 MB → 84 KB |
| S7 Push All 2025-26 (19 demo entries + 20 sales) | 1.55 s | 0.99 s | 1.6× faster | 63 → 38 | 0 → 0 | 0.4 MB → 0.2 MB |
| S8 Pull All 2025-26 (pushed vouchers come back) | 8.49 s | 1.32 s | 6.4× faster | 381 → 55 | 366 → 34 | 1.0 MB → 0.3 MB |

**Same data:** for both companies, the complete dump of everything stored after all steps (YearMaster, LedgerMaster, GroupMaster, StockItemMaster, LedgerOpClBalance, VchHistory with running balances and AlterIDs, DailyStock, push status of every entry) is **byte-for-byte identical** between 1.2 and 1.3 (large company: 22,285 lines; small: 1,136 lines). No missing rows, no extra rows, no duplicates.

## 3. Notes

1. **Daily stock is where the time goes, and where 1.3 saves most.** Repeated pulls with nothing or little changed: 8–9 s → 0.4–0.7 s. For a company with vouchers on almost every day, the *first* daily-stock pull of a year still asks Tally for almost every day (P5: no gain); later pulls ask only from the earliest changed date (P7: an edit dated 30-Jun-2024 → 181 days instead of 366; an edit in the last week → about 7 days).
2. **First pull of a year is a little slower** (P3 +0.36 s, S2 +0.03 s): 1.3 also reads the voucher count and writes the saved state. Every later pull is faster.
3. **P6 (one edit + one delete) is about the same**: when the count differs, 1.3 compares the full voucher list exactly as 1.2 does, and reads the balances again because something was removed. This is deliberate (accuracy first).
4. **Push All with nothing to send** (U2) takes 0.13 s longer: in this test one sales entry dated outside the year is still waiting, so 1.3 reads Tally's lookups once before finding there is nothing to send. With nothing waiting at all it reads nothing.
5. **More bytes but fewer requests** in P5/P7: to know which days can have changed, 1.3 reads the voucher list of the year (GUID, AlterID, date) once - about 1 MB here - instead of asking Tally 366 times.
6. **Push All** (U1, S7): 87 → 56 and 63 → 38 Tally requests. Every entry is still searched in Tally before sending and read back after; nothing is marked Synced without Tally's confirmation.
7. The SQL side (bulk saving of ledgers / stock items / daily stock) is **not in these numbers**: there is no SQL Server here. On SQL Server it reduces the number of statements (one bulk statement instead of one per row) - please compare the log times on your PC.

## 4. How to see it on your PC

Every pull now writes lines like these to the log:

```
Daily stock 2026-2027: no voucher changed since the last run
Pull daily stock 2026-2027: Done - Days asked from Tally: 0, Days checked against Tally: 3, Days saved: 0
Deleted check: Tally has 6 vouchers in 2026-2027, the same as known (6 stored) - none deleted. Full check at least every 24 h (last 04-11 10:15).
Balances of 2026-2027: nothing changed in Tally since the last complete run - kept (44 ledgers)
```

To compare with the 1.2 way on the same data, tick **"Full check (ignore saved state, work as 1.2)"** on tab 2 for one run, or set `DailyStockMode = EveryDay` in the .config file.
