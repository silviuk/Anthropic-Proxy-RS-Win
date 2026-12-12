# Anthropic-Proxy-RS-Win

<img src="assets/icon.svg" width="96" height="96" alt="Anthropic-Proxy-RS-Win icon">

**Original proxy by [Ivan Zakutnii (m0n0x41d)](https://github.com/m0n0x41d), author of [anthropic-proxy-rs](https://github.com/m0n0x41d/anthropic-proxy-rs).** This fork adds a native Windows UI, system tray, profiles and packaging, maintained by Silviu Vlasceanu. The original MIT copyright and license are preserved.

High-performance Rust proxy that translates Anthropic API requests to OpenAI-compatible format. Use Claude Code, Claude Desktop, or any Anthropic API client with OpenRouter, native OpenAI, or any OpenAI-compatible endpoint.

## Features

- **Fast & Lightweight**: Written in Rust with async I/O (~3MB binary)
- **Full Streaming**: Server-Sent Events (SSE) with real-time responses
- **Tool Calling**: Complete support for function/tool calling
- **Universal**: Works with any OpenAI-compatible API (OpenRouter, OpenAI, Azure, local LLMs)
- **Extended Thinking**: Supports Claude's reasoning mode
- **Drop-in Replacement**: Compatible with official Anthropic SDKs

## Windows

The [Windows package](https://github.com/silviuk/Anthropic-Proxy-RS-Win/releases/latest) includes a native settings app with system light/dark appearance, saved setting profiles, proxy Start/Stop, optional autostart at sign-in, and a live request/response log viewer. Use the Setup EXE to install it, or extract the portable ZIP and open `Anthropic-Proxy-RS-Win.exe`. See [WINDOWS.md](WINDOWS.md) for setup and build instructions.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="assets/screenshots/windows-settings-dark.png">
  <img src="assets/screenshots/windows-settings-light.png" alt="Anthropic-Proxy-RS-Win 1.5.4 with saved setting profiles, Apply, Stop and Status buttons, and green running status below the buttons." width="816">
</picture>

The screenshots show version 1.5.4 running on Windows with a local test endpoint and a masked test key. **Apply** saves the form and updates a running proxy. **Start/Stop** uses the last applied settings, and **Status** refreshes the process status.

### Configure Claude Code and Claude Desktop

The proxy must be running on the same PC. Configure it with your OpenAI-compatible provider's endpoint and key.

#### Claude Code

In PowerShell, use the local proxy for this terminal session:

```powershell
$env:ANTHROPIC_BASE_URL = 'http://localhost:3000'
$env:ANTHROPIC_API_KEY = 'sk-dummy-key'
$env:ANTHROPIC_MODEL = 'claude-sonnet-4-6'
claude
```

Use the proxy's saved provider key and model mapping as described below. This example uses a loopback listener without a proxy client token. See [Claude Code's gateway guide](https://code.claude.com/docs/en/llm-gateway) for client-side configuration.

#### Claude Desktop with third-party inference

1. In **Anthropic-Proxy-RS-Win**, enter your OpenAI-compatible provider's URL and actual **API key**. Leave **Use each client's API key** unchecked. Keep the listener on `127.0.0.1` and port `3000` for this same-PC setup.
2. Under **Model mapping**, add `claude-sonnet-4-6=YOUR_UPSTREAM_MODEL_ID` using the exact model ID from your provider. Leave **Completion model** and **Reasoning model** blank to use this mapping. Choose **Apply**, then **Start**.
3. In Claude Desktop, open the top-left app menu on the sign-in screen. Choose **Help → Troubleshooting → Enable Developer Mode**, then **Developer → Configure Third-Party Inference…**. [Anthropic's in-app configuration guide](https://claude.com/docs/third-party/claude-desktop/in-app-configuration#open-the-configuration-window)

| Claude Desktop setting | Value |
| --- | --- |
| Inference provider | **Gateway** |
| Credential kind | **Static API key** |
| Gateway base URL | `http://localhost:3000` |
| Gateway API key | `sk-dummy-key` |
| Gateway auth scheme | **Bearer** (default) |
| Model ID | `claude-sonnet-4-6` |
| Display name | The name of your actual upstream model, as you want it shown in the picker |
| Tier alias | `sonnet` |
| Offer 1M-context variant | Enable only if you've verified that the provider and proxy can handle 1M-token requests for this model |
| Only show the 1M option | Enable only if the 1M variant is offered and you want to hide the standard entry |

Use the base URL as shown. Claude Desktop appends `/v1/messages`. The proxy uses its saved provider key when it forwards the request, so the example uses a placeholder in Claude Desktop. If you configured a **Proxy client token**, add it as an `X-Proxy-Token` header under **Custom request headers**. [Anthropic's gateway guide](https://claude.com/docs/third-party/claude-desktop/gateway#configure-the-app)

You can use another Claude model ID that your version of Claude Desktop recognizes. Use the same ID on the left side of the proxy mapping and choose its tier alias. Claude Desktop can also infer the context window from the ID, so pick one whose expected limits fit your setup. [Anthropic's model configuration guide](https://claude.com/docs/third-party/claude-desktop/models)

Choose **Test connection**, then **Apply Changes** and **Relaunch now**. Select the model by its display name and send a short message to check the setup.

## Quick Start

For Windows, download the installation package or portable ZIP from [GitHub Releases](https://github.com/silviuk/Anthropic-Proxy-RS-Win/releases/latest). The instructions below are for building from source. [Task](https://taskfile.dev) can run the build commands; install it with `brew install go-task` on macOS or follow the [installation guide](https://taskfile.dev/installation/).


```bash
# Install Rust (if needed)
curl --proto '=https' --tlsv1.2 -sSf https://sh.rustup.rs | sh
```

### Build and install to PATH with task

```bash
task local-install
```

### Install with curl

```bash
curl -fsSLo install.sh https://raw.githubusercontent.com/silviuk/Anthropic-Proxy-RS-Win/main/install.sh
bash install.sh --cargo
```

Source installation requires Rust and Cargo. If a Linux or macOS binary is available for a CLI release tag, pass it with `--tag vX.Y.Z` to install the archive after SHA-256 verification.

# Run from anywhere
```bash
UPSTREAM_BASE_URL=https://openrouter.ai/api \
UPSTREAM_API_KEY=sk-or-... \
anthropic-proxy
```

# Or build and run manually
```bash
cargo build --release
UPSTREAM_BASE_URL=https://api.openai.com \
UPSTREAM_API_KEY=sk-... \
./target/release/anthropic-proxy
```

## Configuration

### Command Line Options

```bash
anthropic-proxy --help
```

**Commands:**
| Command | Description |
|---------|-------------|
| `stop` | Stop running daemon |
| `status` | Check daemon status |

**Options:**
| Option | Short | Description |
|--------|-------|-------------|
| `--config <FILE>` | `-c` | Path to custom .env file |
| `--no-env-file` | | Use environment variables without discovering `.env` files |
| `--log-file <FILE>` | | Write plain text logs with rotation at approximately 10 MiB and one backup |
| `--debug` | `-d` | Enable debug logging |
| `--verbose` | `-v` | Enable verbose logging (logs full request/response bodies) |
| `--port <PORT>` | `-p` | Port to listen on (overrides PORT env var) |
| `--bind <ADDR>` | | Address to bind the listener to (overrides `ANTHROPIC_PROXY_BIND`, default `127.0.0.1`) |
| `--allow-lan` | | Allow a non-loopback listener when a client token is configured |
| `--system-prompt-ignore <TEXT>` | | Remove one or more system prompt terms before forwarding upstream (repeat or separate with `;`) |
| `--daemon` | | Run as background daemon |
| `--pid-file <FILE>` | | PID file path (default: `/tmp/anthropic-proxy.pid`) |
| `--help` | `-h` | Print help information |
| `--version` | `-V` | Print version |

### Environment Variables

Configuration can be set via environment variables or `.env` file:

| Variable | Required | Default | Description |
|----------|----------|---------|-------------|
| `UPSTREAM_BASE_URL` | **Yes** | - | OpenAI-compatible endpoint URL |
| `UPSTREAM_API_KEY` | No* | - | API key for upstream service |
| `UPSTREAM_API_KEY_PASSTHROUGH` | No | `false` | Extract the upstream API key from incoming `x-api-key` or `Authorization: Bearer` headers per request (`true`/`false`) |
| `PORT` | No | `3000` | Server port |
| `ANTHROPIC_PROXY_BIND` | No | `127.0.0.1` | Listener bind address. |
| `ANTHROPIC_PROXY_ALLOW_LAN` | No | `false` | Allow a non-loopback listener when a client token is configured. |
| `ANTHROPIC_PROXY_CLIENT_TOKEN` | For LAN | - | Use a random token of at least 24 characters. Clients send it in `X-Proxy-Token` for messages, models and metrics. |
| `UPSTREAM_SHARE_KEY_WITH_FALLBACKS` | No | `false` | Give configured fallback origins the same upstream API key. |
| `UPSTREAM_RETRY_POSTS` | No | `false` | Retry failed POSTs when the first server might already have processed the request. This can duplicate work or charges. |
| `ANTHROPIC_PROXY_SYSTEM_PROMPT_IGNORE_TERMS` | No | - | System prompt terms to remove before forwarding upstream (`;` or newline separated) |
| `ANTHROPIC_PROXY_MODEL_MAP` | No | - | Exact model remapping before the upstream call (`source=target;other=target`) |
| `REASONING_MODEL` | No | (uses request model) | Model to use when extended thinking is enabled** |
| `COMPLETION_MODEL` | No | (uses request model) | Model to use for standard requests (no thinking)** |
| `DEBUG` | No | `false` | Enable debug logging (`1` or `true`) |
| `VERBOSE` | No | `false` | Enable verbose logging (`1` or `true`) |

\* Required if your upstream endpoint needs authentication  
\*\* The proxy automatically detects when a request has extended thinking enabled (via the `thinking` parameter in the request) and routes it to `REASONING_MODEL`. Standard requests without thinking use `COMPLETION_MODEL`. This allows you to use more powerful models for reasoning tasks and faster/cheaper models for simple completions. If not set, the model from the client request is used.

Use a trusted private network or a TLS reverse proxy for remote clients. The proxy listener uses HTTP. Docker deployments that publish a port also need a non-loopback container bind, explicit LAN permission and a client token.

Plain HTTP upstreams remain supported. They send request data and credentials in clear text. The proxy uses explicitly configured URLs, disables upstream redirects and skips cross-origin fallbacks that would need a credential unless sharing is enabled.

`UPSTREAM_BASE_URL` accepts any of these forms:
- Service base URL: `https://api.openai.com` -> `/v1/chat/completions`
- Versioned base URL: `https://gateway.company.internal/v2` -> `/v2/chat/completions`
- Full endpoint: `https://gateway.company.internal/v2/chat/completions`

System prompt sanitization:
- The proxy can remove configured terms from upstream `system` prompts before forwarding.
- Set terms with `ANTHROPIC_PROXY_SYSTEM_PROMPT_IGNORE_TERMS='rm -rf;git reset --hard'`
- Or repeat `--system-prompt-ignore`, for example `--system-prompt-ignore 'rm -rf' --system-prompt-ignore 'git reset --hard'`

Model mapping:
- `ANTHROPIC_PROXY_MODEL_MAP='claude-opus-4-6=openai/gpt-4.1;claude-haiku-4-5=openai/gpt-4.1-mini'`
- `REASONING_MODEL` and `COMPLETION_MODEL` are selected first, then `ANTHROPIC_PROXY_MODEL_MAP` is applied to the final model name before the upstream call

### Configuration File Locations

The proxy searches for `.env` files in the following order:

1. Custom path specified with `--config` flag
2. Current working directory (`./.env`)
3. User home directory (`~/.anthropic-proxy.env`)
4. System-wide config (`/etc/anthropic-proxy/.env`)

If no `.env` file is found, the proxy uses environment variables from your shell.

### API Key Passthrough

When `UPSTREAM_API_KEY_PASSTHROUGH=true` is set, the proxy extracts the API key from each incoming request's `x-api-key` header (the standard header used by Anthropic SDKs and clients) and forwards it as `Authorization: Bearer {key}` to the upstream OpenAI-compatible endpoint.

This is useful when you want each client to authenticate with its own key to the upstream service, rather than using a single static key configured in `UPSTREAM_API_KEY`.

```bash
# Enable passthrough mode (UPSTREAM_API_KEY must NOT be set)
UPSTREAM_API_KEY_PASSTHROUGH=true \
UPSTREAM_BASE_URL=https://openrouter.ai/api \
anthropic-proxy
```

**Important constraints:**
- `UPSTREAM_API_KEY_PASSTHROUGH=true` **cannot** be combined with `UPSTREAM_API_KEY`. If both are set, the proxy will refuse to start.
- If passthrough is enabled but the incoming request has no `x-api-key` header (or an empty one), no `Authorization` header is sent upstream — the upstream endpoint decides whether to accept unauthenticated requests.
- Passthrough applies to both `/v1/messages` and `/v1/models` endpoints, as both receive the `x-api-key` header from Anthropic clients.

## Usage Examples

### With Claude Code

```bash
# Start proxy as daemon and use Claude Code immediately
anthropic-proxy --daemon && ANTHROPIC_BASE_URL=http://localhost:3000 claude

# Or use separate terminals:
# Terminal 1: Start proxy
anthropic-proxy

# Terminal 2: Use Claude Code
ANTHROPIC_BASE_URL=http://localhost:3000 claude
```

### With Debug Logging

```bash
# Enable debug logging via CLI flag
anthropic-proxy --debug

# Or via environment variable
DEBUG=true anthropic-proxy

# Enable verbose logging (logs full request/response bodies)
anthropic-proxy --verbose
```

### With System Prompt Ignore Terms

```bash
# Remove specific terms via environment variable
ANTHROPIC_PROXY_SYSTEM_PROMPT_IGNORE_TERMS='rm -rf;git reset --hard' anthropic-proxy

# Or via CLI flag
anthropic-proxy \
  --system-prompt-ignore 'rm -rf' \
  --system-prompt-ignore 'git reset --hard'
```

### With Custom Config File

```bash
# Use a custom .env file
anthropic-proxy --config /path/to/my-config.env

# Or place it in your home directory
cp .env ~/.anthropic-proxy.env
anthropic-proxy
```

### With Custom Model Overrides

```bash
# Use different models for reasoning vs standard completion
# Reasoning model is used when extended thinking is enabled in the request
# Completion model is used for standard requests without thinking
UPSTREAM_BASE_URL=https://openrouter.ai/api \
  UPSTREAM_API_KEY=sk-or-... \
  REASONING_MODEL=anthropic/claude-3.5-sonnet \
  COMPLETION_MODEL=anthropic/claude-3-haiku \
  PORT=8080 \
  anthropic-proxy

# This allows cost optimization: use powerful models for complex reasoning,
# and faster/cheaper models for simple completions
```

### Running as Daemon

```bash
# Start as background daemon
anthropic-proxy --daemon

# Check daemon status
anthropic-proxy status

# Stop daemon
anthropic-proxy stop

# View daemon logs
tail -f /tmp/anthropic-proxy.log

# Custom PID file location
anthropic-proxy --daemon --pid-file ~/.anthropic-proxy.pid
anthropic-proxy stop --pid-file ~/.anthropic-proxy.pid
```

> **Note**: When running as daemon, logs are written to `/tmp/anthropic-proxy.log`

### With Model Mapping

```bash
UPSTREAM_BASE_URL=https://gateway.company.internal/v2 \
  UPSTREAM_API_KEY=sk-... \
  ANTHROPIC_PROXY_MODEL_MAP='claude-opus-4-6=openai/gpt-4.1;claude-haiku-4-5=openai/gpt-4.1-mini' \
  anthropic-proxy
```

## Supported Features

✅ Text messages  
✅ System prompts (single and multiple)  
✅ Image content (base64)  
✅ Tool/function calling  
✅ Tool results  
✅ Streaming responses  
✅ Extended thinking mode (automatic model routing)  
✅ Temperature, top_p, top_k  
✅ Stop sequences  
✅ Max tokens  

> **Note**: Make sure your upstream model supports tool use. Especially if you are using this proxy for coding agents like Claude Code.

### Extended Thinking Mode

The proxy automatically detects when a request includes the `thinking` parameter (Claude Codes's for example) and routes it to the model specified in `REASONING_MODEL`. Requests without thinking use `COMPLETION_MODEL`. 

If model override variables are not set, the proxy uses the model specified in the client request.

## Known Limitations
The following Anthropic API features are **not supported** currently (Claude Code and similar tools working without these parameters):):

- `tool_choice` parameter (always uses `auto`)
- `service_tier` parameter
- `metadata` parameter
- `context_management` parameter
- `container` parameter
- Citations in responses
- `pause_turn` and `refusal` stop reasons
- Message Batches API
- Files API
- Admin API

## Troubleshooting & Known Pitfalls

**Error: `UPSTREAM_BASE_URL is required`**  
→ You must set the upstream endpoint URL. Examples:
  - OpenRouter: `https://openrouter.ai/api`
  - OpenAI: `https://api.openai.com`
  - Local: `http://localhost:11434`

**Error: `405 Method Not Allowed` or wrong upstream path**  
→ Check how `UPSTREAM_BASE_URL` is being resolved:
  - `https://api.openai.com` -> `https://api.openai.com/v1/chat/completions`
  - `https://openrouter.ai/api` -> `https://openrouter.ai/api/v1/chat/completions`
  - `https://gateway.company.internal/v2` -> `https://gateway.company.internal/v2/chat/completions`
  - `https://gateway.company.internal/v2/chat/completions` -> used as-is
  - Partial paths like `.../chat` and URLs with query strings/fragments are rejected

**Model not found errors**  
→ Set `REASONING_MODEL` and `COMPLETION_MODEL` to override the models from client requests, or use `ANTHROPIC_PROXY_MODEL_MAP` to remap client model names to upstream model names

**Gateway/WAF blocks Claude Code system prompts with `403`**
→ Use `ANTHROPIC_PROXY_SYSTEM_PROMPT_IGNORE_TERMS` or `--system-prompt-ignore` to remove offending terms before forwarding upstream

## License

MIT License - Copyright (c) 2025 m0n0x41d (Ivan Zakutnii)

See [LICENSE](LICENSE) for details.

## Contributing

Contributions welcome! Please:
1. Fork the repository
2. Create a feature branch
3. Make your changes
4. Run `cargo test && cargo clippy`
5. Submit a pull request

## Links

- [Anthropic API Documentation](https://docs.anthropic.com/)
- [OpenRouter Documentation](https://openrouter.ai/docs)
- [Rust Documentation](https://doc.rust-lang.org/)
