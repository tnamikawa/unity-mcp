import asyncio
import time
from types import SimpleNamespace
from unittest.mock import AsyncMock

import pytest

from transport.code_execution import CodeExecutionCoordinator, SlotStore


READY = {"success": True, "data": {"compilation": {}, "assets": {}, "execution": {},
                                   "editor": {"play_mode": {"is_changing": False}}}}
BUSY = {"success": True, "data": {"compilation": {"is_compile_pending": True}}}
DONE = {"success": True, "data": {"result": 42}, "execution": {"state": "completed"}}
PARAMS = {"action": "execute", "code": "return 42;", "execution_id": "first"}


def context(session="A"):
    return SimpleNamespace(session_id=session, report_progress=AsyncMock())


@pytest.fixture
def coordinator(tmp_path):
    return CodeExecutionCoordinator(SlotStore(tmp_path / "slots.sqlite3"), idle_timeout=5.,
                                    poll_interval=.002, progress_interval=.01)


@pytest.mark.asyncio
async def test_other_session_rejected_and_same_session_changed_request_attaches(coordinator):
    entered, release = asyncio.Event(), asyncio.Event()
    executions = []

    async def send(command, params):
        if command == "get_editor_state":
            return READY
        executions.append(params)
        entered.set()
        await release.wait()
        return DONE

    first = asyncio.create_task(coordinator.run(context(), "unity", "execute_code", PARAMS, send))
    await asyncio.wait_for(entered.wait(), 1)
    started = time.monotonic()
    refused = await coordinator.run(context("B"), "unity", "execute_code", PARAMS, send)
    assert time.monotonic() - started < .1
    assert refused["error"] == "code_execution_slot_occupied"
    assert refused["data"]["execution_id"] == "first"
    assert refused["data"]["elapsed_seconds"] >= 0
    second = asyncio.create_task(coordinator.run(context(), "unity", "execute_code",
                                                 {**PARAMS, "code": "different", "execution_id": "new"}, send))
    await asyncio.sleep(.01)
    release.set()
    assert await first == await second == DONE
    assert len(executions) == 1


@pytest.mark.asyncio
async def test_waiter_cancellation_keeps_execution_and_slot(coordinator):
    entered, release = asyncio.Event(), asyncio.Event()
    calls = []

    async def send(command, params):
        if command == "get_editor_state":
            return READY
        calls.append(params)
        entered.set()
        await release.wait()
        return DONE

    first = asyncio.create_task(coordinator.run(context(), "unity", "execute_code", PARAMS, send))
    await entered.wait()
    first.cancel()
    with pytest.raises(asyncio.CancelledError):
        await first
    rejected = await coordinator.run(context("B"), "unity", "execute_code", PARAMS, send)
    assert rejected["error"] == "code_execution_slot_occupied"
    second = asyncio.create_task(coordinator.run(context(), "unity", "execute_code", PARAMS, send))
    release.set()
    assert await second == DONE
    assert len(calls) == 1


@pytest.mark.asyncio
async def test_busy_wait_and_running_both_emit_progress(coordinator):
    coordinator.idle_timeout = 2
    idle, release = asyncio.Event(), asyncio.Event()
    waiting_progress, running_progress = asyncio.Event(), asyncio.Event()
    calls = []

    async def send(command, params):
        if command == "get_editor_state":
            return READY if idle.is_set() else BUSY
        calls.append(params)
        await release.wait()
        return DONE

    ctx = context()
    def progress(**kwargs):
        if "waiting_idle" in kwargs["message"] and ctx.report_progress.call_count >= 2:
            waiting_progress.set()
        if "running" in kwargs["message"]:
            running_progress.set()
    ctx.report_progress.side_effect = progress
    task = asyncio.create_task(coordinator.run(ctx, "unity", "execute_code", PARAMS, send))
    await asyncio.wait_for(waiting_progress.wait(), 1)
    assert not calls
    assert ctx.report_progress.call_count >= 2
    assert (await coordinator.run(context("B"), "unity", "execute_code", PARAMS, send))["error"] == "code_execution_slot_occupied"
    idle.set()
    await asyncio.wait_for(running_progress.wait(), 1)
    assert len(calls) == 1
    assert any("running" in c.kwargs["message"] for c in ctx.report_progress.call_args_list)
    release.set()
    assert await task == DONE


