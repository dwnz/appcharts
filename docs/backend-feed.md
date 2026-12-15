# The app backend feed

AppCharts can read the store notifications your app's backend already receives (Apple's App Store Server
Notifications, Google Play's real-time developer notifications) from one endpoint you add to your backend. With it:

- **New sales count within minutes**, as *pending*, instead of a day or more later when Apple's and Google's own data
  catches up. The store's data confirms each one, or it's dropped after 7 days.
- **Apple purchases are fetched straight away** from the App Store Server API (with an In-App Purchase key).
- **Google subscriptions are linked to your users**, so someone who resubscribes is one customer, not churn and new.
- **Google free trials are counted**: Google's reports only list charges.
- **Cancellations show up before they happen**: someone who turns off renewal is listed as set to cancel, with the
  MRR that will go, for Apple and Google as well as Stripe.

The feed is optional. Without it, AppCharts works from the stores' own data alone.

This page is written so that you, or an AI coding agent working in your backend's repository, can build the endpoint
from it alone. If you're an agent: read the whole page, then build what **Build it** describes, in the backend's
own language and framework, following that repository's conventions.

## What your backend needs already

- It receives **Apple App Store Server Notifications V2** at a URL configured in App Store Connect, and/or
- it receives **Google Play real-time developer notifications** through Cloud Pub/Sub, and looks up each purchase
  with the Google Play Developer API (`purchases.subscriptionsv2.get`).

If it handles subscriptions today, it almost certainly does both. You'll keep a copy of each notification as it
arrives (many backends already log them), and serve that log back to AppCharts in order.

## The contract

```
GET <your feed URL>?limit=<n>&after=<id>
Authorization: Bearer <key>
```

- `limit`: the most events to return. AppCharts asks for 500, and for 1 when it tests the connection.
- `after`: return events **after** this event id, oldest first. Left out on the very first request: start from the
  oldest event you have.
- The key is a long random secret you generate and give to AppCharts when adding the connection. Reject a missing or
  wrong key with **401**. Compare it in constant time.

Response, `200` with `Content-Type: application/json`:

```json
{
  "events": [
    {
      "id": "1042",
      "store": "apple",
      "created": "2026-06-29T10:00:00Z",
      "body": "{\"notificationType\":\"DID_RENEW\",\"subtype\":null,\"data\":{\"environment\":\"Production\",\"bundleId\":\"com.example.app\",\"signedTransactionInfo\":\"eyJhbGciOi...\"}}",
      "purchase": null,
      "userId": "42"
    },
    {
      "id": "1043",
      "store": "google",
      "created": "2026-06-29T10:01:12Z",
      "body": "{\"version\":\"1.0\",\"packageName\":\"com.example.app\",\"eventTimeMillis\":\"1782727272000\",\"subscriptionNotification\":{\"version\":\"1.0\",\"notificationType\":2,\"purchaseToken\":\"kpmhj...\"}}",
      "purchase": { "kind": "androidpublisher#subscriptionPurchaseV2", "latestOrderId": "GPA.3312-...", "lineItems": [ ... ], "...": "..." },
      "userId": "77"
    }
  ],
  "hasMore": true
}
```

| Field | What it is |
|---|---|
| `id` | Your id for the event: unique, and increasing in the order you return events. A string or a number. AppCharts saves the last one it read and asks for `after=` it next time. |
| `store` | `apple` or `google` |
| `created` | When your backend received the notification, UTC, ISO 8601. A time without an offset is read as UTC. |
| `body` | The notification as a **JSON string** (an object works too). Apple: the **decoded payload** of the `signedPayload` JWS (the object with `notificationType`, `subtype` and `data`), with `data.signedTransactionInfo` left as the JWS string Apple sent. Google: the **decoded** Pub/Sub message `data` (the `DeveloperNotification` object with `subscriptionNotification` or `voidedPurchaseNotification`). |
| `purchase` | Google only: the `SubscriptionPurchaseV2` your backend got from `purchases.subscriptionsv2.get` for this notification's token, as an object (or a JSON string). `null` for Apple, or if the lookup failed. |
| `userId` | Optional: your user the purchase belongs to, as a string or number. Send it whenever you know it. |
| `hasMore` | `true` when there are more events after the last one returned |

AppCharts ignores fields it doesn't know, notifications that aren't about a subscription (TEST notifications,
one-time products), and events for other stores.

### Rules that matter

1. **Return events oldest first, with ids that only go up.** AppCharts reads on from the last id it saw and never
   goes back. An event that appears later *with a smaller id* is never read.
2. **Hold back the newest couple of minutes.** If notifications are written concurrently, a row with a smaller id can
   commit after one with a larger id. Only return events older than about 2 minutes, so the order is settled.
