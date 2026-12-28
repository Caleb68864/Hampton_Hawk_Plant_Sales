---
title: Sale-Day Audit Guide
audience: sale-day supervisor / admin / post-sale auditor
last_reviewed: 2026-05-07
related_plans:
  - docs/plans/2026-05-05-04-mobile-pickup-scan-workflow-design.md
  - docs/plans/2026-05-05-06-mobile-sale-day-readiness-and-hardening-design.md
---

# Sale-Day Audit Guide

Where to look for what happened during the sale -- which orders were
fulfilled, when, by whom, via what channel, and what (if anything) failed.
This document is for the supervisor on sale day and the admin doing
post-sale reconciliation.

## What gets recorded

Two backend tables carry the audit truth:

| Table | What it captures |
|-------|------------------|
| `FulfillmentEvent` | One row per scan / fulfill / undo on an order line: order, plant, barcode, result enum, quantity, message, timestamp. |
| `AdminAction` | One row per admin-PIN action: action type, entity, reason (operator-supplied), timestamp. |

### FulfillmentEvent fields (today)

```
Id              Guid
OrderId         Guid
PlantCatalogId  Guid?
Barcode         string
Result          enum (Accepted, Rejected, AlreadyFulfilled, ...)
Quantity        int
Message         string?
CreatedAt       DateTimeOffset
DeletedAt       DateTimeOffset?
UserId          Guid?  -- signed-in station or individual account
Source          enum?  -- server write path, not camera/wedge/typed
```

### AdminAction fields

```
Id          Guid
UserId      Guid?  -- signed-in account
ActionType  string  -- "ForceComplete", "Reset", etc.
EntityType  string  -- "Order", "Inventory", ...
EntityId    Guid
Reason      string  -- supplied via X-Admin-Reason header
Message     string?
CreatedAt   DateTimeOffset
```

## Known gaps -- read this first

`FulfillmentEvent` records nullable `UserId` and `Source`; the order's Scan
history panel shows the account username and server write path. Register scans,
inventory adjustments, admin actions and import batches also record the signed-in
account on new rows. Historical rows can have no account attribution.

**Proposed policy (recovered from an unverified 2026-11-22 draft; the owner has not confirmed it):** fixed stations use shared station accounts; mobile
phones and ad hoc scanners use individual volunteer accounts. A phone dedicated
to a fixed station uses that station's account. A station username identifies
the station, not necessarily the person operating it. Use the shift assignment
sheet when personal attribution is needed for those shared stations.

Remaining gaps: no separate device identifier, and no persisted distinction
between camera, keyboard-wedge and typed input. `Source` identifies the server
write path (PickupScan, SessionScan, ManualFulfill or Undo), not the scanner hardware.
Admin overrides also carry their operator-supplied reason.

## How to answer common audit questions

### "Was this order fulfilled? When?"

1. Open the admin web app on the laptop.
2. Navigate to the order detail.
3. Read the Scan history panel on the order detail. The underlying API is
   `GET /api/orders/{id}/events`.
4. Look at the most recent `Accepted` event for each line. The order
   is **fully fulfilled** when every line has a matching accepted event
   summing to its `qtyOrdered`.

### "Did anything get rejected?"

1. Same surface as above.
2. Filter events by `Result != Accepted`.
3. Each non-accepted event has a `Message` field explaining why
   (`AlreadyFulfilled`, `WrongOrder`, etc.).

### "Did an admin force-complete this?"

1. Open `AdminAction` log (`<surface TBD>` -- ops to confirm whether the
   admin web app exposes this list directly or whether the auditor
   queries the API at `GET /api/admin-actions`).
2. Filter `EntityType=Order, EntityId=<order id>`.
3. The `Reason` field is the operator's free-text explanation.

### "Who scanned this?"

1. Open the order's Scan history and read the **Account** column and timestamp.
2. For an individual account, consult the supervisor's account-to-volunteer list.
3. For a shared station account, match the station and time against the shift
   assignment sheet to identify its operator.
4. If an older event has no account recorded, use the manual log and shift sheet;
   do not assume an account was captured retroactively.

### "Was it a camera scan or a manual entry?"

**Today:** also not directly answerable from `FulfillmentEvent`. The
mobile UI records the source on `console.debug` for the volunteer's own
session (see below) but that telemetry is local to the device and is
gone when the tab closes.

The post-sale procedure: assume any fulfillment that happened during
the paper-backup window was manual or paper-recon (see
`print-and-paper-backup.md`); everything else was either camera or
manual via the mobile shell. The breakdown is `<surface TBD>` until
input-method recording is added.

## Browser console telemetry (operator-only)

The mobile shell emits `console.debug` lines on every scan / lookup.
The lines are **not** stored anywhere -- they only exist as long as
the developer console is open.

Useful to capture:

- `mobile-pickup-scan` -- emitted from `MobilePickupScanPage.tsx` and
  `MobilePickupLookupPage.tsx`. Carries source, code (truncated),
  scannedAtUtc.
- `mobile-lookup-scan` -- emitted from `MobileOrderLookupPage.tsx`.
  Same shape.

If a supervisor is debugging a specific phone live during the sale
(e.g., a station reports phantom rejections), they can:

1. On the laptop, plug the phone in via USB.
2. Open Safari (Mac) or Chrome (any) developer tools and select the
   phone's tab.
3. Watch the **Console** tab while the volunteer reproduces the issue.
4. Filter on `mobile-pickup-scan` or `mobile-lookup-scan`.

Important: these logs **do not include order numbers in plaintext**
(see `hardening-checklist.md` -> "no PII in console"). They include
scan source and timestamp; that is the supported telemetry surface.

## Post-sale checklist

- [ ] Export the `FulfillmentEvent` rows for the sale-day window.
- [ ] Export the `AdminAction` rows for the sale-day window.
- [ ] Reconcile against the manual fulfillment log (if paper backup
      was used).
- [ ] Confirm every Order with status `Open` or `Partial` is intentional
      (e.g., customer never showed up) -- not a missed fulfillment.
- [ ] Archive the paper logs alongside the digital export.

## Related

- `accounts-and-roles.md` -- which station = which account.
- `print-and-paper-backup.md` -- what the paper log looks like.
- `hardening-checklist.md` -- the audit-attribution backlog item.
- `fallback-playbook.md` -- when audit gaps will be most painful.
