import asyncio
import importlib.util
import json
import pathlib
import sys
import types

from mythic_container.MythicCommandBase import PTTaskMessageAllData

_PKG_NAME = "_athena_agent_functions"
_AGENT_FUNCTIONS_DIR = pathlib.Path(__file__).resolve().parents[1]


def _load_tcp_module():
    if _PKG_NAME not in sys.modules:
        pkg = types.ModuleType(_PKG_NAME)
        pkg.__path__ = [str(_AGENT_FUNCTIONS_DIR)]
        pkg.__package__ = _PKG_NAME
        sys.modules[_PKG_NAME] = pkg
    mod_name = f"{_PKG_NAME}.tcp"
    if mod_name in sys.modules:
        return sys.modules[mod_name]
    spec = importlib.util.spec_from_file_location(mod_name, _AGENT_FUNCTIONS_DIR / "tcp.py")
    assert spec is not None and spec.loader is not None
    module = importlib.util.module_from_spec(spec)
    sys.modules[mod_name] = module
    spec.loader.exec_module(module)
    return module


tcp_mod = _load_tcp_module()


def _make_task_data(params: str) -> PTTaskMessageAllData:
    task_data = PTTaskMessageAllData(
        task={
            "id": 100,
            "params": params,
            "original_params": params,
            "tasking_location": "command_line",
            "parameter_group_name": "Default",
        },
        payload={
            "os": "Linux",
            "uuid": "11111111-2222-3333-4444-555555555555",
            "payload_type": "athena",
        },
        build_parameters=[],
        args=tcp_mod.TcpArguments,
    )
    asyncio.run(task_data.args.parse_arguments())
    asyncio.run(task_data.args.verify_required_args_have_values())
    return task_data


def _make_cmd():
    return tcp_mod.TcpCommand(
        agent_path=pathlib.Path("."),
        agent_code_path=".",
        agent_browserscript_path=pathlib.Path("."),
    )


def test_tcp_link_requires_hostname_and_valid_port():
    cmd = _make_cmd()

    missing_port = _make_task_data(json.dumps({"action": "link", "hostname": "127.0.0.1"}))
    resp_err = asyncio.run(cmd.create_go_tasking(missing_port))
    assert resp_err.Success is False
    assert "port" in (resp_err.Error or "").lower()

    bad_port = _make_task_data(json.dumps({"action": "link", "hostname": "127.0.0.1", "port": 70000}))
    resp_bad = asyncio.run(cmd.create_go_tasking(bad_port))
    assert resp_bad.Success is False

    valid = _make_task_data(json.dumps({"action": "link", "hostname": "127.0.0.1", "port": 40000}))
    resp_ok = asyncio.run(cmd.create_go_tasking(valid))
    assert resp_ok.Success is True
    assert resp_ok.DisplayParams == "link to 127.0.0.1:40000"


def test_tcp_unlink_and_list_defaults():
    cmd = _make_cmd()
    for raw, expected_action, expected_display in [
        (json.dumps({"action": "unlink", "link_id": "abc-123"}), "unlink", "unlink abc-123"),
        (json.dumps({"action": "unlink", "hostname": "10.0.0.2", "port": 4444}), "unlink", "unlink from 10.0.0.2:4444"),
        (json.dumps({"action": "unlink"}), "unlink", "unlink"),
        ("", "list", "list"),
    ]:
        td = _make_task_data(raw)
        assert td.args.get_arg("action") == expected_action
        resp = asyncio.run(cmd.create_go_tasking(td))
        assert resp.Success is True
        assert resp.DisplayParams == expected_display
