"""Only a verified local launch may request shutdown, with a separate path for editor quit."""
import json
import os
import signal
from unittest.mock import Mock

import pytest
from starlette.requests import Request

from core.config import config


@pytest.fixture
def server(monkeypatch):
    # Importing main at test collection time changes the process-wide logging setup.
    import main

    monkeypatch.setattr(main, "_unity_instance_token", "launch-token")
    monkeypatch.setattr(main, "_plugin_registry", Mock(stopping=False))
    return main


@pytest.fixture
def routes(server, monkeypatch):
    monkeypatch.setattr(config, "http_remote_hosted", False)
    monkeypatch.setattr(config, "transport_mode", "http")
    monkeypatch.setattr(signal, "getsignal", lambda _: Mock())
    monkeypatch.setattr(signal, "raise_signal", Mock())
    handlers = {}
    app = Mock()
    app.custom_route.side_effect = lambda path, methods: lambda fn: handlers.setdefault(path, fn)
    server._register_shutdown_routes(app)
    return handlers


def request(path, host="127.0.0.1", token="launch-token", project="aaaa", session="s1"):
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
async def test_untrusted_request_does_not_reach_registry(server, routes, path, host, token):
    assert (await routes[path](request(path, host, token))).status_code == 403
    server._plugin_registry.request_quit.assert_not_called()
    signal.raise_signal.assert_not_called()


@pytest.mark.asyncio
@pytest.mark.parametrize("path", [STOP, QUIT])
async def test_remote_or_unmanaged_server_cannot_be_stopped(server, routes, path, monkeypatch):
    monkeypatch.setattr(config, "http_remote_hosted", True)
    assert (await routes[path](request(path))).status_code == 403
    monkeypatch.setattr(config, "http_remote_hosted", False)
    monkeypatch.setattr(server, "_unity_instance_token", "")
    assert (await routes[path](request(path))).status_code == 403
    signal.raise_signal.assert_not_called()


@pytest.mark.asyncio
@pytest.mark.parametrize("handler", [signal.SIG_DFL, signal.default_int_handler])
async def test_requires_installed_shutdown_handler(routes, handler, monkeypatch):
    monkeypatch.setattr(signal, "getsignal", lambda _: handler)
    assert (await routes[STOP](request(STOP))).status_code == 503
    signal.raise_signal.assert_not_called()


@pytest.mark.asyncio
@pytest.mark.parametrize("project,session", [(None, "s1"), ("default", "s1"), ("aaaa", None)])
async def test_incomplete_quit_never_becomes_a_manual_stop(server, routes, project, session):
    response = await routes[QUIT](request(QUIT, project=project, session=session))
    assert response.status_code == 400
    assert response.background is None
    server._plugin_registry.request_quit.assert_not_called()


@pytest.mark.asyncio
async def test_obsolete_session_cannot_quit(server, routes):
    server._plugin_registry.request_quit.return_value = False
    response = await routes[QUIT](request(QUIT))
    assert response.status_code == 409
    assert response.background is None
    signal.raise_signal.assert_not_called()


@pytest.mark.asyncio
async def test_manual_and_automatic_shutdown_send_one_signal_after_response(server, routes):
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
