"""Connection resilience when a domain reload leaves the Unity socket half-open."""
from __future__ import annotations

import json
import socket
import threading
import time
from pathlib import Path
from unittest.mock import Mock

import pytest

from core.config import config
import transport.legacy.unity_connection as uc
from models.models import UnityInstanceInfo
from transport.legacy.stdio_port_registry import StdioPortRegistry
from transport.legacy.unity_connection import UnityConnection


def _start_silent_bridge():
    """Accept and handshake, then never answer (a wedged half-open bridge)."""
    srv = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    srv.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    srv.bind(("127.0.0.1", 0))
    srv.listen(8)
    port = srv.getsockname()[1]
    accepted: list[socket.socket] = []
    stop = threading.Event()

    def serve():
        srv.settimeout(0.5)
        while not stop.is_set():
            try:
                client, _ = srv.accept()
            except socket.timeout:
                continue
            except OSError:
                break
            accepted.append(client)
            try:
                client.sendall(b"WELCOME UNITY-MCP 1 FRAMING=1\n")
            except OSError:
                pass

    threading.Thread(target=serve, daemon=True).start()
    return srv, port, stop, accepted


def _write_reloading_status(tmp_path):
    status_dir = Path(tmp_path) / ".unity-mcp"
    status_dir.mkdir(parents=True, exist_ok=True)
    (status_dir / "unity-mcp-status-deadbeef.json").write_text(
        json.dumps({"reloading": True, "reason": "reloading", "project_path": "x"})
    )


@pytest.fixture
def silent_bridge(monkeypatch, tmp_path):
    srv, port, stop, accepted = _start_silent_bridge()
    monkeypatch.setattr(uc.Path, "home", lambda: Path(tmp_path))
    monkeypatch.setattr(uc.stdio_port_registry, "get_port", lambda instance_id=None: port)
    monkeypatch.setattr(uc.stdio_port_registry, "get_instance", lambda instance_id: None)
    monkeypatch.setattr(config, "connection_timeout", 1.0)
    monkeypatch.setattr(config, "command_total_timeout", 2.0, raising=False)
    try:
        yield port
    finally:
        stop.set()
        try:
            srv.close()
        except OSError:
            pass
        for client in accepted:
            try:
                client.close()
            except OSError:
                pass


def test_send_command_against_wedged_socket_is_bounded(silent_bridge, monkeypatch):
    """A connection_timeout longer than the total budget must not let a single blocking
    recv overrun the ceiling: the deadline caps each recv, so the call still stops near
    command_total_timeout rather than connection_timeout."""
    monkeypatch.setattr(config, "connection_timeout", 5.0)
    conn = UnityConnection(port=silent_bridge, instance_id="Repro@deadbeef")
    start = time.monotonic()
    with pytest.raises(TimeoutError, match="exceeded total deadline"):
        conn.send_command("get_editor_state", {})
    assert time.monotonic() - start < 4.0


def test_send_command_with_retry_is_bounded_by_deadline(silent_bridge, tmp_path, monkeypatch):
    """The reload-wait loop honours command_total_timeout, not just max_wait_s."""
    conn = UnityConnection(port=silent_bridge, instance_id="Repro@deadbeef")
    monkeypatch.setattr(uc, "get_unity_connection", lambda instance_id=None: conn)
    _write_reloading_status(tmp_path)

    start = time.monotonic()
    resp = uc.send_command_with_retry("get_editor_state", {}, instance_id="Repro@deadbeef")
    assert time.monotonic() - start < 6.0
    assert uc._extract_response_reason(resp) == "reloading"


def test_reload_signal_drops_socket_for_fresh_reconnect(silent_bridge, tmp_path):
    """A 'reloading' status drops the socket so the next command reconnects."""
    conn = UnityConnection(port=silent_bridge, instance_id="Repro@deadbeef")
    assert conn.connect() is True
    assert conn.sock is not None
    _write_reloading_status(tmp_path)

    response = conn.send_command("get_editor_state", {})
    assert conn.sock is None
    assert uc._extract_response_reason(response) == "reloading"


