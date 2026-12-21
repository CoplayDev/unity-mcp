from __future__ import annotations

from collections.abc import Mapping
import dataclasses
from enum import Enum
import functools
import inspect
import itertools
import json
import logging
import math
from pathlib import PurePath
import time
from typing import Any, Callable

from pydantic import BaseModel

logger = logging.getLogger("mcp-for-unity-server")

_MAX_STR_LENGTH = 120
_MAX_ERROR_LENGTH = 200
_MAX_ITEMS = 8
_MAX_KEYS = 10
_MAX_DEPTH = 4
_MAX_CONTAINERS = 16


class _SummaryState:
    __slots__ = ("remaining_containers", "active")

    def __init__(self, max_containers: int = _MAX_CONTAINERS) -> None:
        self.remaining_containers = max_containers
        self.active: set[int] = set()


def _truncate_text(text: str, max_len: int = _MAX_ERROR_LENGTH) -> str:
    if len(text) <= max_len:
        return text
    return f"{text[:max_len]}... (len={len(text)})"


def _summarize_str(value: str) -> str | dict[str, Any]:
    if len(value) <= _MAX_STR_LENGTH:
        return value
    return {
        "type": "str",
        "len": len(value),
        "preview": f"{value[:_MAX_STR_LENGTH]}...",
    }


def _summarize_key(key: Any) -> str:
    if isinstance(key, Enum):
        if isinstance(key, str):
            return _truncate_text(key.value, _MAX_STR_LENGTH)
        if isinstance(key, (int, float)):
            return str(key.value)
        return f"{type(key).__name__}.{key.name}"
    if isinstance(key, str):
        return _truncate_text(key, _MAX_STR_LENGTH)
    if key is None or isinstance(key, (bool, int, float)):
        return str(key)
    return f"<{type(key).__name__}>"


def _summarize_value(value: Any, depth: int, state: _SummaryState) -> Any:
    if value is None or isinstance(value, bool):
        return value
    if isinstance(value, Enum):
        if isinstance(value, str):
            return _summarize_str(value.value)
        if isinstance(value, int):
            return int(value.value)
        if isinstance(value, float):
            return float(value.value) if math.isfinite(value.value) else str(value.value)
        return f"{type(value).__name__}.{value.name}"
    if isinstance(value, int):
        return value
    if isinstance(value, float):
        return value if math.isfinite(value) else str(value)
    if isinstance(value, str):
        return _summarize_str(value)
    if isinstance(value, (bytes, bytearray, memoryview)):
        return {"type": type(value).__name__, "len": len(value)}
    if isinstance(value, PurePath):
        return _summarize_str(str(value))

    if isinstance(value, Mapping):
        obj_id = id(value)
        if obj_id in state.active:
            return f"<circular {type(value).__name__}>"
        total = len(value)
        if total == 0:
            return {}
        if depth >= _MAX_DEPTH or state.remaining_containers <= 0:
            return {"type": type(value).__name__, "len": total}
        state.remaining_containers -= 1
        state.active.add(obj_id)
        try:
            items = {
                _summarize_key(k): _summarize_value(v, depth + 1, state)
                for k, v in itertools.islice(value.items(), _MAX_KEYS)
            }
        finally:
            state.active.discard(obj_id)
        if total <= _MAX_KEYS:
            return items
        return {
            "type": type(value).__name__,
            "len": total,
            "items": items,
            "truncated": total - len(items),
        }

    if isinstance(value, (list, tuple)):
        obj_id = id(value)
        if obj_id in state.active:
            return f"<circular {type(value).__name__}>"
        total = len(value)
        if total == 0:
            return []
        if depth >= _MAX_DEPTH or state.remaining_containers <= 0:
            return {"type": type(value).__name__, "len": total}
        state.remaining_containers -= 1
        state.active.add(obj_id)
        try:
            items = [
                _summarize_value(item, depth + 1, state)
                for item in itertools.islice(value, _MAX_ITEMS)
            ]
        finally:
            state.active.discard(obj_id)
        if total <= _MAX_ITEMS:
            return items
        return {
            "type": type(value).__name__,
            "len": total,
            "items": items,
            "truncated": total - len(items),
        }

    if isinstance(value, (set, frozenset)):
        total = len(value)
        if depth >= _MAX_DEPTH or state.remaining_containers <= 0 or total == 0:
            return {"type": type(value).__name__, "len": total}
        state.remaining_containers -= 1
        items = [
            _summarize_value(item, depth + 1, state)
            for item in itertools.islice(value, _MAX_ITEMS)
        ]
        summary: dict[str, Any] = {
            "type": type(value).__name__,
            "len": total,
            "items": items,
        }
        if total > _MAX_ITEMS:
            summary["truncated"] = total - len(items)
        return summary

    if isinstance(value, BaseModel):
        obj_id = id(value)
        if obj_id in state.active:
            return f"<circular {type(value).__name__}>"
        if depth >= _MAX_DEPTH or state.remaining_containers <= 0:
            return {"type": type(value).__name__}
        state.remaining_containers -= 1
        state.active.add(obj_id)
        try:
            fields_set = getattr(value, "model_fields_set", ())
            model_fields = type(value).model_fields
            extra = getattr(value, "model_extra", None) or {}
            entries: list[tuple[str, Any]] = []
            total = 0
            for field_name in model_fields:
                field_val = getattr(value, field_name, None)
                if field_val is not None or field_name in fields_set:
                    total += 1
                    if len(entries) < _MAX_KEYS:
                        entries.append((field_name, field_val))
            if extra:
                remaining = _MAX_KEYS - len(entries)
                if remaining > 0:
                    entries.extend(itertools.islice(extra.items(), remaining))
                total += len(extra)

            fields_summary = {
                _summarize_key(k): _summarize_value(v, depth + 1, state)
                for k, v in entries
            }
        finally:
            state.active.discard(obj_id)
        model_summary: dict[str, Any] = {
            "type": type(value).__name__,
            "fields": fields_summary,
        }
        if total > _MAX_KEYS:
            model_summary["truncated"] = total - len(fields_summary)
        return model_summary

    if dataclasses.is_dataclass(value) and not isinstance(value, type):
        obj_id = id(value)
        if obj_id in state.active:
            return f"<circular {type(value).__name__}>"
        if depth >= _MAX_DEPTH or state.remaining_containers <= 0:
            return {"type": type(value).__name__}
        state.remaining_containers -= 1
        state.active.add(obj_id)
        try:
            dc_fields = dataclasses.fields(value)
            total = len(dc_fields)
            fields_summary = {
                f.name: _summarize_value(getattr(value, f.name, None), depth + 1, state)
                for f in dc_fields[:_MAX_KEYS]
            }
        finally:
            state.active.discard(obj_id)
        dc_summary: dict[str, Any] = {
            "type": type(value).__name__,
            "fields": fields_summary,
        }
        if total > _MAX_KEYS:
            dc_summary["truncated"] = total - len(fields_summary)
        return dc_summary

    return f"<{type(value).__name__}>"


