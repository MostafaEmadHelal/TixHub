# TixHub

Backend API for selling event tickets: venues, events, seat reservation, payment (simulated), tickets, cancellations, waitlist, notifications, dashboard and gate check-in.
Built with .NET 9 minimal API, EF Core and SQL Server.

## Requirements
- .NET 9 SDK
- SQL Server on your machine (Express or Developer)
- k6, only for load tests

## Run
    dotnet run --project src/TixHub.Api --launch-profile TixHub.Api

The API runs on http://localhost:51808 (check it with `GET /health`). The database is created on the first start.
Admin account: `admin@tixhub.local` / `Admin_12345!` (development only).

The connection string is in `src/TixHub.Api/appsettings.json`. The default is `Data Source=.`; for SQL Express use `Data Source=.\\SQLEXPRESS`.

## Documentation
| File | What it answers |
|---|---|
| `docs/decisions.md` | Why the system is designed this way: options, choice, reason and cost |
| `docs/api.md` | How to use each endpoint: who can call it, what to send and what comes back |
| `requests.http` | Ready requests to try the system, one for each user story |

To use `requests.http`: start the API, open the file in VS Code with the REST Client extension, and click **Send Request** from top to bottom. Tokens and ids pass from one request to the next.

## Test
    dotnet test

The tests start the API and create a temporary database, then delete it. They use the local default SQL Server; for another one set `TIXHUB_TEST_SERVER`, for example `$env:TIXHUB_TEST_SERVER=".\SQLEXPRESS"`.

## Load tests
    dotnet run -c Release --project src/TixHub.Api --launch-profile TixHub.Api
    ./load/run-all.ps1        # in a second terminal

Results go to `load/results/`.

## Structure
    src/TixHub.Api/
      Program.cs      setup and dependency injection
      Data/           entities and AppDb
      Endpoints/      HTTP routes: Accounts, Catalog, Orders, Organizer, CheckIn
      Services/       BookingService (rules), PaymentService, background workers, simulators, PDF and QR
    tests/TixHub.Tests/   integration tests
    load/                 k6 scripts and results
    docs/                 design decisions and API documentation
    requests.http         request collection for every user story

## How a purchase works
1. `BookingService` locks the event, checks the rules and creates a `Pending` order for 10 minutes.
2. `PaymentService` saves a payment row, then calls the gateway.
3. On success the order is confirmed, ticket codes are created and an email is queued, all in one save.
4. `EmailWorker` sends the email with the PDF.

## Limits
- Only one API instance, because event locks are in memory.
- SMS is not implemented; notifications are emails.
- See `docs/decisions.md` for the trade-offs.
