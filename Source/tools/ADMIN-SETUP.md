# Balantro Tally Connector 1.7.11 – administrator setup

Operators install the Connector, log in with their Balantro account and work. They never enter a server, database, SQL login or password. After the first login on a PC, the Connector **requests the database connection automatically from the Balantro web server**. It tests the connection with `SELECT 1`, then saves it encrypted for that PC only (Windows DPAPI LocalMachine) in `C:\ProgramData\BalantroConnector\database.dat`.

For this to work, the **web server needs the new provisioning endpoint and one-time configuration** (sections 1–3). Until that is done, new PCs show "The Connector could not be set up on this computer yet" with Retry / Exit.

## 1. One-time: SQL Server

1. **Dedicated login.** Script 26 creates `balantro_connector` with least privileges. Never use `sa`: the server refuses to hand out `sa`, and the Connector refuses to accept it.
2. **Machine registry.** In SSMS, select the Balantro database and run `sql/28-connector-machine-registry.sql`, then `28-...-verify.sql`. This creates `dbo.ConnectorMachines`: one row per Connector PC, with no passwords.
3. **Network.** The SQL port (1433 or yours) must be reachable **only** from the office IPs / VPN, never from the whole Internet. This is required because `TrustServerCertificate=True`: the connection is encrypted, but the certificate identity is not validated.

## 2. One-time: deploy the backend (Laravel website)

Copy these files from `backend-1.7.11/` into the website. They are new files, plus one line in `routes/api.php`:

| File | What |
|---|---|
| `config/connector.php` | Settings, read from `.env`; provisioning is **OFF** by default |
| `app/Http/Controllers/Api/V1/ConnectorProvisioningController.php` | `POST api/v1/connector/database-config` |
| `routes/api.php` | One route added inside the existing `auth:api` group (see the diff) |
| `tests/Feature/ConnectorProvisioningTest.php`, `ConnectorProvisioningCheckTest.php` | 22 automated tests (`php artisan test --filter=ConnectorProvisioning`) |
| `app/Console/Commands/ConnectorProvisioningCheck.php` | `php artisan connector:provisioning-check` (read only) |

Then add to the web server's **`.env`**. The password lives only here: never in the Connector, its ZIP, App.config or source code.

```
CONNECTOR_DB_HOST=203.0.113.10          # host name or IP of the central SQL Server as seen FROM THE OPERATOR PCs (no port, no comma)
CONNECTOR_DB_PORT=1433
CONNECTOR_DB_DATABASE=Balantro
CONNECTOR_DB_USERNAME=balantro_connector
CONNECTOR_DB_PASSWORD=<the balantro_connector password>
CONNECTOR_PROVISIONING_ENABLED=true
# optional (defaults shown):
# CONNECTOR_PROVISIONING_USER_TYPES=DataEntryOperator        # comma separated users.type values
# CONNECTOR_PROVISIONING_REQUIRE_WHITELISTED_IP=true         # same IPWhitelist check as the login
# CONNECTOR_PROVISIONING_REQUIRE_APPROVAL=false              # true = every NEW PC waits until you approve it (section 4)
```

Run `php artisan config:clear` (or `php artisan config:cache` if you cache the configuration).

**Check it (read only, never prints the password):** `php artisan connector:provisioning-check` on the web server. It checks:
- the `CONNECTOR_*` values;
- that the provisioning login is not the website's own login;
- script 28 and the IPWhitelist;
- a real SQL login with the provisioning credentials (SELECT 1);
- that the login has no admin roles and has exactly the reads and writes the Connector needs.

Then, on one operator PC at a whitelisted IP, run `tools\Test-ConnectorProvisioning.ps1` (Windows PowerShell). It logs in, requests the connection, checks the answer, and logs into SQL Server with the received credentials, exactly like the Connector. Make sure the `.env` file is not readable from the web; the default Laravel `public/` layout already ensures this.

**Who gets the connection:** only a user who
- has a valid JWT from `emp_sign_in`, and
- has a `users.type` in the list, and
- is not the demo party, and
- connects from an **active `IPWhitelist` address** (the same table as the login), and
- is on a PC that is not Blocked (and is Approved, in approval mode).

Every decision is written to the Laravel log, without the password. Requests are limited to 10 per minute per user.

## 3. One-time: make the release ZIP

1. Build **Release** in Visual Studio (.NET Framework 4.8 targeting pack).
2. Run `powershell -ExecutionPolicy Bypass -File tools\Make-Release-Package.ps1` in the `Source` folder.
3. Distribute `Release\BalantroTallyConnector-1.7.11.0.zip` to every PC.

- `DbProvisioningUrl` in the exe.config is empty by default. The Connector then derives it from `LoginApiUrl`: `…/api/v1/emp_sign_in` becomes `…/api/v1/connector/database-config`.
- For a TEST site, pass `-LoginApiUrl https://test…/api/v1/emp_sign_in`.

## 4. Managing the PCs (SQL, in the Balantro database)

