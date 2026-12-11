use crate::models::anthropic::{
    ContentBlockStart, Delta, DeltaUsage, ErrorData, MessageDeltaData, MessageStartData,
    StreamEvent, Usage,
};
use crate::models::openai;
use crate::translate::core;

const MAX_BUFFERED_CONTENT: usize = 1024 * 1024;
const MAX_TOOL_CALLS: usize = 128;

#[derive(Debug)]
enum Block {
    Thinking(usize),
    Text(usize),
}

#[derive(Default, Debug)]
struct ToolCall {
    id: Option<String>,
    name: Option<String>,
    arguments: String,
}

#[derive(Debug)]
pub struct StreamState {
    message_id: Option<String>,
    model: Option<String>,
    fallback_model: String,
    block: Option<Block>,
    next_index: usize,
    message_started: bool,
    text_started: bool,
    buffered_bytes: usize,
    reasoning: String,
    tools: std::collections::BTreeMap<usize, ToolCall>,
    finish_reason: Option<String>,
    usage: Option<openai::Usage>,
    finished: bool,
}

pub fn initial_state(fallback_model: String) -> StreamState {
    StreamState {
        message_id: None,
        model: None,
        fallback_model,
        block: None,
        next_index: 0,
        message_started: false,
        text_started: false,
        buffered_bytes: 0,
        reasoning: String::new(),
        tools: Default::default(),
        finish_reason: None,
        usage: None,
        finished: false,
    }
}

pub fn has_finish(state: &StreamState) -> bool {
    state.finish_reason.is_some()
}

pub fn has_ended(state: &StreamState) -> bool {
    state.finished
}

pub fn translate_chunk(state: &mut StreamState, chunk: &openai::StreamChunk) -> Vec<StreamEvent> {
    let mut events = Vec::new();
    if state.finished {
        return events;
    }
    if let Some(usage) = &chunk.usage {
        state.usage = Some(usage.clone());
    }
    let Some(choice) = chunk.choices.first() else {
        return events;
    };
    if state.message_id.is_none() {
        state.message_id = chunk.id.clone();
    }
    if state.model.is_none() {
        state.model = chunk.model.clone();
    }
    if !state.message_started {
        let input_tokens = state.usage.as_ref().map_or(0, |usage| usage.prompt_tokens);
        events.push(StreamEvent::MessageStart {
            message: MessageStartData {
                id: state
                    .message_id
                    .clone()
                    .unwrap_or_else(|| "msg_proxy".into()),
                message_type: "message".into(),
                role: "assistant".into(),
                model: state
                    .model
                    .clone()
                    .unwrap_or_else(|| state.fallback_model.clone()),
                usage: Usage {
                    input_tokens,
                    output_tokens: 0,
                },
            },
        });
        state.message_started = true;
    }

    // Some upstreams populate both aliases in the same delta.
    if let Some(reasoning) = choice
        .delta
        .reasoning_content
        .as_deref()
        .or(choice.delta.reasoning.as_deref())
        .filter(|value| !value.is_empty())
    {
        if state.text_started {
            if !reserve_buffer(state, reasoning.len()) {
                return fail(
                    state,
                    "Buffered upstream reasoning exceeded the size limit.",
                );
            }
            state.reasoning.push_str(reasoning);
        } else {
            emit_reasoning(&mut events, state, reasoning);
        }
    }
    if let Some(content) = choice
        .delta
        .content
        .as_deref()
        .filter(|value| !value.is_empty())
    {
        state.text_started = true;
        emit_text(&mut events, state, content);
    }
    if let Some(tools) = &choice.delta.tool_calls {
        for delta in tools {
            if !buffer_tool(state, delta) {
                return fail(state, "Upstream tool-call data exceeded the size limit.");
            }
        }
    }
    if let Some(reason) = &choice.finish_reason {
        state.finish_reason = Some(reason.clone());
    }
    events
}

fn fail(state: &mut StreamState, message: &str) -> Vec<StreamEvent> {
    state.finished = true;
    translate_error(message.into())
}