@pytest.mark.asyncio
async def test_idle_timeout_never_sends_even_after_late_probe(coordinator):
    coordinator.idle_timeout = .1
    calls = []

    async def send(command, params):
        calls.append(command)
        if command == "get_editor_state":
            await asyncio.sleep(.3)
            return READY
        pytest.fail("Timed out code must never be sent")

    result = await coordinator.run(context(), "unity", "execute_code", PARAMS, send)
    assert result["error"] == "code_idle_wait_timeout"
    assert result["data"]["state"] == "not_started"
    await asyncio.sleep(.32)
    assert calls and set(calls) == {"get_editor_state"}
    _, fresh = coordinator.store.admit("unity", "B", "next")
    assert fresh


@pytest.mark.asyncio
@pytest.mark.parametrize("state", ["completed", "not_started", "running", "unknown", "interrupted"])
async def test_disconnect_reconciles_ledger_and_resends_only_unstarted(coordinator, state):
    calls = []
    probes = 0

    async def send(command, params):
        nonlocal probes
        calls.append((command, params))
        if command == "get_editor_state":
            return READY
        if params["action"] == "execute":
            raise ConnectionError("reload")
        probes += 1
        current = state if probes == 1 else "completed"
        return {"success": True, "data": {"execution": {"state": current},
                                          "response": {"status": "success", "result": DONE}}}

    result = await coordinator.run(context(), "unity", "execute_code", PARAMS, send)
    if state == "interrupted":
        assert result["data"]["state"] == state
    else:
        assert result == DONE
    sends = [p for _, p in calls if p.get("action") == "execute"]
    # Only an attempt Unity proved unstarted is sent again, as a later attempt.
    assert len(sends) == (2 if state == "not_started" else 1)
    assert sends[-1]["attempt"] > sends[0]["attempt"] or len(sends) == 1
    statuses = [p for _, p in calls if p.get("action") == "get_execution_status"]
    assert all(p["settle_unstarted"] for p in statuses)
    assert statuses[0]["settle_attempt"] == sends[0]["attempt"]
    assert probes == (2 if state in {"running", "unknown", "not_started"} else 1)


@pytest.mark.asyncio
async def test_progress_delivery_failure_preserves_worker(coordinator):
    ctx = context()
    ctx.report_progress.side_effect = ConnectionError()
    async def send(command, params):
        await asyncio.sleep(.015)
        return READY if command == "get_editor_state" else DONE
    assert await coordinator.run(ctx, "unity", "execute_code", PARAMS, send) == DONE


@pytest.mark.asyncio
async def test_unidentified_session_does_not_admit(coordinator):
    send = AsyncMock()
    result = await coordinator.run(SimpleNamespace(), "unity", "execute_code", PARAMS, send)
    assert result["error"] == "code_execution_session_required"
    send.assert_not_called()


@pytest.mark.asyncio
async def test_separate_server_process_store_has_one_slot(coordinator):
    other = SlotStore(coordinator.store.path)
    first, fresh = coordinator.store.admit("unity", "A", "first")
    assert fresh
    second, fresh = other.admit("unity", "B", "second")
    assert not fresh and first.token == second.token
    coordinator.store.finish(first, DONE)
    _, fresh = other.admit("unity", "B", "second")
    assert fresh


@pytest.mark.asyncio
async def test_abandoned_slot_is_reconciled_and_never_dispatched(coordinator):
    slot, _ = coordinator.store.admit("unity", "A", "original")
    with coordinator.store.connect() as db:
        db.execute("UPDATE code_slots SET heartbeat=0 WHERE token=?", (slot.token,))
    calls = []
    async def send(command, params):
        calls.append((command, params))
        return {"success": True, "data": {"execution": {"state": "not_started"}}}
    result = await coordinator.run(context(), "unity", "execute_code", PARAMS, send)
    assert result["error"] == "execution_not_started"
    assert calls == [("execute_code", {"action": "get_execution_status", "execution_id": "original",
                                       "settle_unstarted": True,
                                       "admitted_at_unix_ms": int(slot.created * 1000)})]


