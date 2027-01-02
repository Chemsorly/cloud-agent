# ACP messages

Small messages in the form the agents really use, for testing how they become events of the chat log. Written by hand after
looking at real sessions, and cut down to the fields that matter. One JSON-RPC message per line, always from the agent.
**No recordings here:** they can contain tokens and private text.

Seen with `claude-agent-acp` 0.120.1 and OpenCode 2.7.0.

`claude/tasks.jsonl` follows the code of the adapter, not a real session.

`opencode/quota.jsonl` is from OpenCode 2.7.0 with a made-up provider that answers with 402.
