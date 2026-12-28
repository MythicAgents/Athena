import asyncio
import importlib.util
import json
import pathlib
import sys
import types

import pytest
from mythic_container.MythicCommandBase import PTTaskMessageAllData

_PKG_NAME = "_athena_agent_functions"
_AGENT_FUNCTIONS_DIR = pathlib.Path(__file__).resolve().parents[1]


def _load_smb_module():
    if _PKG_NAME not in sys.modules:
        pkg = types.ModuleType(_PKG_NAME)
        pkg.__path__ = [str(_AGENT_FUNCTIONS_DIR)]
        pkg.__package__ = _PKG_NAME
        sys.modules[_PKG_NAME] = pkg
    mod_name = f"{_PKG_NAME}.smb"
    if mod_name in sys.modules:
        return sys.modules[mod_name]
    spec = importlib.util.spec_from_file_location(mod_name, _AGENT_FUNCTIONS_DIR / "smb.py")
    assert spec is not None and spec.loader is not None
    module = importlib.util.module_from_spec(spec)
    sys.modules[mod_name] = module
    spec.loader.exec_module(module)
    return module


smb_mod = _load_smb_module()


def _make_task_data(params: str) -> PTTaskMessageAllData:
    task_data = PTTaskMessageAllData(
        task={
            "id": 99,
            "params": params,
            "original_params": params,
            "tasking_location": "command_line",
            "parameter_group_name": "Default",
        },
        payload={
            "os": "Windows",
            "uuid": "11111111-2222-3333-4444-555555555555",
            "payload_type": "athena",
        },
        build_parameters=[],
        args=smb_mod.SmbArguments,
    )
    asyncio.run(task_data.args.parse_arguments())
    asyncio.run(task_data.args.verify_required_args_have_values())
    return task_data


def test_smb_unlink_with_uuid_parses_and_validates():
    child_uuid = "8528a3ab-08e9-42dc-9d24-41a7c51116ef"
    task_data = _make_task_data(json.dumps({"action": "unlink", "hostname": child_uuid}))

    assert task_data.args.get_arg("action") == "unlink"
    assert task_data.args.get_arg("hostname") == child_uuid
    assert task_data.args.get_arg("pipename") == ""

    cmd = smb_mod.SmbCommand(agent_path=pathlib.Path("."), agent_code_path=".", agent_browserscript_path=pathlib.Path("."))
    resp = asyncio.run(cmd.create_go_tasking(task_data))
    assert resp.Success is True
    assert resp.DisplayParams == f"unlink from {child_uuid}"


def test_smb_unlink_no_target_and_list_do_not_raise():
    for raw, expected_action, expected_display in [
        (json.dumps({"action": "unlink"}), "unlink", "unlink"),
        (json.dumps({"action": "list"}), "list", "list"),
        ("", "list", "list"),
    ]:
        task_data = _make_task_data(raw)
        assert task_data.args.get_arg("action") == expected_action

        cmd = smb_mod.SmbCommand(agent_path=pathlib.Path("."), agent_code_path=".", agent_browserscript_path=pathlib.Path("."))
        resp = asyncio.run(cmd.create_go_tasking(task_data))
        assert resp.Success is True
        assert resp.DisplayParams == expected_display


def test_smb_unlink_json_preserves_link_id():
    payload = json.dumps({"action": "unlink", "link_id": "8528a3ab-08e9-42dc-9d24-41a7c51116ef"})
    task_data = _make_task_data(payload)

    assert task_data.args.get_arg("action") == "unlink"
    assert task_data.args.get_arg("link_id") == "8528a3ab-08e9-42dc-9d24-41a7c51116ef"

    serialized = json.loads(str(task_data.args))
    assert serialized["action"] == "unlink"
    assert serialized["link_id"] == "8528a3ab-08e9-42dc-9d24-41a7c51116ef"

    cmd = smb_mod.SmbCommand(agent_path=pathlib.Path("."), agent_code_path=".", agent_browserscript_path=pathlib.Path("."))
    resp = asyncio.run(cmd.create_go_tasking(task_data))
    assert resp.Success is True
    assert resp.DisplayParams == "unlink 8528a3ab-08e9-42dc-9d24-41a7c51116ef"


def test_smb_link_requires_hostname_and_pipename():
    cmd = smb_mod.SmbCommand(agent_path=pathlib.Path("."), agent_code_path=".", agent_browserscript_path=pathlib.Path("."))

    missing_pipe = _make_task_data(json.dumps({"action": "link", "hostname": "127.0.0.1"}))
    resp_err = asyncio.run(cmd.create_go_tasking(missing_pipe))
    assert resp_err.Success is False
    assert "hostname" in (resp_err.Error or "").lower()

    valid_link = _make_task_data(
        json.dumps({"action": "link", "hostname": "127.0.0.1", "pipename": "athena_pipe"})
    )
    resp_ok = asyncio.run(cmd.create_go_tasking(valid_link))
    assert resp_ok.Success is True
    assert resp_ok.DisplayParams == "link to 127.0.0.1 with pipe athena_pipe"