@pytest.mark.asyncio
async def test_busy_race_before_handler_start_keeps_same_id(coordinator):
    ids = []
    async def send(command, params):
        if command == "get_editor_state":
            return READY
        ids.append(params["execution_id"])
        return {"success": False, "error": "editor_busy"} if len(ids) == 1 else DONE
    assert await coordinator.run(context(), "unity", "execute_code", PARAMS, send) == DONE
    assert ids == ["first", "first"]


@pytest.mark.asyncio
async def test_independent_unity_slots(coordinator):
    async def send(command, params):
        return READY if command == "get_editor_state" else DONE
    results = await asyncio.gather(*(coordinator.run(context(s), u, "execute_code", PARAMS, send)
                                     for s, u in [("A", "one"), ("B", "two")]))
    assert results == [DONE, DONE]


def test_simultaneous_process_store_connections_have_one_winner(coordinator):
    from concurrent.futures import ThreadPoolExecutor
    def admit(i):
        return SlotStore(coordinator.store.path).admit("unity", str(i), str(i))[1]
    with ThreadPoolExecutor(max_workers=12) as pool:
        assert sum(pool.map(admit, range(12))) == 1


@pytest.mark.asyncio
async def test_orphaned_foreign_session_reconciles_without_editor_restart(coordinator):
    slot, _ = coordinator.store.admit("unity", "old-session", "original")
    with coordinator.store.connect() as db:
        db.execute("UPDATE code_slots SET heartbeat=0 WHERE token=?", (slot.token,))
    reconciled = asyncio.Event()
    async def send(command, params):
        assert params["action"] == "get_execution_status"
        reconciled.set()
        return {"success": True, "data": {"execution": {"state": "not_started"}}}
    refused = await coordinator.run(context(), "unity", "execute_code", PARAMS, send)
    assert refused["error"] == "code_execution_slot_occupied"
    await asyncio.wait_for(reconciled.wait(), 1)
    await asyncio.gather(*list(coordinator.workers.values()))
    assert coordinator.store.get(slot.token).result["error"] == "execution_not_started"
    assert coordinator.store.admit("unity", "A", "next")[1]


@pytest.mark.asyncio
@pytest.mark.parametrize("command,params", [
    ("manage_editor", {"action": "stop"}), ("ping", {}), ("refresh_unity", {}),
    ("read_console", {"action": "get"}), ("execute_code", {"action": "get_execution_status"}),
    ("batch_execute", {"commands": [{"tool": "manage_editor", "params": {"action": "stop"}}]}),
])
async def test_ordinary_and_recovery_transport_bypasses_admission(monkeypatch, command, params):
    import transport.unity_transport as transport
    raw = AsyncMock(return_value={"success": True})
    monkeypatch.setattr(transport, "_send_with_unity_instance_raw", raw)
    sent = AsyncMock()
    assert await transport.send_with_unity_instance(sent, "project", command, params,
                                                    retry_on_reload=False) == {"success": True}
    raw.assert_awaited_once_with(sent, "project", command, params, user_id=None, retry_on_reload=False)


@pytest.mark.asyncio
@pytest.mark.parametrize("command,params", [
    ("execute_code", PARAMS),
    ("batch_execute", {"commands": [{"tool": "execute_code", "params": PARAMS}]}),
    ("execute_custom_tool", {"tool_name": "execute_code", "parameters": PARAMS}),
])
async def test_code_wrappers_use_canonical_instance_and_session(monkeypatch, coordinator, command, params):
    from core.config import config
    import fastmcp.server.dependencies as deps
    import transport.code_execution as admission
    import transport.unity_transport as transport
    monkeypatch.setattr(config, "transport_mode", "http")
    monkeypatch.setattr(config, "http_remote_hosted", False)
    monkeypatch.setattr(deps, "get_context", lambda: context())
    monkeypatch.setattr(transport.PluginHub, "get_sessions", AsyncMock(return_value=SimpleNamespace(
        sessions={"plugin": SimpleNamespace(hash="1234567890abcdef", project="game")})))
    monkeypatch.setattr(admission, "get_coordinator", lambda: coordinator)
    calls = []
    async def raw(send_fn, target, tool, args, **kwargs):
        assert target == "1234567890abcdef"
        calls.append((tool, args))
        return READY if tool == "get_editor_state" else DONE
    monkeypatch.setattr(transport, "_send_with_unity_instance_raw", raw)
    assert await transport.send_with_unity_instance(AsyncMock(), "game", command, params) == DONE
    assert [c for c, _ in calls] == ["get_editor_state", command]


