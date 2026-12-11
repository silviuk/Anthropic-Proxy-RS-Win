mod cli;
mod config;
mod daemon;
mod error;
mod logging;
mod metrics;
mod models;
mod proxy;
mod translate;

use anyhow::{ensure, Context};
use axum::{
    body::Body,
    extract::{Request, State},
    http::{HeaderValue, StatusCode},
    middleware::{self, Next},
    response::{IntoResponse, Response},
    routing::{get, post},
    Extension, Router,
};
use clap::Parser;
use cli::{Cli, Command};
use config::Config;
use futures::StreamExt;
use reqwest::Client;
use std::sync::Arc;
use subtle::ConstantTimeEq;
use tokio::sync::Semaphore;
use tower_http::trace::TraceLayer;
use tracing_subscriber::{layer::SubscriberExt, util::SubscriberInitExt};

fn main() -> anyhow::Result<()> {
    let cli = Cli::parse();

    if let Some(command) = cli.command {
        match command {
            Command::Stop { pid_file } => {
                daemon::stop_daemon(&pid_file)?;
                return Ok(());
            }
            Command::Status { pid_file } => {
                daemon::check_status(&pid_file)?;
                return Ok(());
            }
        }
    }

    if cli.daemon {
        if daemon::start(&cli)? {
            return Ok(());
        }
    } else {
        #[cfg(windows)]
        let foreground = !cli.daemon_child;
        #[cfg(not(windows))]
        let foreground = true;
        if foreground {
            eprintln!("Starting proxy in foreground mode");
        }
    }

    let runtime =
        tokio::runtime::Runtime::new().context("Could not initialize the async runtime")?;
    runtime.block_on(async_main(cli))
}

