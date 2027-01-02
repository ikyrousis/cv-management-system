# CV Management System

A CV management application built with ASP.NET Core 10.0 and React. It covers candidate and degree management with CV upload, and hardens the data with application-level AES-256-GCM encryption, JWT bearer authentication with rotating refresh tokens and rate limiting, all covered by unit and integration tests and by security gates in CI.

## Features

### Candidates Management
- Create, read, update, and delete candidates
- Paged list with a pager, 20 candidates per page, totals from the API
- Required fields: First Name, Last Name, Email (each trimmed on the way in; names up to 50 characters, email up to 100)
- Optional fields: Mobile (10-digit validation), Degree selection
- CV file upload (PDF/Word documents, file name up to 255 characters)
- CV download and deletion functionality
- Email validation
- Mobile number validation (exactly 10 digits; surrounding whitespace is ignored)

### Authentication
- JWT bearer authentication on every endpoint except login, refresh, register, verify, resend,
  forgot-password, reset-password, reactivate and the health check
- Self-service account lifecycle: deactivation (reversible; the tenant's data is kept), reactivation
  by password, and permanent closure, which deletes the account, its tenant and every candidate, CV
  and degree the tenant owns
- Email self-registration behind a single-use verification link; registration is the
  only account path
- Password recovery by a single-use emailed link, and password change while signed in; both end every
  existing session of the account
- Login identifies accounts by the email's blind-index digest; unknown address, wrong password,
  unverified account and deactivated account answer identically
- Rotating refresh tokens: one silent refresh on app load, single-flight on 401, one tab at a
  time across the browser, a 30-day limit on any session, server-side logout. All API calls, refresh included, go to relative `/api` paths served by the same origin
  as the app - nginx proxies `/api` to the API in the compose stack and the Vite dev server
  proxies it in development - and a refresh response is validated before anything is stored. The
  refresh credential itself travels only in an HttpOnly, SameSite=Strict cookie that login and
  refresh set; page script never sees it, and logout or any failed refresh clears it
- React frontend: login page (email and password), route guard, bearer-token interceptor
  with 401 auto-redirect and silent resume on load. Public pages for registration (`/register`),
  verification (`/verify-email`, `/resend-verification`) and password recovery (`/forgot-password`,
  `/reset-password`). Changing the password while signed in, and deactivating, reactivating or closing
  an account, have no page: they are API only

### Degrees Management
- Create, read, update, and delete degrees
- Paged list with a pager, 20 degrees per page, totals from the API
- Unique degree names validation, per tenant: two tenants may hold the same name
- Cannot delete degrees that are assigned to candidates, even one that is assigned while the delete runs
- Cleanup functionality to remove unused degrees
- Shows candidate count for each degree

## Running the App

Prerequisites: .NET 10 SDK, Docker Desktop, and Node.js 22.12+ (frontend only; this is Vitest's engine floor, and building without tests runs on Vite's lower 20.19+; the Docker build and CI use Node 26).

### Full stack with Docker

```bash
cp .env.example .env   # then fill in every value (the DB password, the three keys and the email settings)
docker compose up --build
```

Serves the frontend at http://localhost:3000, the API at http://localhost:5293 (Swagger is Development-only), and SQL Server at localhost:1433. The API and SQL Server ports are bound to `127.0.0.1`, so other machines reach the API only through the frontend's port 3000. The frontend container's nginx proxies `/api` to the API service, so the browser only ever talks to the origin on port 3000.

Two values in `.env` say where the frontend is reached. Compose does not start without them; `.env.example` has the local ones, and a deployment on another hostname must change both. `CV_ALLOWED_HOSTS` is the host names the frontend is reached by, without scheme or port, such as `cv.example.com` (several are separated by `;`). With the wrong name every API request answers 400. `CV_ALLOWED_ORIGIN` is the origin the browser loads the frontend from, such as `https://cv.example.com`. With the wrong one the Origin check refuses that frontend, and login, refresh, logout, reactivate, register, verify, resend, forgot-password, reset-password and change-password answer 403.

Start the stack together with Mailpit, the local SMTP capture server, using `docker compose --profile dev up --build`: its protocol port is bound to `127.0.0.1:1025` and its web interface to `127.0.0.1:8025`, never to other hosts, because the interface is an unauthenticated mailbox. Mailpit holds mail in memory and mounts no host volume, its image is pinned to a specific version tag, and it is a profile entry in `docker-compose.yml`, so the default stack never depends on it.

Compose mode and host mode both bind ports 5293 and 3000, so they cannot run at the same time. Run `docker compose down` before starting the backend or frontend on the host.

The `sql` service starts SQL Server directly instead of through the image's launch script, which does not pass on the stop signal, and gives it up to 60 seconds to stop. `docker compose down` therefore shuts the database down cleanly (exit code 0) instead of killing it (137).

The `api` service gets up to 15 seconds to stop, because some Docker installations allow only one by default. The API uses up to 5 of them to finish the registrations, resends and password reset requests it has already accepted, and up to 2 more to close the mail connection. An account saved this late usually gets no mail, because the mail queue is not kept across a stop: the person asks for a new link with resend, or with forgot-password for a reset link.

### Backend on the host

Requires no other stack running: `docker compose down` first (see port note above).

1. Start the database: `docker compose up -d sql`
2. Set the connection string, the three keys and the email settings once (Development only):
   ```bash
   dotnet user-secrets set "ConnectionStrings:CVManagement" "Server=localhost,1433;Database=CVManagementDB;User Id=sa;Password=<your .env password>;TrustServerCertificate=True"
   dotnet user-secrets set "CvEncryption:Key" "$(openssl rand -base64 32)"
   dotnet user-secrets set "CvEncryption:KeyId" "1"
   dotnet user-secrets set "CvAuth:SigningKey" "$(openssl rand -base64 32)"
   dotnet user-secrets set "CvBlindIndex:Key" "$(openssl rand -base64 32)"
   dotnet user-secrets set "Email:Host" "localhost"
   dotnet user-secrets set "Email:Port" "1025"
   dotnet user-secrets set "Email:FromAddress" "noreply@cv.example"
   dotnet user-secrets set "Email:VerificationUrl" "http://localhost:3000/verify-email"
   dotnet user-secrets set "Email:ResetUrl" "http://localhost:3000/reset-password"
   dotnet user-secrets set "Email:RequireTls" "false"
   ```
   The three keys must be distinct 32-byte base64 values; startup refuses any two that are byte-identical. `CvEncryption:KeyId` is a number from 1 to 255 that is stored with every encrypted value (see [Changing the encryption key](#changing-the-encryption-key)). The email settings are required everywhere, including host mode: startup refuses a missing or malformed host, port, sender or link URL rather than discovering it on a failed send. `Email:RequireTls` is true by default and is set to `false` above only because the local Mailpit has no encryption to offer; SMTP credentials (`Email:Username`/`Email:Password`, optional) are refused as a half-pair and refused entirely while `RequireTls` is off, so a password never travels in the clear. No SMTP address or development URL is a built-in default in application code. With Mailpit for it (`docker compose --profile dev up -d sql mailpit`), `Email:Host` is `localhost`, `Email:Port` is `1025`, and Mailpit receives the messages. Two more settings round out the stack: `CV_TRUSTED_PROXY_IP` (compose default `172.28.0.2`, nginx's fixed address on the `cvnet` subnet) names the only peer whose forwarded headers the API believes, and `CV_ALLOW_INSECURE_REFRESH_COOKIE` (default `false`) is the loopback-only cookie opt-out; startup refuses it if any configured origin leaves loopback http.
3. `dotnet run --project backend/CVManagement`
4. Create the first account through registration (the only account path), then verify it. With the
   frontend running, open http://localhost:3000/register. With Mailpit running
   (`docker compose --profile dev up -d sql mailpit`), the verification link is in the captured message
   at http://127.0.0.1:8025: open it, click "Verify my email" and sign in. An account cannot sign in
   until it is verified. The same without the frontend:
   ```bash
   curl -X POST http://localhost:5293/api/auth/register -H "Content-Type: application/json" \
        -H "Origin: http://localhost:3000" \
        -d '{"email":"you@example.test","password":"change-this-password"}'
   # take the token= value from the mailpit message, then:
   curl -X POST http://localhost:5293/api/auth/verify -H "Content-Type: application/json" \
        -H "Origin: http://localhost:3000" \
        -d '{"token":"<token from the link>"}'
   ```
   Direct API clients must send `Origin: http://localhost:3000` on these routes and on
   `/api/auth/resend`, `forgot-password`, `reset-password`, `change-password`, `login`, `refresh`,
   `logout` and `reactivate`; the Origin check refuses without it.

### Schema changes

The EF model in `Data/ApplicationDbContext.cs` is the schema. `Data/DatabaseInitialiser` calls
`EnsureCreatedAsync` on startup inside a retry loop while SQL Server finishes booting, so editing the
model is the whole change and nothing else has to be kept in step with it.

No store here holds data that cannot be recreated: the compose database lives in the disposable
`sqldata` volume and every integration test starts its own container. Changing the model therefore
means editing the model and rebuilding the store:

```bash
docker compose down -v     # drops the sqldata volume
docker compose up --build
```

This is needed for a volume created before tenant isolation: the degree key of candidates now includes
the tenant. `EnsureCreatedAsync` leaves an existing database as it is, so with an old volume the API
starts without a warning, but the database does not refuse another tenant's degree.

It is also needed for a volume created before encrypted values named their key and were bound to their
tenant. Older values are refused, not converted: the API starts, but every login to an existing account
and every read of an existing candidate answers 500. The `.env` file needs `CV_ENCRYPTION_KEY_ID=1` as
well.

EF Core migrations are used only once a store holds data that cannot be recreated, which means the
first long-lived development, staging or production database.

### Changing the encryption key

Every encrypted value names the key that wrote it. A second, read-only key keeps the old values readable
while `rotate-keys` rewrites them, so the API can stay up. Only one change can run at a time.

1. Back up the database and generate a key with `openssl rand -base64 32`.
2. In `.env`, move the current values to `CV_ENCRYPTION_PREVIOUS_KEY` and `CV_ENCRYPTION_PREVIOUS_KEY_ID`.
   Set `CV_ENCRYPTION_KEY` to the new key and `CV_ENCRYPTION_KEY_ID` to a number that was never used
   before. Then run `docker compose up -d api`. With several API instances, first give all of them the new
   key as the previous one, because each must be able to read what the others write.
3. Rewrite the old values:
   ```bash
   docker compose exec api dotnet CVManagement.dll rotate-keys
   ```
   It can be stopped at any time and run again; finished rows are skipped. It exits with 0 only when no
   value needs the old key any more. Otherwise the log names each row it could not read by table, column
   and id: repair or remove those rows and run it again.
4. Empty the two `PREVIOUS` settings and run `docker compose up -d api`.
5. Keep the old key in a safe place for as long as a backup from before step 3 exists.

On the host the settings are `CvEncryption:Key`, `KeyId`, `PreviousKey` and `PreviousKeyId`, and the
command is `dotnet run --project backend/CVManagement -- rotate-keys`.

### Tests

```bash
dotnet test backend/CVManagement.Tests
```

Unit tests always run. Integration tests boot the real API against a SQL Server container via Testcontainers and require Docker; without it they fail.

Frontend tests run on Vitest (jsdom environment): `npm test` inside `frontend/` executes the `*.test.js` files colocated with the sources, and the frontend CI job runs that step. The tier lives in `frontend/vite.config.js`, which is configured to accept the source layout as it is: `.js` files containing JSX (via the esbuild JSX loader override and the React plugin's `include`) and `src/`-rooted imports like `components/Pager` (via explicit aliases matching `jsconfig.json`), so no source file needs to be renamed for the toolchain. The production bundle is emitted to `frontend/build`, which is the folder `frontend/Dockerfile` copies into the nginx image. The lockfile is `lockfileVersion` 3 written by npm 11 (npm 10.9.2 crashes resolving this tree); `npm ci` works with either npm, and regenerating the lock needs npm 11 or newer. Dependency floors: Vite 7 needs Node 20.19+, and Vitest is pinned to the 5.x line because @testing-library/jest-dom 8 supports vitest >=5 <6, while the CI frontend job and the Docker build stage run Node 26.

### Security gates in CI

`.github/workflows/ci.yml` runs, in addition to build and test:

- `dotnet list package --vulnerable --include-transitive` for both projects, failing on any advisory
- `npm audit --omit=dev` as a hard gate on the shipped runtime dependency graph, with the build-time graph reported but non-blocking
- Gitleaks secret scanning over the repository history
- CodeQL analysis for C# and JavaScript, which requires Code Security to be enabled for the repository
- `.github/dependabot.yml` opens security-update pull requests only for NuGet, npm, Docker and GitHub Actions; version updates are deliberate changes

Restore-time auditing is switched on in `CVManagement.csproj` (`NuGetAuditMode=all`), so a newly advisory-flagged transitive package warns during build as well.

## Authentication

Hand-rolled JWT bearer authentication over the app's own user store, chosen deliberately over a
productized identity provider; the tradeoff and the design decisions are asserted by tests.

- **Hashing**: salted PBKDF2-HMAC-SHA512 via `PasswordHasher<User>`, 220,000 iterations configured
  explicitly (a security decision, not a framework default). The stored hash is itself encrypted
  with the same column machinery, so a stolen database file cannot be attacked offline without the
  encryption key. There is no username column: the login identifier is the keyed digest of the
  account email, stored plaintext-by-design beside the encrypted address and uniquely indexed.
- **Self-registration is the only account path**: `POST /api/auth/register` creates a tenant, an
  unverified account and a single-use verification credential in one transaction. The request itself
  only digests the address, hashes the password and queues a job; a background worker looks the
  address up, writes the rows and queues the mail, and a second worker sends it. A duplicate address
  gets the identical 202 body and no mail, so the response cannot enumerate accounts; the raw token never
  persists, only its SHA-256 digest (a plaintext unique column, like the refresh and email-lookup
  digests). `POST /api/auth/verify` consumes the credential and sets the verified flag in one
  save, retiring every other unused link of that account in the same save; used, superseded and
  expired tokens answer identically. A link works for 4 hours
  (`Registration:VerificationTokenLifetimeMinutes`, 240). `POST /api/auth/resend` is rate limited per account with a
  cooldown, not per address, and answers one fixed message that fits every outcome (unknown,
  already verified, cooldown suppressed, sent). A duplicate registration is recognised by its digest
  before any insert, so it writes no database error; the unique index remains the backstop
  if a second API instance registers the same address at the same moment. A failed save is logged by
  its exception type and SQL error number only: Entity Framework's own line quotes the duplicate key,
  here the lookup digest, so it is turned off (`Data/DatabaseFailureLog`). Integration tests prove the closure-equivalents: the
  identical duplicate response, a lost race that logs no digest, single use, expiry, superseded-link retirement and the at-rest digest shape.
- **Password recovery**: `POST /api/auth/forgot-password` takes an address, and like registration only
  digests it and queues a job. **Its 202 means the request was received**, not that the account exists
  or that a mail was sent, and the body is the same for every address. The worker sends a link only to a
  verified account, at most once per 60 seconds (`Recovery:ResetCooldownSeconds`). A deactivated account
  gets one too, because reactivation asks for the password. `POST /api/auth/reset-password` takes the
  token from the link and the new password. A token works once and for 15 minutes
  (`Recovery:ResetTokenLifetimeMinutes`), shorter than a verification link because it opens the account;
  only its SHA-256 digest is stored. A reset replaces the password and ends every session and every other
  reset link of the account, all in one transaction. It starts no session, and a deactivated account stays
  deactivated until its holder reactivates it with the new password. Unknown, used, cancelled and expired
  tokens get the same 400.
- **Account pages**: after a 202 each page shows its own fixed text and the same help for every address,
  and nothing from the response. A login refused because the account is not verified reads like any other
  refused login, and the links to register, recover and resend are always on the login page. Opening a
  verification link sends nothing until the button is clicked, because mail scanners open links too. Both
  link pages take the token out of the address bar on arrival, so a reload needs the link from the mail
  again. A reset signs out the tab it was done in and leads to the login page. The email format and the
  password rules are checked before a request is sent, and the API checks them again.
- **202 means received, not stored**: registrations, resends and reset requests wait in memory. A
  normal shutdown gives them 5 seconds to finish; a restart that takes longer, a crash, or a database
  that fails three attempts drops them. Nobody is told, no mail arrives, and the person asks again.
  When the queue is full (`AccountJobs:Capacity`, 200 by default) all three routes answer 503 and
  accept nothing; that is decided before the address is looked up, so it reveals nothing about it. An
  account is only created once the mail queue has room for its message, so a full mail queue holds
  registrations back and ends in that same 503. Mail the relay refuses, or that a restart loses after
  the account was saved, is recovered by a resend, or by asking for another reset link.
- **Known limit, queue flooding**: the job queue is shared by everyone while the rate limits count per
  client address, so requests from enough addresses can keep it full, and registration, resend and
  forgot-password then answer 503 for everyone until it drains. Login and existing sessions are not
  affected. On Docker Desktop the shared budget described below bites first: all host-side clients
  count as one address, so one of them can use up registration for all.
- **Login carries no oracle**: unknown address, wrong password, unverified account and deactivated
  account all answer with the same bare 401; the integration test compares the response bodies (minus
  the per-request traceId) to prove it. Every failure also costs exactly one password derivation (an
  unknown address verifies against a constant dummy hash produced at startup by the configured
  hasher) and the same single query. The timing was measured as described below for registration: in
  five runs on two CPUs shared with SQL Server, no two of the four failures scored above 0.59 on the
  answer or 0.54 on the burst behind it. Tests that need no clock now guard it: they count the
  derivations, compare their work factors and compare the queries.
- **Registration, resend and forgot-password timing**: none of these requests reads the database, so
  its own time cannot depend on the account. The background worker shares its CPUs with other
  requests, though, so work it did for some addresses only would slow whatever is sent meanwhile. It
  therefore does the same for every address: the same queries, the same inserts of a tenant, an
  account and a credential, and the same commit. Rows that must not stay are undone just before that
  commit. An integration test checks that every kind of address costs the same SQL statements and the
  same commit, and leaves only the rows it should. The price is a full set of inserts for each repeat
  registration, resend and reset request, and gaps in the ids.
- **How the timing was measured**: right behind each registration, resend or reset request went a
  burst of anonymous logouts that outlasted the worker, scored by how well one burst tells two kinds
  of address apart: 0.5 is guessing and 1 is certain, at 100 bursts per kind. On two CPUs shared with
  SQL Server, the code before this change scored about 0.90 for registration and 0.68 for resend. In
  five runs of the current code no burst told a pair apart above 0.59 for registration, 0.61 for
  resend or 0.58 for forgot-password, which compares unknown, unverified, active and deactivated
  addresses. A machine with many CPUs hides the effect, and a busy one drowns it in noise, so no test
  measures it any more: the check of statements and commits above guards it without a clock.
- **What is left for registration**: the worker needs about 0.2 ms more for an address that already has
  an account, because it reads and decrypts that account's row and undoes the rows it wrote. A single
  request right behind the registration scored 0.63 in one of the five runs, and 0.54 (95% interval
  0.51 to 0.57) in a separate measurement with 550 samples per kind.
- **Waiting for the worker**: a login that is refused must not wait for the worker's open transaction
  on the same address. Only a login with the right password takes the account's lock; the rest relies
  on `READ_COMMITTED_SNAPSHOT`, which EF Core turns on for a database it creates; turn it on yourself
  if you point the API at a database you created.
- **The mail itself**: only some addresses get one, and a TLS handshake for each mail costs enough CPU
  to show: 0.62 (95% interval 0.58 to 0.65) in a separate measurement on two CPUs. The mail worker
  therefore sends every mail over one connection that is already open, which scored 0.48 (0.44 to
  0.52), against 0.50 (0.46 to 0.54) with no mail at all. No automated test covers this, because the
  tests send no mail over TLS. Known limit: when a mail finds that the relay has just ended the
  connection, that one mail still pays for a handshake. A relay that ends connections after less than
  20 idle seconds makes that the rule rather than the exception.
- **Rate limiting**: each concern carries its own fixed-window budget, partitioned by client
  address: login at 10 attempts per 15 minutes (credential guessing; reactivation, password change
  and close confirmation share this budget), registration, verification (verify and resend) and recovery
  (forgot-password and reset-password) at 5 each, with a per-account cooldown on the mails on top,
  while refresh carries a wide session budget of 60 per 15 minutes. Logout counts only
  callers without a valid access token, at 10 per 15 minutes; a signed-in logout is never refused, and
  the frontend answers a throttled one by refreshing and trying again signed in. A refusal is still an
  answer that can be timed, so this budget makes probing dearer but is not what hides an account. A
  request refused by the Origin check spends no budget, because that check runs first.
  Every page load spends one of those 60 on its silent resume, and a client that ever burned
  through the whole budget would see the login page until the window resets - the width keeps ordinary
  browsing far from that line.
  Defaults live under `RateLimit` in configuration, one group per budget, such as
  `Login: { PermitLimit, WindowSeconds }` (`RateLimit__Session__PermitLimit` and
  `RateLimit__Login__PermitLimit` are tunable through .env in compose), and every group is validated at
  startup. Startup also refuses names that are no longer read, instead of ignoring a limit that is not
  applied, and says what replaced each: the flat names from before the grouping, such as
  `RateLimit:LoginPermitLimit`, and the older `RateLimit:AuthPermitLimit` and `AuthWindowSeconds`
  (compose: `CV_AUTH_PERMIT_LIMIT`). The tests hammer the endpoints with tight windows to prove the 429s
  are independent per budget, recover on their own window, follow the client address rather than the
  address tried, and never leak across budgets in either direction.
- **Request limit per tenant**: every route that needs a sign-in spends one budget per tenant, reads and
  writes alike: 120 requests at once, coming back at 60 per minute (`RateLimit:Tenant:TokenLimit` and
  `RateLimit:Tenant:TokensPerMinute`, a token bucket, validated at startup). A new route with
  `[Authorize]` is covered by itself. Password change and closing the account spend the login budget
  instead, and a signed-in logout and deactivation are never refused. Over the budget the answer is a 429 whose
  `Retry-After` is the real wait. The log gets one warning per tenant per minute, `Security event: tenant
  <id> is over its request limit`, and no line per refused request; nginx still logs each one. Known
  limits: this slows down and reports bulk reading but does not prevent it, since 50 requests can list
  5,000 candidates and a day allows about 86,000 requests; every account has a budget of its own; each
  API instance counts for itself; and a refused request still costs one small account query, because the
  sign-in is checked first. The candidate and degree pages show the wait from `Retry-After` and repeat
  nothing by themselves: a list that did not load offers "Try again" in place of its rows, and a
  candidate whose CV was refused stays open in the form, where saving again updates that candidate.
- **Allowed origins and host names**: `Cors:AllowedOrigins` and `AllowedHosts` have a value only in
  `appsettings.Development.json`, for `dotnet run` on localhost. In any other environment they come from
  configuration, and the API does not start without them. A request with another `Host` header gets a 400
  before anything else runs, so nginx logs it and the API does not. Startup also refuses a host with a
  scheme or a port, which would never match, and a bare `*`, which would switch the check off;
  `*.example.com` is accepted and covers the subdomains only.
- **Client addresses behind the proxy**: nginx forwards `X-Forwarded-For` and
  `X-Forwarded-Proto`, and the API honours forwarded headers only from the proxy addresses
  listed in `TrustedProxy:Proxies` (the compose stack pins nginx to a fixed subnet address for
  this purpose); from any other peer the headers are ignored outright. The per-address budgets
  therefore meter the address nginx sees, not one shared proxy address, and an IPv4 address and
  its IPv4-mapped IPv6 form share one budget. On Docker Desktop, all host-side clients arrive at
  nginx as one address, so they share one budget there. Requests with no trusted
  proxy configured never consult the headers at all.
- **Tokens**: HS256 access tokens, 15-minute lifetime (`CvAuth:AccessTokenLifetimeMinutes`; startup
  refuses less than 1), carrying `sub` and `tenant_id` and nothing else: no email address, no
  username, no role claim.
  Incoming tokens must also claim HS256: an explicit algorithm allow-list rejects HS384 and
  HS512 signatures the library would otherwise accept on this same key.
  The tests exercise the live middleware with tampered payloads (a tenant-rewrite attempt with
  the original signature), signatures from a different key, expired and not-yet-valid tokens,
  malformed strings, and wrong issuer or audience, and every one is rejected. An executed test
  asserts the tenant claim reaches the principal under exactly the type the API reads it by.
  A token without a usable tenant claim is refused with the same 401.
- **Refresh tokens**: every login and refresh issues a rotating refresh credential
  alongside the access token: 256 bits of CSPRNG, shown once on the wire, stored only as its
  SHA-256 hash, so a stolen database file cannot be replayed against the API. Each refresh
  consumes the presented credential and issues a new window (default 7 days), which is how long
  an abandoned device keeps access. Consumption is a single conditional UPDATE committed in one
  transaction with the successor's insert, so of several concurrent presentations of one
  credential exactly one consumes it. One of the others may take the grace described next; any
  further one is refused, and is a replay once that grace has been used. The frontend keeps a
  browser's own tabs from competing: each refresh runs under a Web Lock (`navigator.locks`) shared
  by all tabs, so the next tab presents the cookie the previous one received. Login waits for the
  same lock, so a refresh in another tab never presents the credential that login has just revoked.
  A refresh or login with no answer gives up after 8 seconds instead of holding the queue. On page
  load a timeout or a network failure of the refresh is tried once more, at once; a refusal never is.
  Browsers offer that lock only on https and localhost; elsewhere each tab guards only itself. A fault mid-rotation rolls the consume back with the insert instead of stranding
  the account with a consumed token and no successor.
- **The grace after a rotation**: a page reloaded, or a connection dropped, while a refresh is in
  flight never receives the new cookie and presents the old one again. For 10 seconds after a
  rotation (`CvAuth:RefreshGraceSeconds`; 0 turns it off and startup refuses more than 60) the old
  credential is accepted once more, provided its replacement has not been used: the replacement is
  revoked and a new one issued in the same transaction, so the session still holds one live
  credential. The grace covers a retry or a reload inside those seconds, not a lost answer noticed
  later: a laptop that slept through the response presents the old credential after the window, and
  that is a replay. When two requests claim the grace at the same moment, one gets it; the other is
  refused without containment and without clearing the cookie, which may already be the winner's.
  Two answers can also land in the wrong order and leave the browser the replaced credential, so
  that one still works for as long as the one that replaced it is unused: whichever comes back first
  continues the session, and presenting the other afterwards is a replay. The price is that a
  credential stolen and replayed within those seconds yields a session. If the real holder refreshes
  first, the thief is cut off and triggers containment by trying again; if the thief refreshes
  first, the holder's next refresh triggers it. Nothing past the session limit, on a deactivated or closed account, or
  ended by logout gets the grace.
- **The session limit**: a session ends 30 days after its login however often it is refreshed
  (`CvAuth:SessionLifetimeDays`). Each refresh row carries the login time, rotation copies it
  unchanged, and no credential or cookie is issued past that point. Reaching the limit revokes
  nothing else on the account; an access token issued just before it still lives out its 15
  minutes. Startup refuses a limit below `CvAuth:RefreshTokenLifetimeDays`.
- **Replay containment**: presenting an already-used credential outside that grace is
  theft-shaped, so it revokes
  every refresh token the account holds; the legitimate holder and the thief are logged out
  together. Expiry is deliberately exempt: an expired credential is abandonment, not theft, and
  causes no collateral damage. Every refresh failure answers with the same bare 401, so the
  response reveals nothing about which state the credential was in.
- **Bearer validation checks the account with every request**: next to the signature, the handler
  reads one bit from the `Users` row behind the `sub` claim, by primary key, and refuses a token
  whose account no longer exists or is deactivated. The projection touches no protected column.
  Closure and deactivation therefore reach issued access tokens on the very next request; only
  logout leaves a token alive to its expiry (the account itself remains active there, which is
  what the user asked to end).
- **The refresh cookie and the Origin check**: login and refresh set `__Host-refresh-token`
  (HttpOnly, Secure, SameSite=Strict, Path=/, Max-Age equal to the refresh lifetime or to what
  is left of the session limit, whichever is shorter, never a Domain); refresh and logout read that
  cookie and no request or response body carries the credential. Login, refresh, logout,
  change-password, reactivate, register, verify, resend, forgot-password and reset-password require an
  `Origin` header that matches an entry in `Cors:AllowedOrigins`, ignoring case - a
  missing or foreign Origin is refused with one fixed 403, so API clients (curl included) must send the
  header. The last six use no cookie; they are included because a foreign page could otherwise spend a
  visitor's rate-limit budgets. A successful login also ends the session
  behind the refresh cookie it replaces, whichever account that belonged to; a failed one leaves it
  alone. As a local convenience
  `CvAuth:AllowInsecureRefreshCookie` (compose `CV_ALLOW_INSECURE_REFRESH_COOKIE`) drops Secure
  and the `__Host-` prefix for browsers that reject strict cookies on plain http://localhost;
  startup refuses it unless every configured origin is a loopback http origin.
- **Account lifecycle routes**: `POST /api/auth/deactivate` (authenticated, no body) sets the
  account inactive and revokes every refresh credential in one transaction; the tenant's
  candidates, CVs and degrees are kept. `POST /api/auth/reactivate` (anonymous, requires
  Origin, on the login rate-limit budget, email and password only) succeeds for exactly a verified,
  deactivated
  account with the correct password; every failure is the same bare 401 as login and costs one
  password derivation, and no session comes out of it. `POST /api/auth/close` (authenticated,
  current password required, on the login budget) deletes, in one transaction, the tenant's
  candidates and degrees, the account's refresh and email credentials, the account and the tenant:
  permanent, and a wrong password changes nothing - it is refused with a 400 and one fixed message,
  not a 401, because a refusal on an authenticated route must never read to the client as a dead
  token. No route takes an account or tenant identifier from body, path or header; authenticated
  routes read the caller's claim.
- **Revocation surfaces**: `POST /api/auth/logout` (requires a live access token) burns the
  credential the caller's cookie carries, answering 204 for unknown, already-used or entirely
  absent tokens as well, so logout carries no oracle. The account is taken from the authenticated principal and is part of
  the revocation predicate, so a caller can end only their own session and only that one session:
  presenting somebody else's credential revokes nothing and reveals neither its existence nor its
  owner, and the account's other devices survive a logout. Deactivation sweeps every refresh
  credential the account holds, in the same transaction, through the holder's own route.
  A failed logout call, or one unanswered for 10 seconds, keeps the session in place and shows one fixed navbar message, unless the
  API has refused the session itself (the login page follows) - the HttpOnly cookie cannot be
  cleared from script, so a half-done sign-out would silently undo itself on the next reload.
- **Password changes**: `POST /api/auth/change-password` (signed in, on the login budget) requires the
  current password; a wrong one changes nothing and gets a 400 with one fixed message, as on closure. A
  change ends every session and reset link of the account, and the answer carries a new session for the
  caller, exactly as login does. Login and change check again, under the
  account's lock (next point), that the password is still the one they verified. A login that overlaps
  a reset therefore cannot leave a session behind that was opened with the old password.
- **One change at a time per account**: everything that changes an existing account, its sessions or its
  links first takes a lock named after the account (`sp_getapplock`, held until the transaction ends):
  login, refresh, logout, reset, password change, deactivation, reactivation, closure, email
  verification, and the worker when it stores a link. Requests for one account wait for each other and
  different accounts never touch each other's rows, so neither can deadlock; integration tests check
  both, path by path. If SQL Server still picks a request as a deadlock victim (error 1205), its
  transaction is rolled back and run again, at most twice. No other error is retried there. The worker
  repeats any failed job as a whole, up to three attempts.
- **Key separation**: three secrets guard the system, the AES encryption key, the JWT signing key and
  the account email blind-index key (`CvBlindIndex:Key`, a 32-byte base64 value from `openssl rand
  -base64 32`). Startup verifies each for presence, base64 form and length and refuses any two that
  are byte-identical, so one leaked key cannot serve two purposes. A wrong blind-index key never
  raises at runtime: it simply misses its index, so every account email lookup returns nothing, which
  is why it is validated at startup and checked after any rotation.
- **Known limits, documented rather than hidden**: a logged-out account's access token still
  lives until its expiry: the account itself remains valid, so the per-request status check
  passes it, and an executed test pins that exact behaviour; the limit is the stateless design,
  chosen over a deny list. Everything else about revocation is immediate: logout closes the
  presented refresh credential, deactivation closes the account's whole refresh set atomically,
  and both states are checked on each authenticated request alongside the signature.
  The same limit applies to a password reset or change: every refresh credential ends at once, but
  an access token issued before it keeps working until it expires, up to 15 minutes later. A reset
  link goes only to the account's own address, so losing both the password and that mailbox means
  losing access to the tenant's data. The frontend keeps the access token in memory only, and the refresh credential lives exclusively in an HttpOnly cookie: script can
  neither read it nor lose it to an XSS payload, rotation bounds it (each token works once, plus the
  one grace use, and replaying a spent one kills the account's whole chain), logout and closure revoke
  server-side, and SameSite=Strict keeps the browser from attaching it to cross-site requests.
  The Origin check is a separate, server-side control: the API refuses a login, refresh or logout
  from an unlisted origin whether or not the cookie came with it.

### Tenant isolation

A signed-in account sees and changes only the candidates, CVs and degrees of its own tenant.

- **Where the tenant comes from**: the `tenant_id` claim of the access token, read once per request
  into `ICurrentTenant`. No body, route value or header can choose it.
- **Two layers**: every candidate and degree statement names the tenant itself, and a query filter on
  the EF Core context adds it again in case one forgets. Without a tenant the filter matches nothing.
  What a save sends carries the tenant next to the id. Nothing bypasses the filter, account closure
  included, and a test keeps it that way.
- **Not filtered**: accounts, sessions, mailed links and the tenant row. Login, registration and the
  background worker need them before a tenant is known; they are found by account id or by digest.
- **Not yours is not found**: another tenant's id gets the answer of an id that does not exist, after
  the same statements. The timing was measured: in five runs on two CPUs shared with SQL Server no
  route scored above 0.54 (0.5 is guessing, 1 is certain), and tests that need no clock guard it. Every
  write is preceded by a read that never waits for a lock, because waiting for another tenant's locked
  row would show that it exists.
- **In the database**: the key from candidates to degrees includes the tenant, so SQL Server itself
  refuses another tenant's degree. It also refuses to delete a degree that came into use since the
  check: the delete then answers the usual 400, and cleanup skips that degree. A candidate saved while
  its degree is being deleted gets the 400 of an unknown degree, and changing a candidate or uploading
  its CV while the candidate is being deleted gets the 404 of a missing id.
- **In the encrypted values**: each one is bound to its tenant, so someone who can write to the database
  but has no key cannot make one tenant read another's value, or move a row to another tenant. The read
  is refused with the fixed 500 and logged as a security event.
- **Limits**: ids are numbered across all tenants, so gaps between a tenant's own ids hint at how much
  the others create. All tenants share one server, and nothing yet limits how much of it one signed-in
  account uses.

### Frontend on the host (development)

1. Navigate to the `frontend` directory
2. Run `npm install` to install dependencies
3. Run `npm start` to start the development server (Vite, pinned to port 3000 with `strictPort`, so it refuses to silently move to another port)
4. Frontend will be available at `http://localhost:3000`; the Vite dev server proxies `/api` to `http://localhost:5293`, mirroring the compose nginx rule, so the API needs no absolute origin and CORS plays no part in development either

With the database only: `docker compose up -d sql`.

## Technical Requirements Met

### Backend (ASP.NET Core 10.0)
- Entity Framework Core with SQL Server (Dockerized)
- JWT bearer authentication with a hand-rolled user store, email self-registration as the only account path, no roles,
  rotating refresh tokens with replay containment and server-side revocation
- Proper validation on all required fields
- Email validation
- Mobile number validation (10 digits)
- File upload for CV (PDF/Word)
- RESTful API endpoints
- Same-origin API calls through the /api proxy (no CORS policy); the configured origin list, each entry validated at startup as an absolute http or https origin with no path or trailing slash, now drives the Origin check on login, refresh, logout, change-password, reactivate, register, verify, resend, forgot-password and reset-password
- Swagger documentation

### Database Schema
- Candidates table with all required fields
- Degrees table with required fields
- Users table for the account store, plus a RefreshTokens table holding only SHA-256 digests
- Tenants table: every account, candidate and degree row carries a required TenantId with a
  restrict-delete foreign key, so no owned row exists outside a tenant and a tenant with rows
  cannot be deleted; a candidate refers to its degree by tenant and id together
- Proper relationships between tables
- Auto-generated IDs
- CreationTime with default values
- CV blob storage

### Frontend (React)
- Vite for the dev server and production build, Vitest (jsdom) for the test tier
- Complete CRUD operations for both entities
- Form validation
- File upload interface
- Responsive design with Bootstrap
- Error handling and user feedback
- Navigation between different sections

## Project Structure

The backend is a single project with three internal tiers. Dependencies point inward through
namespaces: controllers and services never touch `Data/` or `Repositories/` implementations
beyond their interfaces, and an architecture test enforces that for controllers.

| Folder | Tier | Responsibility |
| --- | --- | --- |
| `Controllers/`, `Extensions/`, `Program.cs` | Web | Thin controllers, HTTP routing, binding request DTOs, rendering service results as status codes and decrypt faults as sanitized errors, composition root |
| `DTOs/`, `Entities/`, `Results/`, `Services/`, `Validation/`, `Abstractions/` | Service | Business rules, entities, DTOs, service implementations, the persistence interfaces they depend on, and the shared inbound limits |
| `Data/`, `Repositories/` | Persistence | EF Core context, repository implementations, unit of work, database initialiser, health check |

```
cv-management-system/
├── docker-compose.yml                   # SQL Server + API + frontend (+ Mailpit under the dev profile)
├── .env.example                         # Template for the DB password, the three application keys, and the email, origin, proxy, cookie and throttle settings
├── .github/workflows/ci.yml             # Build, test, NuGet and npm advisories, secret scan, CodeQL
├── .github/dependabot.yml               # security-update PRs only, version updates are deliberate
├── backend/
│   ├── CVManagement.sln                 # Solution, at the backend root
│   ├── CVManagement/                    # Single backend project
│   │   ├── Abstractions/                # Repository and unit-of-work interfaces, owned by the service side
│   │   ├── Controllers/                 # Thin controllers, no EF and no business rules
│   │   ├── DTOs/                        # Request contracts and response read models
│   │   ├── Data/                        # ApplicationDbContext, initialiser, health check
│   │   ├── Entities/                    # Persistence-agnostic entities
│   │   ├── Extensions/                  # Service result -> IActionResult mapping, decrypt fault -> sanitized 500, current tenant and its request limit, key rotation command
│   │   ├── Repositories/                # EF repository implementations, unit of work, projections
│   │   ├── Results/                     # Result / Result<T> and failure kinds
│   │   ├── Services/                    # Service interfaces + implementations
│   │   ├── Validation/                  # Shared input patterns, CV size limits, paging limits
│   │   ├── Dockerfile
│   │   └── Program.cs                   # Composition root
│   └── CVManagement.Tests/              # Unit tests (NSubstitute) + integration tests (Testcontainers)
├── frontend/                            # React frontend (Vite build, Vitest test tier)
│   ├── index.html                       # Vite entry template (the HTML Vite builds from lives at the project root)
│   ├── vite.config.js                   # JSX-in-.js handling, src-rooted aliases, build/ output, dev port 3000, /api dev proxy, Vitest jsdom
│   ├── src/
│   │   ├── components/                  # React Components
│   │   ├── services/                    # API Service layer
│   │   ├── testing/                     # Helpers shared by the tests, not part of the bundle
│   │   └── App.js                       # Main App component
│   ├── public/                          # Static files served as-is (icons, manifest)
│   ├── Dockerfile                       # Node build stage -> nginx serving the bundle
│   └── nginx.conf                       # SPA fallback routing, the /api proxy to the API service, and logs without query strings
└── README.md
```

DTOs are split by direction: `*Request` types carry only client-settable fields and are the sole
place validation attributes are declared, while `*Dto` types are response read models produced by
the query projections.

## API Endpoints

List endpoints page by default: a request without `page` or `pageSize` returns the first 20 records, never the whole table. `pageSize` is capped at 100 (`Validation/PagingLimits`). The full row count is always sent in the `X-Total-Count` response header.

### Authentication
- `POST /api/auth/register` - Ask for an account (requires Origin; 202 means received, not stored; identical whether or not the address existed; 503 when the queue is full)
- `POST /api/auth/verify` - Consume a verification link (requires Origin; 200; used/superseded/expired answer the same 400)
- `POST /api/auth/resend` - Queue a fresh link for an unverified account (requires Origin; 202; one fixed body; 503 when the queue is full)
- `POST /api/auth/forgot-password` - Ask for a reset link (requires Origin; 202 means received, with one fixed body for every address; 5 per 15 minutes, shared with reset-password; 503 when the queue is full)
- `POST /api/auth/reset-password` - Set a new password with the token from the link, ending every session (requires Origin; 200, issues no session; unknown/used/cancelled/expired answer the same 400; shares forgot-password's budget)
- `POST /api/auth/change-password` - Replace the caller's password, ending every session and setting a new refresh cookie (authenticated, current password required, login budget: 10 per 15 minutes; requires Origin; 400 when the current password is wrong)
- `POST /api/auth/login` - Email and password, in one shape; bare 401 on every failure; requires Origin, sets the refresh cookie and ends the session of the one it replaces
- `POST /api/auth/refresh` - Rotate the session from the HttpOnly cookie (no body; requires Origin; any failure clears the cookie)
- `POST /api/auth/logout` - Revoke the cookie's credential and clear it (authenticated, never throttled when signed in, 204 without a cookie; requires Origin)
- `POST /api/auth/deactivate` - Deactivate the caller's account, revoking every session; data kept
  (authenticated, no body)
- `POST /api/auth/reactivate` - Reopen a deactivated account with its own email and password
  (anonymous, login budget; requires Origin; issues no session)
- `POST /api/auth/close` - Delete the caller's account, tenant and all tenant data; current
  password required; permanent (authenticated, no identifiers)

### Candidates
- `GET /api/candidates` - Get all candidates
- `GET /api/candidates/{id}` - Get candidate by ID
- `POST /api/candidates` - Create new candidate
- `PUT /api/candidates/{id}` - Update candidate
- `DELETE /api/candidates/{id}` - Delete candidate
- `POST /api/candidates/{id}/cv` - Upload CV file
- `GET /api/candidates/{id}/cv` - Download CV file
- `DELETE /api/candidates/{id}/cv` - Delete CV file

### Degrees
- `GET /api/degrees` - Get all degrees
- `GET /api/degrees/{id}` - Get degree by ID
- `POST /api/degrees` - Create new degree
- `PUT /api/degrees/{id}` - Update degree
- `DELETE /api/degrees/{id}` - Delete degree
- `DELETE /api/degrees/cleanup` - Delete unused degrees

## Features Implemented

1. **Candidate Management**
   - Full CRUD operations
   - Form validation (required fields, email format, mobile format)
   - CV file upload/download/delete
   - Degree selection from dropdown

2. **Degree Management**
   - Full CRUD operations
   - Unique name validation
   - Protection against deleting degrees in use
   - Bulk cleanup of unused degrees

3. **Data Validation**
   - Server-side validation with proper error messages
   - Client-side validation for better UX
   - Email format validation
   - Mobile number format validation (exactly 10 digits)
   - Inbound text is trimmed at the request contract, so the rules are checked against the value that gets stored

4. **File Management**
   - CV upload with file type restrictions
   - File download functionality
   - File deletion with confirmation

5. **User Experience**
   - Responsive design
   - Loading states
   - Error and success messages
   - Confirmation dialogs for destructive actions
   - Intuitive navigation

## Notes

- Email delivery goes through one interface, `IEmailService` (recipient, subject, body); the production implementation sends SMTP through MailKit, built entirely from the `Email` configuration section: STARTTLS is required by default and a server that does not offer it fails the send, login is used when a username and password are configured, certificate validation is never disabled, and implicit TLS from the first byte (port 465 style) is not supported. The message body is plain text. Startup refuses a half-configured credential pair and refuses credentials altogether while the TLS requirement is off. Automated tests use an in-memory recorder or a test-owned loopback SMTP listener instead of a real server, so no test depends on Mailpit, DNS or delivery succeeding; the loopback tier executes the plaintext send, the login ordering (AUTH before MAIL FROM, over a CRAM-MD5 challenge), the reuse, loss and closing of the connection, and the refusal to submit anything when a server required for TLS never offers STARTTLS. No automated test executes a successful STARTTLS upgrade followed by a send, nor the client-side rejection of an untrusted upgrade certificate: a test acting as a TLS server would need key material persisted outside the process, which these tests refuse to write. The first execution of those paths happens against a real provider. The account job worker enqueues the verification and password reset mails. The mail queue (capacity `MailQueue:Capacity`, validated at startup) is not durable: a restart loses whatever is still buffered, and asking again is the retry. When it is full, the account job worker waits for room before it writes anything.
- The mail worker keeps one authenticated relay connection open and sends every mail over it. It connects at startup, so a relay that cannot be reached shows as one warning in the log right away, and startup goes on. After 20 seconds without a mail it sends a NOOP; if the relay has closed the connection, it opens a new one at once, and while the relay is down it tries again every 20 seconds. A mail that fails partway on the open connection is sent again from the start, once, on a new one. If the relay had already accepted it, the person gets the same link twice. If the second attempt fails too, the mail is dropped with a warning, and asking again is the retry. A recipient the relay refuses for good (a 5xx answer) is not retried and does not end the connection. On a normal shutdown the worker gives up the mail it is sending, drops the queued ones, and ends an idle connection with QUIT, waiting at most 2 seconds for the answer. Each API instance holds its own connection.
- Structured logging via Serilog to the console (docker logs). We log requests (method, path without the query string, status, duration), startup, and infrastructure warnings; services and controllers contain no log statements. The one request not logged is one refused because its tenant is over its request limit; that has a warning of its own, at most one per tenant per minute. Three stated exceptions, all content-free: `SmtpEmailService` logs a single warning when a send fails and one when the relay cannot be reached between mails, both carrying the exception type only; `AccountJobWorker` logs one when it gives up on a job, carrying the exception type only, and one when a shutdown drops jobs, carrying only how many; and `BoundedMailQueue` logs a single warning when a full queue forces a drop, carrying no recipient, subject, body, link or token. The delivery worker logs nothing and survives a failed send.
- A failed database statement or save writes one line per attempt with the exception type and SQL error number. It is a warning for what two requests can do to each other (547 a row that is missing or still used, 2601 and 2627 a duplicate, 1205 a deadlock) and an error for anything else, which for a statement adds its SQL without values. If nothing handles the failure, the request answers 500 and that is logged as an error as well.
- Privacy rule for any future log line: identify by numeric ID, never by content. Names, emails, mobiles, and CV file names are never logged; request bodies are never logged. Query strings are not logged either, because the links in verification and password reset mails carry a secret token there.
- nginx writes its own access and error logs to the same place. Its access log holds the client address, time, method, path, status, size and browser name. The path is cut at the first `?` or `%`, and the Referer header is left out, because it repeats the address of the page, token included. The error log cannot be reformatted and does include the Referer, so the `Referrer-Policy: strict-origin` header tells browsers to send only the origin there. An error on the link page itself would still log its full address. A proxy placed in front of this stack keeps its own logs and needs the same care.
- nginx streams CV uploads and downloads (`/api/candidates/{id}/cv`), because it would otherwise write a large CV to a temporary file, unencrypted. Its 25 MB limit and its timeouts still apply. An upload therefore reaches Kestrel at the client's own speed, so `Program.cs` lets it wait 60 seconds for data, as nginx does, instead of 5
- The API holds an upload in memory while it reads it (`FormOptions.MemoryBufferThreshold`), because ASP.NET Core would otherwise write anything over 64 KB to a temporary file, unencrypted. Saving a 19 MB CV briefly takes about 150 MB of memory. The upload limits below keep that bounded: ten at once peaked at 1.1 GB. Ten at a time without a pause peaked at 2.2 GB with 8 GB available and at 1.4 GB with 2 GB, because .NET collects garbage late while there is room
- At most 2 CV uploads run at the same time per tenant and 10 in total (`RateLimit:CvUploads:PerTenant` and `RateLimit:CvUploads:Total`, both validated at startup). One more is refused at once, not queued, with a 429 and `Retry-After: 5`. A place frees when an upload ends or its connection breaks; nginx cuts a client that sends nothing for 60 seconds. Known limits: a client that keeps sending very slowly keeps its place, and each API instance counts its own uploads
- CV downloads are limited the same way, to 4 at the same time per tenant and 20 in total (`RateLimit:CvDownloads:PerTenant` and `RateLimit:CvDownloads:Total`), because a CV stays in memory until the client has read it. Twenty 19 MB downloads at once peaked at 0.8 GB, and at 1.3 GB when repeated for 20 seconds. The process keeps most of that afterwards (0.7 GB a minute after twenty) and uses it again for the next ones, but plan for the peak
- SqlClient is slow at reading a large value asynchronously: 2.6 seconds for a 19 MB CV, and 50 for twenty at once. So a download reads the CV as a stream (`CvReader`) into an array of its size, which is decrypted and verified as a whole before the first byte is sent. A 19 MB download takes 0.3 seconds, and twenty at once take 1.5 to 1.8. Key rotation needs the whole row and reads it synchronously
- An edit neither reads nor writes the CV, and a new upload overwrites the old one without reading it. Only the request limit per tenant bounds how many edits run at the same time, so an edit must stay cheap: a hundred at once on a candidate with a 19 MB CV take about a second, and the API peaked at 64 MB with 2 GB available. It also means that only a download verifies a stored CV. One that was copied in from another tenant stays unnoticed while the candidate is edited, and is refused and logged at the download
- App-level symmetric encryption (AES-256-GCM): candidate first/last name, email, mobile, CV file name, and CV bytes are encrypted by the application before storage; SQL Server holds only ciphertext for those columns. The key is a 32-byte base64 value from the environment or user-secrets, never committed
- Stored values are versioned: version(1) | key id(1) | nonce(12) | tag(16) | ciphertext, base64 for text columns and raw bytes for the CV. The version, the key id, the tenant id (four bytes) and the column name are authenticated data, so ciphertext copied to another tenant's row or into another protected column does not verify. Only version 0x02 is read; anything else is refused rather than interpreted, and so is a key id that is not configured, without trying another key. A future layout needs a new version byte and its own read branch
- Copying a ciphertext between two rows of one tenant, in the same column, still verifies, and so does putting back an older value of the same row. The row id is not part of what is authenticated, because the database assigns it only after the value was encrypted
- A value converter sees one column and never the tenant of the row, so protected properties have the types `ProtectedText` and `ProtectedBytes`. A save gives each value the tenant of its row (`ApplicationDbContext.SaveChangesAsync`), and a value without a tenant is refused, also in an `ExecuteUpdate`. From the database a value comes sealed: `ProtectedValuesInterceptor` opens those of a loaded entity, and a query that selects single columns opens them itself through `RowOpener`. Reading a value that nobody opened throws
- Deleting a candidate and clearing its CV work from the key alone, so a row whose protected columns cannot be decrypted can still be removed and its CV still detached. Updating a candidate reads the protected columns, because clearing a stored mobile to empty has to be distinguishable from leaving it untouched.
- Encrypted columns carry no queryable meaning: a predicate over one is refused if its operand has no tenant, and otherwise is translated with a freshly encrypted operand and matches nothing. Ordering by one orders ciphertext. Every read therefore goes by `Id`, which stays plaintext, and `ArchitectureTests` keeps the queryable surface inside `Data/` and `Repositories/` so no other tier can write such a predicate by accident.
- Decrypt faults surface while a row is opened, as `CryptographicException`; a stored value that is not valid base64 is one too, because `AesGcmEncryptor` wraps the `FormatException`. `Extensions/EncryptionExceptionHandler` answers them with a fixed 500 ProblemDetails carrying no stored content and no exception detail, in Development and in Production alike. Any request that reads an unreadable row fails as a whole, which for a list means the entire page, so the affected row has to be repaired or removed.
- The tracked CV byte array is only ever replaced with a new array, never edited in place: `ProtectedBytes` compares content but keeps the array itself, also as EF's change-tracking snapshot, which saves a copy of every uploaded CV, so an in-place edit would not be seen as a change.
- The key id lets two keys be in force at once: `CvEncryption:Key` writes, and `CvEncryption:PreviousKey` only reads until `rotate-keys` has rewritten what it wrote. The command takes the account lock for each account and a row lock for each candidate, so it overwrites no change made meanwhile. `AesGcmFormatCompatibilityTests` freezes the payload layout; changing it intentionally means updating that test in the same commit.
- Each value carries a fresh random 12-byte nonce under a single key, which keeps AES-GCM within its random-nonce safety bound only while the total number of encryptions per key stays far below 2^32. Changing the key is what resets that budget.
- Because the converters capture the encryptor instance while EF builds the model, the model cache is keyed on that instance (`EncryptedModelCacheKeyFactory`), so a context configured with a different key cannot inherit a model bound to the first key.
- Losing the encryption key makes stored CVs and personal fields permanently unreadable; there is no recovery path
- The account email has two stored forms, neither redundant: `Users.Email` holds the AES-256-GCM ciphertext of the address, and `Users.EmailLookupHash` holds a 32-byte HMAC-SHA256 digest of the normalized address under the blind-index key, behind a unique index. Lookups and uniqueness go through the digest; the address is never a SQL predicate, because equality on randomized ciphertext always answers false. Both columns are required: registration is the only creation path and always assigns the pair, and login runs on the digest
- Every account email write goes through one seam, `Services/EmailBlindIndex` (`IEmailBlindIndex`), the only code that normalizes an address and computes its digest: `Create` returns the canonical address paired with its digest for storage, and `ForLookup` returns the digest alone for login and duplicate checks. Because nothing outside the seam derives either value, the stored address and its digest cannot disagree about casing. The normalization function is frozen: changing it forces a rewrite pass over every stored digest, since none of them can be recomputed from the stored container alone
- The blind-index key is recoverable in a way the encryption key is not. Rotating it needs only the stored addresses: decrypt each under the unchanged encryption key, recompute the digest under the new key and rewrite it in one transaction, then count the rows whose stored digest differs from the recomputed one and expect zero. The pass runs while the API is out of service or at deploy time before traffic, because a live process holding the new key cannot match rows still carrying old digests
- `Microsoft.*` logging is pinned to Warning because EF Core logs SQL statements with parameter values at Information level
- Data persists in SQL Server; the Docker volume `sqldata` keeps it across container restarts
- CV files are stored in the database as encrypted `varbinary` (AES-256-GCM); uploads are capped at 20 MB and file names at 255 characters by `Validation/CvLimits`, enforced both in the request pipeline and in the service
- Encrypted string columns are `nvarchar(max)` holding base64, which costs about 2.7 times the raw ciphertext bytes (4/3 for base64, then 2 bytes per character) and cannot be indexed in SQL Server. `CVFile` is `varbinary(max)` and costs 30 bytes over the original. Because ciphertext length tracks plaintext length exactly, field lengths and CV sizes are visible to anyone who can read the table
- `GET /health` reports Healthy while the app can reach SQL Server
- List responses are bounded by default, so a caller that needs every record pages through it. The degree dropdown in the candidate form does exactly that (`degreesAPI.getAllComplete`) rather than assuming one request returns all options
- When a stored value cannot be decrypted, the request fails with a fixed 500 and the log gets an Error line that starts with `Security event: stored value refused` and names the table, the column, the row id and the reason, for accounts and candidates, in requests, in the background worker and in `rotate-keys`. It never contains the value or a key. Reading a row stops at its first refused column, so a repaired row can still report another one. For a list, every refused row of the page is named
- The database starts empty; degrees are created through the UI or API
- The frontend includes proper error handling and user feedback
- All validation requirements from the assignment are implemented
- The cleanup functionality prevents orphaned degree records