@pytest.mark.asyncio
async def test_mcp_context_progress_reaches_client(monkeypatch, coordinator):
    from fastmcp import FastMCP, Client, Context
    server = FastMCP("admission-test")
    @server.tool
    async def execute(ctx: Context):
        async def send(command, params):
            await asyncio.sleep(.02)
            return READY if command == "get_editor_state" else DONE
        return await coordinator.run(ctx, "unity", "execute_code", PARAMS, send)
    notifications = []
    async def progress(progress, total, message):
        notifications.append(message)
    async with Client(server, progress_handler=progress) as client:
        result = await client.call_tool("execute", {})
    assert result.data == DONE
    assert any("waiting_idle" in message for message in notifications)
    assert any("running" in message for message in notifications)


@pytest.mark.asyncio
@pytest.mark.parametrize("section,values", [
    ("compilation", {"is_compiling": True}),
    ("compilation", {"is_compile_pending": True}),
    ("compilation", {"is_domain_reload_pending": True}),
    ("compilation", {"has_compile_errors": True}),
    ("assets", {"is_updating": True}),
    ("editor", {"play_mode": {"is_changing": True}}),
])
async def test_raw_editor_snapshot_without_advice_waits_until_clear(coordinator, section, values):
    probes = 0
    calls = []
    async def send(command, params):
        nonlocal probes
        calls.append(command)
        if command == "get_editor_state":
            probes += 1
            return {"success": True, "data": {section: values}} if probes == 1 else READY
        assert probes >= 2
        return DONE
    assert await coordinator.run(context(), "unity", "execute_code", PARAMS, send) == DONE
    assert calls == ["get_editor_state", "get_editor_state", "execute_code"]


def failed_compilation(**compilation):
    return {"success": True, "data": {
        "compilation": {"has_compile_errors": True, **compilation},
        "execution": {"is_running": False, "blocker": {"success": False, "error": "compilation_failed", "data": {
            "error_count": 1, "state": "not_started", "execution_started": False,
            "errors": [{"file": "Assets/A.cs", "line": 35, "column": 3, "message": "error CS0618"}],
            "next_action": "Fix the errors, call refresh_unity"}}}}}


@pytest.mark.asyncio
async def test_failed_compilation_is_returned_at_once_and_frees_the_slot(coordinator):
    state = failed_compilation()
    calls = []

    async def send(command, params):
        calls.append(command)
        return state if command == "get_editor_state" else DONE

    result = await coordinator.run(context(), "unity", "execute_code", PARAMS, send)
    assert result["error"] == "compilation_failed"
    assert result["data"]["errors"][0]["file"] == "Assets/A.cs"
    assert result["data"]["execution_id"] == "first"
    assert result["data"]["execution_started"] is False
    assert calls == ["get_editor_state"]

    # The same request runs once the compilation is repaired.
    state = READY
    assert await coordinator.run(context(), "unity", "execute_code", PARAMS, send) == DONE


@pytest.mark.asyncio
@pytest.mark.parametrize("transition", [{"is_compiling": True}, {"is_compile_pending": True}])
async def test_errors_of_a_previous_compilation_do_not_fail_a_running_one(coordinator, transition):
    # Unity withholds the blocker while a transition can still clear the old failure.
    states = [{"success": True, "data": {"compilation": {"has_compile_errors": True, **transition},
                                         "execution": {"is_running": False, "blocker": None}}}] * 3 + [READY]

    async def send(command, params):
        return states.pop(0) if command == "get_editor_state" else DONE

    assert await coordinator.run(context(), "unity", "execute_code", PARAMS, send) == DONE
    assert not states


@pytest.mark.asyncio
async def test_compilation_that_fails_while_waiting_ends_the_wait(coordinator):
    states = [BUSY, BUSY, failed_compilation()]

    async def send(command, params):
        assert command == "get_editor_state"
        return states.pop(0)

    result = await coordinator.run(context(), "unity", "execute_code", PARAMS, send)
    assert result["error"] == "compilation_failed"


