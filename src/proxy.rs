use crate::config::Config;
use crate::error::{ProxyError, ProxyResult};
use crate::metrics;
use crate::models::{anthropic, openai};
use crate::translate::{pipeline, stream};
use axum::{
    body::Body,
    extract::rejection::JsonRejection,
    http::{HeaderMap, HeaderValue},
    response::{IntoResponse, Response},
    Extension, Json,
};
use bytes::Bytes;
use futures::stream::{Stream, StreamExt};
use reqwest::Client;
use std::sync::Arc;
use std::time::{Duration, Instant};

const REQUEST_BUDGET: Duration = Duration::from_secs(300);
const MODELS_BUDGET: Duration = Duration::from_secs(60);
const STREAM_DURATION: Duration = Duration::from_secs(1800);
const MAX_UPSTREAM_JSON: usize = 8 * 1024 * 1024;
const MAX_STREAM_FRAME: usize = 1024 * 1024;

pub async fn proxy_handler(
    Extension(config): Extension<Arc<Config>>,
    Extension(client): Extension<Client>,
    headers: HeaderMap,
    request: Result<Json<anthropic::AnthropicRequest>, JsonRejection>,
) -> ProxyResult<Response> {
    let Json(req) = request.map_err(|error| {
        if matches!(error, JsonRejection::JsonDataError(_)) {
            return ProxyError::Transform(
                "Unsupported or invalid message content or tool definition.".into(),
            );
        }
        ProxyError::Transform("Expected a valid JSON request within the body size limit.".into())
    })?;
    let is_streaming = req.stream.unwrap_or(false);
    let api_key = upstream_key(&config, &headers)?;

    tracing::debug!(streaming = is_streaming, "Received chat request");
    if config.verbose {
        tracing::trace!(
            "Incoming Anthropic request: {}",
            serde_json::to_string(&req)?
        );
    }
    let openai_req = pipeline::translate_request(req, &translation_policy(&config))?;
    if config.verbose {
        tracing::trace!(
            "Transformed OpenAI request: {}",
            serde_json::to_string(&openai_req)?
        );
    }

    let mut observation = metrics::RequestObservation::new(is_streaming);
    let result = forward_chat(
        &config,
        &client,
        openai_req,
        api_key.as_deref(),
        is_streaming,
    )
    .await;
    match result {
        Ok(response) => {
            observation.status = response.status().as_u16();
            let (parts, body) = response.into_parts();
            let body = body.into_data_stream().inspect(move |_| {
                let _ = &observation;
            });
            Ok(Response::from_parts(parts, Body::from_stream(body)))
        }
        Err(error) => {
            observation.status = error.status().as_u16();
            Err(error)
        }
    }
}

pub async fn list_models_handler(
    Extension(config): Extension<Arc<Config>>,
    Extension(client): Extension<Client>,
    headers: HeaderMap,
) -> ProxyResult<Response> {
    let api_key = upstream_key(&config, &headers)?;
    let response = send_upstream(&config, &client, api_key.as_deref(), None, false).await?;
    let upstream: openai::ModelsListResponse = bounded_json(response).await?;
    Ok(Json(pipeline::translate_models_list(upstream)).into_response())
}

fn resolve_api_key(config: &Config, headers: &HeaderMap) -> Option<String> {
    if !config.passthrough_api_key {
        return config.api_key.clone();
    }
    headers
        .get("x-api-key")
        .and_then(|value| value.to_str().ok())
        .filter(|value| !value.is_empty())
        .or_else(|| {
            let bearer = headers
                .get(axum::http::header::AUTHORIZATION)?
                .to_str()
                .ok()?;
            let (scheme, key) = bearer.split_once(' ')?;
            (scheme.eq_ignore_ascii_case("bearer") && !key.trim().is_empty()).then_some(key.trim())
        })
        .map(ToOwned::to_owned)
}

fn upstream_key(config: &Config, headers: &HeaderMap) -> ProxyResult<Option<String>> {
    let key = resolve_api_key(config, headers);
    if config.passthrough_api_key && key.is_none() {
        return Err(ProxyError::Unauthorized);
    }
    Ok(key)
}

