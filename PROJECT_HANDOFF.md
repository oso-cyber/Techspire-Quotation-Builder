# Techspire Quotation Builder - Project Handoff

Updated: 27 November 2026

This document is a handoff for continuing the work in another coding assistant, including OpenAI Codex. It records the implementation, what has been verified, the current server deployment state, and the next steps. It contains no passwords, tokens, or tenant/client ID values.

## Goal

Connect the Windows Tauri quotation desktop app to the SQL Server database `TechspireQuotationBuilder` through a .NET API hosted on `192.168.247.245`. The desktop must authenticate users with Microsoft Entra ID; SQL credentials stay on the API host. Enforce roles and a 30-minute inactivity timeout before providing app data.

## Architecture and implementation

- The desktop signs in with Entra using the system browser, authorization-code PKCE, and the native redirect `http://localhost`. No client secret is used by the desktop.
- The Rust/Tauri layer exchanges and refreshes tokens. Refresh tokens stay in Rust memory and are not written to local storage.
- The API validates Entra v2 access tokens, the `access_as_user` scope, and the `admin`, `sales_manager`, or `user` app roles.
- The API maintains identity-bound sessions with a 30-minute idle timeout. Restarting the API clears those sessions.
- The SQL schema stores records in `dbo.TechspireAppData`, with JSON payloads for clients, catalogue, quotations, packages, templates, quote templates, and company settings. The SQL schema script also creates `TechspireApiRuntimeRole` with table-scoped permissions.
- The desktop uses API data when built with `VITE_API_BASE_URL` and running under Tauri. Browser development continues to use its local SQLite/IndexedDB database.
- The first shared-data import is admin-only and only succeeds while the central table is empty. The local SQLite database is retained. Imported historical quotations are assigned to the importing Entra identity for authorization while keeping their original displayed creator.
- Standard users see and manage their own quotations. Admins and sales managers can view and manage all quotations. Catalogue and company settings changes are restricted to admins and sales managers.
- API HTTPS has not been configured. Keep the API bound to loopback until a separate API certificate is configured and trusted by client machines. Do not reuse the SQL certificate or its private key.

## Work completed

- Implemented Entra desktop sign-in, API token validation, API sessions, role checks, and 30-minute inactivity handling.
- Implemented SQL-backed API routes for workspace status/data, initial import, record saves, catalogue batch updates, and quote-template deletion.
- Added SQL table/role setup in [server/Techspire.Api/schema.sql](./server/Techspire.Api/schema.sql).
- Added the admin import screen, remote data adapter, and Entra-identity quote ownership in the desktop app.
- Added setup and security instructions to [README.md](./README.md).
- Built the frontend successfully; all 57 frontend tests pass; lint passes; both API tests pass; `dotnet publish` succeeded.
- A local API smoke test confirmed the protected data-status route returns HTTP 401 without a token.

## Server setup and current status

The user ran the schema in SSMS, created the `TechspireApiUser` SQL login/database user, and added it to `TechspireApiRuntimeRole`.

The API host is a Windows machine accessed by Remote Desktop. The API was launched manually with:

```powershell
dotnet C:\TechspireApi\Techspire.Api.dll
```

The updated publish output was created on the development PC at:

```text
server\Techspire.Api\bin\Release\net10.0\publish\
```

The user copied the updated files to `C:\TechspireApi`. An initial startup attempt failed because the process could not see `ConnectionStrings__Techspire`. The connection string was then confirmed in the Administrator user-variable store; at that time the Entra settings were still missing.

The latest server test shows the updated API is now running: `/api/data/status` returns HTTP 401 without an Entra token, as expected. `/health/database` returns HTTP 503 with `{"status":"unhealthy"}`. The API log reports SQL error number `-2146893022`, which corresponds to the Windows SSPI `SEC_E_WRONG_PRINCIPAL` error (target principal name is incorrect). This points to SQL TLS certificate name validation; it is not evidence of a bad SQL password.

