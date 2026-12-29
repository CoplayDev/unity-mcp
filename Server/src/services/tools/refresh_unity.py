from __future__ import annotations

import asyncio
import logging
import os
import time
from collections.abc import Awaitable, Callable
from typing import Annotated, Any, Literal

from fastmcp import Context
from mcp.types import ToolAnnotations

from models import MCPResponse
from services.custom_tool_service import get_user_id_from_context
from services.registry import mcp_for_unity_tool
from services.tools import get_unity_instance_from_context
import transport.unity_transport as unity_transport
import transport.legacy.unity_connection as _legacy_conn
from services.state.external_changes_scanner import external_changes_scanner
import services.resources.editor_state as editor_state

logger = logging.getLogger(__name__)


class _EditorMismatch(Exception):
    """Readiness came from an editor other than the refresh target."""


def _in_pytest() -> bool:
    """Return True when running inside pytest to avoid polling unmocked resources."""
    return "PYTEST_CURRENT_TEST" in os.environ


async def wait_for_editor_ready(
    ctx: Context, timeout_s: float = 30.0, *, expected_instance: str | None = None,
) -> tuple[bool | None, float]:
    """Poll editor_state until Unity is ready for tool calls.

    Returns (ready, elapsed_seconds). None means only a stale snapshot was
    available, False means the wait timed out. Treats exceptions from
    get_editor_state as "not ready yet" so the loop survives transient
    connection errors during domain reload.
    """
    if _in_pytest():
        return (True, 0.0)

    start = time.monotonic()
    while time.monotonic() - start < timeout_s:
        try:
            state_resp = await editor_state.get_editor_state(ctx)
            state = state_resp.model_dump() if hasattr(state_resp, "model_dump") else state_resp
            if isinstance(state, dict) and state.get("error") == "instance_mismatch":
                raise _EditorMismatch(expected_instance)
            data = (state or {}).get("data") if isinstance(state, dict) else None
            advice = (data or {}).get("advice") if isinstance(data, dict) else None
            if expected_instance and isinstance(data, dict):
                observed = (data.get("unity") or {}).get("instance_id")
                if observed and observed != expected_instance:
                    raise _EditorMismatch(observed)
            if isinstance(advice, dict):
                if advice.get("ready_for_tools") is True:
                    return (True, time.monotonic() - start)
                # An idle editor may reuse a snapshot indefinitely. Avoid a timeout
                # without reporting stale data as a fresh readiness confirmation.
                if advice.get("blocking_reasons") == ["stale_status"]:
                    return (None, time.monotonic() - start)
        except _EditorMismatch:
            raise
        except Exception:
            pass  # not ready yet — keep polling
        await asyncio.sleep(0.25)

    return (False, time.monotonic() - start)


def is_reloading_rejection(resp: Any) -> bool:
    """True when Unity rejected a command because it thinks it is reloading.

    The command was never executed, so retrying is safe.
    """
    if not isinstance(resp, dict) or resp.get("success"):
        return False
    data = resp.get("data") or {}
    return data.get("reason") == "reloading" and resp.get("hint") == "retry"


def is_connection_lost_after_send(resp: Any) -> bool:
    """True when a mutation's response indicates TCP was lost after command was sent.

    Script mutations trigger domain reload which kills the TCP connection.
    The mutation was likely executed but the response was lost.
    """
    if isinstance(resp, dict):
        if resp.get("success"):
            return False
        err = (resp.get("error") or resp.get("message") or "").lower()
    else:
        if getattr(resp, "success", None):
            return False
        err = (getattr(resp, "error", "") or "").lower()
    return "connection closed" in err or "disconnected" in err or "aborted" in err


async def send_mutation(
    ctx: Context,
    unity_instance: str | None,
    command: str,
    params: dict[str, Any],
    *,
    verify_after_disconnect: Callable[[], Awaitable[dict | None]] | None = None,
) -> dict | Any:
    """Send a non-idempotent mutation with reload recovery.

    Handles the full retry/recovery pattern for script mutations:
    1. Send with retry_on_reload=False (don't re-send if Unity is reloading)
    2. If reloading rejection (command never executed) → wait + retry once
    3. If connection lost after send → wait + verify via callback
    4. Wait for editor readiness before returning

    Args:
        verify_after_disconnect: async callable returning a replacement response
            dict if the mutation was verified after connection loss, or None to
            keep the original error response.
    """
    resp = await unity_transport.send_with_unity_instance(
        _legacy_conn.async_send_command_with_retry,
        unity_instance,
        command,
        params,
        retry_on_reload=False,
    )
    if is_reloading_rejection(resp):
        await wait_for_editor_ready(ctx)
        resp = await unity_transport.send_with_unity_instance(
            _legacy_conn.async_send_command_with_retry,
            unity_instance,
            command,
            params,
            retry_on_reload=False,
        )
    if is_connection_lost_after_send(resp) and verify_after_disconnect:
        await wait_for_editor_ready(ctx)
        verified = await verify_after_disconnect()
        if verified is not None:
            resp = verified
    await wait_for_editor_ready(ctx)
    return resp


