# Design decisions

For each decision I wrote the options I considered, what I chose, why, and what it costs me.

## 1. Project structure
**Options:** (a) four projects (Domain, Application, Infrastructure, API); (b) one API project split into `Data`, `Services` and `Endpoints`.
**Choice:** (b).
**Why:** the system is small and I can follow a request from endpoint to database without jumping between projects.
**Cost:** nothing stops one area from using another area's tables, so NFR-12 is only partly met. All areas share `AppDb`.

## 2. Preventing double booking (BR-1, NFR-2)
**Options:** serializable transactions; a row version on seats; a lock per event plus a unique index.
**Choice:** a `SemaphoreSlim` per event, plus a filtered unique index on `OrderSeat(EventId, SeatId)` where `IsActive = 1`.
**Why:** the lock makes "check the seats, then take them" one step, so the losers get a clean 409. It also makes the 6-seat limit (BR-3) safe. The index is a safety net in the database.
**Cost:** the lock lives in memory, so only one API instance can run. Requests for the same event are handled one at a time.

## 3. Reservation and order
**Options:** separate `Reservation` and `Order` tables; one `Order` with an expiry time.
**Choice:** one `Order`. `Pending` with `ExpiresAt` is the reservation.
**Why:** there is one status to keep correct instead of two.
**Cost:** the reservation has no identity of its own. A released reservation is stored as `Expired`.

## 4. Never charging twice (NFR-5)
**Options:** call the gateway and save the result afterwards; save a `Payment` row first and use its id as the request id.
**Choice:** save first.
**Why:** if the app stops or the call times out, I still know what I asked for. Sending the same id again returns the first result.
**Cost:** one extra write, and a payment can stay `Pending` for a while.

## 5. Slow or silent gateway (NFR-7)
**Options:** wait for the answer; wait a limited time and finish in the background.
**Choice:** wait at most 5.5 seconds, return `202`, and let `PaymentWorker` retry with the same id. The event lock is not held during the call.
**Why:** one slow payment must not slow down other customers.
**Cost:** the client has to check the order again after a `202`.

## 6. Payment that succeeds too late
**Options:** always refund; confirm if the seats are still free, otherwise refund in full.
**Choice:** the second one.
**Why:** the customer wanted the tickets, so I only refund when I really cannot give them.
**Cost:** an order can go from `Expired` to `Confirmed`, which is an exception to the normal state flow.

## 7. Notifications (F11, NFR-4, NFR-6)
**Options:** send during the request; save a message row and send it from a worker.
**Choice:** the `Messages` table, saved together with the business change, sent by `EmailWorker`.
**Why:** buying still works when the provider is down, pending messages survive a restart, and no message exists for a change that was not saved. The message id stops duplicates.
**Cost:** emails arrive a few seconds later. Exactly-once delivery relies on the provider ignoring a repeated id.

## 8. Time-based work
**Options:** a job library (Hangfire, Quartz); `BackgroundService` loops.
**Choice:** `BackgroundService` checking the database every second.
**Why:** no extra dependency, and all state is in the database so it resumes after a restart.
**Cost:** it checks even when there is nothing to do, and would need coordination with several instances.

## 9. Event cancellation (F9)
**Options:** refund inside the request; record the cancellation and refunds, then refund in the background.
**Choice:** in one transaction, cancel the orders and save a pending refund for each. `PaymentWorker` sends them.
**Why:** the request does not wait for the gateway, and a restart continues where it stopped without refunding twice.
**Cost:** I have not measured that it returns within 2 seconds for 20,000 tickets.

## 10. Waitlist order (BR-8)
**Options:** let anyone buy freed seats that do not fit the first person in line; keep them for the line.
**Choice:** while somebody is waiting, public reservations for that event are refused.
**Why:** customers are served strictly in the order they joined.
**Cost:** if the first person wants more seats than are free, those seats stay unsold until more are freed.

## 11. Ticket scanning (F13)
**Options:** read the ticket, check it, then save; one conditional `UPDATE`.
**Choice:** `UPDATE ... WHERE ScannedAt IS NULL`.
**Why:** the database guarantees that only one of two gates gets one updated row.
**Cost:** the reason for a rejection needs a second read.

## 12. External simulators
**Options:** separate services; classes inside the API behind interfaces.
**Choice:** `IPaymentGateway` and `IMessagingProvider` inside the API, with their own record tables.
**Why:** one command starts everything, tests can replace them, and records can be counted.
**Cost:** they do not show real network failures.

## 13. Authentication
**Options:** write my own user tables; ASP.NET Core Identity with JWT.
**Choice:** Identity with JWT.
**Why:** password hashing and roles are already solved.
**Cost:** a new role only works after the user signs in again.

## 14. Browsing performance (NFR-1)
**Options:** query every time; distributed cache (Redis); in-memory cache.
**Choice:** in-memory cache for 3 seconds on event details and the seat map.
**Why:** it is inside the 5-second freshness limit (NFR-3) and needs no extra server. Reserving always reads real data.
**Cost:** each instance would have its own cache.

## 15. Database setup
**Options:** EF Core migrations; `EnsureCreated`.
**Choice:** `EnsureCreated` on startup.
**Why:** a fresh clone runs without extra steps.
**Cost:** it cannot update an existing database. I would switch to migrations before keeping real data.

## 16. Tests
**Options:** EF in-memory provider; a real SQL Server.
**Choice:** integration tests through the API against a temporary SQL Server database.
**Why:** unique indexes and concurrent updates do not behave the same in memory.
**Cost:** tests need SQL Server and are slower.
