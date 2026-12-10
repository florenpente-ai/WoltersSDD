# Tasks

## 1. Local application

- [x] 1.1 Scaffold the standalone Angular 21 workspace and lockfile, enable strict TypeScript and template checks, and configure the CLI Vitest target. Verify a clean `npm ci` and `npm run build -- --configuration production` with Node.js 24.12.0. (D6)
- [x] 1.2 Configure loopback-only serving on port 4200 and proxy `/api/**` to `http://127.0.0.1:5080`. Add local startup and provider-switch instructions to the README. Verify same-origin proxy requests in the browser walkthrough. (D6)

## 2. Bronze and pipeline

- [x] 2.1 Implement the typed Bronze client and file form. Test with `HttpTestingController` that CSV and JSON send the original file body with the required headers, reserved filename characters are encoded, and HTTP 201 and 200 return metadata. Verify that an uncertain upload retries the exact same attempt, a new attempt gets a new UUID v4, duplicate in-flight submissions issue one POST, and a replay yields one displayed ingestion. (D1, D2)
- [x] 2.2 Implement in-memory ingestion selection, the pipeline client, and execution state. Test ordered unique IDs, exact body property casing, empty and over-limit selection controls, one pending submission, and re-enabled controls after completion and error. (D2)
- [x] 2.3 Implement activity and publication rendering plus operation-specific safe HTTP error mapping. Test HTTP 200 failed and blocked activities, each recognized failure code and an unknown code, document rejection, published and replayed results, and mixed dispositions after partial publication. Cover HTTP 400, 404, 409, 413, 415, and 500, connection failures and non-JSON responses. Assert available trace and correlation IDs, no leaked raw errors, no Gold reads for failed runs, and cleared pending state. (D1, D3, D4)

## 3. Gold views

- [x] 3.1 Implement typed summary, aggregate, and quality GETs and the snapshot read state. Test the exact versioned GET URLs and response IDs, loading, read failure, mismatched snapshot IDs, stale view clearing on a new run, and read-only retry with no duplicate GET batch or pipeline POST. (D2, D4, D5)
- [x] 3.2 Render fiscal and quality data using accessible tables and status feedback. Test multiple currencies across all views, fixed-scale amounts, zero and undefined VAT, empty fiscal views, and quality counts and reasons. Verify the tab order, labels, status announcements, and narrow-screen layout in the browser. (D5, D6)

## 4. Local integration verification

- [x] 4.1 Run `npm test -- --watch=false` and `npm run build -- --configuration production` from the dashboard workspace. Run the existing `dotnet test FiscalDataPlatform.slnx -c Release` suite from the repository root and repeat with `FISCAL_TEST_AZURITE=1` and local Azurite running. Record actual results and any unavailable checks against the requirements. (D1–D6)
- [x] 4.2 Run the actual API walkthrough below on the filesystem and repeat the upload, run, replay, and Gold result steps with Azurite. Include the walkthrough in the README and record browser evidence tied to D1–D6. The Azurite check uses local Docker Compose.

### Browser walkthrough after implementation

1. In PowerShell from the repository root, start the API with the default storage and limits. Use a fresh terminal or clear any previous provider and limit overrides.

   ```powershell
   dotnet run --project src/FiscalDataPlatform.Api -c Release --no-launch-profile -- --environment Development --urls http://127.0.0.1:5080
   ```

2. From the repository root in another terminal, install from the dashboard lockfile and start the application. Open `http://localhost:4200`.

   ```powershell
   Set-Location src/FiscalDataPlatform.Dashboard
   npm ci
   npm start
   ```

