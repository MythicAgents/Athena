import asyncio
import base64
import importlib.util
import json
import pathlib
import sys
import types
import uuid
from types import SimpleNamespace
from unittest.mock import AsyncMock, patch

import pytest
from mythic_container.MythicCommandBase import (
    PTTaskCompletionFunctionMessage,
    PTTaskMessageAllData,
)

_PKG_NAME = "_athena_agent_functions"
_AGENT_FUNCTIONS_DIR = pathlib.Path(__file__).resolve().parents[1]


def _ensure_pkg():
    if _PKG_NAME not in sys.modules:
        pkg = types.ModuleType(_PKG_NAME)
        pkg.__path__ = [str(_AGENT_FUNCTIONS_DIR)]
        pkg.__package__ = _PKG_NAME
        sys.modules[_PKG_NAME] = pkg


def _load_module(filename: str, mod_suffix: str):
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


ds_mod = _load_module("ds.py", "ds")
ds_connect_mod = _load_module("ds-connect.py", "ds_connect")
ds_query_mod = _load_module("ds-query.py", "ds_query")
load_asm_mod = _load_module("load-assembly.py", "load_assembly")
plugin_utilities = sys.modules[f"{_PKG_NAME}.athena_utils.plugin_utilities"]


def _b64(data: str | bytes) -> str:
    raw = data.encode("utf-8") if isinstance(data, str) else data
    return base64.b64encode(raw).decode("ascii")


def _make_task_data(args_cls, params: dict, group_name: str = "Default", payload_os: str = "Windows") -> PTTaskMessageAllData:
    params_json = json.dumps(params)
    task_data = PTTaskMessageAllData(
        task={
            "id": 77,
            "params": params_json,
            "original_params": params_json,
            "tasking_location": "command_line",
            "parameter_group_name": group_name,
        },
        payload={
            "os": payload_os,
            "uuid": "11111111-2222-3333-4444-555555555555",
            "payload_type": "athena",
        },
        build_parameters=[],
        args=args_cls,
    )
    asyncio.run(task_data.args.parse_arguments())
    return task_data


