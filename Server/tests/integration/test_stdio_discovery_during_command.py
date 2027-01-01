"""Instance discovery must not cut off a command that is waiting for its reply (#1574).

Unity's stdio bridge serves one client: a new connection closes the previous one. Probing the
port while a command was running lost the reply, and the retry made Unity run the command twice.
"""

import json
import socket
import struct
import threading
import time
from pathlib import Path
from unittest.mock import AsyncMock, Mock, patch

import pytest

from transport.legacy import unity_connection
from transport.legacy.port_discovery import PortDiscovery
from transport.legacy.stdio_port_registry import StdioPortRegistry
from transport.legacy.unity_connection import UnityConnectionPool


class SingleClientBridge:
    """Behaves like StdioBridgeHost.cs: a new connection closes the older ones."""

    def __init__(self) -> None:
        self.commands: list[str] = []
        self.command_started = threading.Event()
        self.finish_command = threading.Event()
        self._closed = False
        self._clients: list[socket.socket] = []
        self._server = socket.create_server(("127.0.0.1", 0))
        self.port: int = self._server.getsockname()[1]
        threading.Thread(target=self._accept, daemon=True).start()

    def close(self) -> None:
        self._closed = True
        self._server.close()
        self._drop(self._clients)

    @staticmethod
    def _drop(clients: list[socket.socket]) -> None:
        for client in clients:
            try:
                client.shutdown(socket.SHUT_RDWR)
            except OSError:
                pass
            client.close()

    def _accept(self) -> None:
        while True:
            try:
                client, _ = self._server.accept()
            except OSError:
                return
            if self._closed:  # closing the listener does not wake accept() on every platform
                client.close()
                return
            older, self._clients = self._clients, [client]
            client.sendall(b"WELCOME UNITY-MCP 1 FRAMING=1\n")
            self._drop(older)
            threading.Thread(target=self._serve, args=(client,), daemon=True).start()

    def _serve(self, client: socket.socket) -> None:
        reader = client.makefile("rb")
        try:
            while header := reader.read(8):
                payload = reader.read(struct.unpack(">Q", header)[0])
                if payload == b"ping":
                    result = {"message": "pong"}
                else:
                    self.commands.append(json.loads(payload)["type"])
                    self.command_started.set()
                    self.finish_command.wait(10)
                    result = {"success": True}
                reply = json.dumps({"status": "success", "result": result}, separators=(",", ":")).encode()
                client.sendall(struct.pack(">Q", len(reply)) + reply)
        except OSError:
            pass


@pytest.fixture
def bridge(tmp_path, monkeypatch):
    monkeypatch.setenv("UNITY_MCP_STATUS_DIR", str(tmp_path))
    monkeypatch.setenv("HOME", str(tmp_path))
    monkeypatch.setenv("USERPROFILE", str(tmp_path))
    monkeypatch.delenv("UNITY_MCP_DEFAULT_INSTANCE", raising=False)
    bridge = SingleClientBridge()
    (tmp_path / "unity-mcp-status-abc123.json").write_text(
        json.dumps({"unity_port": bridge.port, "project_path": "C:/Demo/Assets"}))
    yield bridge
    bridge.finish_command.set()
    bridge.close()


@pytest.mark.parametrize("discover", [
    lambda pool: pool.discover_all_instances(force_refresh=True),
    lambda pool: StdioPortRegistry().get_instances(force_refresh=True),
], ids=["pool", "registry"])
def test_discovery_leaves_running_command_alone(bridge, monkeypatch, discover):
    pool = UnityConnectionPool()
    monkeypatch.setattr(unity_connection, "_unity_connection_pool", pool)
    connection = pool.get_connection()
    results: list = []
    worker = threading.Thread(
        target=lambda: results.append(connection.send_command("manage_gameobject", {"action": "create"})))
    worker.start()
    assert bridge.command_started.wait(5)

    instances = discover(pool)
    bridge.finish_command.set()
    worker.join(15)

    assert bridge.commands == ["manage_gameobject"], "Unity ran the command more than once"
    assert results == [{"success": True}]
    assert [instance.id for instance in instances] == ["Demo@abc123"]


def test_discovery_drops_instance_once_unity_closes_the_connection(bridge):
    pool = UnityConnectionPool()
    connection = pool.get_connection()
    assert connection.is_connected()

    bridge.close()
    deadline = time.monotonic() + 5
    while connection.is_connected() and time.monotonic() < deadline:
        time.sleep(0.01)

    assert not connection.is_connected()
    assert pool.discover_all_instances(force_refresh=True) == []


def test_is_connected_does_not_race_with_connect(bridge: SingleClientBridge) -> None:
    """Discovery must skip a busy connection even before the socket exists."""
    conn = unity_connection.UnityConnection(port=bridge.port)
    dial = socket.create_connection
    seen: list[bool] = []

    def check_during_dial(address: tuple[str, int], timeout: float) -> socket.socket:
        check = threading.Thread(target=lambda: seen.append(conn.is_connected()))
        check.start()
        check.join(3)
        assert seen == [True]
        return dial(address, timeout)

    with patch.object(socket, "create_connection", check_during_dial):
        assert conn.connect()
    conn.disconnect()


