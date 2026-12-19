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
| `ANNAHUB_ADAPTER_TOKEN` | _(empty)_ | Optional shared secret matching `X-Adapter-Token` |
| `WA_SESSION_DB` | `/data/whatsapp/session.db` | Persistent SQLite session path |