def _format_call_summary(args: tuple[Any, ...], kwargs: dict[str, Any]) -> str:
    try:
        summary = {
            "args": _summarize_value(args, 0, _SummaryState()),
            "kwargs": _summarize_value(kwargs, 0, _SummaryState()),
        }
        return json.dumps(
            summary,
            ensure_ascii=False,
            separators=(",", ":"),
            allow_nan=False,
        )
    except Exception:
        return '{"args":"<unavailable>","kwargs":"<unavailable>"}'


def _format_result_summary(result: Any) -> str:
    try:
        summary = _summarize_value(result, 0, _SummaryState())
        return json.dumps(
            summary,
            ensure_ascii=False,
            separators=(",", ":"),
            allow_nan=False,
        )
    except Exception:
        return f'"<{type(result).__name__}>"'


def _extract_result_status(result: Any) -> str | None:
    """Extract 'success' or 'error' in O(1) when result carries a bool success flag."""
    try:
        if isinstance(result, dict):
            success = result.get("success")
        elif isinstance(result, BaseModel):
            success = getattr(result, "success", None)
        else:
            return None
    except Exception:
        return None
    if isinstance(success, bool):
        return "success" if success else "error"
    return None


def _log_call_start(
    type_label: str,
    name: str,
    args: tuple[Any, ...],
    kwargs: dict[str, Any],
) -> None:
    if logger.isEnabledFor(logging.INFO):
        logger.info("%s '%s' called", type_label, name)
    if logger.isEnabledFor(logging.DEBUG):
        logger.debug(
            "%s '%s' call summary: %s",
            type_label,
            name,
            _format_call_summary(args, kwargs),
        )


def _log_call_return(
    type_label: str,
    name: str,
    result: Any,
    start: float,
) -> None:
    if logger.isEnabledFor(logging.INFO):
        elapsed_ms = (time.perf_counter() - start) * 1000.0
        status = _extract_result_status(result)
        if status is not None:
            logger.info(
                "%s '%s' returned (status=%s, duration_ms=%.1f)",
                type_label,
                name,
                status,
                elapsed_ms,
            )
        else:
            logger.info(
                "%s '%s' returned (duration_ms=%.1f)",
                type_label,
                name,
                elapsed_ms,
            )
    if logger.isEnabledFor(logging.DEBUG):
        logger.debug(
            "%s '%s' return summary: %s",
            type_label,
            name,
            _format_result_summary(result),
        )


def _log_call_failure(
    type_label: str,
    name: str,
    exc: Exception,
    start: float,
) -> None:
    if not logger.isEnabledFor(logging.INFO):
        return
    elapsed_ms = (time.perf_counter() - start) * 1000.0
    exc_type = type(exc).__name__
    try:
        exc_msg = _truncate_text(str(exc))
    except Exception:
        exc_msg = ""
    if exc_msg:
        logger.info(
            "%s '%s' failed (%s, duration_ms=%.1f): %s",
            type_label,
            name,
            exc_type,
            elapsed_ms,
            exc_msg,
        )
    else:
        logger.info(
            "%s '%s' failed (%s, duration_ms=%.1f)",
            type_label,
            name,
            exc_type,
            elapsed_ms,
        )


def log_execution(name: str, type_label: str):
    """Decorator to log call status at INFO and structured summaries at DEBUG."""
    def decorator(func: Callable) -> Callable:
        @functools.wraps(func)
        def _sync_wrapper(*args: Any, **kwargs: Any) -> Any:
            _log_call_start(type_label, name, args, kwargs)
            start = time.perf_counter()
            try:
                result = func(*args, **kwargs)
            except Exception as exc:
                _log_call_failure(type_label, name, exc, start)
                raise
            _log_call_return(type_label, name, result, start)
            return result

        @functools.wraps(func)
        async def _async_wrapper(*args: Any, **kwargs: Any) -> Any:
            _log_call_start(type_label, name, args, kwargs)
            start = time.perf_counter()
            try:
                result = await func(*args, **kwargs)
            except Exception as exc:
                _log_call_failure(type_label, name, exc, start)
                raise
            _log_call_return(type_label, name, result, start)
            return result

        return _async_wrapper if inspect.iscoroutinefunction(func) else _sync_wrapper
    return decorator
