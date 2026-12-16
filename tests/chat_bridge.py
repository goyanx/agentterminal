"""Windows integration checks. Run with py -3 tests/chat_bridge.py path/to/AgentTerminal.exe."""
import concurrent.futures
import contextlib
import json
import re
import subprocess
import sys
import time

exe = sys.argv[1]
chat = "agent_terminal_chat"


@contextlib.contextmanager
def start(*args):
    proc = subprocess.Popen([exe, *args], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                            encoding="utf-8", errors="strict")
    try:
        yield proc
    finally:
        proc.kill()
        proc.wait(timeout=5)
        proc.stdin.close()
        proc.stdout.close()


class Client:
    def __init__(self, proc):
        self.proc = proc
        self.seq = 0
        self.rpc("initialize", {"protocolVersion": "2025-11-25", "capabilities": {},
                                "clientInfo": {"name": "bridge-test", "version": "1"}})

    def rpc(self, method, params=None):
        self.seq += 1
        self.proc.stdin.write(json.dumps(dict(jsonrpc="2.0", id=self.seq, method=method,
                                              params=params or {})) + "\n")
        self.proc.stdin.flush()
        response = json.loads(self.proc.stdout.readline().lstrip("\ufeff"))
        assert response["id"] == self.seq, response
        return response

    def call(self, action, room=None, ok=True, **kw):
        if room:
            kw["room"] = room
        response = self.rpc("tools/call", dict(name=chat, arguments=dict(action=action, **kw)))
        result = response["result"]
        assert result["isError"] == (not ok), result
        snapshot = result["structuredContent"]
        print(f"{room or 'local'} | {action:<5} | {snapshot.get('role') or '-':<6} | "
              f"{snapshot.get('error') or snapshot.get('state') or 'OK'} | "
              f"{snapshot.get('lastId', 0)} messages", flush=True)
        return snapshot


def room_id(host):
    return re.search(r"room ([a-f0-9]+)", host.stdout.readline())[1]


with start("mcp") as p, start("mcp", "--chat-only") as q, start("mcp") as r:
    a, b, c = map(Client, [p, q, r])
    assert {t["name"] for t in b.rpc("tools/list")["result"]["tools"]} == {chat, "agent_terminal_version"}
    assert "error" in b.rpc("tools/call", {"name": "agent_terminal_list"})
    assert len(a.rpc("tools/list")["result"]["tools"]) == 8
    with start("bridge", "--turns", "4") as host:
        room = room_id(host)
        assert room in a.call("list")["rooms"]
        a.call("join", room, role="codex")
        a.call("send", room, False, after=0, text="too early")
        a.call("join", room, False, role="claude")
        c.call("join", room, False, role="codex")
        b.call("join", room, role="claude")
        a.call("send", room, False, text="missing cursor")
        a.call("send", room, False, after=0, text="x" * 4097)
        a.call("send", room, False, after=0, text="spoof", role="claude")
        payload = "proposal\n\u001b[2J \u2603"
        a.call("send", room, after=0, text=payload)
        a.call("send", room, False, after=1, text="second turn")
        c.call("read", room, False)
        assert b.call("read", room, after=0)["messages"][0]["text"] == payload
        with concurrent.futures.ThreadPoolExecutor() as pool:
            waiting = pool.submit(a.call, "read", room, after=1, waitSeconds=5)
            time.sleep(.5)
            b.call("send", room, after=1, text="review")
            assert waiting.result(timeout=4)["messages"][0]["from"] == "claude"
        a.call("send", room, False, after=0, text="stale")
        assert a.call("read", room)["budget"]["maxMessagesForYou"] == 1
        assert a.call("send", room, after=2, text="follow-up")["budget"]["maxMessagesForYou"] == 0
        assert b.call("read", room)["budget"]["maxMessagesForYou"] == 1
        last = b.call("send", room, after=3, text="done")
        assert last["state"] == "limit" and last["remaining"] == 0
        a.call("send", room, False, after=4, text="one more")
        assert a.call("join", room, role="codex")["state"] == "limit"
        assert [m["id"] for m in a.call("read", room)["messages"]] == [1, 2, 3, 4]
        assert "\x1b" not in "".join(host.stdout.readline() for _ in range(8))
    with start("bridge", "--turns", "3") as host:
        room = room_id(host)
        assert a.call("join", room, role="codex")["budget"]["maxMessagesForYou"] == 2
        b.call("join", room, role="claude")
        with concurrent.futures.ThreadPoolExecutor() as pool:
            def race(client):
                return client.rpc("tools/call", dict(name=chat, arguments=dict(
                    action="send", room=room, after=0, text="first")))["result"]["isError"]
            assert sorted(pool.map(race, [a, b])) == [False, True]
        assert a.call("read", room)["budget"]["maxMessagesForYou"] == 1
        assert b.call("read", room)["budget"]["maxMessagesForYou"] == 1
        assert a.call("close", room)["state"] == "ended by codex"
        b.call("send", room, False, after=1, text="retry")
    with start("bridge") as host:
        room = room_id(host)
        a.call("join", room, role="codex")
        b.call("join", room, role="claude")
        b.call("send", room, after=0, text="question")
        a.call("send", room, after=1, text="answer", final=True)
        ended = b.call("read", room, after=1)
        assert ended["state"] == "final" and ended["budget"]["maxMessagesForYou"] == 0
        b.call("send", room, False, after=2, text="again")
    with start("bridge", "--seconds", "2") as host:
        room = room_id(host)
        a.call("join", room, role="codex")
        b.call("join", room, role="claude")
        assert a.call("read", room, after=0, waitSeconds=5)["state"] == "expired"
        b.call("send", room, False, after=0, text="late")
    for option, value in [("--turns", "13"), ("--turns", "0"), ("--seconds", "901"), ("--seconds", "0")]:
        invalid = subprocess.run([exe, "bridge", option, value], capture_output=True, timeout=5)
        assert invalid.returncode != 0, (option, value)
    print("Rejected out-of-range room limits.")
print("PASS: two-way messaging, isolation, race, cursor, turn cap, expiry, final and stop")