pub fn translate_done(state: &mut StreamState) -> Vec<StreamEvent> {
    if state.finished {
        return Vec::new();
    }
    if !state.message_started {
        return fail(state, "The upstream stream contained no message.");
    }
    if state.tools.values().any(|tool| {
        tool.id.is_none()
            || tool.name.is_none()
            || serde_json::from_str::<serde_json::Value>(&tool.arguments)
                .map_or(true, |args| !args.is_object())
    }) {
        return fail(state, "Upstream returned incomplete tool-call data.");
    }

    let mut events = Vec::new();
    close_current_block(&mut events, state);
    let reasoning = std::mem::take(&mut state.reasoning);
    if !reasoning.is_empty() {
        emit_reasoning(&mut events, state, &reasoning);
        close_current_block(&mut events, state);
    }
    for (_, tool) in std::mem::take(&mut state.tools) {
        let index = next_index(state);
        events.push(StreamEvent::ContentBlockStart {
            index,
            content_block: ContentBlockStart::ToolUse {
                id: tool.id.unwrap_or_default(),
                name: tool.name.unwrap_or_default(),
            },
        });
        events.push(StreamEvent::ContentBlockDelta {
            index,
            delta: Delta::InputJsonDelta {
                partial_json: tool.arguments,
            },
        });
        events.push(StreamEvent::ContentBlockStop { index });
    }
    let input_tokens = state.usage.as_ref().map(|usage| usage.prompt_tokens);
    let output_tokens = state
        .usage
        .as_ref()
        .map_or(0, |usage| usage.completion_tokens);
    if let Some(input) = input_tokens {
        crate::metrics::tokens(input, output_tokens);
    }
    events.push(StreamEvent::MessageDelta {
        delta: MessageDeltaData {
            stop_reason: core::map_stop_reason(Some(
                state.finish_reason.as_deref().unwrap_or("stop"),
            )),
            stop_sequence: None,
        },
        usage: DeltaUsage {
            input_tokens,
            output_tokens,
        },
    });
    events.push(StreamEvent::MessageStop);
    state.finished = true;
    events
}

pub fn translate_error(message: String) -> Vec<StreamEvent> {
    vec![StreamEvent::Error {
        error: ErrorData {
            error_type: "stream_error".into(),
            message,
        },
    }]
}

fn next_index(state: &mut StreamState) -> usize {
    let index = state.next_index;
    state.next_index += 1;
    index
}

fn close_current_block(events: &mut Vec<StreamEvent>, state: &mut StreamState) {
    if let Some(Block::Thinking(index) | Block::Text(index)) = state.block.take() {
        events.push(StreamEvent::ContentBlockStop { index });
    }
}

fn emit_reasoning(events: &mut Vec<StreamEvent>, state: &mut StreamState, reasoning: &str) {
    let index = if let Some(Block::Thinking(index)) = state.block {
        index
    } else {
        close_current_block(events, state);
        let index = next_index(state);
        events.push(StreamEvent::ContentBlockStart {
            index,
            content_block: ContentBlockStart::Thinking {
                thinking: String::new(),
            },
        });
        state.block = Some(Block::Thinking(index));
        index
    };
    events.push(StreamEvent::ContentBlockDelta {
        index,
        delta: Delta::ThinkingDelta {
            thinking: reasoning.to_string(),
        },
    });
}

fn emit_text(events: &mut Vec<StreamEvent>, state: &mut StreamState, content: &str) {
    let index = if let Some(Block::Text(index)) = state.block {
        index
    } else {
        close_current_block(events, state);
        let index = next_index(state);
        events.push(StreamEvent::ContentBlockStart {
            index,
            content_block: ContentBlockStart::Text {
                text: String::new(),
            },
        });
        state.block = Some(Block::Text(index));
        index
    };
    events.push(StreamEvent::ContentBlockDelta {
        index,
        delta: Delta::TextDelta {
            text: content.to_string(),
        },
    });
}

fn reserve_buffer(state: &mut StreamState, extra: usize) -> bool {
    if extra > MAX_BUFFERED_CONTENT - state.buffered_bytes {
        return false;
    }
    state.buffered_bytes += extra;
    true
}