async fn async_main(cli: Cli) -> anyhow::Result<()> {
    let mut config = Config::from_environment(cli.config, !cli.no_env_file)?;
    config.allow_lan |= cli.allow_lan;

    if cli.debug {
        config.debug = true;
    }
    if cli.verbose {
        config.verbose = true;
    }
    if let Some(port) = cli.port {
        config.port = port;
    }
    if let Some(bind) = cli.bind {
        let trimmed = bind.trim();
        if !trimmed.is_empty() {
            config.bind = trimmed.to_string();
        }
    }
    if !cli.system_prompt_ignore.is_empty() {
        config.system_prompt_ignore_terms.extend(
            cli.system_prompt_ignore
                .into_iter()
                .map(|term| term.trim().to_string())
                .filter(|term| !term.is_empty()),
        );
        Config::dedupe_ignore_terms(&mut config.system_prompt_ignore_terms);
    }

    let log_level = if config.verbose {
        tracing::Level::TRACE
    } else if config.debug {
        tracing::Level::DEBUG
    } else {
        tracing::Level::INFO
    };

    let file_logging = cli.log_file.is_some();
    let writer: Box<dyn std::io::Write + Send> = match cli.log_file {
        Some(path) => Box::new(logging::RotatingLog::open(path)?),
        None => Box::new(std::io::stdout()),
    };
    tracing_subscriber::registry()
        .with(
            tracing_subscriber::EnvFilter::try_from_default_env()
                .unwrap_or_else(|_| format!("anthropic_proxy={}", log_level).into()),
        )
        .with(
            tracing_subscriber::fmt::layer()
                .with_ansi(!file_logging)
                .with_writer(std::sync::Mutex::new(writer)),
        )
        .init();

    tracing::info!("Starting Anthropic Proxy v{}", env!("CARGO_PKG_VERSION"));
    tracing::info!("Bind: {}", config.bind);
    tracing::info!("Port: {}", config.port);
    tracing::info!(
        count = config.upstream_urls.len(),
        "Configured upstream endpoints"
    );
    if !config.acknowledge_http
        && config.upstream_urls.iter().any(|url| {
            reqwest::Url::parse(url).is_ok_and(|url| {
                url.scheme() == "http"
                    && url.host_str().is_some_and(|host| {
                        !host.eq_ignore_ascii_case("localhost")
                            && !host
                                .trim_matches(['[', ']'])
                                .parse::<std::net::IpAddr>()
                                .is_ok_and(|ip| ip.is_loopback())
                    })
            })
        })
    {
        tracing::warn!("HTTP upstreams send requests and credentials without encryption.");
    }
    if let Some(ref model) = config.reasoning_model {
        tracing::info!("Reasoning Model Override: {}", model);
    }
    if let Some(ref model) = config.completion_model {
        tracing::info!("Completion Model Override: {}", model);
    }
    if config.passthrough_api_key {
        tracing::info!("API Key: passthrough mode (extracted from x-api-key header)");
    } else if config.api_key.is_some() {
        tracing::info!("API Key: configured");
    } else {
        tracing::info!("API Key: not set (using unauthenticated endpoint)");
    }
    tracing::debug!(
        ignore_terms = config.system_prompt_ignore_terms.len(),
        model_mappings = config.model_map.len(),
        "Configured translation options"
    );

    tracing::info!("Initializing proxy metrics");
    let metrics_handle = metrics::install();
    tracing::info!("Initializing upstream HTTP client");
    let client = Client::builder()
        .connect_timeout(std::time::Duration::from_secs(10))
        .read_timeout(std::time::Duration::from_secs(90))
        .redirect(reqwest::redirect::Policy::none())
        .retry(reqwest::retry::never())
        .pool_max_idle_per_host(10)
        .build()
        .context("Could not initialize the upstream HTTP client")?;

    let config = Arc::new(config);

    let access = Access {
        token: config
            .client_token
            .as_deref()
            .map(HeaderValue::from_str)
            .transpose()?,
        requests: Arc::new(Semaphore::new(32)),
    };
    let app = Router::new()
        .route("/v1/messages", post(proxy::proxy_handler))
        .route("/v1/models", get(proxy::list_models_handler))
        .route(
            "/metrics",
            get(move || {
                let handle = metrics_handle.clone();
                async move { handle.render() }
            }),
        )
        .route_layer(middleware::from_fn_with_state(access, check_access))
        .route("/health", get(health_handler))
        .layer(Extension(config.clone()))
        .layer(Extension(client))
        .layer(TraceLayer::new_for_http());

    let addr = format!("{}:{}", config.bind, config.port);
    let addresses: Vec<_> = tokio::net::lookup_host(&addr)
        .await
        .with_context(|| format!("Could not resolve listen address {addr}"))?
        .collect();
    ensure!(
        addresses.iter().all(|address| address.ip().is_loopback())
            || (config.allow_lan && config.client_token.is_some()),
        "Non-loopback listeners require --allow-lan (or ANTHROPIC_PROXY_ALLOW_LAN=true) and ANTHROPIC_PROXY_CLIENT_TOKEN"
    );
    let listener = tokio::net::TcpListener::bind(addresses.as_slice())
        .await
        .with_context(|| format!("Could not listen on {addr}"))?;

    if !listener.local_addr()?.ip().is_loopback() {
        tracing::warn!("LAN clients must send X-Proxy-Token. Use a trusted network or a TLS reverse proxy for encrypted inbound traffic.");
    }

    #[cfg(windows)]
    let shutdown_event = cli
        .daemon_child
        .then(|| daemon::register_worker(&cli.pid_file))
        .transpose()?;

    tracing::info!("Listening on {}", addr);
    tracing::info!("Proxy ready to accept requests");

    axum::serve(listener, app)
        .with_graceful_shutdown(async move {
            #[cfg(windows)]
            if let Some(event) = shutdown_event {
                event.wait().await;
                return;
            }
            let _ = tokio::signal::ctrl_c().await;
        })
        .await?;

    Ok(())
}

#[derive(Clone)]
struct Access {
    token: Option<HeaderValue>,
    requests: Arc<Semaphore>,
}

async fn check_access(State(access): State<Access>, request: Request, next: Next) -> Response {
    if let Some(expected) = &access.token {
        let valid = request
            .headers()
            .get("x-proxy-token")
            .is_some_and(|presented| bool::from(expected.as_bytes().ct_eq(presented.as_bytes())));
        if !valid {
            return (
                StatusCode::UNAUTHORIZED,
                "A valid X-Proxy-Token is required.",
            )
                .into_response();
        }
    }
    let Ok(permit) = access.requests.try_acquire_owned() else {
        return (
            StatusCode::SERVICE_UNAVAILABLE,
            "The proxy is busy. Try again shortly.",
        )
            .into_response();
    };
    let (parts, body) = next.run(request).await.into_parts();
    // Streaming responses keep their slot until the body finishes or is dropped.
    let body = body.into_data_stream().inspect(move |_| {
        let _ = &permit;
    });
    Response::from_parts(parts, Body::from_stream(body))
}

async fn health_handler() -> &'static str {
    "OK"
}
