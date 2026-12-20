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


def _make_task_data(args_cls, params: str | dict) -> PTTaskMessageAllData:
    encoded = json.dumps(params) if isinstance(params, dict) else params
    task_data = PTTaskMessageAllData(
        task={
            "id": 77,
            "params": encoded,
            "original_params": encoded,
            "tasking_location": "command_line",
            "parameter_group_name": "Default",
        },
        payload={
            "os": "Windows",
            "uuid": "11111111-2222-3333-4444-555555555555",
            "payload_type": "athena",
        },
        build_parameters=[],
        args=args_cls,
    )
    if isinstance(params, dict):
        asyncio.run(task_data.args.parse_dictionary(params))
    else:
        asyncio.run(task_data.args.parse_arguments())
    asyncio.run(task_data.args.verify_required_args_have_values())
    return task_data


arp_mod = _load_mod("arp-scan.py", "arp_scan")


@pytest.mark.parametrize(
    ("raw", "expected_cidr", "expected_timeout"),
    [
        ("192.168.1.0/24", "192.168.1.0/24", 60),
        ("192.168.1.0/24 15", "192.168.1.0/24", 15),
        ("-cidr 10.0.0.0/24", "10.0.0.0/24", 60),
        ("-cidr 10.0.0.0/24 -timeout 25", "10.0.0.0/24", 25),
        ("--cidr=172.16.0.0/24 --timeout=10", "172.16.0.0/24", 10),
        ('{"cidr": "192.168.1.0/24", "timeout": 30}', "192.168.1.0/24", 30),
        ('{"cidr": "192.168.1.0/24"}', "192.168.1.0/24", 60),
        ({"cidr": "10.1.2.0/24", "timeout": 12}, "10.1.2.0/24", 12),
    ],
)
def test_arp_scan_argument_parsing(raw, expected_cidr, expected_timeout):
    task_data = _make_task_data(arp_mod.ArpScanArguments, raw)
    assert task_data.args.get_arg("cidr") == expected_cidr
    assert task_data.args.get_arg("timeout") == expected_timeout


@pytest.mark.parametrize(
    "raw",
    [
        "",
        "   ",
        "-cidr",
        "-timeout 10",
        "192.168.1.0/24 0",
        "192.168.1.0/24 -5",
        "192.168.1.0/24 notanumber",
        "-unknown foo",
        "192.168.1.0/24 10 extra",
    ],
)
def test_arp_scan_invalid_arguments_raise(raw):
    with pytest.raises(ValueError):
        _make_task_data(arp_mod.ArpScanArguments, raw)


def test_arp_scan_create_go_tasking_sets_display_params():
    task_data = _make_task_data(arp_mod.ArpScanArguments, "192.168.1.0/24 20")
    cmd = arp_mod.ArpScanCommand(
        agent_path=pathlib.Path("."),
        agent_code_path=".",
        agent_browserscript_path=pathlib.Path("."),
    )
    resp = asyncio.run(cmd.create_go_tasking(task_data))
    assert resp.Success is True
    assert resp.DisplayParams == "192.168.1.0/24 (timeout: 20s)"
