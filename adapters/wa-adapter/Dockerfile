FROM golang:1.25-bookworm AS build
WORKDIR /src

RUN apt-get update && apt-get install -y --no-install-recommends \
    gcc \
    libc6-dev \
    libsqlite3-dev \
    ca-certificates \
    && rm -rf /var/lib/apt/lists/*

COPY go.mod ./
COPY main.go ./

RUN go get go.mau.fi/whatsmeow@latest && go mod tidy && CGO_ENABLED=1 GOOS=linux go build -trimpath -o /out/wa-adapter .

FROM debian:bookworm-slim
WORKDIR /app

RUN apt-get update && apt-get install -y --no-install-recommends \
    ca-certificates \
    libsqlite3-0 \
    && rm -rf /var/lib/apt/lists/* \
    && mkdir -p /data/whatsapp

COPY --from=build /out/wa-adapter /app/wa-adapter

ENV ANNAHUB_INTERNAL_WS="ws://annahub:8080/internal/adapter"
ENV ANNAHUB_HTTP_BASE="http://annahub:8080"
ENV WA_SESSION_DB="/data/whatsapp/session.db"

ENTRYPOINT ["/app/wa-adapter"]