@pytest.mark.asyncio
@pytest.mark.parametrize("command,params,can_retry", [
    ("manage_gameobject", {"action": "create"}, False),
    ("batch_execute", {"commands": []}, False),
    ("get_custom_tool", {}, False),
    ("manage_script", {"action": "read"}, True),
])
async def test_lost_reply_retries_only_known_reads(
    bridge: SingleClientBridge, monkeypatch: pytest.MonkeyPatch, command: str, params: dict, can_retry: bool,
) -> None:
    conn = UnityConnectionPool().get_connection()
    bridge.finish_command.set()
    receive = conn.receive_full_response

    def lose_reply(sock: socket.socket) -> bytes:
        assert json.loads(receive(sock))["result"]["success"]
        monkeypatch.setattr(conn, "receive_full_response", receive)
        raise ConnectionResetError("lost reply")

    monkeypatch.setattr(conn, "receive_full_response", lose_reply)
    monkeypatch.setattr(unity_connection, "get_unity_connection", lambda _: conn)
    monkeypatch.setattr(unity_connection, "_resync_tools_after_reconnect", AsyncMock())
    result = await unity_connection.async_send_command_with_retry(command, params)
    assert result["success"] is can_retry
    assert bridge.commands == ([command, command] if can_retry else [command])
    if not can_retry:
        assert result["data"]["reason"] == "outcome_unknown"
        assert not result.get("hint")


def test_explicit_unity_error_is_terminal(bridge: SingleClientBridge, monkeypatch: pytest.MonkeyPatch) -> None:
    conn = UnityConnectionPool().get_connection()
    bridge.finish_command.set()
    receive = conn.receive_full_response

    def reject(sock: socket.socket) -> bytes:
        receive(sock)
        return b'{"status":"error","error":"Cannot reload scene"}'

    monkeypatch.setattr(conn, "receive_full_response", reject)
    result = unity_connection.send_command_with_retry("manage_scene", {"action": "load"}, _connection=conn)
    assert not result.success and result.error == "Cannot reload scene"
    assert bridge.commands == ["manage_scene"]


def test_write_retries_local_preflight_but_never_a_tool_result() -> None:
    conn = Mock()
    preflight = unity_connection.MCPResponse(
        success=False, hint="retry", data={"reason": "reloading", "retry_after_ms": 1},
    )
    result = {"success": False, "message": "reload failed", "data": {"reason": "reloading"}}
    conn.send_command.side_effect = [preflight, result]
    assert unity_connection.send_command_with_retry("custom_tool", {}, _connection=conn) == result
    assert conn.send_command.call_count == 2


def test_retry_never_follows_a_port_to_another_project(bridge, tmp_path, monkeypatch):
    conn = UnityConnectionPool().get_connection()
    bridge.finish_command.set()
    receive = conn.receive_full_response

    def lose_reply(sock):
        receive(sock)
        # The read can be retried, but only against the original project.
        (tmp_path / "unity-mcp-status-abc123.json").rename(tmp_path / "unity-mcp-status-def456.json")
        monkeypatch.setattr(conn, "receive_full_response", receive)
        raise ConnectionResetError("lost reply")

    monkeypatch.setattr(conn, "receive_full_response", lose_reply)
    with pytest.raises(ConnectionError):
        conn.send_command("get_editor_state", {}, max_attempts=1)
    assert bridge.commands == ["get_editor_state"]


def test_scan_sees_connection_opened_after_discovery_started(bridge, monkeypatch):
    pool = UnityConnectionPool()
    pool.discover_all_instances()  # Cache the target before the overlapping scan.
    scan = PortDiscovery.discover_all_unity_instances
    connection = None

    def open_before_scan(**kwargs):
        nonlocal connection
        monkeypatch.setattr(PortDiscovery, "discover_all_unity_instances", scan)
        connection = pool.get_connection()
        return scan(**kwargs)

    monkeypatch.setattr(PortDiscovery, "discover_all_unity_instances", open_before_scan)
    pool.discover_all_instances(force_refresh=True)
    assert connection.is_connected()


def test_unbound_editor_cannot_claim_another_editors_port(bridge: SingleClientBridge, tmp_path: Path) -> None:
    other = tmp_path / "unity-mcp-status-def456.json"
    for reason in ("starting", "port_busy", "start_failed", "stopped"):
        other.write_text(json.dumps({
            "unity_port": bridge.port, "project_path": "C:/Other/Assets",
            "reason": reason, "reloading": reason == "port_busy",
            "last_heartbeat": "2099-01-01T00:00:00Z",
        }))
        assert [i.id for i in PortDiscovery.discover_all_unity_instances()] == ["Demo@abc123"]
        assert StdioPortRegistry().get_instance("Other@def456") is None