```sql
-- all Connector PCs
SELECT machine_name, status, last_user_email, last_ip, last_connector_version, last_provisioned_on, provision_count, note
FROM dbo.ConnectorMachines ORDER BY last_request_on DESC;

-- block a lost / retired PC (it gets nothing any more; also change the SQL password, section 5)
UPDATE dbo.ConnectorMachines SET status = 'Blocked', note = N'lost laptop, 01-12-2026' WHERE machine_name = N'OPERATOR-PC-7';

-- approval mode (CONNECTOR_PROVISIONING_REQUIRE_APPROVAL=true): approve a waiting PC
UPDATE dbo.ConnectorMachines SET status = 'Approved', note = N'approved by admin' WHERE machine_name = N'OPERATOR-PC-8' AND status = 'Pending';
```

`machine_name` is what the PC reports. The real key is `machine_id`, a GUID created once per PC in `C:\ProgramData\BalantroConnector\machine-id.txt`.

## 5. Changing the SQL password (rotation)

1. `ALTER LOGIN balantro_connector WITH PASSWORD = '<new>';`
2. Put the new password in `.env` `CONNECTOR_DB_PASSWORD`, then run `php artisan config:clear`.
3. Nothing to do on the PCs. At the next start, SQL Server refuses the old saved password (error 18456). The Connector then **requests the connection again once, automatically**, tests it, saves it and continues. The scheduled `/auto-pull` does the same.

## 6. Manual maintenance (administrators only)

Database settings are no longer part of the operator workflow. A **Windows administrator** can still enter or correct a PC's connection by hand. Use this, for example, before the backend is deployed, or on a PC that must use another server:

- Right-click `BalantroTallyConnector.exe` → **Run as administrator**, or start it as administrator with `/database-settings`.
- When the Connector runs elevated, the problem windows also show **Database settings...**, and the main window's Settings ▾ menu enables **Database connection... (administrator)**.
- A connection saved this way is used as-is, and is not replaced by provisioning unless SQL Server refuses it.

## 7. What operators see, and what you do

| Operator message | Log / code | Your action |
|---|---|---|
| "…not switched on on the Balantro server…" | `provisioning_disabled` (HTTP 503) | Section 2: set `CONNECTOR_PROVISIONING_ENABLED=true` |
| "…not set up on the Balantro server yet…" | `provisioning_not_configured` | Fill in `CONNECTOR_DB_*` (no `sa`, password set, host without a port) |
| "…server is not ready…(script 28)" | `machine_registry_missing` | Run script 28 |
| "This computer's internet address (x.x.x.x) is not allowed…" | `ip_not_whitelisted` | Add the office IP to `IPWhitelist` (as for the login) |
| "Your account type may not set up…" | `user_type_not_allowed` | Adjust `CONNECTOR_PROVISIONING_USER_TYPES` if intended |
| "This computer is waiting for approval…" / "…is blocked…" | `machine_pending_approval` / `machine_blocked` | Section 4 |
| "…does not offer the automatic database setup yet…" | HTTP 404 | Backend files not deployed (section 2) |
| "The connection to the central Balantro database could not be made from this computer" | SELECT 1 failed (SQL error number in the log) | Network / VPN / firewall to the SQL port; `CONNECTOR_DB_HOST` must be reachable from the PCs |
| "Too many attempts…" | HTTP 429 | Wait one minute |

The Connector log is in `%LOCALAPPDATA%\BalantroConnector\Logs`. It contains the server, database and login name, never the password.

## 8. Files on each PC

| What | Where |
|---|---|
| Program and application settings (the same on every PC) | `C:\BalantroConnector\` (exe + exe.config; no database details) |
| The PC's database connection (DPAPI LocalMachine) | `C:\ProgramData\BalantroConnector\database.dat` |
| The PC's provisioning id (not secret) | `C:\ProgramData\BalantroConnector\machine-id.txt` |
| Unusable or old files (never deleted, newest 10) | `C:\ProgramData\BalantroConnector\Backup\` |

Folder permissions, set at creation:
- SYSTEM and Administrators: Full control;
- Users: Modify.

Every Windows account on the PC, including the auto-pull account, uses the same connection.

## 9. Upgrading from 1.7.10

Replace the exe and the exe.config with those from the 1.7.11 ZIP.
- A PC that already has a working `database.dat` keeps using it.
- A PC without one gets one automatically after login, once the backend is deployed.

## 10. Security summary

**Controls:**
- The SQL password exists only in the web server's `.env` and, encrypted, on each PC.
- It travels only over HTTPS, in an authenticated (JWT) response with `no-store`.
- The endpoint is IP-whitelisted, limited to the allowed user types and throttled.
- Every hand-out is recorded per PC, and a PC can be blocked.
- The password is never logged.

**Inherent trade-off:**
- Because each operator PC connects directly to SQL Server, the PC must hold the password. Any authorised operator account at a whitelisted IP can therefore obtain it, and any Windows account in the PC's Users group can decrypt that PC's copy. This was the same before, when the password was typed in.
- Mitigations:
  - the least-privilege `balantro_connector` login;
  - the SQL port restricted to office IPs / VPN;
  - password rotation (section 5);
  - blocking PCs (section 4).
