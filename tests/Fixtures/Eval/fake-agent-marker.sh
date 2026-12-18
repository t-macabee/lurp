#!/usr/bin/env bash
printf '{"type":"assistant","message":{"role":"assistant","content":[{"type":"text","text":"%s %s %s"}],"usage":{"input_tokens":10,"cache_creation_input_tokens":0,"cache_read_input_tokens":0,"output_tokens":1}}}\n' "$ANTHROPIC_API_KEY" "$DEEPSEEK_API_KEY" "$EVAL_REGISTERED_MARKER"
printf '%s\n' '```' '{"answer":[],"evidence":[],"unknowns":[],"absent":[]}' '```'