@pytest.mark.parametrize("discovery_error", [False, True])
def test_pinned_connection_does_not_retry_another_editors_port(
    monkeypatch: pytest.MonkeyPatch, tmp_path: Path, discovery_error: bool,
) -> None:
    conn = UnityConnection(port=6400, instance_id="First@123")
    attempts = []

    def discover(*, force_refresh: bool) -> list[UnityInstanceInfo]:
        if discovery_error:
            raise OSError("registry unavailable")
        return [UnityInstanceInfo(id="Second@456", name="Second", hash="456",
                                  path="/second", port=6400, status="running")]

    def fail_connect(*args) -> bool:
        attempts.append(conn.port)
        return False

    monkeypatch.setattr(uc.Path, "home", lambda: tmp_path)
    monkeypatch.setattr(uc.time, "sleep", lambda _: None)
    monkeypatch.setattr(conn, "connect", fail_connect)
    monkeypatch.setattr(uc.stdio_port_registry, "get_instances", discover)
    monkeypatch.setattr(uc.stdio_port_registry, "get_instance", lambda instance_id: None)
    monkeypatch.setattr(uc.stdio_port_registry, "get_port", lambda instance_id: 6401)
    with pytest.raises(ConnectionError):
        conn.send_command("get_editor_state", {}, max_attempts=2)
    assert attempts == [6400]


def test_pool_checks_project_before_first_command_and_after_reconnect(
    monkeypatch: pytest.MonkeyPatch, tmp_path: Path,
) -> None:
    monkeypatch.setattr(uc.Path, "home", lambda: tmp_path)
    target = UnityInstanceInfo(
        id="A@123", name="A", path="/A/Assets", hash="123", port=6400, status="running")
    pool = uc.UnityConnectionPool()
    monkeypatch.setattr(pool, "discover_all_instances", lambda: [target])
    monkeypatch.setattr(uc.stdio_port_registry, "get_instances", lambda **kwargs: [])
    first = Mock()
    first.gettimeout.return_value = 1
    first.recv.return_value = b"WELCOME UNITY-MCP 1 FRAMING=1\n"
    monkeypatch.setattr(uc.socket, "create_connection", lambda *args: first)
    conn = pool.get_connection(target.id)
    monkeypatch.setattr(conn, "_ensure_live_connection", lambda: None)

    def reply(path: str) -> bytes:
        return json.dumps({"status": "success", "result": {
            "success": True, "data": {"assetsPath": path}}}).encode()

    ok = b'{"status":"success","result":{"success":true}}'
    receive = Mock(side_effect=[reply("/A/Assets"), ok, ok, reply("/B/Assets")])
    monkeypatch.setattr(conn, "receive_full_response", receive)
    for _ in range(2):
        assert conn.send_command("get_editor_state", {})["success"]
    assert receive.call_count == 3

    # The old discovery entry still points to the port now owned by B.
    conn.disconnect()
    other = Mock()
    other.gettimeout.return_value = 1
    other.recv.return_value = first.recv.return_value
    monkeypatch.setattr(uc.socket, "create_connection", lambda *args: other)
    result = pool.get_connection(target.id).send_command("refresh_unity", {}, max_attempts=0)
    assert not result.success and result.data["reason"] == "send_failed"
    other.sendall.assert_called_once()
    assert json.loads(other.sendall.call_args.args[0][8:])["type"] == "get_project_info"


def test_connection_failure_refreshes_cached_port_before_backoff(monkeypatch) -> None:
    instance_id = "Repro@deadbeef"
    discovered_port = 6400

    def discover_instances() -> list[UnityInstanceInfo]:
        return [
            UnityInstanceInfo(
                id=instance_id,
                name="Repro",
                path="/tmp/Repro/Assets",
                hash="deadbeef",
                port=discovered_port,
                status="running",
            )
        ]

    registry = StdioPortRegistry()
    monkeypatch.setattr(
        "transport.legacy.stdio_port_registry.PortDiscovery.discover_all_unity_instances",
        discover_instances,
    )
    monkeypatch.setattr(config, "port_registry_ttl", 60.0)

    assert registry.get_port(instance_id) == 6400
    discovered_port = 6401

    monkeypatch.setattr(uc, "stdio_port_registry", registry)
    conn = UnityConnection(port=6400, instance_id=instance_id)
    attempted_ports: list[int] = []
    ports_before_backoff: list[int] = []

    def fail_connect(connect_timeout: float | None = None) -> bool:
        attempted_ports.append(conn.port)
        return False

    monkeypatch.setattr(conn, "connect", fail_connect)
    monkeypatch.setattr(
        uc.time, "sleep", lambda _seconds: ports_before_backoff.append(conn.port)
    )

    with pytest.raises(ConnectionError, match="Could not connect to Unity"):
        conn.send_command("get_editor_state", {}, max_attempts=1)

    assert attempted_ports == [6400, 6401]
    assert ports_before_backoff == [6401]