class TestDecodeLdap:
    def test_decodes_guid_sid_filetime_generalized_time_multiline_and_text(self):
        expected_guid = uuid.UUID("12345678-9abc-def0-1234-56789abcdef0")
        # S-1-5-21-67305985-134678021-500
        sid_bytes = bytes([
            0x01, 0x04, 0x00, 0x00, 0x00, 0x00, 0x00, 0x05,
            0x15, 0x00, 0x00, 0x00,
            0x01, 0x02, 0x03, 0x04,
            0x05, 0x06, 0x07, 0x08,
            0xF4, 0x01, 0x00, 0x00,
        ])
        # 2024-01-01T00:00:00 in Windows FILETIME ticks
        ascii_filetime = "133485408000000000"
        binary_filetime = (133485408000000000).to_bytes(8, "little", signed=False)

        payload = [
            {
                "DistinguishedName": "CN=Administrator,CN=Users,DC=corp,DC=local",
                "Attributes": {
                    "cn": [_b64("Administrator")],
                    "objectGUID": [_b64(expected_guid.bytes_le)],
                    "objectSid": [_b64(sid_bytes)],
                    "pwdLastSet": [_b64(ascii_filetime)],
                    "lastLogon": [_b64(binary_filetime)],
                    "accountExpires": [_b64(str(0x7FFFFFFFFFFFFFFF))],
                    "lockoutTime": [_b64("0")],
                    "whenCreated": [_b64("20240102030405.0Z")],
                    "memberOf": [
                        _b64("CN=Domain Admins,CN=Users,DC=corp,DC=local"),
                        _b64("CN=Enterprise Admins,CN=Users,DC=corp,DC=local"),
                    ],
                },
            }
        ]

        output = plugin_utilities.decode_ldap(json.dumps(payload))

        assert "CN=Administrator,CN=Users,DC=corp,DC=local" in output
        assert "cn: Administrator" in output
        assert f"objectGUID: {expected_guid}" in output
        assert "objectSid: S-1-5-21-67305985-134678021-500" in output
        assert "pwdLastSet: 2024-01-01T00:00:00" in output
        assert "lastLogon: 2024-01-01T00:00:00" in output
        assert "accountExpires: Never" in output
        assert "lockoutTime: Never" in output
        assert "whenCreated: \n\t\t2024-01-02T03:04:05" in output
        assert "\t\tCN=Domain Admins,CN=Users,DC=corp,DC=local" in output
        assert "\t\tCN=Enterprise Admins,CN=Users,DC=corp,DC=local" in output

    def test_decodes_snake_case_ldap_payload_and_empty_list(self):
        assert plugin_utilities.decode_ldap("[]") == ""

        expected_guid = uuid.UUID("abcdef01-2345-6789-abcd-ef0123456789")
        # S-1-5-21-67305985-134678021-500
        sid_bytes = bytes([
            0x01, 0x04, 0x00, 0x00, 0x00, 0x00, 0x00, 0x05,
            0x15, 0x00, 0x00, 0x00,
            0x01, 0x02, 0x03, 0x04,
            0x05, 0x06, 0x07, 0x08,
            0xF4, 0x01, 0x00, 0x00,
        ])
        ascii_filetime = "133485408000000000"

        payload = [
            {
                "distinguished_name": "CN=Bob,CN=Users,DC=corp,DC=local",
                "attributes": {
                    "cn": [_b64("Bob")],
                    "objectGUID": [_b64(expected_guid.bytes_le)],
                    "objectSid": [_b64(sid_bytes)],
                    "pwdLastSet": [_b64(ascii_filetime)],
                    "whenCreated": [_b64("20240506070809.0Z")],
                    "memberOf": [
                        _b64("CN=Domain Users,CN=Users,DC=corp,DC=local"),
                        _b64("CN=IT Ops,CN=Users,DC=corp,DC=local"),
                    ],
                },
            }
        ]

        output = plugin_utilities.decode_ldap(json.dumps(payload))

        assert "CN=Bob,CN=Users,DC=corp,DC=local" in output
        assert "cn: Bob" in output
        assert f"objectGUID: {expected_guid}" in output
        assert "objectSid: S-1-5-21-67305985-134678021-500" in output
        assert "pwdLastSet: 2024-01-01T00:00:00" in output
        assert "whenCreated: \n\t\t2024-05-06T07:08:09" in output
        assert "\t\tCN=Domain Users,CN=Users,DC=corp,DC=local" in output
        assert "\t\tCN=IT Ops,CN=Users,DC=corp,DC=local" in output

    def test_handles_malformed_binary_and_passthrough_inputs(self):
        assert plugin_utilities.decode_ldap("") == ""
        assert plugin_utilities.decode_ldap("   ") == "   "
        assert plugin_utilities.decode_ldap("No active LDAP connection") == "No active LDAP connection"
        assert plugin_utilities.decode_ldap('{"not": "a list"}') == '{"not": "a list"}'

        malformed_entry = [
            "ignored-non-dict",
            {
                "Attributes": {
                    "objectGUID": [_b64(b"short")],
                    "objectSid": [_b64(b"\x01\x05\x00\x00\x00\x00\x00\x05")],
                    "pwdLastSet": [_b64(b"\xff\xfe")],
                    "whenCreated": [_b64("not-a-timestamp")],
                    "rawBin": [_b64(b"\xff\xfe\xfd")],
                    "emptyAttr": [],
                }
            },
        ]

        output = plugin_utilities.decode_ldap(json.dumps(malformed_entry))

        assert "(unknown)" in output
        assert "objectGUID: (invalid guid)" in output
        assert "objectSid: (invalid sid)" in output
        assert "pwdLastSet: (invalid filetime)" in output
        assert "(binary timestamp data)" in output
        assert "rawBin: (binary data)" in output
        assert "emptyAttr: \n" in output


