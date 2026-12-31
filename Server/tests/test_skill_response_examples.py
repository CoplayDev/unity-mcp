"""Check the skill's wire examples against the response models, without a live editor."""
import json
import re
from pathlib import Path
from unittest.mock import Mock

import pytest

from models import MCPResponse
from services.resources.editor_state import EditorStateData
from services.resources.gameobject import ComponentsResponse, GameObjectResponse, SingleComponentResponse
from services.tools.run_tests import GetTestJobResponse, RunTestsStartResponse


REFERENCES = Path(__file__).resolve().parents[2] / "unity-mcp-skill" / "references"


def _example(document: str, heading: str) -> dict:
    text = (REFERENCES / document).read_text(encoding="utf-8")
    section = text.split(f"### {heading}\n", 1)[1].split("\n##", 1)[0]
    match = re.search(r"```json\n(.*?)\n```", section, re.DOTALL)
    assert match, f"Missing JSON response example for {heading}"
    return json.loads(match.group(1))


def test_editor_state_example_has_nested_readiness():
    reply = MCPResponse.model_validate(_example("resources-reference.md", "mcpforunity://editor/state"))
    assert reply.success
    state = EditorStateData.model_validate(reply.data)
    assert state.advice.ready_for_tools is True
    assert state.compilation.is_compiling is False
    assert state.compilation.is_domain_reload_pending is False


def test_test_job_examples_follow_one_job_to_completion():
    start = RunTestsStartResponse.model_validate(_example("tools-reference.md", "run_tests"))
    poll = GetTestJobResponse.model_validate(_example("tools-reference.md", "get_test_job"))
    assert start.success and poll.success
    assert start.data.job_id == poll.data.job_id
    assert start.data.status == "running"
    assert poll.data.status == "succeeded"
    assert poll.data.result.summary.failed == 0


def test_find_gameobjects_example_uses_unity_pagination_keys():
    # FindGameObjects.cs passes the Unity payload through unchanged, unlike get_hierarchy.
    reply = MCPResponse.model_validate(_example("tools-reference.md", "find_gameobjects"))
    assert reply.success
    page = reply.data
    assert page["instanceIDs"] and all(isinstance(i, int) for i in page["instanceIDs"])
    assert page["hasMore"] == (page["nextCursor"] is not None)


def test_gameobject_resource_examples_and_prompt_use_component_wire_fields():
    uri = "mcpforunity://scene/gameobject/{instance_id}"
    obj = GameObjectResponse.model_validate(_example("resources-reference.md", uri))
    page = ComponentsResponse.model_validate(_example("resources-reference.md", uri + "/components"))
    single = SingleComponentResponse.model_validate(
        _example("resources-reference.md", uri + "/component/{component_name}")
    )
    assert obj.success and page.success and single.success
    assert obj.data.instanceID == page.data.gameObjectID == single.data.gameObjectID
    assert page.data.totalCount == len(page.data.components) > 0
    assert all(isinstance(c["instanceID"], int) and "typeName" in c for c in page.data.components)
    assert single.data.component in page.data.components
    assert single.data.component["typeName"] == "UnityEngine.Rigidbody"
    assert "mass" in single.data.component["properties"]

    prompt = (REFERENCES.parents[1] / ".claude/prompts/nl-gameobject-suite.md").read_text(encoding="utf-8")
    components = prompt.split("### GO-3.", 1)[1].split("### GO-4.", 1)[0]
    rigidbody = prompt.split("### GO-7.", 1)[1].split("### GO-8.", 1)[0]
    assert "data.components" in components and "data.items" not in components
    assert "data.component.typeName" in rigidbody and single.data.component["typeName"] in rigidbody
    assert "data.component.properties.mass" in rigidbody


def _run_workflow(heading, **tools):
    """Exercise the published example with stubbed MCP tools and no Unity session."""
    path = REFERENCES / "workflows.md"
    section = path.read_text(encoding="utf-8").split(f"### {heading}\n", 1)[1].split("\n##", 1)[0]
    snippet = re.search(r"```python\n(.*?)\n```", section, re.DOTALL)
    assert snippet, f"Missing Python workflow for {heading}"
    env = {"__builtins__": {"range": range, "len": len, "print": print,
                            "RuntimeError": RuntimeError, "TimeoutError": TimeoutError}, **tools}
    exec(compile(snippet.group(1), str(path), "exec"), env)
    return env


@pytest.mark.parametrize("status", ["succeeded", "failed", "cancelled"])
def test_workflow_polls_the_started_job_until_terminal(status):
    start = _example("tools-reference.md", "run_tests")
    job_id = start["data"]["job_id"]
    poll = Mock(side_effect=[
        {"success": True, "data": {"job_id": job_id, "status": state, "result": None}}
        for state in ("running", status)
    ])
    run = Mock(return_value=start)
    env = _run_workflow("Run Specific Tests", run_tests=run, get_test_job=poll)
    run.assert_called_once()
    assert [call.kwargs["job_id"] for call in poll.call_args_list] == [job_id, job_id]
    assert env["job"]["status"] == status


@pytest.mark.parametrize("ids", [[], [17, 18]])
def test_workflow_collects_all_pages_before_mutation(ids):
    pages = [{"instanceIDs": [i], "nextCursor": n + 1} for n, i in enumerate(ids)]
    pages.append({"instanceIDs": [], "nextCursor": None})
    search = Mock(side_effect=[{"success": True, "data": page} for page in pages])
    batch = Mock()
    _run_workflow("Mass Property Update", find_gameobjects=search, batch_execute=batch)
    assert [call.kwargs["cursor"] for call in search.call_args_list] == list(range(len(pages)))
    if ids:
        batch.assert_called_once()
        assert [c["params"]["target"] for c in batch.call_args.kwargs["commands"]] == ids
    else:
        batch.assert_not_called()


@pytest.mark.parametrize("count,limit,sizes", [(0, 25, []), (50, None, [25, 25]), (7, 3, [3, 3, 1])])
def test_cleanup_batches_only_reviewed_ids(count, limit, sizes):
    ids = list(range(1, count + 1))
    search = Mock(return_value={"success": True, "data": {"instanceIDs": ids + [999]}})
    state = Mock(return_value={"success": True, "data": {
        "advice": {"ready_for_tools": True}, "settings": {"batch_execute_max_commands": limit},
    }})
    batch = Mock(return_value={"success": True})
    env = _run_workflow("Cleanup Pattern", find_gameobjects=search, read_resource=state, batch_execute=batch)
    batch.assert_not_called()
    assert env["delete_reviewed"](ids) == [batch.return_value] * len(sizes)
    batches = [call.kwargs["commands"] for call in batch.call_args_list]
    assert [len(commands) for commands in batches] == sizes
    assert [cmd["params"]["target"] for commands in batches for cmd in commands] == ids


def test_cleanup_surfaces_partial_failure_and_stops_before_the_next_batch():
    search = Mock(return_value={"success": True, "data": {"instanceIDs": [1, 2, 3]}})
    state = Mock(return_value={"success": True, "data": {
        "advice": {"ready_for_tools": True}, "settings": {"batch_execute_max_commands": 2},
    }})
    failed = {"success": False, "data": {"results": [{"callSucceeded": True}, {"callSucceeded": False}]}}
    batch = Mock(return_value=failed)
    env = _run_workflow("Cleanup Pattern", find_gameobjects=search, read_resource=state, batch_execute=batch)
    with pytest.raises(RuntimeError) as exc:
        env["delete_reviewed"]([1, 2, 3])
    assert exc.value.args[0] == {"targets": [1, 2], "response": failed}
    batch.assert_called_once()
