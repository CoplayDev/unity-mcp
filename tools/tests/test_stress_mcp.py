"""Test stress client behavior without opening a real Unity connection."""
import asyncio
import hashlib
import io
import json
from pathlib import Path
import sys
from unittest.mock import AsyncMock, Mock

import pytest

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import stress_mcp as stress


def test_status_port_is_scoped_to_the_requested_project(tmp_path, monkeypatch):
    monkeypatch.setenv("UNITY_MCP_STATUS_DIR", str(tmp_path))
    status = tmp_path / "unity-mcp-status-a.json"
    status.write_text('{"unity_port": 6500, "project_path": "/Example"}')
    assert stress.discover_port("/Example") == 6500
    assert stress.discover_port("/Other") == 6400


@pytest.mark.asyncio
async def test_handshake_and_ping_frame():
    wire = io.BytesIO()
    wire.drain = AsyncMock()
    await stress.write_frame(wire, stress.make_ping_frame())
    wire.drain.assert_awaited_once()
    assert wire.getvalue() == b"\x00\x00\x00\x00\x00\x00\x00\x04ping"

    reader = asyncio.StreamReader()
    reader.feed_data(b"WELCOME UNITY-MCP 1 FRAMING=1\n" + wire.getvalue() + b"UNKNOWN\n")
    reader.feed_eof()
    await stress.do_handshake(reader)
    assert await stress.read_frame(reader) == b"ping"
    with pytest.raises(ConnectionError):
        await stress.do_handshake(reader)
    with pytest.raises(ConnectionError):
        await stress.read_frame(reader)


@pytest.mark.asyncio
async def test_disconnects_back_off_without_sleeping(monkeypatch):
    clock = Mock()
    clock.time.side_effect = [0] * 9 + [1]
    monkeypatch.setattr(stress, "time", clock)
    monkeypatch.setattr(asyncio, "open_connection", AsyncMock(side_effect=ConnectionError))
    sleep = AsyncMock()
    monkeypatch.setattr(asyncio, "sleep", sleep)
    stats = {"disconnects": 0, "errors": 0}
    await stress.client_loop(0, "localhost", 6400, 1, stats)
    delays = [call.args[0] for call in sleep.await_args_list if call.args[0] > 0]
    assert stats == {"disconnects": 9, "errors": 0}
    assert delays[:2] == pytest.approx([0.2, 0.3])
    assert delays[-2:] == [2.0, 2.0]


@pytest.mark.asyncio
async def test_reload_churn_reads_each_target_before_applying_guarded_edits(tmp_path, monkeypatch):
    assets = tmp_path / "Assets"
    assets.mkdir()
    for name in ("A.cs", "B.cs"):
        (assets / name).touch()
    # Finish after the first storm, without coupling the clock to marker creation.
    sleep = AsyncMock()
    monkeypatch.setattr(asyncio, "sleep", sleep)
    monkeypatch.setattr(stress, "time", Mock(time=lambda: sleep.await_count))
    writer = Mock(wait_closed=AsyncMock())
    monkeypatch.setattr(asyncio, "open_connection", AsyncMock(return_value=(None, writer)))
    monkeypatch.setattr(stress, "do_handshake", AsyncMock())
    monkeypatch.setattr(stress, "read_frame", AsyncMock(return_value=b'{"success":true,"data":{"contents":"code"}}'))
    send = AsyncMock()
    monkeypatch.setattr(stress, "write_frame", send)
    stats = {}
    await stress.reload_churn_task(str(tmp_path), 1, str(assets / "A.cs"), "localhost", 6400, stats, storm_count=2)
    assert stats["applies"] == 2
    payloads = [json.loads(call.args[1]) for call in send.await_args_list]
    assert len(payloads) == 4 and all(p["type"] == "manage_script" for p in payloads)
    requests = [p["params"] for p in payloads]
    assert {r["name"] for r in requests} == {"A", "B"}
    for seq, (read, edit) in enumerate(zip(requests[::2], requests[1::2])):
        assert read["action"] == "read" and edit["action"] == "apply_text_edits"
        assert read["name"] == edit["name"]
        assert read["path"] == edit["path"] == "Assets"
        assert edit["precondition_sha256"] == hashlib.sha256(b"code").hexdigest()
        assert edit["edits"][0]["newText"].startswith(f"\n// MCP_STRESS seq={seq} ")