@pytest.mark.asyncio
async def test_compilation_failure_found_at_dispatch_is_final(coordinator):
    # Unity checks again right before the handler; that refusal carries no execution record.
    refusal = failed_compilation()["data"]["execution"]["blocker"]
    sends = []

    async def send(command, params):
        if command == "get_editor_state":
            return READY
        sends.append(params)
        return refusal

    result = await coordinator.run(context(), "unity", "execute_code", PARAMS, send)
    assert result["error"] == "compilation_failed"
    assert len(sends) == 1


@pytest.mark.asyncio
@pytest.mark.parametrize("tool,params,is_code", [
    ("execute_code", PARAMS, True),
    ("batch_execute", {"commands": [{"tool": "execute_code", "params": PARAMS}]}, True),
    ("manage_editor", {"action": "stop"}, False),
    ("execute_code", {"action": "get_execution_status"}, False),
])
async def test_only_code_admission_bypasses_middleware_reconnect_wait(monkeypatch, tool, params, is_code):
    from core.config import config
    from transport.unity_instance_middleware import UnityInstanceMiddleware
    from transport.plugin_hub import PluginHub
    monkeypatch.setattr(config, "transport_mode", "http")
    monkeypatch.setattr(config, "http_remote_hosted", False)
    middleware = UnityInstanceMiddleware()
    middleware.get_active_instance = AsyncMock(return_value="game@1234567890abcdef")
    monkeypatch.setattr(PluginHub, "is_configured", lambda: True)
    resolve = AsyncMock(return_value="plugin-session")
    monkeypatch.setattr(PluginHub, "_resolve_session_id", resolve)
    ctx = SimpleNamespace(set_state=AsyncMock())
    await middleware._inject_unity_instance(SimpleNamespace(
        fastmcp_context=ctx, message=SimpleNamespace(name=tool, arguments=params)))
    if is_code:
        resolve.assert_not_called()
    else:
        resolve.assert_awaited_once()
    ctx.set_state.assert_any_await("unity_instance", "game@1234567890abcdef", serializable=False)


def test_rest_command_route_without_mcp_session_cannot_bypass_admission():
    # Importing main configures process logging; isolate the real app route test
    # so infrastructure characterization tests retain their original logging.
    import subprocess
    import sys
    from pathlib import Path
    script = r"""
import asyncio, json
from types import SimpleNamespace
from unittest.mock import AsyncMock
from main import create_mcp_server
from core.config import config
from transport.plugin_hub import PluginHub
async def check():
    config.http_remote_hosted = False
    app = create_mcp_server(project_scoped_tools=True).http_app()
    route = next(route for route in app.routes if route.path == "/api/command")
    sessions = AsyncMock()
    PluginHub.get_sessions = sessions
    code = {"action": "execute", "code": "return 42;"}
    for command, params in [
        ("execute_code", code),
        ("batch_execute", {"commands": [{"tool": "execute_code", "params": code}]}),
        ("execute_custom_tool", {"tool_name": "execute_code", "parameters": code}),
    ]:
        result = await route.endpoint(SimpleNamespace(json=AsyncMock(return_value={"type": command, "params": params})))
        assert json.loads(result.body)["error"] == "code_execution_session_required"
    sessions.assert_not_called()
asyncio.run(check())
"""
    script = "import sys; sys.path.insert(0, " + repr(str(Path(__file__).parents[1] / "src")) + ")\n" + script
    result = subprocess.run([sys.executable, "-c", script], capture_output=True, text=True, timeout=30)
    assert result.returncode == 0, result.stdout + result.stderr