class TestDsCommandWrappers:
    def test_ds_command_creates_tasking(self):
        task_data = _make_task_data(ds_mod.DsArguments, {"action": "disconnect"})
        cmd = ds_mod.DsCommand(
            agent_path=pathlib.Path("."),
            agent_code_path=".",
            agent_browserscript_path=pathlib.Path("."),
        )

        resp = asyncio.run(cmd.create_go_tasking(task_data))

        assert resp.Success is True
        assert resp.TaskID == 77

    def test_ds_connect_dispatches_directly_to_ds_plugin(self):
        task_data = _make_task_data(
            ds_connect_mod.DsConnectArguments,
            {
                "username": "alice",
                "password": "secret",
                "domain": "corp.local",
                "server": "dc01.corp.local",
            },
        )
        cmd = ds_connect_mod.DsConnectCommand(
            agent_path=pathlib.Path("."),
            agent_code_path=".",
            agent_browserscript_path=pathlib.Path("."),
        )

        resp = asyncio.run(cmd.create_go_tasking(task_data))

        assert resp.Success is True
        assert resp.CommandName == "ds"
        assert "secret" not in (resp.DisplayParams or "")
        assert "alice" in (resp.DisplayParams or "")
        assert json.loads(str(task_data.args)) == {
            "action": "connect",
            "username": "alice",
            "password": "secret",
            "domain": "corp.local",
            "server": "dc01.corp.local",
        }

    def test_ds_connect_display_preserves_upn_and_rejects_partial_credentials(self):
        cmd = ds_connect_mod.DsConnectCommand(
            agent_path=pathlib.Path("."),
            agent_code_path=".",
            agent_browserscript_path=pathlib.Path("."),
        )

        upn_task = _make_task_data(
            ds_connect_mod.DsConnectArguments,
            {
                "username": "alice@other.local",
                "password": "secret",
                "domain": "corp.local",
                "server": "dc01.corp.local:636",
            },
        )
        resp = asyncio.run(cmd.create_go_tasking(upn_task))
        assert resp.DisplayParams == "dc01.corp.local:636 as alice@other.local"

        partial_user = _make_task_data(
            ds_connect_mod.DsConnectArguments,
            {"username": "alice", "domain": "corp.local"},
        )
        with pytest.raises(ValueError, match="Both username and password"):
            asyncio.run(cmd.create_go_tasking(partial_user))

        ds_cmd = ds_mod.DsCommand(
            agent_path=pathlib.Path("."),
            agent_code_path=".",
            agent_browserscript_path=pathlib.Path("."),
        )
        partial_pass = _make_task_data(
            ds_mod.DsArguments,
            {"action": "connect", "password": "secret", "domain": "corp.local"},
        )
        with pytest.raises(ValueError, match="Both username and password"):
            asyncio.run(ds_cmd.create_go_tasking(partial_pass))

    def test_ds_query_dispatches_ds_query_subtask_with_ldap_callback(self):
        task_data = _make_task_data(
            ds_query_mod.DsQueryArguments,
            {
                "ldapfilter": "(adminCount=1)",
                "objectcategory": "user",
                "searchbase": "DC=corp,DC=local",
                "properties": "cn,mail",
            },
        )
        cmd = ds_query_mod.DsQueryCommand(
            agent_path=pathlib.Path("."),
            agent_code_path=".",
            agent_browserscript_path=pathlib.Path("."),
        )

        with patch.object(
            plugin_utilities,
            "SendMythicRPCTaskCreateSubtask",
            new=AsyncMock(return_value=SimpleNamespace(Success=True, Error="")),
        ) as mock_subtask:
            resp = asyncio.run(cmd.create_go_tasking(task_data))

        assert resp.Success is True
        assert cmd.completion_functions["command_callback"] is plugin_utilities.default_ldap_completion_callback
        subtask_msg = mock_subtask.await_args.args[0]
        assert subtask_msg.CommandName == "ds"
        assert subtask_msg.SubtaskCallbackFunction == "command_callback"
        assert json.loads(subtask_msg.Params) == {
            "action": "query",
            "objectcategory": "user",
            "ldapfilter": "(adminCount=1)",
            "searchbase": "DC=corp,DC=local",
            "properties": "cn,mail",
        }

    def test_ds_query_raises_when_subtask_creation_fails(self):
        task_data = _make_task_data(ds_query_mod.DsQueryArguments, {"objectcategory": "*"})
        cmd = ds_query_mod.DsQueryCommand(
            agent_path=pathlib.Path("."),
            agent_code_path=".",
            agent_browserscript_path=pathlib.Path("."),
        )

        with patch.object(
            plugin_utilities,
            "SendMythicRPCTaskCreateSubtask",
            new=AsyncMock(return_value=SimpleNamespace(Success=False, Error="boom")),
        ):
            with pytest.raises(Exception, match="Failed to create subtask 'ds'"):
                asyncio.run(cmd.create_go_tasking(task_data))