def test_handshake_rechecks_port_owner_even_if_old_status_remains(bridge, tmp_path, monkeypatch):
    pool = UnityConnectionPool()
    pool.discover_all_instances()
    connect = socket.create_connection

    def change_owner(*args, **kwargs):
        sock = connect(*args, **kwargs)
        # The old file has no heartbeat. The new owner reports one in UTC.
        (tmp_path / "unity-mcp-status-def456.json").write_text(json.dumps({
            "unity_port": bridge.port, "project_path": "C:/Other/Assets",
            "last_heartbeat": "2099-01-01T00:00:00Z",
        }))
        return sock

    monkeypatch.setattr(socket, "create_connection", change_owner)
    with pytest.raises(ConnectionError):
        pool.get_connection("Demo@abc123")
    assert not bridge.commands


@pytest.mark.asyncio
async def test_cached_reload_returns_retry_without_reconnecting(
    bridge: SingleClientBridge, tmp_path: Path, monkeypatch: pytest.MonkeyPatch,
) -> None:
    pool = UnityConnectionPool()
    monkeypatch.setattr(unity_connection, "_unity_connection_pool", pool)
    conn = pool.get_connection()
    (tmp_path / "unity-mcp-status-abc123.json").write_text('{"reloading":true}')
    assert unity_connection._is_reloading_response(conn.send_command("get_editor_state", {}))

    with patch.object(socket, "create_connection", side_effect=ConnectionRefusedError) as dial:
        response = await unity_connection.async_send_command_with_retry("get_editor_state", {}, max_retries=0)
    dial.assert_not_called()
    assert response.hint == "retry"
    assert conn.sock is None


def test_handshake_checks_the_socket_even_if_retry_updates_cached_port(
    bridge: SingleClientBridge, tmp_path: Path, monkeypatch: pytest.MonkeyPatch,
) -> None:
    conn = UnityConnectionPool().get_connection()
    conn.disconnect()
    bridge.finish_command.set()

    def move_during_handshake(sock: socket.socket) -> None:
        # Simulate a concurrent retry publishing the new port after the dial.
        conn.port = sock.getpeername()[1] - 1
        (tmp_path / "unity-mcp-status-abc123.json").write_text(
            json.dumps({"unity_port": conn.port, "project_path": "C:/Demo/Assets"}))

    monkeypatch.setattr(conn, "_prepare_socket", move_during_handshake)
    with pytest.raises(ConnectionError):
        conn.send_command("manage_gameobject", {"action": "create"}, max_attempts=0)
    assert not bridge.commands


def test_create_expiring_during_handshake_is_not_sent(bridge: SingleClientBridge) -> None:
    conn = unity_connection.UnityConnection(port=bridge.port)
    bridge.finish_command.set()
    with (
        socket.create_connection((conn.host, conn.port), timeout=2) as sock,
        patch.object(unity_connection, "time", wraps=time) as clock,
    ):
        client = Mock(wraps=sock)
        clock.monotonic.return_value = 10.0

        def handshake(size: int, flags: int = 0) -> bytes:
            clock.monotonic.return_value = 12.0
            return sock.recv(size, flags)

        client.recv.side_effect = handshake
        with patch.object(socket, "create_connection", return_value=client), pytest.raises(TimeoutError):
            conn.send_command("manage_gameobject", {"action": "create"}, max_attempts=0, deadline=11.0)
        client.sendall.assert_not_called()


@pytest.mark.parametrize("explicit", [False, True])
def test_unrelated_reload_cannot_block_selected_editor(bridge, tmp_path, monkeypatch, explicit):
    # The home registry and the selected registry both contain unrelated reloads.
    home = tmp_path / ".unity-mcp"
    home.mkdir()
    target = tmp_path / "unity-mcp-status-abc123.json"
    for folder in (home, tmp_path):
        (folder / "unity-mcp-status-other.json").write_text('{"reloading":true}')
    bridge.finish_command.set()
    if explicit:
        conn = unity_connection.UnityConnection(port=bridge.port, status_file=target)
        monkeypatch.setattr(unity_connection.stdio_port_registry, "get_port",
                            lambda *_: pytest.fail("direct probe must stay on the selected port"))
    else:
        conn = UnityConnectionPool().get_connection("Demo@abc123")
    try:
        assert conn.send_command("get_project_info", {}, max_attempts=0) == {"success": True}
        assert bridge.commands == ["get_project_info"]
        target.write_text('{"reloading":true}')
        assert unity_connection._is_reloading_response(conn.send_command("get_project_info", {}))
        assert bridge.commands == ["get_project_info"]
    finally:
        conn.disconnect()


@pytest.mark.parametrize("reply", [b"null", b"[]", b'"text"'])
def test_probe_rejects_non_object_envelopes(bridge, tmp_path, monkeypatch, reply):
    conn = unity_connection.UnityConnection(port=bridge.port)
    bridge.finish_command.set()
    monkeypatch.setattr(conn, "receive_full_response", lambda *_: reply)
    try:
        with pytest.raises(ValueError, match="JSON object"):
            conn.send_command("get_project_info", {}, max_attempts=0)
    finally:
        conn.disconnect()
