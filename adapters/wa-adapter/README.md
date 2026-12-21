# AnnaHub WhatsApp Sidecar (`wa-adapter`)

Thin Go sidecar wrapping [`whatsmeow`](https://github.com/tulir/whatsmeow) that connects to `AnnaHub.Server` over `/internal/adapter`.

## Start

```bash
docker compose --profile whatsapp up -d --build wa-adapter
```

## Pair (QR Login)

1. Open the AnnaHub Web Dashboard (`/setup`).
2. Under **Configured Adapters**, find **WhatsApp** (`QrRequired`).
3. Click **QR** and scan the rendered QR image in WhatsApp (**Linked Devices → Link a Device**).
4. Once connected, the status switches automatically to **Connected**, and contacts, groups, and recent history sync into PostgreSQL.

## Environment Variables

| Variable | Default | Description |
|---|---|---|
| `ANNAHUB_INTERNAL_WS` | `ws://annahub:8080/internal/adapter` | AnnaHub internal sidecar WebSocket URL |
| `ANNAHUB_HTTP_BASE` | `http://annahub:8080` | AnnaHub HTTP base URL for `/media/upload` |
| `ANNAHUB_ADAPTER_TOKEN` | _(empty)_ | Required shared secret sent as `X-Adapter-Token`; must match the Hub's `ANNAHUB_ADAPTER_TOKEN`. Hub rejects `/media/upload` with `503` when unset or `401` when mismatched. |
| `WA_SESSION_DB` | `/data/whatsapp/session.db` | Persistent SQLite session path |

## Avatars

Directory sync emits contacts and groups immediately (with any cached avatar URL) and then refreshes missing avatars in the background. Avatars are looked up with `GetProfilePictureInfo` using the contact or group JID, downloaded with a bounded HTTP GET, and uploaded to the Hub's `/media/upload` endpoint. The signed `/media/...` URL returned by the Hub is kept intact in memory for 6 hours; failures are backed off for 10 minutes. Live and historical messages fill `sender_avatar_url` from this cache and warm it on a miss, so the first message from a cold contact can be emitted without an avatar.

## Historical media

History messages older than 24 hours are not downloaded during sync. Their raw WhatsApp message protobuf is kept in a bounded in-memory LRU (32 MiB / 4096 entries), and their image, video, audio, document and sticker segments carry `file_id` = `whatsapp-history:<chat-jid>:<message-id>` with an empty `url`.

When the Hub calls `media.resolve` with that `resource_id`, the adapter downloads the media through `client.Download`, uploads it with `/media/upload`, and returns `{ "url": "/media/<id>?token=<hmac>" }`. The cache is metadata only and is lost on restart; an evicted or post-restart resource returns `ok=false` until history sync repopulates it.

## On-demand history

`messages.history` sends an ON_DEMAND sync request using the supplied anchor (or the oldest known message for the chat). A request completes when enough messages arrive, WhatsApp signals completion, or a 1 second quiet period elapses; 12 seconds is the hard timeout and at most 50 messages are requested. Incoming history is still emitted as `message.synced` so the Hub stores it silently.

The response keeps `items`, `has_more` and `next_cursor`, and adds `complete`, `retryable`, and optional `error`. A partial page returns `ok=true` with `complete=false, retryable=true`. An empty timeout returns `ok=false` with the same flags and a safe error message. Both carry the page under `data`.