3. **Keep the history.** The first read takes everything you have, and AppCharts can be told to read it all again
   (a backfill). Keep events for at least as long as you want AppCharts to know about them; a year or more is good.
4. **Store the notification as received, and the purchase as it was then.** For Google, save the purchase you looked
   up *at the time*, next to the notification. Looking it up later gives today's state, not that moment's.
5. **Verify notifications before storing them**, as your backend should already: Apple's JWS signature chain (use
   Apple's App Store Server Library or your platform's equivalent, not hand-written crypto), and Google's Pub/Sub push
   authentication. AppCharts trusts what the feed returns.
6. **Include every notification type**, not only purchases and renewals. Renewal-setting changes (Apple's
   `DID_CHANGE_RENEWAL_STATUS`, Google's `SUBSCRIPTION_CANCELED` and `SUBSCRIPTION_RESTARTED`) are how AppCharts
   knows who's set to cancel; it ignores types it doesn't use.
7. **Page with `limit`**: never return more than asked. Return `hasMore: false` with an empty list when there's
   nothing after `after`.

## Build it

1. **A table for the notifications**, if your backend doesn't keep one. For example (Postgres):

   ```sql
   CREATE TABLE store_notifications (
       id        bigserial PRIMARY KEY,
       store     text        NOT NULL,           -- 'apple' or 'google'
       received  timestamptz NOT NULL DEFAULT now(),
       body      text        NOT NULL,           -- the decoded notification JSON
       purchase  jsonb,                          -- Google: the SubscriptionPurchaseV2 looked up at the time
       user_id   text                            -- your user, when known
   );
   CREATE INDEX ON store_notifications (received);
   ```

2. **Write a row in each webhook handler**, after verifying the notification and before (or regardless of) your own
   processing, so a failure in your logic doesn't lose the event:
   - Apple handler: decode the verified `signedPayload` and store its payload JSON as `body`. Set `user_id` from your
     own records, by `originalTransactionId` (or `appAccountToken`, if your app sets one).
   - Google handler: decode the Pub/Sub message's base64 `data` and store it as `body`. Store the
     `SubscriptionPurchaseV2` you look up for its `purchaseToken` as `purchase`. Set `user_id` from your records, by
     purchase token (or `obfuscatedExternalAccountId`, if your app sets one).

3. **The endpoint**, `GET /appcharts/events` or similar:

   ```sql
   SELECT id, store, received, body, purchase, user_id
   FROM store_notifications
   WHERE id > :after                                  -- 0 when after is missing
     AND received < now() - interval '2 minutes'
   ORDER BY id
   LIMIT :limit + 1                                   -- one extra row tells you hasMore
   ```

   Return the first `limit` rows, and `hasMore` = whether the extra row came back. Cap `limit` (at 1000, say). Check
   the bearer key first.

4. **The key**: generate 32 or more random bytes, base64url-encoded. Keep it in your backend's secret store, not in
   source control. Give it to AppCharts once.

5. **Backfill, optional**: if your backend kept notifications before this table existed, copy them in, oldest first,
   so ids follow their order. Where you only have each purchase's *current* state, still include it: AppCharts uses
   it for user links. Its trial and pending-payment logic only looks at recent events.

6. **Check it**:

   ```sh
   curl -s -H "Authorization: Bearer $KEY" "https://api.example.com/appcharts/events?limit=2" | jq
   curl -s -o /dev/null -w "%{http_code}\n" "https://api.example.com/appcharts/events?limit=1"   # 401
   ```

   Then take the last id and ask for `after=<that id>`: the next events follow on, with no repeats.

## Connect it in AppCharts

**Connections → Add app backend**: the feed's full `https://` address and the key. AppCharts tests it, reads all of
it once, then polls every 5 minutes (`Sync:FeedMinutes`). The sync log shows how many Apple and Google notifications
each read found. Removing the connection deletes the stored events.

## The user links CSV

Separately from the feed, **Upload user links** on the Apple connection takes a CSV of your app's subscriptions:

```
store,token,user_id,status,expires,trialends
apple,2000001234567890,42,active,2027-01-14T03:00:00Z,
google,kpmhjgaocdo...,77,grace_period,2026-12-20T01:00:00Z,
stripe,sub_1Abc...,9,canceled,2026-11-02T00:00:00Z,
```

- `store`: `apple`, `google` or `stripe`. `token`: Apple's original transaction id, Google's purchase token, or the
  Stripe subscription id. `user_id`: your user.
- `status`, `expires` and `trialends` are optional, for **Checks → Compare with your app**. A status of `active`,
  `trialing` or `grace_period` counts as current.
- It tells AppCharts which Apple purchases to fetch the full history of, and links purchases the feed hasn't seen.
  Where the CSV and the feed's `userId` disagree, the CSV wins.
