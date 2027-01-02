# SharpCoreDeepseekProxy

[![CI](https://github.com/MPCoreDeveloper/SharpCoreDeepseekProxy/actions/workflows/ci.yml/badge.svg)](https://github.com/MPCoreDeveloper/SharpCoreDeepseekProxy/actions/workflows/ci.yml)
[![Docker image](https://github.com/MPCoreDeveloper/SharpCoreDeepseekProxy/actions/workflows/docker.yml/badge.svg)](https://github.com/MPCoreDeveloper/SharpCoreDeepseekProxy/actions/workflows/docker.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)

A local, C# 15 / .NET 11 proxy that fixes DeepSeek HTTP 400 errors caused by
clients omitting prior reasoning when tools are enabled.

DeepSeek's thinking mode requires the `reasoning_content` of earlier assistant
turns (OpenAI-compatible format) or the thinking blocks with their signatures
(Anthropic-compatible format) to be sent back in later requests that carry
tools. Many clients drop those fields from their conversation history. This
proxy captures the reasoning from DeepSeek responses, stores it per
conversation in an encrypted [SharpCoreDB](https://www.nuget.org/packages/SharpCoreDB)
database, and restores it into matching assistant messages before forwarding a
request upstream.

It supports the OpenAI-compatible chat completions format and DeepSeek's
Anthropic-compatible messages format. It does not convert between the two
protocols: keep the client on its existing protocol and change only the base
URL.

## Features

- Transparent forwarding to `https://api.deepseek.com` for both protocols.
- Restores OpenAI `reasoning_content` and Anthropic signed thinking blocks.
- Captures reasoning from regular JSON responses and from streamed SSE
  responses, including fragmented tool-call JSON.
- Conversation-scoped storage: reasoning from one conversation is never
  injected into another.
- Conversation-aware retention: evicts whole idle conversations instead of
  cutting turns out of an active conversation.
- Encrypted SharpCoreDB data store (AES-256-GCM at rest) with no native
  dependencies, suitable for the Alpine container image.
- `IHttpClientFactory`-managed HTTP client and a small `/stats` endpoint for
  cache visibility.
- Production endpoints: `/healthz`, `/readyz`, `/metrics`, and structured
  correlation/upstream logging.

## Quick start

### Docker image

The image is published to GitHub Container Registry (GHCR):

```powershell
docker pull ghcr.io/mpcoredeveloper/sharpcoredeepseekproxy:latest
```

Pull and run the published image:

```powershell
docker run -d `
  --name sharpcore-deepseek-proxy `
  --restart unless-stopped `
  -p 127.0.0.1:8787:8787 `
  -e DEEPSEEK_API_KEY="your-deepseek-api-key" `
  -v sharpcore-deepseek-proxy-data:/data `
  ghcr.io/mpcoredeveloper/sharpcoredeepseekproxy:latest
```

Replace `mpcoredeveloper` with your own GitHub owner when using a fork. The
image is published to the GitHub Container Registry by the included workflow.

### Docker Compose (build from source)

Docker Desktop with Docker Compose is required. In PowerShell:

```powershell
$env:DEEPSEEK_API_KEY = "your-deepseek-api-key"
docker compose up --build -d
```

Check that the proxy is running:

```powershell
Invoke-RestMethod http://localhost:8787/health
```

The response is `{"status":"ok"}`. `GET http://localhost:8787/stats` returns
conversation counts, cached bytes, cache hits and misses, and eviction
counters. The published port is bound to `127.0.0.1`, so it is not exposed to
other machines on the network.

### Run from source

Requires the .NET 11 SDK (C# 15):

```powershell
$env:DEEPSEEK_API_KEY = "your-deepseek-api-key"
$env:REASONING_DB_PATH = ".\data\reasoning.scdb"
dotnet run --project SharpCoreDeepseekProxy.csproj
```

When running outside the container, point `REASONING_DB_PATH` to a local folder
because the default `/data/reasoning.scdb` targets the container volume.

## Configure your client

Keep the provider and protocol unchanged. Change the base URL to one of:

| Client protocol | Base URL |
| --- | --- |
| OpenAI-compatible | `http://localhost:8787/v1` |
| Anthropic-compatible | `http://localhost:8787/anthropic` |

If a client requires an API key in its settings, enter any placeholder value.
The proxy replaces it with `DEEPSEEK_API_KEY` before sending the request
upstream (`Authorization: Bearer ...` for the OpenAI format, `x-api-key` for the
Anthropic format). Use a DeepSeek model supported by your account, such as
`deepseek-v4-pro` or `deepseek-flash`.

### Conversation identity

Clients can send `X-Conversation-Id` with a stable value for each conversation.
When the header is absent, the proxy derives a session from the first user
message plus the optional `metadata.user_id` or `user` field. If compaction or
trimming changes that identity, Anthropic thinking can still be recovered when
the prior tool-use ID uniquely identifies one cached turn; ambiguous matches
are left unchanged. A stable header remains the preferred way to keep all
conversation state in one session.

## Configuration

| Environment variable | Default | Purpose |
| --- | --- | --- |
| `DEEPSEEK_API_KEY` | required | Upstream API key; also the source for the default database key. |
| `REASONING_DB_PATH` | `/data/reasoning.scdb` | SharpCoreDB database file. |
| `REASONING_DB_PASSWORD` | derived from `DEEPSEEK_API_KEY` | Explicit encryption password for the database. |
| `REASONING_MAX_MIB` | `64` | Logical budget in MiB for cached reasoning JSON. |
| `REASONING_SESSION_TTL_HOURS` | `168` | Idle conversation retention in hours (default 7 days). |
| `DEEPSEEK_BASE_URL` | `https://api.deepseek.com` | Base URL for the DeepSeek Anthropic/OpenAI-compatible API. |
| `REASONING_CACHE_TTL` | `168h` | Alias for cache idle TTL; accepts hours or a .NET duration. |
| `REASONING_CACHE_MAX_ITEMS` | `10000` | Requested reasoning entry capacity; the SharpCoreDB byte budget remains authoritative. |
| `MODEL_MAP_JSON` | `{}` | JSON map of Copilot model names to DeepSeek model names. |
| `UPSTREAM_TIMEOUT_SECONDS` | `600` | Legacy alias for the upstream read timeout. |
| `UPSTREAM_CONNECT_TIMEOUT_SECONDS` | `15` | TCP connect timeout. |
| `UPSTREAM_READ_TIMEOUT_SECONDS` | `600` | Time allowed between upstream bytes. |
| `REQUEST_TIMEOUT_SECONDS` | `900` | Per-request wall-clock timeout. |
| `SSE_KEEPALIVE_INTERVAL_SECONDS` | `15` | Sends `: keepalive` while upstream data is idle. |
| `UPSTREAM_POOLED_CONNECTION_LIFETIME_SECONDS` | `600` | Minimum/normal pooled connection lifetime. |
| `UPSTREAM_IDLE_CONNECTION_TIMEOUT_SECONDS` | `600` | Minimum/normal idle connection timeout. |
| `PROXY_INTERNAL_RETRY_ENABLED` | `false` | Opt-in retry for safe GET/HEAD upstream requests only. |
| `UPSTREAM_CIRCUIT_BREAKER_FAILURE_THRESHOLD` | `5` | Truncation/5xx failures opening the upstream circuit. |
| `UPSTREAM_CIRCUIT_BREAKER_COOLDOWN_SECONDS` | `30` | Circuit cooldown after repeated upstream failures. |
| `MAX_TOKENS_CEILING` | `8192` | Maximum `max_tokens`/`max_completion_tokens` forwarded upstream. |
| `LOG_LEVEL` | `Information` | ASP.NET log level. |
| `METRICS_ENABLED` | `true` | Enables the `/metrics` Prometheus endpoint. |

### Database key

When `REASONING_DB_PASSWORD` is not set, the SharpCoreDB key is derived from the
DeepSeek API key:

```text
SHA-256("SharpCoreDeepseekProxy:reasoning-cache:v1\0" + DEEPSEEK_API_KEY)
```

So the API key is used, but not verbatim: a domain-separated hash keeps the
database key independent from the upstream credential while remaining
reproducible across restarts. Rotating `DEEPSEEK_API_KEY` changes the derived
key. If that happens, the old database cannot be decrypted, so it is moved aside
as `<name>.unreadable-<timestamp>` and a fresh cache is created. Set
`REASONING_DB_PASSWORD` explicitly if the cache must survive API-key rotation.
Remove old quarantined files manually when they are no longer needed.

The proxy's earlier `thinking-cache.json` format is not migrated; the database
starts empty and rebuilds as new responses arrive.

## Reasoning retention and data handling

The proxy sends API requests to `https://api.deepseek.com`. Hidden reasoning and
Anthropic thinking signatures are stored in the encrypted SharpCoreDB file.
Protect the Docker host, the data volume, and the encryption settings
accordingly.

Storage is organised by conversation session using two tables: a small
metadata table for retention decisions and one JSON blob per session containing
its reasoning entries and lookup indexes. A write touches one session row instead
of rewriting the whole cache.

Retention is conversation-aware:

- Every cached reasoning turn of an active conversation is preserved. Eviction
  removes a session as a whole, never individual entries, because DeepSeek
  requires all prior reasoning to be replayed when tools are present.
- When the logical budget is exceeded, the least-recently-used sessions are
  evicted until usage fits. The conversation of the current request is never
  partially evicted; if it alone exceeds the budget it is kept intact with a
  warning.
- Sessions idle longer than `REASONING_SESSION_TTL_HOURS` are removed.
- SharpCoreDB is compacted (VACUUM) after deletions so disk space is reclaimed.

Lookup within a session tries tool-call IDs, complete message fingerprints, and
hashes of individual text blocks. If an Anthropic session identity changed, the
proxy can recover a turn by a tool-use ID only when that ID maps to one cached
session; duplicate or ambiguous IDs are never used across sessions. When a
request with tools still has a cache miss, the proxy logs a warning and leaves
the message unchanged. It does not inject an empty Anthropic `thinking` block.

SharpCoreDB uses a single-process database file. Run one proxy instance per
database file; do not start multiple replicas against the same data volume.

## Development

```powershell
dotnet build SharpCoreDeepseekProxy.csproj
dotnet run --project tests/SharpCoreDeepseekProxy.Tests.csproj
```

The test project is a self-contained console test runner covering REST and SSE
reasoning capture, both protocols, session isolation, session eviction and TTL,
database reopen, wrong-password quarantine, and an end-to-end `ProxyService`
test through `IHttpClientFactory`.

Build the container locally with:

```powershell
docker build -t sharpcoredeepseekproxy:local .
```

## Publishing

The workflows in `.github/workflows` run the build and tests on every push and
pull request, and publish multi-platform (`linux/amd64`, `linux/arm64`) images
to `ghcr.io/<owner>/sharpcoredeepseekproxy` on pushes to `main` and version tags
(`v1.0.0`, `v1.1.0`, ...). If the repository secret `DOCKERHUB_TOKEN` is
configured with a Docker Hub access token that has read/write permission, those
runs also publish to `docker.io/possethsoftware/sharpcoredeepseekproxy`.
Without the secret, Docker Hub is skipped so the build does not attempt an
unauthenticated push. After the first publication, set the GHCR package
visibility to public in the repository's package settings so others can pull
the image.

## Security

This proxy is intended for local use behind a loopback-bound port. Do not expose
it to the internet. Only use it with a client that is permitted to send the
conversation content to DeepSeek. The cache contains hidden reasoning and
signatures; treat the data volume as sensitive. Never commit a real API key or
database password.

## License

Licensed under the [MIT License](LICENSE).