fn translation_policy(config: &Config) -> pipeline::TranslationPolicy {
    pipeline::TranslationPolicy {
        reasoning_model: config.reasoning_model.clone(),
        completion_model: config.completion_model.clone(),
        model_map: config.model_map.clone(),
        ignore_terms: config.system_prompt_ignore_terms.clone(),
    }
}

fn can_send_key(
    primary: &reqwest::Url,
    candidate: &reqwest::Url,
    has_key: bool,
    share_key: bool,
) -> bool {
    !has_key || share_key || candidate.origin() == primary.origin()
}

async fn send_upstream(
    config: &Config,
    client: &Client,
    key: Option<&str>,
    request: Option<&openai::OpenAIRequest>,
    streaming: bool,
) -> ProxyResult<reqwest::Response> {
    let chat = request.is_some();
    let endpoint = if chat { "chat_completions" } else { "models" };
    let urls = if chat {
        config.chat_completions_urls()
    } else {
        config.models_urls()
    };
    let primary = reqwest::Url::parse(&urls[0])
        .map_err(|_| ProxyError::Config("Invalid upstream URL".into()))?;
    let deadline = tokio::time::Instant::now() + if chat { REQUEST_BUDGET } else { MODELS_BUDGET };
    let timeout = || ProxyError::UpstreamTimeout;
    let mut last_error = ProxyError::Upstream("No compatible upstream responded.".into());

    for (index, url) in urls.into_iter().enumerate() {
        let url = reqwest::Url::parse(&url)
            .map_err(|_| ProxyError::Config("Invalid upstream URL".into()))?;
        if !can_send_key(&primary, &url, key.is_some(), config.share_upstream_key) {
            tracing::warn!(
                upstream = index + 1,
                "Skipped fallback because sharing a credential with its origin is disabled"
            );
            continue;
        }
        let remaining = deadline
            .checked_duration_since(tokio::time::Instant::now())
            .ok_or_else(timeout)?;
        let builder = match request {
            Some(body) => client.post(url).json(body),
            None => client.get(url),
        };
        let builder = if let Some(key) = key {
            builder.bearer_auth(key)
        } else {
            builder
        };
        let started = Instant::now();
        let response = tokio::time::timeout_at(
            deadline,
            builder
                .timeout(if streaming {
                    STREAM_DURATION
                } else {
                    remaining
                })
                .send(),
        )
        .await
        .map_err(|_| timeout())?;
        let response = match response {
            Ok(response) => {
                metrics::upstream_latency(started.elapsed().as_secs_f64(), endpoint);
                response
            }
            Err(error) => {
                tracing::warn!(
                    upstream = index + 1,
                    timeout = error.is_timeout(),
                    connect = error.is_connect(),
                    "Upstream request failed"
                );
                metrics::upstream_error(endpoint);
                let safe_retry = !chat || config.retry_posts || error.is_connect();
                last_error = if error.is_timeout() {
                    timeout()
                } else {
                    ProxyError::Http(error.without_url())
                };
                if safe_retry {
                    continue;
                }
                return Err(last_error);
            }
        };
        let status = response.status();
        if status.is_success() {
            return Ok(response);
        }
        tracing::warn!(upstream = index + 1, %status, "Upstream rejected the request");
        metrics::upstream_error(endpoint);
        last_error = ProxyError::Upstream(format!(
            "Upstream rejected the request (HTTP {}).",
            status.as_u16()
        ));
        if status.as_u16() == 429 || (status.is_server_error() && (!chat || config.retry_posts)) {
            continue;
        }
        return Err(last_error);
    }
    Err(last_error)
}