The SQL Server Configuration Manager certificate-details screenshot shows Subject `CN=WIN-VILCD7EGUOR` and SAN `DNS Name=WIN-VILCD7EGUOR`, expiring 26 November 2028. The screenshot's Enhanced Key Usage shows **Client Authentication** (`1.3.6.1.5.5.7.3.2`), not Server Authentication. If that is the certificate bound to the SQL Server instance, it is not suitable for SQL Server TLS. The SQL API's `SEC_E_WRONG_PRINCIPAL` error also requires checking the certificate name against the connection-string host. Do not paste the full connection string; it contains the SQL password.

## Next steps

1. Do not rely on the current certificate for SQL TLS until its Enhanced Key Usage is verified. The screenshot shows Client Authentication, not Server Authentication. Obtain/install a certificate that includes **Server Authentication** (`1.3.6.1.5.5.7.3.1`) and has `WIN-VILCD7EGUOR` in its SAN. Prefer a certificate issued by a trusted internal CA.
2. Configure the correct certificate for the SQL Server instance in SQL Server Configuration Manager and restart the SQL Server service if required. Ensure the SQL Server service account has access to the certificate's private key.
3. Ensure the API host trusts the issuing CA. For a self-signed certificate only, install its public `.cer` in the API host's Local Computer trusted root store; never copy or reuse the SQL certificate's private key for API HTTPS.
4. Compare the SQL connection string's `Server=` host to the certificate SAN. Prefer `WIN-VILCD7EGUOR` as the DNS server name if it resolves to `192.168.247.245`. If retaining an IP or alias, only use `HostNameInCertificate=WIN-VILCD7EGUOR` after verifying that SAN and the proper Server Authentication EKU are present. Keep `Encrypt=True;TrustServerCertificate=False`; do not bypass certificate validation.
5. In Windows Environment Variables, ensure these are under **User variables for Administrator**:
   - `ConnectionStrings__Techspire`: SQL connection string with the dedicated login.
   - `Entra__TenantId`: the Entra tenant ID.
   - `Entra__ApiClientId`: the **API app registration** application/client ID, not the desktop app ID.
6. Open a fresh Administrator PowerShell and confirm settings exist without printing them:

   ```powershell
   'ConnectionStrings__Techspire','Entra__TenantId','Entra__ApiClientId' | ForEach-Object {
       $name = $_
       [pscustomobject]@{
           Name = $name
           Present = [bool][Environment]::GetEnvironmentVariable($name, 'User')
           AvailableToThisShell = [bool][Environment]::GetEnvironmentVariable($name, 'Process')
       }
   }
   ```

7. Start the updated API:

   ```powershell
   dotnet C:\TechspireApi\Techspire.Api.dll
   ```

   If startup says `ConnectionStrings:Techspire` is missing, verify `AvailableToThisShell` is `True`. Do not print or paste the connection-string value.

8. From a second PowerShell window on the server, verify:

   ```powershell
   curl.exe -i http://127.0.0.1:5080/health/database
   curl.exe -i http://127.0.0.1:5080/api/data/status
   ```

   Expected responses: health is HTTP 200 with `{"status":"healthy"}`; unauthenticated data status is HTTP 401. HTTP 404 means the new build is not running. Do not expose this HTTP endpoint to the LAN.

9. Configure API HTTPS with a dedicated certificate and trusted hostname. Do not use the SQL Server certificate/private key. Only then bind the API for desktop access.
10. Set `VITE_API_BASE_URL` to the final HTTPS origin in the development build environment, rebuild the Tauri app, and test Entra sign-in.
11. Sign in as an admin on the intended primary desktop. Review the local record counts and import once. SQL must reject the import if the shared table already contains any records. Keep the local SQLite database as a backup.
12. Test standard-user versus manager/admin quotation visibility, saving/reopening drafts, shared client/catalogue data, backup/export behavior, and the 30-minute inactivity timeout against the deployed API.

## Safety notes

- Never put the SQL password in this document, source control, the desktop `.env` file, or chat.
- The Codex/OpenAI VS Code extension is separate from GitHub Copilot chat. It will not automatically import this Copilot conversation.
- Prefer running coding tools on the development PC, not the production API host, because the server environment contains SQL credentials.
- This repository has uncommitted work on branch `feature/server-authentication`. Preserve existing changes; do not reset or discard the worktree.
