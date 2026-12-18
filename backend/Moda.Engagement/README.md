# MODA Customer Engagement

Customer Engagement owns the customer-to-product favorites relationship in its own PostgreSQL database. It stores opaque Identity subject IDs and Catalog product IDs. It has no cross-service foreign keys. Rewards remain a future capability. Reviews are tied to verified paid order items and are published after moderation.

## Contracts

The API gateway validates a Customer session and derives the subject ID from the verified Identity principal. Customers cannot choose another subject. The gateway checks that a product is published before saving it, and resolves current localized product names for list responses. Archived products are omitted from the list. Removing an archived product remains possible through the API.

| Gateway route | Response |
| --- | --- |
| `GET /api/v1/me/favorites?lang=en&cursor=` | `{ items: [{ productId, slug, name }], nextCursor }` |
| `GET /api/v1/me/favorites/{productId}` | `{ saved }` |
| `PUT /api/v1/me/favorites/{productId}` | `204` for a saved or already-saved published product, `404` for an unavailable product |
| `DELETE /api/v1/me/favorites/{productId}` | `204` including when already removed |

Mutations require `X-Moda-Request: 1`. List pages contain at most 100 product IDs ordered by ID. Use `nextCursor` to continue, even when a page contains no published products. Responses are private and marked no-store.

The internal routes use `/internal/v1/customers/{customerId}/favorites` and its `/{productId}` child. They require `X-Service-Key` and the mutation marker for writes. Only the gateway supplies the verified customer identity in normal operation.

## Configuration

Compose supplies `ENGAGEMENT_PASSWORD` and `ENGAGEMENT_KEY` for Development. Outside Development, configure distinct non-local secrets of at least 32 UTF-8 bytes. Apply migrations with `--migrate` before starting the service in Staging or Production. The service exposes `/health` for liveness and `/ready` for database readiness.

Issue [#93](https://github.com/Yasin4261/MODA/issues/93) covers customer isolation, idempotency, publication checks and responsive bilingual storefront verification. The Compose CI journey also seeds a synthetic record for the isolated backup/restore rehearsal.

## Verified reviews

Checkout verifies the authenticated customer's ownership of a confirmed paid order item. The gateway resolves its variant to a published Catalog product. Engagement stores one review per order item and accepts ratings from 1 to 5 with a trimmed comment of at most 1000 characters. An identical create is replayable. Customer edits require the current version and return the review to pending. Deletion removes the review.

The global `engagement.reviews.moderate` Admin grant controls the pending queue and decisions. Approve and reject use optimistic concurrency and write an append-only moderation event in the same transaction. Public responses include approved comments, ratings and summary statistics, with no customer or order identifiers. Public and pending pages contain at most 20 entries and use ID cursors.

The synthetic Compose fulfillment journey covers unpaid and cross-customer denial, replay, invalid ratings, grant enforcement, moderation, edit invalidation, audit persistence and responsive controls.