async fn bounded_json<T: serde::de::DeserializeOwned>(
    response: reqwest::Response,
) -> ProxyResult<T> {
    let too_large = || ProxyError::Upstream("Upstream response exceeds the size limit.".into());
    if response
        .content_length()
        .is_some_and(|length| length > MAX_UPSTREAM_JSON as u64)
    {
        return Err(too_large());
    }
    let mut bytes = Vec::new();
    let mut stream = response.bytes_stream();
    while let Some(chunk) = stream.next().await {
        let chunk = chunk.map_err(|error| {
            if error.is_timeout() {
                ProxyError::UpstreamTimeout
            } else {
                ProxyError::Http(error.without_url())
            }
        })?;
        if chunk.len() > MAX_UPSTREAM_JSON - bytes.len() {
            return Err(too_large());
        }
        bytes.extend_from_slice(&chunk);
    }
    serde_json::from_slice(&bytes)
        .map_err(|_| ProxyError::Upstream("Upstream returned an invalid response.".into()))
}

async fn forward_chat(
    config: &Config,
    client: &Client,
    request: openai::OpenAIRequest,
    key: Option<&str>,
    streaming: bool,
) -> ProxyResult<Response> {
    let response = send_upstream(config, client, key, Some(&request), streaming).await?;
    let verbose = config.verbose;
    if streaming {
        let upstream = response.bytes_stream().inspect(move |result| {
            if verbose {
                if let Ok(bytes) = result {
                    tracing::trace!("Received OpenAI stream: {}", String::from_utf8_lossy(bytes));
                }
            }
        });
        let stream = create_sse_stream(upstream, request.model).inspect(move |result| {
            if verbose {
                if let Ok(bytes) = result {
                    tracing::trace!(
                        "Transformed Anthropic stream: {}",
                        String::from_utf8_lossy(bytes)
                    );
                }
            }
        });
        let headers = [
            (
                "content-type",
                HeaderValue::from_static("text/event-stream"),
            ),
            ("cache-control", HeaderValue::from_static("no-cache")),
        ];
        return Ok((headers, Body::from_stream(stream)).into_response());
    }
    let upstream: openai::OpenAIResponse = bounded_json(response).await?;
    metrics::tokens(
        upstream.usage.prompt_tokens,
        upstream.usage.completion_tokens,
    );
    if verbose {
        tracing::trace!(
            "Received OpenAI response: {}",
            serde_json::to_string(&upstream)?
        );
    }
    let translated = pipeline::translate_response(upstream, &request.model)
        .map_err(|_| ProxyError::Upstream("Upstream returned an incomplete response.".into()))?;
    if verbose {
        tracing::trace!(
            "Transformed Anthropic response: {}",
            serde_json::to_string(&translated)?
        );
    }
    Ok(Json(translated).into_response())
}

fn serialize_event(event: &anthropic::StreamEvent) -> String {
    format!(
        "event: {}\ndata: {}\n\n",
        event.event_type(),
        serde_json::to_string(event).unwrap_or_default()
    )
}

fn create_sse_stream(
    upstream: impl Stream<Item = Result<Bytes, impl std::fmt::Display + Send + 'static>>
        + Send
        + 'static,
    fallback_model: String,
) -> impl Stream<Item = Result<Bytes, std::io::Error>> + Send {
    async_stream::stream! {
        let mut line = Vec::new();
        let mut data = Vec::new();
        let mut state = stream::initial_state(fallback_model);
        let mut failure = "Upstream stream ended before a complete response.";
        tokio::pin!(upstream);

        'upstream: while let Some(chunk) = upstream.next().await {
            let Ok(bytes) = chunk else {
                failure = "The upstream connection closed with a stream error.";
                break;
            };
            for part in bytes.split_inclusive(|byte| *byte == b'\n') {
                if part.len() > MAX_STREAM_FRAME - line.len() {
                    failure = "An upstream stream line exceeded the size limit.";
                    break 'upstream;
                }
                line.extend_from_slice(part);
                if !line.ends_with(b"\n") {
                    continue;
                }
                line.pop();
                if line.ends_with(b"\r") { line.pop(); }

                if line.is_empty() && !data.is_empty() {
                    if data == b"[DONE]" {
                        for event in stream::translate_done(&mut state) {
                            yield Ok(Bytes::from(serialize_event(&event)));
                        }
                        return;
                    }
                    match serde_json::from_slice::<openai::StreamChunk>(&data) {
                        Ok(chunk) => {
                            for event in stream::translate_chunk(&mut state, &chunk) {
                                yield Ok(Bytes::from(serialize_event(&event)));
                            }
                            if stream::has_ended(&state) { return; }
                        }
                        Err(_) => {
                            failure = "Upstream sent an invalid stream event.";
                            break 'upstream;
                        }
                    }
                    data.clear();
                } else if let Some(value) = line.strip_prefix(b"data:") {
                    let value = value.strip_prefix(b" ").unwrap_or(value);
                    let separator = usize::from(!data.is_empty());
                    if value.len() + separator > MAX_STREAM_FRAME - data.len() {
                        failure = "An upstream stream event exceeded the size limit.";
                        break 'upstream;
                    }
                    if separator != 0 { data.push(b'\n'); }
                    data.extend_from_slice(value);
                }
                line.clear();
            }
        }
        let complete = failure == "Upstream stream ended before a complete response."
            && line.is_empty() && data.is_empty() && stream::has_finish(&state);
        let events = if complete {
            stream::translate_done(&mut state)
        } else {
            tracing::warn!("{failure}");
            stream::translate_error(failure.to_string())
        };
        for event in events {
            yield Ok(Bytes::from(serialize_event(&event)));
        }
    }
}