fn buffer_tool(state: &mut StreamState, delta: &openai::DeltaToolCall) -> bool {
    if state.tools.len() >= MAX_TOOL_CALLS && !state.tools.contains_key(&delta.index) {
        return false;
    }
    let old = state.tools.get(&delta.index);
    let id = delta
        .id
        .as_ref()
        .filter(|_| old.is_none_or(|tool| tool.id.is_none()));
    let name = delta
        .function
        .as_ref()
        .and_then(|f| f.name.as_ref())
        .filter(|_| old.is_none_or(|tool| tool.name.is_none()));
    let arguments = delta
        .function
        .as_ref()
        .and_then(|f| f.arguments.as_deref())
        .unwrap_or_default();
    if !reserve_buffer(
        state,
        id.map_or(0, String::len) + name.map_or(0, String::len) + arguments.len(),
    ) {
        return false;
    }
    let tool = state.tools.entry(delta.index).or_default();
    if let Some(id) = id {
        tool.id = Some(id.clone());
    }
    if let Some(name) = name {
        tool.name = Some(name.clone());
    }
    tool.arguments.push_str(arguments);
    true
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    fn text_chunk(id: &str, model: &str, content: &str) -> openai::StreamChunk {
        serde_json::from_value(json!({
            "id": id, "model": model,
            "choices": [{ "index": 0, "delta": { "content": content } }]
        }))
        .unwrap()
    }

    fn reasoning_chunk(id: &str, model: &str, reasoning: &str) -> openai::StreamChunk {
        serde_json::from_value(json!({
            "id": id, "model": model,
            "choices": [{ "index": 0, "delta": { "reasoning": reasoning } }]
        }))
        .unwrap()
    }

    fn reasoning_content_chunk(id: &str, model: &str, reasoning: &str) -> openai::StreamChunk {
        serde_json::from_value(json!({
            "id": id, "model": model,
            "choices": [{ "index": 0, "delta": { "reasoning_content": reasoning } }]
        }))
        .unwrap()
    }

    fn finish_chunk(id: &str, model: &str, reason: &str) -> openai::StreamChunk {
        serde_json::from_value(json!({
            "id": id, "model": model,
            "choices": [{ "index": 0, "delta": {}, "finish_reason": reason }]
        }))
        .unwrap()
    }

    fn finish_chunk_with_usage(
        id: &str,
        model: &str,
        reason: &str,
        prompt_tokens: u32,
        completion_tokens: u32,
    ) -> openai::StreamChunk {
        serde_json::from_value(json!({
            "id": id,
            "model": model,
            "choices": [{ "index": 0, "delta": {}, "finish_reason": reason }],
            "usage": {
                "prompt_tokens": prompt_tokens,
                "completion_tokens": completion_tokens,
                "total_tokens": prompt_tokens + completion_tokens
            }
        }))
        .unwrap()
    }

    fn tool_start_chunk(id: &str, model: &str, tool_id: &str, name: &str) -> openai::StreamChunk {
        serde_json::from_value(json!({
            "id": id, "model": model,
            "choices": [{ "index": 0, "delta": {
                "tool_calls": [{ "index": 0, "id": tool_id, "type": "function",
                    "function": { "name": name } }]
            }}]
        }))
        .unwrap()
    }

    fn tool_args_chunk(id: &str, model: &str, args: &str) -> openai::StreamChunk {
        serde_json::from_value(json!({
            "id": id, "model": model,
            "choices": [{ "index": 0, "delta": {
                "tool_calls": [{ "index": 0, "function": { "arguments": args } }]
            }}]
        }))
        .unwrap()
    }

    fn event_types(events: &[StreamEvent]) -> Vec<&str> {
        events.iter().map(|e| e.event_type()).collect()
    }

    #[test]
    fn text_stream_produces_correct_event_sequence() {
        let mut state = initial_state("fallback".into());

        let e1 = translate_chunk(&mut state, &text_chunk("1", "gpt-4o", "Hello"));
        assert_eq!(
            event_types(&e1),
            [
                "message_start",
                "content_block_start",
                "content_block_delta"
            ]
        );

        let e2 = translate_chunk(&mut state, &text_chunk("1", "gpt-4o", " world"));
        assert_eq!(event_types(&e2), ["content_block_delta"]);

        let e3 = translate_chunk(&mut state, &finish_chunk("1", "gpt-4o", "stop"));
        assert!(e3.is_empty());

        let e4 = translate_done(&mut state);
        assert_eq!(
            event_types(&e4),
            ["content_block_stop", "message_delta", "message_stop"]
        );
    }

    #[test]
    fn thinking_then_text_produces_two_blocks() {
        let mut state = initial_state("fallback".into());

        let e1 = translate_chunk(&mut state, &reasoning_chunk("1", "gpt-4o", "Let me think"));
        assert_eq!(
            event_types(&e1),
            [
                "message_start",
                "content_block_start",
                "content_block_delta"
            ]
        );

        let e2 = translate_chunk(&mut state, &text_chunk("1", "gpt-4o", "Answer: 42"));
        assert_eq!(
            event_types(&e2),
            [
                "content_block_stop",
                "content_block_start",
                "content_block_delta"
            ]
        );

        if let StreamEvent::ContentBlockStart { index, .. } = &e2[1] {
            assert_eq!(*index, 1);
        }
    }

    #[test]
    fn reasoning_content_produces_thinking_block() {
        let mut state = initial_state("fallback".into());

        let events = translate_chunk(&mut state, &reasoning_content_chunk("1", "gpt-4o", "Think"));

        assert_eq!(
            event_types(&events),
            [
                "message_start",
                "content_block_start",
                "content_block_delta"
            ]
        );
        if let StreamEvent::ContentBlockDelta { delta, .. } = &events[2] {
            assert!(matches!(delta, Delta::ThinkingDelta { thinking } if thinking == "Think"));
        }
    }

    #[test]
    fn tool_call_stream() {
        let mut state = initial_state("fallback".into());

        let e1 = translate_chunk(
            &mut state,
            &tool_start_chunk("1", "gpt-4o", "call_abc", "read_file"),
        );
        assert_eq!(event_types(&e1), ["message_start"]);

        let e2 = translate_chunk(
            &mut state,
            &tool_args_chunk("1", "gpt-4o", r#"{"path":"/tmp"}"#),
        );
        assert!(e2.is_empty());
        translate_chunk(&mut state, &finish_chunk("1", "gpt-4o", "tool_calls"));

        let events = translate_done(&mut state);
        assert_eq!(
            event_types(&events),
            [
                "content_block_start",
                "content_block_delta",
                "content_block_stop",
                "message_delta",
                "message_stop"
            ]
        );
        assert!(matches!(&events[0], StreamEvent::ContentBlockStart {
            content_block: ContentBlockStart::ToolUse { id, name }, ..
        } if id == "call_abc" && name == "read_file"));
        assert!(matches!(&events[3], StreamEvent::MessageDelta { delta, .. }
            if delta.stop_reason.as_deref() == Some("tool_use")));
        assert!(translate_done(&mut state).is_empty());
    }

    #[test]
    fn finish_chunk_with_usage_maps_input_and_output_tokens() {
        let mut state = initial_state("fallback".into());

        translate_chunk(&mut state, &text_chunk("1", "gpt-4o", "Hello"));
        translate_chunk(&mut state, &finish_chunk("1", "gpt-4o", "stop"));
        let mut usage_chunk = finish_chunk_with_usage("1", "gpt-4o", "stop", 7, 3);
        usage_chunk.choices.clear();
        assert!(translate_chunk(&mut state, &usage_chunk).is_empty());
        let events = translate_done(&mut state);

        if let StreamEvent::MessageDelta { usage, .. } = &events[1] {
            assert_eq!(usage.input_tokens, Some(7));
            assert_eq!(usage.output_tokens, 3);
        } else {
            panic!("expected message_delta");
        }
    }

    #[test]
    fn text_then_tool_call() {
        let mut state = initial_state("fallback".into());

        translate_chunk(&mut state, &text_chunk("1", "gpt-4o", "I'll read that."));

        let e2 = translate_chunk(
            &mut state,
            &tool_start_chunk("1", "gpt-4o", "call_xyz", "read_file"),
        );

        assert!(e2.is_empty());
        translate_chunk(&mut state, &tool_args_chunk("1", "gpt-4o", "{}"));
        let events = translate_done(&mut state);
        assert_eq!(
            &event_types(&events)[..2],
            ["content_block_stop", "content_block_start"]
        );
    }

    #[test]
    fn message_start_uses_chunk_metadata() {
        let mut state = initial_state("my-fallback".into());

        let events = translate_chunk(&mut state, &text_chunk("chatcmpl-42", "gpt-4o", "hi"));

        if let StreamEvent::MessageStart { message } = &events[0] {
            assert_eq!(message.id, "chatcmpl-42");
            assert_eq!(message.model, "gpt-4o");
            assert_eq!(message.role, "assistant");
        }
    }

    #[test]
    fn fallback_model_used_when_chunk_omits_model() {
        let mut state = initial_state("my-fallback".into());

        let chunk: openai::StreamChunk = serde_json::from_value(json!({
            "choices": [{ "index": 0, "delta": { "content": "hey" } }]
        }))
        .unwrap();

        let events = translate_chunk(&mut state, &chunk);

        if let StreamEvent::MessageStart { message } = &events[0] {
            assert_eq!(message.model, "my-fallback");
        }
    }

    #[test]
    fn error_event_produced() {
        let events = translate_error("connection reset".into());
        assert_eq!(event_types(&events), ["error"]);

        if let StreamEvent::Error { error } = &events[0] {
            assert!(error.message.contains("connection reset"));
        }
    }

    #[test]
    fn empty_content_not_emitted() {
        let mut state = initial_state("fallback".into());

        let chunk: openai::StreamChunk = serde_json::from_value(json!({
            "id": "1", "model": "gpt-4o",
            "choices": [{ "index": 0, "delta": { "content": "" } }]
        }))
        .unwrap();

        let events = translate_chunk(&mut state, &chunk);

        let deltas: Vec<_> = events
            .iter()
            .filter(|e| matches!(e, StreamEvent::ContentBlockDelta { .. }))
            .collect();
        assert!(deltas.is_empty());
    }
}
