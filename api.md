# API documentation

Base URL: `http://localhost:51808`. Interactive version: `/swagger`. Runnable examples: `../requests.http`.

## Conventions
- Send `Content-Type: application/json`. Dates are ISO 8601, amounts have 2 decimals, statuses are strings.
- Protected endpoints need `Authorization: Bearer <token>`.
- You can send `X-Correlation-ID`; it is returned and written in the logs.
- Errors from the business rules look like `{ "message": "..." }`.

| Code | Meaning |
|---|---|
| 200 / 201 / 202 / 204 | OK / created / accepted, still processing / done, no body |
| 400 | invalid input |
| 401 / 403 | not signed in / wrong role or not assigned |
| 402 | payment failed |
| 404 | not found, or not yours |
| 409 | not allowed in the current state |

## Accounts (F1)
| Method and path | Who | Body | Success | Errors | Story |
|---|---|---|---|---|---|
| `POST /api/auth/register` | anyone | `{email, password}` (8+ chars with upper, lower, digit, symbol) | 201 `{userId}` | 400 | US-1.1 |
| `POST /api/auth/login` | anyone | `{email, password}` | 200 `{token}` | 401 | US-1.1 |
| `PUT /api/admin/users/{email}/roles/{role}` | Admin | role: `Organizer` or `GateStaff` | 200 | 400, 404 | US-1.2 |
| `POST /api/events/{eventId}/staff` | Organizer | `{email}` | 204 | 400, 404 | US-1.3 |

## Venues (F2)
| Method and path | Who | Body | Success | Errors | Story |
|---|---|---|---|---|---|
| `POST /api/venues` | Organizer | `{name, address, capacity}` | 201 venue | 400 | US-2.1 |
| `POST /api/venues/{venueId}/seats` | Organizer | `[{section, row, number}]` | 200 seats with ids | 400 over capacity, 404, 409 duplicate or on sale | US-2.2 |
| `DELETE /api/venues/{venueId}/seats/{seatId}` | Organizer | - | 204 | 404, 409 | US-2.3 |

## Events (F3)
Event body: `{venueId, title, description, category, city, startsAt, endsAt}`.
States: `Draft → Published → OnSale ⇄ SoldOut → Completed`, or `Cancelled`.

| Method and path | Who | Body | Success | Errors | Story |
|---|---|---|---|---|---|
| `POST /api/events` | Organizer | event body | 201 event | 400, 404 | US-3.1 |
| `PUT /api/events/{eventId}` | Organizer | event body | 200 event | 400, 404, 409 sales open | US-3.5 |
| `POST /api/events/{eventId}/categories` | Organizer | `{name, price, earlyBirdPrice?, earlyBirdEndsAt?, seatIds}` | 201 category | 400, 404, 409 | US-3.2, 3.3 |
| `DELETE /api/events/{eventId}/categories/{categoryId}` | Organizer | - | 204 | 404, 409 | US-3.2 |
| `POST /api/events/{eventId}/publish` | Organizer | - | 200 event | 400 seats without category, 409 | US-3.4 |
| `POST /api/events/{eventId}/sales` | Organizer | `{opensAt}` | 200 event | 400, 409 | US-3.4 |

## Browsing (F4) - no sign-in
| Method and path | Query | Success | Story |
|---|---|---|---|
| `GET /api/events` | `city, category, from, to, page` (50 per page) | 200 list sorted by date | US-4.1 |
| `GET /api/events/{eventId}` | - | 200 `{details, categories:[{id, name, price, currentPrice, earlyBirdEndsAt}]}` | US-4.2 |
| `GET /api/events/{eventId}/seats` | - | 200 `[{id, section, row, number, categoryId, available}]` | US-4.3 |

## Reservation, payment, orders (F5-F8)
| Method and path | Body | Success | Errors | Story |
|---|---|---|---|---|
| `POST /api/events/{eventId}/reservations` | `{seatIds}` | 201 `{orderId, expiresAt, total}` | 400, 404, 409 (`seatIds` lists taken seats) | US-5.1 |
| `POST /api/orders/{orderId}/pay` | - | 200 confirmed, 202 pending | 402, 404, 409 | US-6.1, 6.2 |
| `GET /api/orders/mine` | - | 200 `[{id, eventId, status, total, expiresAt, secondsLeft}]` | - | US-5.2, 7.1 |
| `POST /api/orders/{orderId}/cancel` | - | 200; unpaid becomes `Expired`, confirmed becomes `Cancelled` (90% refund) | 404, 409 | US-5.3, 8.1 |
| `GET /api/orders/{orderId}/tickets` | - | 200 `[{id, code, seat, categoryName, price, valid, qr}]` | 404 | US-7.2 |
| `GET /api/tickets/{ticketId}/qr` | - | 200 PNG | 404 | US-7.2 |
| `GET /api/orders/{orderId}/pdf` | - | 200 PDF | 404 | US-7.3 |

All need a signed-in customer and only return your own data.

## Event cancellation (F9) - Organizer
| Method and path | Success | Story |
|---|---|---|
| `POST /api/events/{eventId}/cancel` | 200 `{eventId, buyersNotified}` | US-9.1 |
| `GET /api/events/{eventId}/cancellation` | 200 `{refunded, refundsPending, refundsFailed, cancelledOrders, emailsSent, emailsPending}` | US-9.2 |
| `POST /api/events/{eventId}/cancellation/retry` | 200 `{retried}` | US-9.2 |

## Waitlist (F10) - signed-in customer
| Method and path | Body | Success | Errors | Story |
|---|---|---|---|---|
| `POST /api/events/{eventId}/waitlist` | `{seatCount}` 1-6 | 201 | 400, 409 not sold out or already joined | US-10.1 |
| `DELETE /api/events/{eventId}/waitlist` | - | 204 | 404 | US-10.3 |

An offer (US-10.2) appears as a `Pending` order in `/api/orders/mine` with 15 minutes to pay.

## Notifications (F11)
No endpoint to call: confirmation (US-11.1), reminder (US-11.2) and cancellation or offer emails (US-11.3) are sent automatically.

## Dashboard and check-in (F12, F13)
| Method and path | Who | Body | Success | Story |
|---|---|---|---|---|
| `GET /api/events/{eventId}/dashboard` | Organizer | - | 200 `{byCategory, perDay}` | US-12.1, 12.2 |
| `POST /api/events/{eventId}/scan` | assigned GateStaff | `{code, gate}` | 200 `{admitted, result}` | US-13.1 |
| `GET /api/events/{eventId}/attendance` | Organizer | - | 200 `{admitted, expected}` | US-13.2 |

## Simulator records - Admin
`GET /api/sim/payments` and `GET /api/sim/messages` return the last 1000 records. `GET /health` is public.