#[cfg(test)]
mod tests {
    use super::create_sse_stream;
    use bytes::Bytes;
    use futures::stream::{self, StreamExt};
    use serde_json::{json, Value};
    use std::fmt;

    #[derive(Debug)]
    struct TestError;
    impl fmt::Display for TestError {
        fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
            write!(f, "test error")
        }
    }

    fn openai_chunk(
        id: &str,
        model: &str,
        content: Option<&str>,
        finish_reason: Option<&str>,
    ) -> String {
        let mut delta = json!({});
        if let Some(c) = content {
            delta["content"] = json!(c);
        }
        let mut choice = json!({ "index": 0, "delta": delta });
        if let Some(fr) = finish_reason {
            choice["finish_reason"] = json!(fr);
        }
        let chunk = json!({
            "id": id,
            "model": model,
            "choices": [choice],
        });
        format!("data: {}\n\n", serde_json::to_string(&chunk).unwrap())
    }

    fn openai_chunk_with_reasoning(id: &str, model: &str, reasoning: &str) -> String {
        let chunk = json!({
            "id": id,
            "model": model,
            "choices": [{ "index": 0, "delta": { "reasoning": reasoning } }],
        });
        format!("data: {}\n\n", serde_json::to_string(&chunk).unwrap())
    }

    fn openai_chunk_with_reasoning_content(id: &str, model: &str, reasoning: &str) -> String {
        let chunk = json!({
            "id": id,
            "model": model,
            "choices": [{ "index": 0, "delta": { "reasoning_content": reasoning } }],
        });
        format!("data: {}\n\n", serde_json::to_string(&chunk).unwrap())
    }

    fn openai_chunk_with_tool_call(
        id: &str,
        model: &str,
        tool_id: Option<&str>,
        name: Option<&str>,
        args: Option<&str>,
        finish_reason: Option<&str>,
    ) -> String {
        let mut tc = json!({ "index": 0 });
        if let Some(tid) = tool_id {
            tc["id"] = json!(tid);
            tc["type"] = json!("function");
        }
        let mut func = json!({});
        if let Some(n) = name {
            func["name"] = json!(n);
        }
        if let Some(a) = args {
            func["arguments"] = json!(a);
        }
        if !func.as_object().unwrap().is_empty() {
            tc["function"] = func;
        }
        let mut choice = json!({ "index": 0, "delta": { "tool_calls": [tc] } });
        if let Some(fr) = finish_reason {
            choice["finish_reason"] = json!(fr);
        }
        let chunk = json!({
            "id": id,
            "model": model,
            "choices": [choice],
        });
        format!("data: {}\n\n", serde_json::to_string(&chunk).unwrap())
    }

    fn openai_done() -> String {
        "data: [DONE]\n\n".to_string()
    }

    fn make_stream(
        chunks: Vec<String>,
    ) -> impl futures::Stream<Item = Result<Bytes, TestError>> + Send + 'static {
        stream::iter(chunks.into_iter().map(|c| Ok(Bytes::from(c))))
    }

    async fn collect_events(chunks: Vec<String>, model: &str) -> Vec<Value> {
        let s = make_stream(chunks);
        let sse = create_sse_stream(s, model.to_string());
        tokio::pin!(sse);

        let mut events = Vec::new();
        while let Some(Ok(bytes)) = sse.next().await {
            let text = String::from_utf8_lossy(&bytes);
            for segment in text.split("\n\n").filter(|s| !s.is_empty()) {
                if let Some(data_line) = segment.lines().find(|l| l.starts_with("data: ")) {
                    let json_str = data_line.strip_prefix("data: ").unwrap();
                    if let Ok(v) = serde_json::from_str::<Value>(json_str) {
                        events.push(v);
                    }
                }
            }
        }
        events
    }

    use crate::config::Config;
    use axum::http::HeaderMap;

    fn make_x_api_key_header(value: &str) -> HeaderMap {
        let mut headers = HeaderMap::new();
        headers.insert(
            axum::http::header::HeaderName::from_static("x-api-key"),
            axum::http::HeaderValue::from_str(value).unwrap(),
        );
        headers
    }

    #[tokio::test]
    async fn resolve_api_key_passthrough_extracts_x_api_key() {
        let config = Config {
            passthrough_api_key: true,
            api_key: None,
            ..Default::default()
        };
        let headers = make_x_api_key_header("sk-my-test-key");
        let key = super::resolve_api_key(&config, &headers);
        assert_eq!(key, Some("sk-my-test-key".to_string()));
    }

    #[tokio::test]
    async fn resolve_api_key_passthrough_ignores_empty_header() {
        let config = Config {
            passthrough_api_key: true,
            api_key: None,
            ..Default::default()
        };
        // Empty header value returns None
        let key = super::resolve_api_key(&config, &HeaderMap::new());
        assert_eq!(key, None);

        // Explicitly empty value also returns None
        let headers = make_x_api_key_header("");
        let key = super::resolve_api_key(&config, &headers);
        assert_eq!(key, None);
    }

    #[tokio::test]
    async fn resolve_api_key_passthrough_returns_none_when_missing() {
        let config = Config {
            passthrough_api_key: true,
            api_key: None,
            ..Default::default()
        };
        let headers = HeaderMap::new();
        let key = super::resolve_api_key(&config, &headers);
        assert_eq!(key, None);
    }

    #[tokio::test]
    async fn resolve_api_key_static_key_when_passthrough_disabled() {
        let config = Config {
            passthrough_api_key: false,
            api_key: Some("sk-upstream".to_string()),
            ..Default::default()
        };
        // Even if x-api-key is present, static key wins when passthrough is off
        let headers = make_x_api_key_header("sk-ignored");
        let key = super::resolve_api_key(&config, &headers);
        assert_eq!(key, Some("sk-upstream".to_string()));
    }

    #[tokio::test]
    async fn resolve_api_key_both_missing_returns_none() {
        let config = Config {
            passthrough_api_key: false,
            api_key: None,
            ..Default::default()
        };
        let headers = HeaderMap::new();
        let key = super::resolve_api_key(&config, &headers);
        assert_eq!(key, None);
    }

    #[tokio::test]
    async fn text_stream_produces_message_start_content_block_and_stop() {
        let chunks = vec![
            openai_chunk("chatcmpl-1", "gpt-4o", Some("Hello"), None),
            openai_chunk("chatcmpl-1", "gpt-4o", Some(" world"), None),
            openai_chunk("chatcmpl-1", "gpt-4o", None, Some("stop")),
            openai_done(),
        ];

        let events = collect_events(chunks, "fallback").await;

        assert_eq!(events[0]["type"], "message_start");
        assert_eq!(events[0]["message"]["id"], "chatcmpl-1");
        assert_eq!(events[0]["message"]["model"], "gpt-4o");
        assert_eq!(events[0]["message"]["role"], "assistant");

        assert_eq!(events[1]["type"], "content_block_start");
        assert_eq!(events[1]["content_block"]["type"], "text");

        assert_eq!(events[2]["type"], "content_block_delta");
        assert_eq!(events[2]["delta"]["type"], "text_delta");
        assert_eq!(events[2]["delta"]["text"], "Hello");

        assert_eq!(events[3]["type"], "content_block_delta");
        assert_eq!(events[3]["delta"]["text"], " world");

        assert_eq!(events[4]["type"], "content_block_stop");

        assert_eq!(events[5]["type"], "message_delta");
        assert_eq!(events[5]["delta"]["stop_reason"], "end_turn");

        assert_eq!(events[6]["type"], "message_stop");
    }

    #[tokio::test]
    async fn thinking_then_text_produces_two_content_blocks() {
        let chunks = vec![
            openai_chunk_with_reasoning("chatcmpl-2", "gpt-4o", "Let me think..."),
            openai_chunk_with_reasoning("chatcmpl-2", "gpt-4o", " more thinking"),
            openai_chunk("chatcmpl-2", "gpt-4o", Some("The answer is 42"), None),
            openai_chunk("chatcmpl-2", "gpt-4o", None, Some("stop")),
            openai_done(),
        ];

        let events = collect_events(chunks, "fallback").await;

        assert_eq!(events[0]["type"], "message_start");
        assert_eq!(events[1]["type"], "content_block_start");
        assert_eq!(events[1]["content_block"]["type"], "thinking");
        assert_eq!(events[1]["index"], 0);
        assert_eq!(events[4]["type"], "content_block_stop");
        assert_eq!(events[4]["index"], 0);
        assert_eq!(events[5]["type"], "content_block_start");
        assert_eq!(events[5]["content_block"]["type"], "text");
        assert_eq!(events[5]["index"], 1);
    }

    #[tokio::test]
    async fn reasoning_content_stream_produces_thinking_block() {
        let chunks = vec![
            openai_chunk_with_reasoning_content("chatcmpl-2", "gpt-4o", "Let me think..."),
            openai_chunk("chatcmpl-2", "gpt-4o", Some("The answer is 42"), None),
            openai_chunk("chatcmpl-2", "gpt-4o", None, Some("stop")),
            openai_done(),
        ];

        let events = collect_events(chunks, "fallback").await;

        assert_eq!(events[1]["type"], "content_block_start");
        assert_eq!(events[1]["content_block"]["type"], "thinking");
        assert_eq!(events[2]["delta"]["type"], "thinking_delta");
        assert_eq!(events[2]["delta"]["thinking"], "Let me think...");
    }

    #[tokio::test]
    async fn tool_call_stream_produces_tool_use_block() {
        let chunks = vec![
            openai_chunk_with_tool_call(
                "chatcmpl-3",
                "gpt-4o",
                Some("call_abc"),
                Some("read_file"),
                None,
                None,
            ),
            openai_chunk_with_tool_call(
                "chatcmpl-3",
                "gpt-4o",
                None,
                None,
                Some("{\"path\":"),
                None,
            ),
            openai_chunk_with_tool_call(
                "chatcmpl-3",
                "gpt-4o",
                None,
                None,
                Some("\"/tmp\"}"),
                None,
            ),
            openai_chunk("chatcmpl-3", "gpt-4o", None, Some("tool_calls")),
            openai_done(),
        ];

        let events = collect_events(chunks, "fallback").await;
        assert_eq!(events[1]["content_block"]["type"], "tool_use");
        assert_eq!(events[1]["content_block"]["id"], "call_abc");
        assert_eq!(events[4]["delta"]["stop_reason"], "tool_use");
    }

    #[tokio::test]
    async fn done_without_finish_reason_still_produces_message_stop() {
        let chunks = vec![
            openai_chunk("chatcmpl-4", "gpt-4o", Some("hi"), None),
            openai_done(),
        ];
        let events = collect_events(chunks, "fallback").await;
        assert_eq!(events.last().unwrap()["type"], "message_stop");
    }

    #[tokio::test]
    async fn fallback_model_used_when_upstream_omits_model() {
        let chunk = json!({
            "choices": [{ "index": 0, "delta": { "content": "hey" } }],
        });
        let chunks = vec![
            format!("data: {}\n\n", serde_json::to_string(&chunk).unwrap()),
            openai_chunk("id", "gpt-4o", None, Some("stop")),
            openai_done(),
        ];
        let events = collect_events(chunks, "my-fallback-model").await;
        assert_eq!(events[0]["message"]["model"], "my-fallback-model");
    }

    #[tokio::test]
    async fn empty_content_chunks_are_not_emitted() {
        let chunks = vec![
            openai_chunk("chatcmpl-5", "gpt-4o", Some(""), None),
            openai_chunk("chatcmpl-5", "gpt-4o", Some("hello"), None),
            openai_chunk("chatcmpl-5", "gpt-4o", None, Some("stop")),
            openai_done(),
        ];
        let events = collect_events(chunks, "fallback").await;
        let text_deltas: Vec<_> = events
            .iter()
            .filter(|e| e["type"] == "content_block_delta" && e["delta"]["type"] == "text_delta")
            .collect();
        assert_eq!(text_deltas.len(), 1);
        assert_eq!(text_deltas[0]["delta"]["text"], "hello");
    }

    #[tokio::test]
    async fn stream_error_produces_error_event_and_stops() {
        let items: Vec<Result<Bytes, TestError>> = vec![
            Ok(Bytes::from(openai_chunk(
                "chatcmpl-6",
                "gpt-4o",
                Some("start"),
                None,
            ))),
            Err(TestError),
        ];
        let s = stream::iter(items);
        let sse = create_sse_stream(s, "fallback".to_string());
        tokio::pin!(sse);

        let mut events = Vec::new();
        while let Some(Ok(bytes)) = sse.next().await {
            let text = String::from_utf8_lossy(&bytes);
            for segment in text.split("\n\n").filter(|s| !s.is_empty()) {
                if let Some(data_line) = segment.lines().find(|l| l.starts_with("data: ")) {
                    let json_str = data_line.strip_prefix("data: ").unwrap();
                    if let Ok(v) = serde_json::from_str::<Value>(json_str) {
                        events.push(v);
                    }
                }
            }
        }
        let error_events: Vec<_> = events.iter().filter(|e| e["type"] == "error").collect();
        assert_eq!(error_events.len(), 1);
    }

    #[tokio::test]
    async fn chunked_delivery_handles_split_sse_frames() {
        let full_chunk = openai_chunk("chatcmpl-7", "gpt-4o", Some("split"), None);
        let mid = full_chunk.len() / 2;
        let part1 = full_chunk[..mid].to_string();
        let part2 = format!(
            "{}{}{}",
            &full_chunk[mid..],
            openai_chunk("chatcmpl-7", "gpt-4o", None, Some("stop")),
            openai_done()
        );
        let events = collect_events(vec![part1, part2], "fallback").await;
        let text_deltas: Vec<_> = events
            .iter()
            .filter(|e| e["type"] == "content_block_delta" && e["delta"]["type"] == "text_delta")
            .collect();
        assert_eq!(text_deltas.len(), 1);
        assert_eq!(text_deltas[0]["delta"]["text"], "split");
    }

    #[tokio::test]
    async fn text_then_tool_call_produces_two_blocks() {
        let chunks = vec![
            openai_chunk("chatcmpl-8", "gpt-4o", Some("I'll read that file."), None),
            openai_chunk_with_tool_call(
                "chatcmpl-8",
                "gpt-4o",
                Some("call_xyz"),
                Some("read_file"),
                None,
                None,
            ),
            openai_chunk_with_tool_call(
                "chatcmpl-8",
                "gpt-4o",
                None,
                None,
                Some("{\"path\":\"/etc\"}"),
                None,
            ),
            openai_chunk("chatcmpl-8", "gpt-4o", None, Some("tool_calls")),
            openai_done(),
        ];
        let events = collect_events(chunks, "fallback").await;
        let block_starts: Vec<_> = events
            .iter()
            .filter(|e| e["type"] == "content_block_start")
            .collect();
        assert_eq!(block_starts.len(), 2);
        assert_eq!(block_starts[0]["content_block"]["type"], "text");
        assert_eq!(block_starts[1]["content_block"]["type"], "tool_use");
    }
}
