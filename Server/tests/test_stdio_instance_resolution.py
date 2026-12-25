"""Stdio instance-resolution guard tests.

Regression coverage for #1023: the stdio connection pool used to silently
route an unbound session (no unity_instance, no default) to the most-recently
heartbeated editor, letting one project's session retarget another. The pool
now refuses to guess when 2+ instances are connected, mirroring the HTTP
"multiple connected, no active set" guard.
"""

from datetime import datetime, timedelta

import pytest

from models.models import UnityInstanceInfo
from transport.legacy.unity_connection import UnityConnectionPool


def _instance(name: str, port: int, heartbeat: datetime | None) -> UnityInstanceInfo:
    return UnityInstanceInfo(
        id=f"{name}@{name.lower()}hash",
        name=name,
        path=f"/path/{name}",
        hash=f"{name.lower()}hash",
        port=port,
        status="running",
        last_heartbeat=heartbeat,
    )


def test_resolve_none_with_single_instance_selects_it():
    """Sole connected instance is unambiguous and selected without a hint."""
    pool = UnityConnectionPool()
    only = _instance("Solo", 6400, datetime.now())

    resolved = pool._resolve_instance_id(None, [only])

    assert resolved.id == only.id


def test_resolve_none_with_multiple_instances_raises():
    """2+ instances and nothing pinned must error instead of guessing (#1023)."""
    pool = UnityConnectionPool()
    now = datetime.now()
    newer = _instance("Newer", 6400, now)
    older = _instance("Older", 6401, now - timedelta(seconds=30))

    with pytest.raises(ConnectionError, match="Multiple Unity instances"):
        pool._resolve_instance_id(None, [newer, older])


def test_resolve_none_does_not_fall_back_to_most_recent_heartbeat():
    """The guard must not leak the most-recently-heartbeated id into the error.

    Proves we no longer auto-pick sorted_instances[0]; both ids are offered as
    explicit choices rather than one being silently returned.
    """
    pool = UnityConnectionPool()
    now = datetime.now()
    newer = _instance("Newer", 6400, now)
    older = _instance("Older", 6401, now - timedelta(seconds=30))

    with pytest.raises(ConnectionError) as exc_info:
        pool._resolve_instance_id(None, [newer, older])

    message = str(exc_info.value)
    assert newer.id in message
    assert older.id in message


def test_resolve_none_with_default_instance_still_works():
    """An explicit default short-circuits the multi-instance guard."""
    pool = UnityConnectionPool()
    pool._default_instance_id = "Newer@newerhash"
    now = datetime.now()
    newer = _instance("Newer", 6400, now)
    older = _instance("Older", 6401, now - timedelta(seconds=30))

    resolved = pool._resolve_instance_id(None, [newer, older])

    assert resolved.id == "Newer@newerhash"


def test_resolve_explicit_identifier_unaffected_by_guard():
    """Explicit selection still resolves even with multiple instances."""
    pool = UnityConnectionPool()
    now = datetime.now()
    newer = _instance("Newer", 6400, now)
    older = _instance("Older", 6401, now - timedelta(seconds=30))

    resolved = pool._resolve_instance_id("Older@olderhash", [newer, older])

    assert resolved.id == "Older@olderhash"


def test_resolve_no_instances_raises_distinct_error():
    """No instances at all still raises the "none found" error, not the guard."""
    pool = UnityConnectionPool()

    with pytest.raises(ConnectionError, match="No Unity Editor instances found"):
        pool._resolve_instance_id(None, [])


@pytest.mark.asyncio
async def test_stdio_default_is_not_overridden_by_a_surviving_editor(monkeypatch: pytest.MonkeyPatch) -> None:
    from fastmcp import Client, Context, FastMCP
    from core.config import config
    from transport.legacy import unity_connection
    from transport.unity_instance_middleware import UnityInstanceMiddleware

    first = _instance("First", 6400, None)
    other = _instance("Other", 6401, None)
    visible = [first]
    monkeypatch.setattr(config, "transport_mode", "stdio")
    monkeypatch.setenv("UNITY_MCP_DEFAULT_INSTANCE", first.id)
    pool = UnityConnectionPool()
    monkeypatch.setattr(unity_connection, "get_unity_connection_pool", lambda: pool)
    monkeypatch.setattr(pool, "discover_all_instances", lambda **kwargs: visible)
    server = FastMCP("stdio-routing")
    server.add_middleware(UnityInstanceMiddleware())

    @server.tool
    async def target(ctx: Context) -> str:
        return pool._resolve_instance_id(await ctx.get_state("unity_instance"), visible).id

    async with Client(server) as client:
        assert (await client.call_tool("target", {})).data == first.id
        visible.append(other)
        assert (await client.call_tool("target", {})).data == first.id
        visible.remove(first)
        result = await client.call_tool("target", {}, raise_on_error=False)
        assert result.is_error and first.id in result.content[0].text
        assert (await client.call_tool("target", {"unity_instance": other.id})).data == other.id
