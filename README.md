# Techspire IT Quotation Builder

Quotation builder for Techspire IT (Pty) Ltd. The desktop app uses React, TypeScript, Vite and Tauri 2. With the API configured, the Windows desktop app signs in with Entra and reads and writes shared SQL data through the server API. Existing desktop SQLite data is retained for the first import and local backup. When running in a regular browser, a separate SQLite database is persisted in that browser's IndexedDB for development and smoke testing.

## Requirements

- Node.js 20.19+ or 22.12+
- Rust stable toolchain with Cargo
- Visual Studio C++ Build Tools (MSVC)
- Microsoft Edge WebView2 Runtime

## Install and run the Windows desktop app

For normal day-to-day use, install the Windows desktop app using the generated setup executable. It runs locally and keeps data in the Windows user profile; it does not depend on the development server or browser storage.

To rebuild the Windows installer:

```powershell
npm run app:build
```

For development, run the desktop app from the project:

```powershell
npm install
npm run app:dev
```

## Frontend development

```powershell
npm run dev
```

The browser version is for development only. It has a separate SQLite database in that browser's IndexedDB; it does not share products, packages or quotations with the Windows desktop app. Use the app's Backup & restore page to transfer data between them.

## Server API and shared SQL workspace

The .NET 10 API stores shared app data in SQL Server and requires `ConnectionStrings__Techspire`, `Entra__TenantId`, and `Entra__ApiClientId` environment settings. Configure the API app registration to issue v2 access tokens (`api.requestedAccessTokenVersion: 2`). The API rejects any database other than `TechspireQuotationBuilder`, requires encrypted SQL connections with certificate validation enabled, and requires Entra access tokens with the `access_as_user` scope and one of the `admin`, `sales_manager`, or `user` app roles.

Before starting the API, run [schema.sql](./server/Techspire.Api/schema.sql) in SQL Server Management Studio against `TechspireQuotationBuilder`. It creates the shared data table and `TechspireApiRuntimeRole`. Add the dedicated SQL database user used by the API to that role, for example:

```sql
USE [TechspireQuotationBuilder];
ALTER ROLE TechspireApiRuntimeRole ADD MEMBER [TechspireApiUser];
```

The runtime account needs only the table permissions granted by the script; do not run the API as a SQL administrator. Keep its connection string in the API host's protected environment or secret store.

The Tauri desktop sign-in uses the system browser and the registered native redirect URI `http://localhost`; it uses PKCE and does not require a client secret. Copy `.env.example` to `.env.local` and set `VITE_API_BASE_URL` to the final API HTTPS origin. The desktop app checks the API certificate and rejects non-HTTPS API URLs outside local development.

When an administrator first signs in and the SQL workspace is empty, the app previews and offers to import the current desktop's local data. The import is admin-only and SQL rejects it unless the shared table is empty. The local SQLite database is retained as a backup. Imported historical quotations are assigned to the importing administrator for access control while retaining their original displayed creator. Standard users can load and change their own quotations; administrators and sales managers can view and manage all quotations. Clients, catalogue items, packages and company settings are shared; catalogue and company settings can only be changed by administrators or sales managers. Backup export downloads a snapshot of the shared workspace; restoring into the desktop's connected workspace uses the same admin-only, empty-workspace import and never replaces existing shared data.

Keep the API bound to loopback during testing; do not expose it to the LAN until API HTTPS is configured with a certificate trusted by each desktop. Do not reuse the SQL Server certificate or its private key for API HTTPS. Set the tenant and API app client IDs from the Entra registrations, and supply the SQL connection string through the API host's protected environment or secret store:

```powershell
$env:Entra__TenantId = "<tenant-id>"
$env:Entra__ApiClientId = "<API-app-client-id>"
$env:ASPNETCORE_URLS = "http://127.0.0.1:5080"
dotnet run --project server\Techspire.Api
```

Check `http://127.0.0.1:5080/health/database`. A successful response is `{"status":"healthy"}`; a failed check returns HTTP 503 with a generic status, while the detailed failure is written to the API host's logs. Protected `/api/data` routes require an active identity-bound API session. `/api/data/import` is admin-only and empty-workspace-only. API sessions expire after 30 minutes without activity and are cleared when the API restarts. HTTPS is not yet configured; do not expose the API to desktop clients until it is.

## Verification

```powershell
npm run build
npm test
npm run lint
dotnet test server\Techspire.Api.Tests
```

The calculation regression test includes the supplied reference quote’s expected subtotal of R371,180.00, VAT of R55,677.00 and total of R426,857.00.

## Current features

- Local client and product/service catalogue management, including CSV import/export
- Package-first quotation builder with saved package cards, reusable whole-quotation templates, client snapshots, editable quantities, discounts, per-line VAT, hourly service rates and live PDF preview
- Automatic local saving for valid quotation drafts, post-export finalisation, quotation history and status tracking
- PDF export directly to Downloads, followed by an in-app PDF viewer with a print action
- Reusable quotation templates created from saved quotations; using one starts a fresh draft with refreshed dates and editable client, items, quantities, prices, terms and notes
- Branded A4 PDFs using the Techspire logo from the supplied quotation reference, with an optional company-logo override, pricing schedule, continuation pages and acceptance section
- Company details, VAT defaults, validity, approved terms and optional logo settings
- SQLite backup and restore, native save/open dialogs in the desktop app

Hourly catalogue services multiply the saved hourly rate by the hours entered in a quotation; the hours are omitted from the exported pricing schedule. Packages accept multiple products or services. Valid drafts with a client and at least one valid line item are saved automatically while editing. Generated PDFs are saved directly to the user's Downloads folder and opened in the in-app viewer, where they can be printed. Save a quotation first, then create a reusable quotation template from the Quotation templates page. The company profile defaults (contact details, registration/VAT numbers and preparer) are taken from the supplied quotation reference and can be changed in Settings. Default ordering terms are included in new quotations and PDF exports and can be edited in Settings.