class TestDefaultLdapCompletionCallback:
    @staticmethod
    def _make_completion_msg(with_subtask: bool = True):
        parent = SimpleNamespace(Task=SimpleNamespace(ID=100))
        subtask = SimpleNamespace(Task=SimpleNamespace(ID=200)) if with_subtask else None
        return SimpleNamespace(TaskData=parent, SubtaskData=subtask)

    def test_forwards_and_decodes_multichunk_ldap_output(self):
        raw_json = json.dumps([
            {
                "DistinguishedName": "CN=Alice,DC=corp,DC=local",
                "Attributes": {"cn": [_b64("Alice")]},
            }
        ])
        mid = len(raw_json) // 2
        search_resp = SimpleNamespace(
            Success=True,
            Error="",
            Responses=[
                SimpleNamespace(Response=raw_json[:mid].encode("utf-8")),
                SimpleNamespace(Response=raw_json[mid:]),
            ],
        )

        with (
            patch.object(plugin_utilities, "SendMythicRPCResponseSearch", new=AsyncMock(return_value=search_resp)),
            patch.object(
                plugin_utilities,
                "SendMythicRPCResponseCreate",
                new=AsyncMock(return_value=SimpleNamespace(Success=True, Error="")),
            ) as mock_create,
        ):
            result = asyncio.run(plugin_utilities.default_ldap_completion_callback(self._make_completion_msg()))

        assert result.Success is True
        assert result.Completed is True
        assert result.TaskStatus == "success"
        written = mock_create.await_args.args[0].Response.decode("utf-8")
        assert "CN=Alice,DC=corp,DC=local" in written
        assert "cn: Alice" in written

    def test_handles_missing_subtask_data_and_rpc_failures(self):
        no_sub = asyncio.run(
            plugin_utilities.default_ldap_completion_callback(self._make_completion_msg(with_subtask=False))
        )
        assert no_sub.Success is False
        assert no_sub.TaskStatus == "error"

        with patch.object(
            plugin_utilities,
            "SendMythicRPCResponseSearch",
            new=AsyncMock(return_value=SimpleNamespace(Success=False, Error="search failed", Responses=[])),
        ):
            search_err = asyncio.run(plugin_utilities.default_ldap_completion_callback(self._make_completion_msg()))
        assert search_err.Success is False
        assert "search failed" in (search_err.Stderr or "")

        with (
            patch.object(
                plugin_utilities,
                "SendMythicRPCResponseSearch",
                new=AsyncMock(return_value=SimpleNamespace(Success=True, Error="", Responses=[])),
            ),
            patch.object(
                plugin_utilities,
                "SendMythicRPCResponseCreate",
                new=AsyncMock(return_value=SimpleNamespace(Success=False, Error="create failed")),
            ),
        ):
            create_err = asyncio.run(plugin_utilities.default_ldap_completion_callback(self._make_completion_msg()))
        assert create_err.Success is False
        assert "create failed" in (create_err.Stderr or "")

    def test_default_completion_callback_separates_ndjson_chunks_without_breaking_single_chunk(self):
        search_resp = SimpleNamespace(
            Success=True,
            Error="",
            Responses=[
                SimpleNamespace(Response=b'{"stage":"spawn","pid":42}'),
                SimpleNamespace(Response=b""),
                SimpleNamespace(Response=b'{"injected":true}\n'),
                SimpleNamespace(Response=b'{"error":"trailing"}'),
            ],
        )
        with (
            patch.object(plugin_utilities, "SendMythicRPCResponseSearch", new=AsyncMock(return_value=search_resp)),
            patch.object(
                plugin_utilities,
                "SendMythicRPCResponseCreate",
                new=AsyncMock(return_value=SimpleNamespace(Success=True, Error="")),
            ) as mock_create,
        ):
            result = asyncio.run(plugin_utilities.default_completion_callback(self._make_completion_msg()))

        assert result.Success is True
        written = mock_create.await_args.args[0].Response.decode("utf-8")
        assert written == '{"stage":"spawn","pid":42}\n{"injected":true}\n{"error":"trailing"}'

        single_resp = SimpleNamespace(
            Success=True,
            Error="",
            Responses=[SimpleNamespace(Response=b'{"ok":true}')],
        )
        with (
            patch.object(plugin_utilities, "SendMythicRPCResponseSearch", new=AsyncMock(return_value=single_resp)),
            patch.object(
                plugin_utilities,
                "SendMythicRPCResponseCreate",
                new=AsyncMock(return_value=SimpleNamespace(Success=True, Error="")),
            ) as mock_single_create,
        ):
            single_result = asyncio.run(plugin_utilities.default_completion_callback(self._make_completion_msg()))

        assert single_result.Success is True
        assert mock_single_create.await_args.args[0].Response.decode("utf-8") == '{"ok":true}'


