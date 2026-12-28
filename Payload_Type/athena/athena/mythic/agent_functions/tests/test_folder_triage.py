import asyncio
import importlib.util
import json
import pathlib
import sys
import types
from unittest.mock import AsyncMock, patch

import pytest
from mythic_container.MythicCommandBase import PTTaskMessageAllData, ParameterType, SupportedOS

_PKG_NAME = "_athena_agent_functions"
_AGENT_FUNCTIONS_DIR = pathlib.Path(__file__).resolve().parents[1]


def _ensure_pkg():
    if _PKG_NAME not in sys.modules:
        pkg = types.ModuleType(_PKG_NAME)
        pkg.__path__ = [str(_AGENT_FUNCTIONS_DIR)]
        pkg.__package__ = _PKG_NAME
        sys.modules[_PKG_NAME] = pkg


def _load_mod(filename: str, mod_suffix: str):
    _ensure_pkg()
    mod_name = f"{_PKG_NAME}.{mod_suffix}"
    if mod_name in sys.modules:
        return sys.modules[mod_name]
    spec = importlib.util.spec_from_file_location(mod_name, _AGENT_FUNCTIONS_DIR / filename)
    assert spec is not None and spec.loader is not None
    module = importlib.util.module_from_spec(spec)
    sys.modules[mod_name] = module
    spec.loader.exec_module(module)
    return module


def _make_task_data(
    args_cls,
    params: str | dict,
    group_name: str = "Default",
    callback_id: int | None = None,
) -> PTTaskMessageAllData:
    encoded = json.dumps(params) if isinstance(params, dict) else params
    kwargs = {
        "task": {
            "id": 91,
            "params": encoded,
            "original_params": encoded,
            "tasking_location": "command_line",
            "parameter_group_name": group_name,
        },
        "payload": {
            "os": "Windows",
            "uuid": "11111111-2222-3333-4444-555555555555",
            "payload_type": "athena",
        },
        "build_parameters": [],
        "args": args_cls,
    }
    if callback_id is not None:
        kwargs["callback"] = {"id": callback_id}
    task_data = PTTaskMessageAllData(**kwargs)
    if isinstance(params, dict):
        asyncio.run(task_data.args.parse_dictionary(params))
    else:
        asyncio.run(task_data.args.parse_arguments())
    asyncio.run(task_data.args.verify_required_args_have_values())
    return task_data


folder_triage_mod = _load_mod("folder-triage.py", "folder_triage")


def _make_cmd():
    return folder_triage_mod.FolderTriageCommand(
        agent_path=pathlib.Path("."),
        agent_code_path=".",
        agent_browserscript_path=pathlib.Path("."),
    )


def _fake_task(task_id: int, params: dict, *, completed: bool = True, status: str = "completed"):
    return types.SimpleNamespace(
        TaskID=task_id,
        Completed=completed,
        Status=status,
        Params=json.dumps(params),
    )


def _expected_default_rules_bytes() -> bytes:
    data = json.loads(folder_triage_mod.DEFAULT_RULES_PATH.read_text(encoding="utf-8"))
    return json.dumps(data, separators=(",", ":")).encode("utf-8")


def test_folder_triage_targets_param_is_array():
    targets_param = next(a for a in folder_triage_mod.FolderTriageArguments("").args if a.name == "targets")
    assert targets_param.type == ParameterType.Array


def test_folder_triage_json_preserves_local_unc_comma_paths_and_optional_flags():
    td = _make_task_data(
        folder_triage_mod.FolderTriageArguments,
        json.dumps(
            {
                "targets": [r"C:\Program Files\MyApp", r"C:\Shares\Legal, Tax", r"\\dc01\SYSVOL"],
                "roots-only": True,
                "denied": True,
                "interest": 2,
                "max-grep-size": 500000,
                "context": 64,
                "threads": 16,
                "timeout": 30,
            }
        ),
    )
    assert td.args.get_arg("targets") == [r"C:\Program Files\MyApp", r"C:\Shares\Legal, Tax", r"\\dc01\SYSVOL"]
    assert td.args.get_arg("roots_only") is True
    assert td.args.get_arg("denied") is True
    assert td.args.get_arg("interest") == 2
    assert td.args.get_arg("max_grep_size") == 500000
    assert td.args.get_arg("context") == 64
    assert td.args.get_arg("threads") == 16
    assert td.args.get_arg("timeout") == 30

    fake_file = types.SimpleNamespace(AgentFileId="default-rules-uuid")
    with patch.object(folder_triage_mod, "create_mythic_file", new=AsyncMock(return_value=fake_file)) as mock_create:
        resp = asyncio.run(_make_cmd().create_go_tasking(td))

    assert resp.DisplayParams == r"C:\Program Files\MyApp, C:\Shares\Legal, Tax, \\dc01\SYSVOL, roots_only, denied, interest>=2, max_grep=500000, context=64, threads=16, timeout=30s"
    assert td.args.get_arg("default_rules_file") == "default-rules-uuid"
    mock_create.assert_awaited_once_with(
        91,
        _expected_default_rules_bytes(),
        "folder_triage_rules.json",
        delete_after_fetch=True,
    )


