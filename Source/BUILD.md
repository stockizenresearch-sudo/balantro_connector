# Building the Balantro Tally Connector

## Requirements
- **To build:**
  - Visual Studio 2019 or 2022 (Community is fine).
  - 1.7.10: the .NET Framework **4.8** targeting pack (Visual Studio Installer > Individual components > ".NET Framework 4.8 targeting pack", or the .NET Framework 4.8 Developer Pack).
- **To run:**
  - Windows 10 (1903 or newer) or Windows 11, which include .NET Framework 4.8. Older Windows needs the .NET Framework 4.8 runtime installed.
  - TallyPrime with XML access on (F1 Help > Settings > Connectivity: TallyPrime acts as Server or Both, port 9000).
  - The central SQL Server, reachable from that PC (VPN or IP allow-list).

## Build in Visual Studio
1. Open `BalantroTallyConnector.sln`.
2. Choose **Release**, then **Build > Build Solution**.
3. The program is `BalantroTallyConnector\bin\Release\BalantroTallyConnector.exe`, together with `BalantroTallyConnector.exe.config` (made from `App.config`).
4. 1.7.10: make the package for the operator PCs only with `tools\Make-Release-Package.ps1` (see `tools\ADMIN-SETUP.md`). The database connection is NOT put in the .config: each PC enters it once after the first login, and it is kept encrypted in `%ProgramData%\BalantroConnector\database.dat` on that PC.

## Build without Visual Studio (any PC with .NET Framework 4.x)
```
C:\Windows\Microsoft.NET\Framework\v4.0.30319\MSBuild.exe BalantroTallyConnector.sln /p:Configuration=Release
```
That MSBuild version accepts C# 5, which is the language level the code uses. It needs the .NET Framework 4.8 Developer Pack (reference assemblies) installed.

## The supplied exe
1.7.14: the `.exe` in `Run\` was compiled from the `Source\` folder of the same zip outside Visual Studio, with the Roslyn compiler:
- C# 5, Release (optimised), AnyCPU with "Prefer 32-bit" (the Visual Studio default for this project), TRACE defined
- the .NET Framework **4.8** reference assemblies (mono/reference-assemblies, v4.8), the same `<Compile>` and `<Reference>` lists as the .csproj
- 0 errors; 1 warning that 1.7.13 has too (CS0649, `Json.Raw.Text` in Reconcile.cs)
- the same build of the unchanged 1.7.13 source gives an exe whose types, methods, fields, assembly references and PE flags are
  identical to the 1.7.13 exe you built in Visual Studio (checked from the metadata), so the pipeline matches Visual Studio's.

It was **not** run on Windows / .NET Framework: the build environment has no Windows. Its connector logic (not the windows) was run
against the simulated Tally with the mock tests (`tests-mock`, see `verification\`). Windows may show "unknown publisher"
(SmartScreen) because the exe is not code-signed. You can build it yourself from the source with the steps above; the result is the
same program.

## Project layout
| Folder | Contents |
|---|---|
| `Engine\` | TallySync 1.0 engine: XML client (`Tally\TallyClient.cs`), tolerant XML reader, master/voucher pull, ledger/voucher push with read-back. The only changes for Balantro: a year period for the voucher pull (`PeriodFrom/PeriodTo`), and the date + amounts check for entries sent before (`CheckAmounts`). |
| `Store\` | `IStore.cs` (everything read or written in SQL), `SqlStore.cs` (SQL Server, parameterised, transactions), `Models.cs` |
| `Sync\` | `Connector.cs` (session, years, groups, ledgers, stock items, run log), `VoucherSync.cs` (vouchers, LedgerOpClBalance, deleted check, running balance, Tally check), `StockSync.cs` (DailyStock, Pull All), `PushSync.cs` (portal rows to Tally and results back), `SyncState.cs` (1.3 saved state of the last complete run) |
| `Auth\` | `AuthService.cs` (login through `api/v1/emp_sign_in`, Data Entry Operator check, session expiry), `MiniJson.cs` |
| `UI\` | `LoginForm.cs` and `MainForm.cs`, built in code (no designer files are needed) |
| `App\` | `Program.cs` (reads the .config file, then login, then the main window), `AppConfig.cs` (all settings of the .config file), `Settings.cs` (last company / year / email), `FileLog.cs` |