3. Use the dashboard to upload `samples/bronze/invoices.csv` and `samples/bronze/invoices.json` from the repository root. Check the returned metadata and confirm each POST went to the Angular origin using the raw body and required headers. Select CSV then JSON. Run the pipeline and expect two completed Silver activities and completed Gold, all marked Published. Verify the three Gold GETs use the returned snapshot ID. Expect two EUR invoices with net `150.00`, VAT `31.50`, gross `181.50`, and four accepted, two duplicate, and four rejected Silver rows. Deliberately rerun the same selection and expect Replayed for all activities and the same snapshot ID.
4. Create the following additional synthetic files in an OS temporary directory using PowerShell. These exercise a committed rejection, currency separation and VAT buckets, and the default 10,000-record Silver limit.

   ```powershell
   $dashboardFixtures = Join-Path ([System.IO.Path]::GetTempPath()) "fiscal-dashboard-$([guid]::NewGuid())"
   New-Item -ItemType Directory -Path $dashboardFixtures | Out-Null
   Set-Content -LiteralPath (Join-Path $dashboardFixtures 'malformed.json') -Value '[' -Encoding ascii
   $dashboardHeader = 'invoice_id,issued_on,customer_id,currency,net_amount,tax_amount,total_amount'
   $dashboardUsdRows = @(
       $dashboardHeader
       'DEMO-USD-01,2026-01-15,DEMO-USD-CUSTOMER,USD,25.00,0.00,25.00'
       'DEMO-USD-02,2026-02-01,DEMO-USD-CUSTOMER,USD,0.00,0.00,0.00'
   )
   Set-Content -LiteralPath (Join-Path $dashboardFixtures 'usd.csv') -Value $dashboardUsdRows -Encoding ascii
   $dashboardLimitRows = @($dashboardHeader) + (@($dashboardUsdRows[1]) * 10001)
   Set-Content -LiteralPath (Join-Path $dashboardFixtures 'silver-limit.csv') -Value $dashboardLimitRows -Encoding ascii
   $dashboardFixtures
   ```

5. Upload `malformed.json` and `usd.csv`. Select them alongside the two repository fixtures and run. Expect completed Silver with Document rejected for the malformed file, completed Gold, one rejected document in quality, and distinct EUR and USD totals. USD has two invoices and amounts `25.00` net, `0.00` VAT, and `25.00` gross. Its effective VAT view has separate `0.00%` and Undefined rows.
6. Upload `silver-limit.csv` and run with only that ingestion selected. Bronze should accept it. The pipeline should return HTTP 200 with a failed Silver activity (`silver_limit_exceeded`) and blocked Gold. The dashboard should show the failure and issue no Gold reads. Stop the API and try an upload with Angular still running. Confirm the UI shows a safe message and retry becomes available. Restart the API, retry that upload, and confirm the same key is used.
7. For Azurite, stop the API, start the repository's existing emulator with `docker compose up -d`, set `$env:Storage__Provider = 'AzureBlob'` in the API terminal and repeat step 1 with that override and the same loopback URL. Refresh the dashboard to start a new page session, then repeat step 3. Expect the same results using the same proxy and controls. The guide requires no Azure subscription or cloud resources.

### Browser verification evidence

- **D1, D2, D6.** Headless Microsoft Edge 158 used the dashboard on `localhost:4200`, bound to IPv6 loopback on this host. Both local API providers accepted CSV and JSON with the expected binary content type, percent-encoded filename and UUID v4 key. The committed content matched the fixtures byte for byte. The UI showed ingestion metadata and sent the ordered selection in the sole `ingestionIds` property.
- **D3, D5, D6.** The filesystem and Azurite browser runs both showed Published followed by Replayed, with the same snapshot ID per selection and three same-origin Gold GETs. Both showed the expected EUR totals and Silver quality counts.
- **D1, D3–D6.** The filesystem browser run also showed a committed document rejection, separate EUR and USD totals, zero and undefined VAT buckets, and an HTTP 200 Silver limit failure with blocked Gold and no Gold reads. Losing a committed upload response produced a safe connection error. Retrying used the same key and resolved the original ingestion via HTTP 200. At 390 px, keyboard focus and checkbox selection worked, status regions were present, and the wide fiscal table scrolled within its focusable region.

### Build and test evidence

- **D1–D6.** Node.js 24.12.0 and npm 11.6.2 passed a clean lockfile install. The Angular Vitest suite passed 30 tests in five files, and the production build passed with a 185.13 kB initial bundle.
- **D6.** The .NET Release build passed with zero warnings and errors. The standard Release regression run passed 190 tests and skipped the 11 opt-in Azurite cases. The Release run with Azurite enabled passed all 201 tests.