@pytest.mark.asyncio
@pytest.mark.parametrize("has_code", [True, False])
async def test_batch_frontend_reaches_admission_without_code_readiness_preflight(monkeypatch, has_code):
    import importlib
    batch = importlib.import_module("services.tools.batch_execute")
    ctx = context()
    limit = AsyncMock(return_value=25)
    send = AsyncMock(return_value={"success": False, "error": "code_execution_slot_occupied"})
    monkeypatch.setattr(batch, "_get_max_commands_from_editor_state", limit)
    monkeypatch.setattr(batch, "get_unity_instance_from_context", AsyncMock(return_value="game@1234567890abcdef"))
    monkeypatch.setattr(batch, "send_with_unity_instance", send)
    commands = [{"tool": "execute_code", "params": PARAMS}] if has_code else [
        {"tool": "manage_editor", "params": {"action": "stop"}}]
    result = await batch.batch_execute(ctx, commands)
    assert result["error"] == "code_execution_slot_occupied"
    send.assert_awaited_once()
    if has_code:
        limit.assert_not_called()
    else:
        limit.assert_awaited_once_with(ctx)


@pytest.mark.parametrize("batch", [False, True])
def test_retry_control_cleanup_preserves_csharp_return_value(batch):
    from transport.code_execution import without_retry
    returned = {"hint": "retry", "retry_after_ms": 123,
                "nested": [{"recommended_retry_after_ms": 456}]}
    execution = {"success": True, "hint": "retry", "data": {"result": returned, "retry_after_ms": 500}}
    value = {"success": True, "hint": "retry", "data": {"results": [
        {"tool": "execute_code", "result": execution}]}} if batch else execution
    cleaned = without_retry(value)
    assert "hint" not in cleaned
    child = cleaned["data"]["results"][0]["result"] if batch else cleaned
    assert "hint" not in child and "retry_after_ms" not in child["data"]
    assert child["data"]["result"] == returned


@pytest.mark.asyncio
async def test_blocked_main_thread_reports_unresponsive_without_executing(tmp_path):
    # A player build blocks Unity's main thread: state probes never answer.
    coordinator = CodeExecutionCoordinator(SlotStore(tmp_path / "slots.sqlite3"), idle_timeout=5.,
                                           poll_interval=.002, progress_interval=.01,
                                           unresponsive_timeout=.05, probe_timeout=.01)
    executions = []

    async def send(command, params):
        if command == "get_editor_state":
            await asyncio.sleep(10)
        executions.append(params)
        return DONE

    started = time.monotonic()
    result = await asyncio.wait_for(coordinator.run(context(), "unity", "execute_code", PARAMS, send), 2)
    assert time.monotonic() - started < 1
    assert result["error"] == "editor_unresponsive"
    assert result["data"]["execution_started"] is False
    assert executions == []


@pytest.mark.asyncio
async def test_disconnected_reload_keeps_waiting_until_ready(tmp_path):
    # A domain reload disconnects briefly; that is not an unresponsive main thread.
    coordinator = CodeExecutionCoordinator(SlotStore(tmp_path / "slots.sqlite3"), idle_timeout=5.,
                                           poll_interval=.002, progress_interval=.01,
                                           unresponsive_timeout=.02, probe_timeout=.01)
    probes = []

    async def send(command, params):
        if command == "get_editor_state":
            probes.append(1)
            if len(probes) < 40:
                raise ConnectionError("reloading")
            return READY
        return DONE

    result = await asyncio.wait_for(coordinator.run(context(), "unity", "execute_code", PARAMS, send), 2)
    assert result == DONE


@pytest.mark.asyncio
async def test_reconcile_without_definitive_state_releases_slot(tmp_path):
    # An Editor that answers without an execution state (old plugin journal error, or
    # disconnected for good) must not hold the shared slot forever.
    coordinator = CodeExecutionCoordinator(SlotStore(tmp_path / "slots.sqlite3"), idle_timeout=5.,
                                           poll_interval=.002, progress_interval=.01, reconcile_timeout=.05)

    async def send(command, params):
        if command == "get_editor_state":
            return READY
        if params["action"] == "execute":
            return {"success": False, "error": "execution_storage_error",
                    "data": {"execution_id": "first", "state": "queued"}}
        return {"success": False, "error": "execution_storage_error"}

    result = await asyncio.wait_for(coordinator.run(context(), "unity", "execute_code", PARAMS, send), 2)
    assert result["error"] == "execution_result_unknown"
    assert result["data"]["last_error"] == "execution_storage_error"
    assert coordinator.store.admit("unity", "B", "next")[1]