@pytest.mark.parametrize(
    "raw",
    [
        "",
        "   ",
        r"C:\Users \\dc01\SYSVOL",
        "-roots-only",
        '{"targets": ',
        '["not", "an", "object"]',
    ],
)
def test_folder_triage_invalid_raw_args_raise(raw):
    with pytest.raises(ValueError):
        _make_task_data(folder_triage_mod.FolderTriageArguments, raw)


def test_folder_triage_targetlist_and_rules_file_preserve_file_ids_and_skip_default_rules():
    assert folder_triage_mod.FolderTriageCommand.cmd == "folder-triage"
    assert folder_triage_mod.FolderTriageCommand.attributes.supported_os == [SupportedOS.Windows]

    targets_id = "11111111-2222-4333-8444-555555555555"
    rules_id = "22222222-3333-4444-8555-666666666666"
    td = _make_task_data(
        folder_triage_mod.FolderTriageArguments,
        {"inputlist": targets_id, "rules_file": rules_id, "roots_only": True, "interest": 2},
        group_name="TargetList",
    )

    async def fake_get_name(file_id: str) -> str:
        return "targets.txt" if file_id == targets_id else "custom_rules.json"

    with (
        patch.object(folder_triage_mod, "get_mythic_file_name", side_effect=fake_get_name),
        patch.object(folder_triage_mod, "create_mythic_file", new=AsyncMock()) as mock_create,
        patch.object(folder_triage_mod, "SendMythicRPCTaskSearch", new=AsyncMock()) as mock_search,
    ):
        resp = asyncio.run(_make_cmd().create_go_tasking(td))

    assert resp.Success is True
    assert td.args.get_arg("inputlist") == targets_id
    assert not td.args.has_arg("targetlist")
    assert td.args.get_arg("rules_file") == rules_id
    assert not td.args.has_arg("rules_json")
    assert not td.args.has_arg("default_rules_file")
    mock_create.assert_not_awaited()
    mock_search.assert_not_awaited()
    assert "targets.txt" in resp.DisplayParams
    assert "rules=custom_rules.json" in resp.DisplayParams
    assert "roots_only" in resp.DisplayParams
    assert "interest>=2" in resp.DisplayParams


def test_folder_triage_creates_default_rules_file_on_first_run():
    td = _make_task_data(folder_triage_mod.FolderTriageArguments, {"targets": [r"C:\Users"]}, callback_id=7)
    search_resp = types.SimpleNamespace(Success=True, Tasks=[])
    fake_file = types.SimpleNamespace(AgentFileId="rules-file-uuid-1")
    with (
        patch.object(folder_triage_mod, "SendMythicRPCTaskSearch", new=AsyncMock(return_value=search_resp)) as mock_search,
        patch.object(folder_triage_mod, "create_mythic_file", new=AsyncMock(return_value=fake_file)) as mock_create,
    ):
        resp = asyncio.run(_make_cmd().create_go_tasking(td))

    assert resp.Success is True
    mock_search.assert_awaited_once()
    msg = mock_search.await_args.args[0]
    assert msg.SearchCallbackID == 7
    assert msg.SearchCommandNames == ["folder-triage"]
    assert msg.SearchCompleted is True

    mock_create.assert_awaited_once_with(
        91,
        _expected_default_rules_bytes(),
        "folder_triage_rules.json",
        delete_after_fetch=True,
    )
    assert td.args.get_arg("default_rules_file") == "rules-file-uuid-1"
    decoded = json.loads(mock_create.await_args.args[1].decode("utf-8"))
    assert len(decoded["rules"]) == 100
    assert len(decoded["passwords"]) == 17