async def verify_edit_by_sha(
    unity_instance: str | None,
    name: str,
    path: str,
    pre_sha: str | None,
) -> bool:
    """Verify a script edit was applied by comparing SHA before and after.

    Returns True if the file's SHA changed (edit likely applied).
    """
    if not pre_sha:
        return False
    try:
        verify = await unity_transport.send_with_unity_instance(
            _legacy_conn.async_send_command_with_retry,
            unity_instance,
            "manage_script",
            {"action": "get_sha", "name": name, "path": path},
        )
        if isinstance(verify, dict) and verify.get("success"):
            new_sha = (verify.get("data") or {}).get("sha256")
            return bool(new_sha and new_sha != pre_sha)
    except Exception as exc:
        logger.debug(
            "Failed to verify edit after disconnect for %s at %s: %r",
            name, path, exc,
        )
    return False


@mcp_for_unity_tool(
    description=(
        "Request a Unity asset database refresh and optionally a script compilation. With wait_for_ready "
        "(the default), the server waits through compilation and domain reload for the selected editor. "
        "Without a bound editor, verify readiness on the intended instance before continuing."
    ),
    annotations=ToolAnnotations(
        title="Refresh Unity",
        destructiveHint=True,
    ),
)
async def refresh_unity(
    ctx: Context,
    mode: Annotated[Literal["if_dirty", "force"], "Refresh mode"] = "if_dirty",
    scope: Annotated[Literal["assets", "scripts", "all"],
                     "Refresh scope"] = "all",
    compile: Annotated[Literal["none", "request"],
                       "Whether to request compilation"] = "none",
    wait_for_ready: Annotated[bool,
                              "If true, check editor readiness and return ready_confirmed; false returns at once"] = True,
) -> MCPResponse | dict[str, Any]:
    return await _refresh_unity(ctx, mode, scope, compile, wait_for_ready)


async def _infer_target(ctx: Context) -> str | None:
    if unity_transport._is_http_transport():
        from transport.unity_instance_middleware import get_unity_instance_middleware
        return await get_unity_instance_middleware()._maybe_autoselect_instance(ctx)
    pool = _legacy_conn.get_unity_connection_pool()
    try:
        instances = await asyncio.to_thread(pool.discover_all_instances)
        return pool._resolve_instance_id(None, instances).id
    except ConnectionError:
        return None  # The transport reports the missing or ambiguous editor.