@pytest.mark.asyncio
async def test_live_execution_is_not_expired_by_reconcile_timeout(tmp_path):
    coordinator = CodeExecutionCoordinator(SlotStore(tmp_path / "slots.sqlite3"), idle_timeout=5.,
                                           poll_interval=.002, progress_interval=.01, reconcile_timeout=.02)
    polls = []

    async def send(command, params):
        if command == "get_editor_state":
            return READY
        if params["action"] == "execute":
            raise ConnectionError("reload")
        polls.append(1)
        await asyncio.sleep(.001)
        state = "running" if len(polls) < 60 else "completed"
        return {"success": True, "data": {"execution": {"state": state},
                                          "response": {"status": "success", "result": DONE}}}

    assert await asyncio.wait_for(coordinator.run(context(), "unity", "execute_code", PARAMS, send), 2) == DONE
    assert len(polls) == 60


@pytest.mark.asyncio
async def test_execution_lost_by_editor_restart_is_reported(coordinator):
    async def send(command, params):
        if command == "get_editor_state":
            return READY
        if params["action"] == "execute":
            raise ConnectionError("editor exited")
        return {"success": True, "data": {"execution": {"state": "lost"}}}

    result = await coordinator.run(context(), "unity", "execute_code", PARAMS, send)
    assert result["error"] == "execution_lost"
    assert result["data"]["execution_started"] is None


@pytest.mark.asyncio
async def test_repeated_execution_id_returns_stored_result_without_sending(coordinator):
    calls = []

    async def send(command, params):
        calls.append(command)
        return READY if command == "get_editor_state" else DONE

    assert await coordinator.run(context(), "unity", "execute_code", PARAMS, send) == DONE
    sent = calls.count("execute_code")
    assert await coordinator.run(context("B"), "unity", "execute_code", PARAMS, send) == DONE
    assert calls.count("execute_code") == sent
    conflict = await coordinator.run(context(), "unity", "execute_code", {**PARAMS, "code": "return 1;"}, send)
    assert conflict["error"] == "execution_id_conflict"
    assert calls.count("execute_code") == sent


@pytest.mark.asyncio
async def test_repeated_execution_id_after_unstarted_result_runs(coordinator):
    coordinator.idle_timeout = .05
    ready = False
    sends = []

    async def send(command, params):
        if command == "get_editor_state":
            return READY if ready else BUSY
        sends.append(params["attempt"])
        return DONE

    assert (await coordinator.run(context(), "unity", "execute_code", PARAMS, send))["error"] == "code_idle_wait_timeout"
    ready = True
    coordinator.idle_timeout = 5
    assert await coordinator.run(context(), "unity", "execute_code", PARAMS, send) == DONE
    assert len(sends) == 1


@pytest.mark.asyncio
async def test_player_build_answer_waits_as_a_transition(tmp_path):
    coordinator = CodeExecutionCoordinator(SlotStore(tmp_path / "slots.sqlite3"), idle_timeout=5.,
                                           poll_interval=.002, progress_interval=.01,
                                           unresponsive_timeout=.02, probe_timeout=.5)
    probes = []

    async def send(command, params):
        if command == "get_editor_state":
            probes.append(1)
            if len(probes) < 60:
                return {"success": True, "data": {"observed_at_unix_ms": int(time.time() * 1000),
                                                  "build": {"is_building_player": True},
                                                  "execution": {"is_running": False}}}
            return READY
        return DONE

    assert await asyncio.wait_for(coordinator.run(context(), "unity", "execute_code", PARAMS, send), 2) == DONE
    assert len(probes) == 60


def test_existing_store_without_fingerprint_column_is_migrated(tmp_path):
    import sqlite3
    path = tmp_path / "slots.sqlite3"
    with sqlite3.connect(str(path)) as db:
        db.execute("CREATE TABLE code_slots (token TEXT PRIMARY KEY, instance TEXT, session TEXT, "
                   "execution_id TEXT, created REAL, phase TEXT, result TEXT, owner TEXT, heartbeat REAL)")
        db.execute("INSERT INTO code_slots VALUES ('t','unity','s','old',1,'reconciling',NULL,'o',0)")
    store = SlotStore(path)
    slot, fresh = store.admit("unity", "A", "new")
    assert not fresh and slot.execution_id == "old" and slot.fingerprint is None
