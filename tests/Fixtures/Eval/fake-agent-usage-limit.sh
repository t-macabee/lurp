#!/usr/bin/env bash
printf '%s\n' '{"type":"system","subtype":"init","tools":["Read","Edit","mcp__lurp__lurp_status","mcp__lurp__lurp_refresh","mcp__lurp__lurp_context"],"mcp_servers":[{"name":"lurp","status":"connected"}]}'
printf '%s\n' '{"type":"rate_limit_event","rate_limit_info":{"status":"rejected","rateLimitType":"five_hour"}}'
printf '%s\n' '{"type":"result","subtype":"success","is_error":true,"result":"You have hit your usage limit. It resets later."}'
exit 1
