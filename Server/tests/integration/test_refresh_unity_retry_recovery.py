import pytest

from models import MCPResponse
from services.state.external_changes_scanner import external_changes_scanner
from services.state.external_changes_scanner import ExternalChangesState

from .test_helpers import DummyContext


@pytest.mark.asyncio
async def test_refresh_unity_recovers_from_retry_disconnect(monkeypatch):
    """
    Option A: if Unity disconnects and the transport returns hint=retry, refresh_unity(wait_for_ready=true)
    should poll readiness and then return success + clear external dirty.
    """
    from services.tools.refresh_unity import refresh_unity

    ctx = DummyContext()
    await ctx.set_state("unity_instance", "UnityMCPTests@cc8756d4cce0805a")

    # Seed dirty state
    inst = "UnityMCPTests@cc8756d4cce0805a"
    external_changes_scanner._states[inst] = ExternalChangesState(dirty=True, dirty_since_unix_ms=1)

    async def fake_send_with_unity_instance(send_fn, unity_instance, command_type, params, **kwargs):
        if command_type == "refresh_unity":
            return {"success": False, "error": "disconnected", "hint": "retry"}
        elif command_type == "get_editor_state":
            return {"success": True, "data": {"advice": {"ready_for_tools": True}}}
        raise ValueError(f"Unexpected command: {command_type}")

    import services.tools.refresh_unity as refresh_mod
    monkeypatch.setattr(refresh_mod.unity_transport, "send_with_unity_instance", fake_send_with_unity_instance)

    resp = await refresh_unity(ctx, wait_for_ready=True)
    payload = resp.model_dump() if hasattr(resp, "model_dump") else resp
    assert payload["success"] is True
    assert payload.get("data", {}).get("recovered_from_disconnect") is True

    # Dirty should be cleared
    assert external_changes_scanner._states[inst].dirty is False


def _state(blocker):
    execution = {"is_running": False, "blocker": None}
    if blocker:
        execution["blocker"] = {"success": False, "error": "compilation_failed", "data": {
            "error_count": 1, "state": "not_started", "execution_started": False,
            "errors": [{"file": "Assets/A.cs", "line": 1, "column": 2, "message": "error CS0103"}],
            "next_action": "Fix the errors"}}
    return {"success": True, "data": {"execution": execution}}


@pytest.mark.asyncio
@pytest.mark.parametrize("options,blocker,fails", [
    ({"compile": "request"}, True, True),
    ({"compile": "request", "scope": "assets"}, True, True),
    ({}, True, True),
    ({"scope": "assets"}, True, False),
    ({"compile": "request", "wait_for_ready": False}, True, False),
    ({"compile": "request"}, False, False),
])
async def test_refresh_unity_reports_failed_compilation(monkeypatch, options, blocker, fails):
    import services.tools.refresh_unity as refresh_mod

    ctx = DummyContext()
    await ctx.set_state("unity_instance", "UnityMCPTests@cc8756d4cce0805a")

    async def fake_send_with_unity_instance(send_fn, unity_instance, command_type, params, **kwargs):
        if command_type == "refresh_unity":
            return {"success": True, "message": "Refresh requested.", "data": {"resulting_state": "compiling"}}
        if command_type == "get_editor_state":
            return _state(blocker)
        # get_editor_state also looks up the project root; it tolerates a failure.
        return {"success": False, "error": "unavailable"}

    monkeypatch.setattr(refresh_mod.unity_transport, "send_with_unity_instance", fake_send_with_unity_instance)

    resp = await refresh_mod.refresh_unity(ctx, **options)
    payload = resp.model_dump() if hasattr(resp, "model_dump") else resp
    assert payload["success"] is not fails
    if fails:
        assert payload["error"] == "compilation_failed"
        assert payload["data"]["errors"][0]["file"] == "Assets/A.cs"
        assert "execution_started" not in payload["data"]
