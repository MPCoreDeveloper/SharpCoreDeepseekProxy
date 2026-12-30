# Using the SharpCore DeepSeek Proxy

This guide shows you how to start the proxy and connect an AI client. You need Docker Desktop, a DeepSeek API key, and an AI client that lets you set a custom API URL.

## What the proxy does

The proxy sends requests from your AI client to DeepSeek. In conversations that use tools, it saves some reasoning data. A later request may need this data. The proxy tries to add it back if the client does not send it.

The proxy is not a chat app. It does not create a DeepSeek account or API key. You need your own valid DeepSeek API key. Your requests go over the internet to `https://api.deepseek.com`.

The proxy supports two API protocols:

- OpenAI-compatible: `http://localhost:8787/v1`
- Anthropic-compatible: `http://localhost:8787/anthropic`

Use the URL that matches your AI client's protocol. The proxy does not convert one protocol to the other.

## 1. Start the proxy with Docker Compose

Open PowerShell in the repository folder. The folder must contain `compose.yaml`. First, set your DeepSeek API key. Replace the example text with your own key:

```powershell
$env:DEEPSEEK_API_KEY = "paste-your-deepseek-key-here"
```

This environment variable lasts only in this PowerShell window. Do not paste your real key into a shared document or message.

To use the published Docker image, run:

```powershell
docker compose pull
docker compose up -d --no-build
```

Or build the image from the source code:

```powershell
docker compose up --build -d
```

Choose one method. The proxy listens on port `8787` on your computer.

## 2. Check that the proxy works

Run this in PowerShell:

```powershell
Invoke-RestMethod http://localhost:8787/health
```

You should see a response with `status` set to `ok`. This checks that the proxy is running. It does not check whether your API key is valid.

## 3. Set up your AI client

Open your AI client's settings. Set the API URL that matches its protocol:

- Use `http://localhost:8787/v1` for an OpenAI-compatible client.
- Use `http://localhost:8787/anthropic` for an Anthropic-compatible client.

Change only the API URL. Keep your client's protocol the same. The proxy does not translate OpenAI requests into Anthropic requests, or the other way around.

If your client requires an API key, enter temporary text such as `local-proxy`. This is not your real DeepSeek key. Before sending the request to DeepSeek, the proxy replaces the client's key with the value from `DEEPSEEK_API_KEY`.

Also enter a model name that your DeepSeek account can use. The proxy does not choose the model for you.

## 4. Stop the proxy and keep its data

Stop the Compose version with:

```powershell
docker compose down
```

The proxy saves reasoning data in the Docker volume named `reasoning-cache`. This volume stays on your computer after `docker compose down`. Use `docker compose down -v` only if you also want to delete the saved data.

The database is encrypted. If you do not set a database password, the proxy uses a value based on your DeepSeek API key. If you change that key, the proxy may not be able to read the old database. Set `REASONING_DB_PASSWORD` if you need the database to stay readable after an API key change.

## Troubleshooting

- **The proxy will not start:** Check that `DEEPSEEK_API_KEY` is set in the same PowerShell window. Then view the logs with `docker compose logs --tail 50`.
- **The health check does not work:** Check whether the container is running with `docker compose ps`. Also check whether another program is using port `8787`.
- **DeepSeek reports a key error:** Check that your real key is valid and that your account can use the selected model. The health check does not test the key.
- **You still get an HTTP 400 error about thinking or a signature:** First check that your client uses the right protocol and API URL, and that it keeps using the same conversation. The proxy tries to restore reasoning data, but it cannot fix every error. The cause of a single 400 error is not always clear.

## Privacy and security

The proxy sends your API requests to DeepSeek. It saves some reasoning data and Anthropic signatures in an encrypted database on your computer. Treat the Docker volume as sensitive data.

The Compose setup binds port `8787` to `localhost` only. Other computers on your network should not be able to reach the proxy. The proxy does not require local client sign-in. A program on your computer that connects to this port can send requests using your DeepSeek key. Do not use the proxy with software you do not trust, and do not expose the port to the internet.
