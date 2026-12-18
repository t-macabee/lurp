import json
import os
import subprocess
import sys

agent = sys.argv[1]
args = sys.argv[2:]
mode = os.environ.get("FAKE_EVAL_MODE", "connect")
final = "```json\n{\"answer\":[],\"evidence\":[],\"unknowns\":[],\"absent\":[]}\n```"
arm_tools = ["lurp_status", "lurp_refresh", "lurp_query"]


def fail(message):
    sys.stderr.write(message + "\n")
    sys.exit(1)


def load_server():
    if agent == "claude":
        if "--mcp-config" not in args:
            fail("fake claude: no --mcp-config")
        path = args[args.index("--mcp-config") + 1]
    else:
        if "--no-extensions" in args and "builtin:mcp" not in [args[i + 1] for i, a in enumerate(args[:-1]) if a in ("--extension", "-e")]:
            fail("fake pi: --no-extensions without --extension builtin:mcp disables MCP")
        selected = args[args.index("--tools") + 1].split(",") if "--tools" in args else []
        undeclared = [name for name in arm_tools if "mcp__lurp__" + name not in selected and "mcp__lurp__*" not in selected]
        if undeclared:
            fail("fake pi: --tools does not declare " + ",".join(undeclared))
        path = os.path.join(os.environ.get("PI_CODING_AGENT_DIR", ""), "mcp.json")
    with open(path, encoding="utf-8") as handle:
        config = json.load(handle)
    if "mcp_servers" in config:
        fail(f"fake {agent}: config has mcp_servers")
    servers = config.get("mcpServers")
    if not isinstance(servers, dict) or "lurp" not in servers:
        fail(f"fake {agent}: config has no mcpServers.lurp")
    server = servers["lurp"]
    if not isinstance(server.get("command"), str) or not isinstance(server.get("args"), list):
        fail(f"fake {agent}: lurp entry has no command and args")
    if agent == "claude" and os.environ.get("MCP_TOOL_TIMEOUT") != "600000":
        fail("fake claude: MCP_TOOL_TIMEOUT is not 600000")
    if agent == "pi":
        if server.get("exposure") != "direct":
            fail("fake pi: exposure is not direct")
        if server.get("timeout") != 600:
            fail("fake pi: timeout is not 600")
    return server


def list_tools(server):
    process = subprocess.Popen([server["command"]] + server["args"], stdin=subprocess.PIPE,
                               stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, text=True)

    def send(message):
        process.stdin.write(json.dumps(message) + "\n")
        process.stdin.flush()

    def receive(request_id):
        while True:
            line = process.stdout.readline()
            if not line:
                fail(f"fake {agent}: server closed before response {request_id}")
            message = json.loads(line)
            if message.get("id") == request_id:
                return message

    send({"jsonrpc": "2.0", "id": "init-1", "method": "initialize",
          "params": {"protocolVersion": "2025-11-25", "capabilities": {},
                     "clientInfo": {"name": "fake", "version": "1"}}})
    receive("init-1")
    send({"jsonrpc": "2.0", "method": "notifications/initialized"})
    send({"jsonrpc": "2.0", "id": "list-2", "method": "tools/list", "params": {}})
    names = [tool["name"] for tool in receive("list-2")["result"]["tools"]]
    process.stdin.close()
    process.wait(timeout=60)
    return names


names = list_tools(load_server()) if mode == "connect" else [] if mode == "notools" else arm_tools
mcp_names = ["mcp__lurp__" + name for name in names]

if agent == "claude":
    print(json.dumps({"type": "system", "subtype": "init", "tools": ["Read", "Edit"] + mcp_names,
                      "mcp_servers": [{"name": "lurp", "status": "connected"}]}), flush=True)
    if mode == "notools":
        for turn in range(3):
            print(json.dumps({"type": "assistant", "message": {"id": f"m{turn}", "content": [{"type": "text", "text": "reading"}],
                                                               "usage": {"input_tokens": 10, "output_tokens": 1}}}), flush=True)
    print(json.dumps({"type": "result", "subtype": "success", "is_error": False, "result": final}), flush=True)
else:
    print(json.dumps({"type": "session", "version": 3}), flush=True)
    print(json.dumps({"type": "message_start", "message": {"role": "system", "content": "",
                                                           "toolsAdded": [{"name": "read"}, {"name": "edit"}]}}), flush=True)
    if mcp_names:
        print(json.dumps({"type": "message_start", "message": {"role": "system", "content": "",
                                                               "toolsAdded": [{"name": name} for name in mcp_names]}}), flush=True)
    print(json.dumps({"type": "message_start", "message": {"role": "assistant", "content": []}}), flush=True)
    if mode == "codemode":
        print(json.dumps({"type": "tool_execution_start", "toolName": "codemode", "args": {}}), flush=True)
    print(json.dumps({"type": "message_end", "message": {"role": "assistant",
                                                         "content": [{"type": "text", "text": final}],
                                                         "usage": {"input": 10, "output": 5, "cacheRead": 0, "cacheWrite": 0}}}),
          flush=True)
    print(json.dumps({"type": "turn_end"}), flush=True)