class TestLoadAssemblyForDs:
    @pytest.mark.parametrize(
        ("payload_os", "subdir"),
        [
            ("Windows", "windows"),
            ("Linux", "linux"),
            ("macOS", "macos"),
        ],
    )
    def test_loads_platform_specific_directory_services_protocols_dll(self, tmp_path, payload_os, subdir):
        dll_dir = tmp_path / "bin" / subdir
        dll_dir.mkdir(parents=True)
        expected_bytes = f"sdp-{subdir}".encode("ascii")
        (dll_dir / "System.DirectoryServices.Protocols.dll").write_bytes(expected_bytes)

        task_data = _make_task_data(
            load_asm_mod.LoadAssemblyArguments,
            {"libraryname": "System.DirectoryServices.Protocols.dll"},
            group_name="InternalLib",
            payload_os=payload_os,
        )
        cmd = load_asm_mod.LoadAssemblyCommand(
            agent_path=tmp_path,
            agent_code_path=str(tmp_path),
            agent_browserscript_path=tmp_path,
        )

        resp = asyncio.run(cmd.create_go_tasking(task_data))

        assert resp.DisplayParams == "System.DirectoryServices.Protocols.dll"
        assert base64.b64decode(task_data.args.get_arg("asm")) == expected_bytes

    def test_raises_when_directory_services_dll_missing(self, tmp_path):
        task_data = _make_task_data(
            load_asm_mod.LoadAssemblyArguments,
            {"libraryname": "System.DirectoryServices.Protocols.dll"},
            group_name="InternalLib",
            payload_os="Windows",
        )
        cmd = load_asm_mod.LoadAssemblyCommand(
            agent_path=tmp_path,
            agent_code_path=str(tmp_path),
            agent_browserscript_path=tmp_path,
        )

        with pytest.raises(Exception, match="Failed to find the specified DLL file"):
            asyncio.run(cmd.create_go_tasking(task_data))