async def _refresh_unity(ctx: Context, mode: str, scope: str, compile: str, wait_for_ready: bool,
                         *, automatic_for: str | None = None):
    unity_instance = await get_unity_instance_from_context(ctx)
    # Reuse the authenticated request identity before claiming an edit.
    user_id = await get_user_id_from_context(ctx)
    # An unpinned request keeps one target for dispatch, readiness and
    # acknowledgement, even if another editor becomes the default meanwhile.
    target = unity_instance or automatic_for or await _infer_target(ctx)
    if automatic_for and target != automatic_for:
        return
    release_request = external_changes_scanner.begin_refresh(target, automatic=bool(automatic_for))
    if release_request is None:
        return
    revision = external_changes_scanner.revision(target) if target else None

    params: dict[str, Any] = {
        "mode": mode,
        "scope": scope,
        "compile": compile,
        "wait_for_ready": bool(wait_for_ready),
    }

    recovered_from_disconnect = False
    unconfirmed_reason = None
    # Don't retry on reload - refresh_unity triggers compilation/reload,
    # so retrying would cause multiple reloads (issue #577)
    try:
        response = await unity_transport.send_with_unity_instance(
            _legacy_conn.async_send_command_with_retry, target, "refresh_unity", params,
            user_id=user_id, retry_on_reload=False,
        )
    except Exception:
        release_request()
        raise

    response_dict = response if isinstance(response, dict) else (response.model_dump() if hasattr(response, "model_dump") else response.__dict__)
    if not response_dict.get("success", True):
        details = response_dict.get("data")
        reason = details.get("reason") if isinstance(details, dict) else None
        if reason in ("response_timeout", "session_disconnected"):
            unconfirmed_reason = reason

        # Older transports reported a dropped reply with a retry hint. Never
        # infer delivery from a socket error alone (including WinError 10053).
        legacy_disconnect = (
            not reason and response_dict.get("hint") == "retry" and is_connection_lost_after_send(response_dict)
        )
        if not (unconfirmed_reason or legacy_disconnect):
            release_request()
            return MCPResponse(**response_dict)
        if compile != "request" and not (wait_for_ready and target):
            return MCPResponse(**response_dict)
        recovered_from_disconnect = True

    # Optional server-side wait loop (defensive): if Unity tool doesn't wait or returns quickly,
    # poll the canonical editor_state resource until ready or timeout.
    ready_confirmed = None
    waited_s = 0.0
    # Without a target, another editor can become the default during reload.
    # Its readiness and dirty state belong to that editor.
    if wait_for_ready and target:
        # editor_state reads the target from request state. Do not persist an
        # inferred instance as a session selection.
        if not unity_instance:
            await ctx.set_state("unity_instance", target, serializable=False)
        try:
            ready_confirmed, waited_s = await wait_for_editor_ready(
                ctx, timeout_s=60.0, expected_instance=target)
        except _EditorMismatch:
            return MCPResponse(
                success=False,
                message="A different Unity editor reported readiness. The refresh was not acknowledged.",
                data={"reason": "instance_mismatch", "expected_instance": target},
            )
        finally:
            if not unity_instance:
                await ctx.set_state("unity_instance", unity_instance, serializable=False)

        # If we timed out without confirming readiness, log and return failure
        if ready_confirmed is False:
            logger.warning("refresh_unity: Timed out after 60s waiting for editor to become ready")
            return MCPResponse(
                success=False,
                message="Timed out after 60s waiting for editor readiness.",
                data={"timeout": True, "wait_seconds": 60.0},
            )

    # A queued command can expire or lose its session before Unity executes it.
    # An idle snapshot confirms readiness only, so retain pending changes.
    if unconfirmed_reason:
        return MCPResponse(
            success=True,
            message="Unity did not confirm the refresh. " + (
                "The editor is ready." if ready_confirmed else "Editor readiness is unknown."
            ),
            data={
                "reason": unconfirmed_reason, "ready_confirmed": ready_confirmed is True,
                "recovered_from_disconnect": unconfirmed_reason == "session_disconnected",
                "resulting_state": "idle" if ready_confirmed else "unknown",
                "waited_seconds": round(waited_s, 1),
                "hint": "Verify the expected changes before requesting another refresh.",
            },
        )

    # Only a real reply confirms import. Readiness after a lost reply does not,
    # and Unity skips AssetDatabase.Refresh for scripts-only requests.
    if not recovered_from_disconnect:
        result = response_dict.get("data")
        skipped = isinstance(result, dict) and result.get("refresh_triggered") is False
        if target and scope in ("assets", "all") and not skipped:
            external_changes_scanner.clear_dirty(target, revision)
        # The request finished. If it could not acknowledge the edit (scripts
        # only, or the watcher is restarting), let the next refresh try.
        release_request()

    if not wait_for_ready and not recovered_from_disconnect:
        return MCPResponse(**response_dict) if isinstance(response, dict) else response

    # A domain reload can drop Unity's reply. Do not pass its retry hint to
    # agents after recovery, or they may enqueue a second compilation.
    data = {"recovered_from_disconnect": True} if recovered_from_disconnect else dict(response_dict.get("data") or {})
    if "resulting_state" in data:
        data["unity_state_at_reply"] = data["resulting_state"]
    if wait_for_ready:
        data["waited_seconds"] = round(waited_s, 1)
    data["ready_confirmed"] = ready_confirmed is True
    if ready_confirmed:
        message = ("Connection restored; editor is ready." if recovered_from_disconnect
                   else "Refresh complete; editor is ready.")
        data["resulting_state"] = "idle"
        data["hint"] = "No need to poll editor state before the next call."
        if data.get("compile_started") is False:
            data["hint"] = "Requested compilation did not start during the wait and may have been deferred."
    else:
        message = "Refresh requested; editor readiness was not confirmed."
        data["resulting_state"] = "unknown"
        if wait_for_ready and not target:
            data["hint"] = "Select the refreshed Unity instance before checking editor state."
        elif wait_for_ready:
            data["hint"] = "The last editor snapshot was stale. Check editor state if the next call reports Unity is busy."
        else:
            data["hint"] = "Poll the mcpforunity://editor/state resource until data.advice.ready_for_tools is true."

    return MCPResponse(success=True, message=message, data=data)
