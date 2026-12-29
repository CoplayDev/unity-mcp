"""Only a verified local launch may request shutdown, with a separate path for editor quit."""
import json
import os
import signal
from collections.abc import Awaitable, Callable
from types import ModuleType
from unittest.mock import Mock

import pytest
from starlette.requests import Request
from starlette.responses import JSONResponse

from core.config import config
from transport.plugin_hub import InstanceSelectionRequiredError, PluginHub
from transport.plugin_registry import PluginRegistry

Routes = dict[str, Callable[[Request], Awaitable[JSONResponse]]]


@pytest.fixture
def server(monkeypatch: pytest.MonkeyPatch) -> ModuleType:
    # Importing main at test collection time changes the process-wide logging setup.
    import main

    monkeypatch.setattr(main, "_unity_instance_token", "launch-token")
    monkeypatch.setattr(main, "_plugin_registry", Mock(stopping=False))
    return main


@pytest.fixture
def routes(server: ModuleType, monkeypatch: pytest.MonkeyPatch) -> Routes:
    monkeypatch.setattr(config, "http_remote_hosted", False)
    monkeypatch.setattr(config, "transport_mode", "http")
    monkeypatch.setattr(signal, "getsignal", lambda _: Mock())
    monkeypatch.setattr(signal, "raise_signal", Mock())
    handlers = {}
    app = Mock()
    app.custom_route.side_effect = lambda path, methods: lambda fn: handlers.setdefault(path, fn)
    server._register_shutdown_routes(app)
    return handlers


def request(
    path: str, host: str = "127.0.0.1", token: str | None = "launch-token",
    project: str | None = "aaaa", session: str | None = "s1",
) -> Request:
    headers = {"x-unity-instance-token": token, "x-unity-project-hash": project, "x-unity-session-id": session}
    return Request({"type": "http", "method": "POST", "path": path, "client": (host, 1234),
                    "headers": [(k.encode(), v.encode()) for k, v in headers.items() if v is not None]})


STOP = "/_unity/shutdown"
QUIT = "/_unity/editor-quit"


@pytest.mark.asyncio
@pytest.mark.parametrize("path", [STOP, QUIT])
@pytest.mark.parametrize("host,token", [
    ("127.0.0.1", None), ("127.0.0.1", "wrong"), ("127.0.0.1", "\u00e9"),
    ("192.0.2.1", "launch-token"), ("unknown", "launch-token"),
])
async def test_untrusted_request_does_not_reach_registry(
    server: ModuleType, routes: Routes, path: str, host: str, token: str | None,
) -> None:
    assert (await routes[path](request(path, host, token))).status_code == 403
    server._plugin_registry.request_quit.assert_not_called()
    signal.raise_signal.assert_not_called()


@pytest.mark.asyncio
@pytest.mark.parametrize("path", [STOP, QUIT])
async def test_remote_or_unmanaged_server_cannot_be_stopped(
    server: ModuleType, routes: Routes, path: str, monkeypatch: pytest.MonkeyPatch,
) -> None:
    monkeypatch.setattr(config, "http_remote_hosted", True)
    assert (await routes[path](request(path))).status_code == 403
    monkeypatch.setattr(config, "http_remote_hosted", False)
    monkeypatch.setattr(server, "_unity_instance_token", "")
    assert (await routes[path](request(path))).status_code == 403
    signal.raise_signal.assert_not_called()


@pytest.mark.asyncio
@pytest.mark.parametrize("handler", [signal.SIG_DFL, signal.default_int_handler])
async def test_requires_installed_shutdown_handler(
    routes: Routes, handler: object, monkeypatch: pytest.MonkeyPatch,
) -> None:
    monkeypatch.setattr(signal, "getsignal", lambda _: handler)
    assert (await routes[STOP](request(STOP))).status_code == 503
    signal.raise_signal.assert_not_called()


@pytest.mark.asyncio
@pytest.mark.parametrize("project,session", [(None, "s1"), ("default", "s1"), ("aaaa", None)])
async def test_incomplete_quit_never_becomes_a_manual_stop(
    server: ModuleType, routes: Routes, project: str | None, session: str | None,
) -> None:
    response = await routes[QUIT](request(QUIT, project=project, session=session))
    assert response.status_code == 400
    assert response.background is None
    server._plugin_registry.request_quit.assert_not_called()


@pytest.mark.asyncio
async def test_obsolete_session_cannot_quit(server: ModuleType, routes: Routes) -> None:
    server._plugin_registry.request_quit.return_value = False
    response = await routes[QUIT](request(QUIT))
    assert response.status_code == 409
    assert response.background is None
    signal.raise_signal.assert_not_called()


@pytest.fixture
def registry(server: ModuleType, monkeypatch: pytest.MonkeyPatch) -> PluginRegistry:
    registry = PluginRegistry(managed=True)
    monkeypatch.setattr(server, "_plugin_registry", registry)
    monkeypatch.setattr(PluginHub, "_registry", registry)
    monkeypatch.setenv("UNITY_MCP_DISCONNECT_GRACE_S", "600")
    return registry


@pytest.mark.asyncio
@pytest.mark.parametrize("quit_first", [True, False])
async def test_confirmed_quit_restores_routing_to_the_surviving_editor(
    registry: PluginRegistry, routes: Routes, quit_first: bool,
) -> None:
    await registry.register("old", "A", "aaaa", "6000")
    await registry.register("s1", "A", "aaaa", "6000")
    await registry.register("s2", "B", "bbbb", "6000")
    if quit_first:
        assert (await routes[QUIT](request(QUIT))).status_code == 202
    await PluginHub._record_disconnect("s1")
    await registry.unregister("s1")
    if not quit_first:
        assert (await routes[QUIT](request(QUIT, session="old"))).status_code == 409
        with pytest.raises(InstanceSelectionRequiredError):
            await PluginHub._resolve_session_id(None)
        assert (await routes[QUIT](request(QUIT))).status_code == 202
    assert await PluginHub._resolve_session_id(None) == "s2"
    assert PluginHub._load_recent_disconnects() == {}


@pytest.mark.asyncio
async def test_quit_preserves_another_projects_reload_guard(registry: PluginRegistry, routes: Routes) -> None:
    await registry.register("s1", "A", "aaaa", "6000")
    await registry.register("s2", "B", "bbbb", "6000")
    for session in ("s1", "s2"):
        await PluginHub._record_disconnect(session)
        await registry.unregister(session)
    assert (await routes[QUIT](request(QUIT))).status_code == 202
    assert PluginHub.recently_disconnected_instances() == ["B@bbbb"]
    assert list(PluginHub._load_recent_disconnects()) == ["B@bbbb"]


@pytest.mark.asyncio
async def test_manual_and_automatic_shutdown_send_one_signal_after_response(
    server: ModuleType, routes: Routes,
) -> None:
    registry = server._plugin_registry
    registry.request_quit.return_value = True
    accepted = await routes[QUIT](request(QUIT))
    assert accepted.status_code == 202 and accepted.background is None
    project, session, on_idle = registry.request_quit.call_args.args
    assert (project, session) == ("aaaa", "s1")
    assert not registry.stopping
    first = await routes[STOP](request(STOP, "::1"))
    second = await routes[STOP](request(STOP))
    assert first.status_code == 202 and json.loads(first.body)["pid"] == os.getpid()
    signal.raise_signal.assert_not_called()
    await first.background()
    await second.background()
    on_idle()
    assert registry.stopping
    registry.cancel_quit.assert_called()
    signal.raise_signal.assert_called_once_with(signal.SIGINT)