def test_folder_triage_omits_default_rules_file_after_prior_completed_delivery():
    td = _make_task_data(folder_triage_mod.FolderTriageArguments, {"targets": [r"C:\Users"]}, callback_id=7)
    prior = _fake_task(10, {"targets": [r"C:\Temp"], "default_rules_file": "prior-rules-uuid"})
    search_resp = types.SimpleNamespace(Success=True, Tasks=[prior])
    with (
        patch.object(folder_triage_mod, "SendMythicRPCTaskSearch", new=AsyncMock(return_value=search_resp)),
        patch.object(folder_triage_mod, "create_mythic_file", new=AsyncMock()) as mock_create,
    ):
        resp = asyncio.run(_make_cmd().create_go_tasking(td))

    assert resp.Success is True
    assert not td.args.has_arg("default_rules_file")
    mock_create.assert_not_awaited()


@pytest.mark.parametrize(
    "prior_tasks,rpc_success",
    [
        ([_fake_task(10, {"default_rules_file": "prior-uuid"}, status="error")], True),
        ([_fake_task(10, {"targets": [r"C:\Temp"], "rules_file": "custom-uuid"})], True),
        ([_fake_task(91, {"default_rules_file": "self-uuid"})], True),
        ([], False),
    ],
)
def test_folder_triage_resends_default_rules_file_when_prior_delivery_unconfirmed(prior_tasks, rpc_success):
    td = _make_task_data(folder_triage_mod.FolderTriageArguments, {"targets": [r"C:\Users"]}, callback_id=7)
    search_resp = types.SimpleNamespace(Success=rpc_success, Tasks=prior_tasks)
    fake_file = types.SimpleNamespace(AgentFileId="resent-rules-uuid")
    with (
        patch.object(folder_triage_mod, "SendMythicRPCTaskSearch", new=AsyncMock(return_value=search_resp)),
        patch.object(folder_triage_mod, "create_mythic_file", new=AsyncMock(return_value=fake_file)) as mock_create,
    ):
        resp = asyncio.run(_make_cmd().create_go_tasking(td))

    assert resp.Success is True
    assert td.args.get_arg("default_rules_file") == "resent-rules-uuid"
    mock_create.assert_awaited_once()


def test_folder_triage_targetlist_group_sends_default_rules_file_only_first_time():
    targets_id = "11111111-2222-4333-8444-555555555555"
    fake_file = types.SimpleNamespace(AgentFileId="first-rules-uuid")

    with patch.object(folder_triage_mod, "get_mythic_file_name", new=AsyncMock(return_value="targets.txt")):
        first = _make_task_data(folder_triage_mod.FolderTriageArguments, {"inputlist": targets_id}, group_name="TargetList", callback_id=9)
        with (
            patch.object(folder_triage_mod, "SendMythicRPCTaskSearch", new=AsyncMock(return_value=types.SimpleNamespace(Success=True, Tasks=[]))),
            patch.object(folder_triage_mod, "create_mythic_file", new=AsyncMock(return_value=fake_file)) as mock_create_first,
        ):
            asyncio.run(_make_cmd().create_go_tasking(first))
        assert first.args.get_arg("inputlist") == targets_id
        assert first.args.get_arg("default_rules_file") == "first-rules-uuid"
        mock_create_first.assert_awaited_once()

        second = _make_task_data(folder_triage_mod.FolderTriageArguments, {"inputlist": targets_id}, group_name="TargetList", callback_id=9)
        prior = _fake_task(12, {"inputlist": targets_id, "default_rules_file": "first-rules-uuid"})
        with (
            patch.object(folder_triage_mod, "SendMythicRPCTaskSearch", new=AsyncMock(return_value=types.SimpleNamespace(Success=True, Tasks=[prior]))),
            patch.object(folder_triage_mod, "create_mythic_file", new=AsyncMock()) as mock_create_second,
        ):
            asyncio.run(_make_cmd().create_go_tasking(second))
        assert second.args.get_arg("inputlist") == targets_id
        assert not second.args.has_arg("default_rules_file")
        mock_create_second.assert_not_awaited()


@pytest.mark.parametrize(
    "bad_params",
    [
        {},
        {"roots_only": True},
        {"targets": []},
        {"targets": ["   "]},
        {"targets": r"\\dc01\SYSVOL"},
        {"targets": [r"\\dc01\SYSVOL"], "interest": 4},
        {"targets": [r"\\dc01\SYSVOL"], "threads": 0},
        {"targets": [r"\\dc01\SYSVOL"], "threads": 65},
        {"targets": [r"\\dc01\SYSVOL"], "max_grep_size": -1},
        {"targets": [r"\\dc01\SYSVOL"], "context": 70000},
        {"targets": [r"\\dc01\SYSVOL"], "timeout": -5},
    ],
)
def test_folder_triage_validates_bounds(bad_params):
    with pytest.raises(ValueError):
        _make_task_data(folder_triage_mod.FolderTriageArguments, bad_params)
