import asyncio
import importlib.util
import json
import pathlib
import sys
import types
from types import SimpleNamespace
from unittest.mock import AsyncMock, patch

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


def _make_task_data(
    args_cls,
    params: str | dict,
    *,
    group_name: str = "Default",
    location: str = "command_line",
) -> PTTaskMessageAllData:
    raw = json.dumps(params) if isinstance(params, dict) else params
    task_data = PTTaskMessageAllData(
        task={
            "id": 101,
            "params": raw,
            "original_params": raw,
            "tasking_location": location,
            "parameter_group_name": group_name,
        },
        payload={
            "os": "Windows",
            "uuid": "11111111-2222-3333-4444-555555555555",
            "payload_type": "athena",
        },
        build_parameters=[],
        args=args_cls,
    )
    if isinstance(params, dict) and hasattr(task_data.args, "parse_dictionary"):
        asyncio.run(task_data.args.parse_dictionary(params))
    else:
        asyncio.run(task_data.args.parse_arguments())
    asyncio.run(task_data.args.verify_required_args_have_values())
    return task_data


def _make_cmd(cmd_cls):
    return cmd_cls(
        agent_path=pathlib.Path("."),
        agent_code_path=".",
        agent_browserscript_path=pathlib.Path("."),
    )


# Load all modules under test
load_mod = _load_mod("load.py", "load")
builder_mod = _load_mod("builder.py", "builder")
ds_mod = _load_mod("ds.py", "ds")
ds_connect_mod = _load_mod("ds-connect.py", "ds_connect")
ds_query_mod = _load_mod("ds-query.py", "ds_query")
ds_disconnect_mod = _load_mod("ds-disconnect.py", "ds_disconnect")
smb_link_mod = _load_mod("smb-link.py", "smb_link")
smb_unlink_mod = _load_mod("smb-unlink.py", "smb_unlink")
smb_list_mod = _load_mod("smb-list.py", "smb_list")
tcp_link_mod = _load_mod("tcp-link.py", "tcp_link")
tcp_unlink_mod = _load_mod("tcp-unlink.py", "tcp_unlink")
tcp_list_mod = _load_mod("tcp-list.py", "tcp_list")
reg_mod = _load_mod("reg.py", "reg")
reg_query_mod = _load_mod("reg-query.py", "reg_query")
reg_add_mod = _load_mod("reg-add.py", "reg_add")
reg_delete_mod = _load_mod("reg-delete.py", "reg_delete")
token_mod = _load_mod("token.py", "token")
token_make_mod = _load_mod("token-make.py", "token_make")
token_steal_mod = _load_mod("token-steal.py", "token_steal")
token_list_mod = _load_mod("token-list.py", "token_list")
token_remove_mod = _load_mod("token-remove.py", "token_remove")
http_server_mod = _load_mod("http-server.py", "http_server")
http_server_start_mod = _load_mod("http-server-start.py", "http_server_start")
http_server_host_mod = _load_mod("http-server-host.py", "http_server_host")
http_server_list_mod = _load_mod("http-server-list.py", "http_server_list")
http_server_stop_mod = _load_mod("http-server-stop.py", "http_server_stop")
rportfwd_mod = _load_mod("rportfwd.py", "rportfwd")
rportfwd_start_mod = _load_mod("rportfwd-start.py", "rportfwd_start")
rportfwd_stop_mod = _load_mod("rportfwd-stop.py", "rportfwd_stop")
rportfwd_list_mod = _load_mod("rportfwd-list.py", "rportfwd_list")
portfwd_mod = _load_mod("portfwd.py", "portfwd")
portfwd_start_mod = _load_mod("portfwd-start.py", "portfwd_start")
portfwd_stop_mod = _load_mod("portfwd-stop.py", "portfwd_stop")
socks_mod = _load_mod("socks.py", "socks")
socks_start_mod = _load_mod("socks-start.py", "socks_start")
socks_stop_mod = _load_mod("socks-stop.py", "socks_stop")
keylogger_mod = _load_mod("keylogger.py", "keylogger")
keylogger_start_mod = _load_mod("keylogger-start.py", "keylogger_start")
keylogger_stop_mod = _load_mod("keylogger-stop.py", "keylogger_stop")
ssh_mod = _load_mod("ssh.py", "ssh")
sftp_mod = _load_mod("sftp.py", "sftp")
plugin_utilities = sys.modules[f"{_PKG_NAME}.athena_utils.plugin_utilities"]


class TestRegistryAndLoadExpansion:
    @pytest.mark.parametrize(
        ("parent", "expected_subcommands"),
        [
            ("ds", ["ds-connect", "ds-query", "ds-disconnect"]),
            ("smb", ["smb-link", "smb-unlink", "smb-list"]),
            ("tcp", ["tcp-link", "tcp-unlink", "tcp-list"]),
            ("reg", ["reg-query", "reg-add", "reg-delete"]),
            ("token", ["token-make", "token-steal", "token-list", "token-remove"]),
            ("http-server", ["http-server-start", "http-server-host", "http-server-list", "http-server-stop"]),
            ("rportfwd", ["rportfwd-start", "rportfwd-stop", "rportfwd-list"]),
            ("portfwd", ["portfwd-start", "portfwd-stop"]),
            ("socks", ["socks-start", "socks-stop"]),
            ("keylogger", ["keylogger-start", "keylogger-stop"]),
        ],
    )
    def test_plugin_subcommands_are_registered_in_builder_and_unloadable(self, parent, expected_subcommands):
        subcommands = plugin_utilities.get_plugin_subcommands()[parent]
        assert subcommands == expected_subcommands
        assert parent in builder_mod.COMMAND_EXPANSIONS
        assert builder_mod.COMMAND_EXPANSIONS[parent]() == expected_subcommands

        unloadable = set(plugin_utilities.get_unloadable_commands())
        for subcmd in expected_subcommands:
            assert subcmd in unloadable

    @pytest.mark.parametrize(
        ("parent", "subcommand"),
        [
            ("smb", "smb-link"),
            ("tcp", "tcp-link"),
            ("reg", "reg-query"),
            ("token", "token-make"),
            ("token", "token-remove"),
            ("http-server", "http-server-stop"),
            ("rportfwd", "rportfwd-start"),
            ("rportfwd", "rportfwd-list"),
            ("portfwd", "portfwd-start"),
            ("socks", "socks-stop"),
            ("keylogger", "keylogger-stop"),
            ("ds", "ds-disconnect"),
        ],
    )
    def test_load_rejects_direct_loading_of_split_subcommands(self, tmp_path, parent, subcommand):
        cmd = load_mod.LoadCommand(agent_path=tmp_path, agent_code_path=str(tmp_path), agent_browserscript_path=tmp_path)
        task_data = _make_task_data(load_mod.LoadArguments, {"command": subcommand})

        with patch.object(load_mod.message_utilities, "send_agent_message", new=AsyncMock()) as mock_msg:
            with pytest.raises(Exception, match=f"Please load {parent} to enable this command"):
                asyncio.run(cmd.create_go_tasking(task_data))

        mock_msg.assert_awaited_once()


class TestDsSplitCommands:
    def test_ds_connect_credential_store_extracts_fields_and_redacts_password(self):
        task_data = _make_task_data(
            ds_connect_mod.DsConnectArguments,
            {
                "credential": {"account": "jdoe", "credential": "SuperSecret!", "realm": "corp.local"},
                "server": "dc01.corp.local",
            },
            group_name="Credential Store",
            location="modal",
        )
        resp = asyncio.run(_make_cmd(ds_connect_mod.DsConnectCommand).create_go_tasking(task_data))

        assert resp.Success is True
        assert resp.CommandName == "ds"
        assert "SuperSecret!" not in resp.DisplayParams
        assert "corp.local\\jdoe" in resp.DisplayParams
        payload = json.loads(str(task_data.args))
        assert payload == {
            "action": "connect",
            "username": "jdoe",
            "password": "SuperSecret!",
            "domain": "corp.local",
            "server": "dc01.corp.local",
        }

    def test_ds_query_supports_json_and_trust_category(self):
        task_data = _make_task_data(
            ds_query_mod.DsQueryArguments,
            json.dumps(
                {
                    "ldapfilter": "(name=*)",
                    "objectcategory": "trust",
                    "properties": "cn,trustPartner",
                }
            ),
        )
        assert task_data.args.get_arg("ldapfilter") == "(name=*)"
        assert task_data.args.get_arg("objectcategory") == "trust"
        assert task_data.args.get_arg("properties") == "cn,trustPartner"

    def test_ds_disconnect_dispatches_directly_to_ds(self):
        task_data = _make_task_data(ds_disconnect_mod.DsDisconnectArguments, "")
        resp = asyncio.run(_make_cmd(ds_disconnect_mod.DsDisconnectCommand).create_go_tasking(task_data))

        assert resp.Success is True
        assert resp.CommandName == "ds"
        assert json.loads(str(task_data.args)) == {"action": "disconnect"}

    def test_ds_parent_parses_json_and_redacts_password(self):
        task_data = _make_task_data(
            ds_mod.DsArguments,
            json.dumps(
                {
                    "action": "connect",
                    "username": "admin",
                    "password": "Hunter2",
                    "domain": "corp.local",
                }
            ),
        )
        resp = asyncio.run(_make_cmd(ds_mod.DsCommand).create_go_tasking(task_data))

        assert resp.Success is True
        assert "Hunter2" not in resp.DisplayParams
        assert task_data.args.get_arg("action") == "connect"


class TestSmbSplitCommands:
    def test_smb_link_json_and_mythic_connection_info(self):
        cli_td = _make_task_data(
            smb_link_mod.SmbLinkArguments,
            json.dumps({"hostname": "10.0.0.5", "pipename": "athena_pipe"}),
        )
        resp = asyncio.run(_make_cmd(smb_link_mod.SmbLinkCommand).create_go_tasking(cli_td))
        assert resp.Success is True
        assert resp.CommandName == "smb"
        assert json.loads(str(cli_td.args)) == {
            "action": "link",
            "hostname": "10.0.0.5",
            "pipename": "athena_pipe",
        }

        conn_td = _make_task_data(
            smb_link_mod.SmbLinkArguments,
            {
                "connection_info": {
                    "host": "DC01",
                    "c2_profile": {"name": "smb", "parameters": {"pipename": "corp_pipe"}},
                }
            },
            group_name="Mythic Link",
            location="modal",
        )
        resp2 = asyncio.run(_make_cmd(smb_link_mod.SmbLinkCommand).create_go_tasking(conn_td))
        assert resp2.Success is True
        assert resp2.CommandName == "smb"
        assert json.loads(str(conn_td.args)) == {
            "action": "link",
            "hostname": "DC01",
            "pipename": "corp_pipe",
        }

    def test_smb_unlink_link_info_and_bare_cli(self):
        bare_td = _make_task_data(smb_unlink_mod.SmbUnlinkArguments, "")
        resp_bare = asyncio.run(_make_cmd(smb_unlink_mod.SmbUnlinkCommand).create_go_tasking(bare_td))
        assert resp_bare.Success is True
        assert resp_bare.CommandName == "smb"
        assert json.loads(str(bare_td.args))["action"] == "unlink"

        link_td = _make_task_data(
            smb_unlink_mod.SmbUnlinkArguments,
            {
                "link_info": {
                    "callback_uuid": "8528a3ab-08e9-42dc-9d24-41a7c51116ef",
                    "host": "DC01",
                    "c2_profile": {"name": "smb", "parameters": {"pipename": "corp_pipe"}},
                }
            },
            group_name="Link Info",
            location="modal",
        )
        resp_link = asyncio.run(_make_cmd(smb_unlink_mod.SmbUnlinkCommand).create_go_tasking(link_td))
        assert resp_link.Success is True
        assert resp_link.CommandName == "smb"
        assert json.loads(str(link_td.args)) == {
            "action": "unlink",
            "link_id": "8528a3ab-08e9-42dc-9d24-41a7c51116ef",
            "hostname": "DC01",
            "pipename": "corp_pipe",
        }

    def test_smb_list_dispatches_directly(self):
        td = _make_task_data(smb_list_mod.SmbListArguments, "")
        resp = asyncio.run(_make_cmd(smb_list_mod.SmbListCommand).create_go_tasking(td))
        assert resp.Success is True
        assert resp.CommandName == "smb"
        assert json.loads(str(td.args)) == {"action": "list"}


class TestTcpSplitCommands:
    def test_tcp_link_json_and_mythic_connection_info(self):
        cli_td = _make_task_data(
            tcp_link_mod.TcpLinkArguments,
            json.dumps({"hostname": "10.0.0.9", "port": 40001}),
        )
        resp = asyncio.run(_make_cmd(tcp_link_mod.TcpLinkCommand).create_go_tasking(cli_td))
        assert resp.Success is True
        assert resp.CommandName == "tcp"
        assert json.loads(str(cli_td.args)) == {
            "action": "link",
            "hostname": "10.0.0.9",
            "port": 40001,
        }

        conn_td = _make_task_data(
            tcp_link_mod.TcpLinkArguments,
            {
                "connection_info": {
                    "host": "APP01",
                    "c2_profile": {"name": "tcp", "parameters": {"port": "42222"}},
                }
            },
            group_name="Mythic Link",
            location="modal",
        )
        resp2 = asyncio.run(_make_cmd(tcp_link_mod.TcpLinkCommand).create_go_tasking(conn_td))
        assert resp2.Success is True
        assert resp2.CommandName == "tcp"
        assert json.loads(str(conn_td.args)) == {
            "action": "link",
            "hostname": "APP01",
            "port": 42222,
        }

    def test_tcp_unlink_link_info_and_bare_cli(self):
        bare_td = _make_task_data(tcp_unlink_mod.TcpUnlinkArguments, "")
        resp_bare = asyncio.run(_make_cmd(tcp_unlink_mod.TcpUnlinkCommand).create_go_tasking(bare_td))
        assert resp_bare.Success is True
        assert resp_bare.CommandName == "tcp"
        assert json.loads(str(bare_td.args))["action"] == "unlink"

        link_td = _make_task_data(
            tcp_unlink_mod.TcpUnlinkArguments,
            {
                "link_info": {
                    "callback_uuid": "11111111-2222-3333-4444-555555555555",
                    "host": "APP01",
                    "c2_profile": {"name": "tcp", "parameters": {"port": 42222}},
                }
            },
            group_name="Link Info",
            location="modal",
        )
        resp_link = asyncio.run(_make_cmd(tcp_unlink_mod.TcpUnlinkCommand).create_go_tasking(link_td))
        assert resp_link.Success is True
        assert resp_link.CommandName == "tcp"
        assert json.loads(str(link_td.args)) == {
            "action": "unlink",
            "link_id": "11111111-2222-3333-4444-555555555555",
            "hostname": "APP01",
            "port": 42222,
        }

    def test_tcp_list_dispatches_directly(self):
        td = _make_task_data(tcp_list_mod.TcpListArguments, "")
        resp = asyncio.run(_make_cmd(tcp_list_mod.TcpListCommand).create_go_tasking(td))
        assert resp.Success is True
        assert resp.CommandName == "tcp"
        assert json.loads(str(td.args)) == {"action": "list"}


class TestRegSplitCommands:
    def test_reg_query_preserves_windows_backslashes_in_json(self):
        td = _make_task_data(
            reg_query_mod.RegQueryArguments,
            json.dumps(
                {
                    "keyPath": r"HKLM\Software\Microsoft\Windows\CurrentVersion\Run",
                    "hostname": "DC01",
                }
            ),
        )
        resp = asyncio.run(_make_cmd(reg_query_mod.RegQueryCommand).create_go_tasking(td))

        assert resp.Success is True
        assert resp.CommandName == "reg"
        assert json.loads(str(td.args)) == {
            "action": "query",
            "keyPath": r"HKLM\Software\Microsoft\Windows\CurrentVersion\Run",
            "hostName": "DC01",
        }

    def test_reg_add_validates_dword_and_binary(self):
        bad_dword = _make_task_data(
            reg_add_mod.RegAddArguments,
            {"keyPath": r"HKCU\Software\Test", "keyName": "Flag", "keyValue": "notanint", "keyType": "dword"},
        )
        resp_err = asyncio.run(_make_cmd(reg_add_mod.RegAddCommand).create_go_tasking(bad_dword))
        assert resp_err.Success is False
        assert "integer" in resp_err.Error.lower()

        bad_bin = _make_task_data(
            reg_add_mod.RegAddArguments,
            {"keyPath": r"HKCU\Software\Test", "keyName": "Blob", "keyValue": "%%%notb64", "keyType": "binary"},
        )
        resp_bin_err = asyncio.run(_make_cmd(reg_add_mod.RegAddCommand).create_go_tasking(bad_bin))
        assert resp_bin_err.Success is False
        assert "base64" in resp_bin_err.Error.lower()

        good_td = _make_task_data(
            reg_add_mod.RegAddArguments,
            json.dumps(
                {
                    "keypath": r"HKCU\Software\Test",
                    "keyname": "App",
                    "keyvalue": r"C:\Temp\a.exe",
                    "keytype": "string",
                }
            ),
        )
        resp_ok = asyncio.run(_make_cmd(reg_add_mod.RegAddCommand).create_go_tasking(good_td))
        assert resp_ok.Success is True
        assert resp_ok.CommandName == "reg"
        assert json.loads(str(good_td.args))["action"] == "add"

    def test_reg_delete_dispatches_directly(self):
        td = _make_task_data(
            reg_delete_mod.RegDeleteArguments,
            json.dumps({"keyPath": r"HKCU\Software\Test", "keyName": "MyVal"}),
        )
        resp = asyncio.run(_make_cmd(reg_delete_mod.RegDeleteCommand).create_go_tasking(td))
        assert resp.Success is True
        assert resp.CommandName == "reg"
        assert json.loads(str(td.args)) == {
            "action": "delete",
            "keyPath": r"HKCU\Software\Test",
            "keyName": "MyVal",
            "hostName": "",
        }

    def test_reg_parent_json_no_longer_crashes_with_attribute_error(self):
        td = _make_task_data(
            reg_mod.RegArguments,
            json.dumps(
                {
                    "action": "query",
                    "keyPath": r"HKLM\Software\Microsoft\Windows\CurrentVersion\Run",
                }
            ),
        )
        resp = asyncio.run(_make_cmd(reg_mod.RegCommand).create_go_tasking(td))
        assert resp.Success is True
        assert td.args.get_arg("action") == "query"
        assert td.args.get_arg("keyPath") == r"HKLM\Software\Microsoft\Windows\CurrentVersion\Run"


class TestTokenSplitCommands:
    def test_token_make_sets_exact_csharp_netOnly_key_and_redacts_password(self):
        td = _make_task_data(
            token_make_mod.TokenMakeArguments,
            json.dumps(
                {
                    "username": "alice",
                    "password": "Secret!",
                    "domain": "corp.local",
                    "netonly": True,
                    "name": "mytok",
                }
            ),
        )
        resp = asyncio.run(_make_cmd(token_make_mod.TokenMakeCommand).create_go_tasking(td))
        assert resp.Success is True
        assert resp.CommandName == "token"
        assert "Secret!" not in resp.DisplayParams
        payload = json.loads(str(td.args))
        assert payload == {
            "action": "make",
            "username": "alice",
            "password": "Secret!",
            "domain": "corp.local",
            "netOnly": True,
            "name": "mytok",
        }

    def test_token_make_credential_store(self):
        td = _make_task_data(
            token_make_mod.TokenMakeArguments,
            {
                "credential": {"account": "bob", "credential": "P@ss!", "realm": "CORP"},
                "netOnly": False,
            },
            group_name="Credential Store",
            location="modal",
        )
        resp = asyncio.run(_make_cmd(token_make_mod.TokenMakeCommand).create_go_tasking(td))
        assert resp.Success is True
        assert resp.CommandName == "token"
        assert "P@ss!" not in resp.DisplayParams
        payload = json.loads(str(td.args))
        assert payload["action"] == "make"
        assert payload["username"] == "bob"
        assert payload["domain"] == "CORP"
        assert payload["netOnly"] is False

    def test_token_steal_and_list(self):
        steal_td = _make_task_data(token_steal_mod.TokenStealArguments, json.dumps({"pid": 1234}))
        resp_steal = asyncio.run(_make_cmd(token_steal_mod.TokenStealCommand).create_go_tasking(steal_td))
        assert resp_steal.Success is True
        assert resp_steal.CommandName == "token"
        assert json.loads(str(steal_td.args)) == {"action": "steal", "pid": 1234}

        list_td = _make_task_data(token_list_mod.TokenListArguments, "")
        resp_list = asyncio.run(_make_cmd(token_list_mod.TokenListCommand).create_go_tasking(list_td))
        assert resp_list.Success is True
        assert resp_list.CommandName == "token"
        assert json.loads(str(list_td.args)) == {"action": "list"}

    def test_token_parent_json_no_longer_crashes(self):
        td = _make_task_data(token_mod.TokenArguments, json.dumps({"action": "steal", "pid": 4242}))
        resp = asyncio.run(_make_cmd(token_mod.TokenCommand).create_go_tasking(td))
        assert resp.Success is True
        assert td.args.get_parameter_group_name() == "Steal"
        assert td.args.get_arg("action") == "steal"
        assert td.args.get_arg("pid") == 4242

        list_td = _make_task_data(token_mod.TokenArguments, json.dumps({"action": "list"}))
        assert list_td.args.get_parameter_group_name() == "List"
        assert json.loads(str(list_td.args)) == {"action": "list"}

        make_td = _make_task_data(
            token_mod.TokenArguments,
            json.dumps({"action": "make", "username": "alice", "password": "Secret!"}),
        )
        assert make_td.args.get_parameter_group_name() == "Make"
        assert make_td.args.get_arg("netOnly") is True
        make_resp = asyncio.run(_make_cmd(token_mod.TokenCommand).create_go_tasking(make_td))
        assert make_resp.Success is True
        assert "Secret!" not in make_resp.DisplayParams

        with pytest.raises(ValueError):
            _make_task_data(token_mod.TokenArguments, json.dumps({"action": "make"}))

    def test_token_remove_valid_alias_validation_and_parent(self):
        rm_td = _make_task_data(token_remove_mod.TokenRemoveArguments, json.dumps({"token_id": 3}))
        resp_rm = asyncio.run(_make_cmd(token_remove_mod.TokenRemoveCommand).create_go_tasking(rm_td))
        assert resp_rm.Success is True
        assert resp_rm.CommandName == "token"
        assert resp_rm.DisplayParams == "remove token 3"
        assert json.loads(str(rm_td.args)) == {"action": "remove", "token_id": 3}

        alias_td = _make_task_data(token_remove_mod.TokenRemoveArguments, json.dumps({"id": 7}))
        resp_alias = asyncio.run(_make_cmd(token_remove_mod.TokenRemoveCommand).create_go_tasking(alias_td))
        assert resp_alias.Success is True
        assert json.loads(str(alias_td.args)) == {"action": "remove", "token_id": 7}

        for bad_id in (0, -1):
            bad_td = _make_task_data(token_remove_mod.TokenRemoveArguments, {"token_id": bad_id})
            resp_bad = asyncio.run(_make_cmd(token_remove_mod.TokenRemoveCommand).create_go_tasking(bad_td))
            assert resp_bad.Success is False

        with pytest.raises(ValueError):
            _make_task_data(token_remove_mod.TokenRemoveArguments, {"token_id": True})

        parent_td = _make_task_data(token_mod.TokenArguments, json.dumps({"action": "remove", "token_id": 3}))
        assert parent_td.args.get_parameter_group_name() == "Remove"
        parent_resp = asyncio.run(_make_cmd(token_mod.TokenCommand).create_go_tasking(parent_td))
        assert parent_resp.Success is True
        assert parent_resp.DisplayParams == "remove token 3"
        assert json.loads(str(parent_td.args)) == {"action": "remove", "token_id": 3}

        parent_alias_td = _make_task_data(token_mod.TokenArguments, json.dumps({"action": "remove", "id": 5}))
        assert parent_alias_td.args.get_parameter_group_name() == "Remove"
        assert parent_alias_td.args.get_arg("token_id") == 5

        parent_bad_td = _make_task_data(token_mod.TokenArguments, {"action": "remove", "token_id": 0})
        assert asyncio.run(_make_cmd(token_mod.TokenCommand).create_go_tasking(parent_bad_td)).Success is False


class TestHttpServerSplitCommands:
    def test_http_server_start_host_list_stop(self):
        start_td = _make_task_data(http_server_start_mod.HttpServerStartArguments, json.dumps({"port": 9090}))
        resp_start = asyncio.run(_make_cmd(http_server_start_mod.HttpServerStartCommand).create_go_tasking(start_td))
        assert resp_start.Success is True
        assert resp_start.CommandName == "http-server"
        assert json.loads(str(start_td.args)) == {"action": "start", "port": 9090}

        bad_port_td = _make_task_data(http_server_start_mod.HttpServerStartArguments, json.dumps({"port": 70000}))
        resp_bad = asyncio.run(_make_cmd(http_server_start_mod.HttpServerStartCommand).create_go_tasking(bad_port_td))
        assert resp_bad.Success is False

        host_td = _make_task_data(
            http_server_host_mod.HttpServerHostArguments,
            {"fileName": "/payload.bin", "file": "11111111-2222-4333-8444-555555555555"},
        )
        with (
            patch.object(http_server_host_mod, "get_mythic_file", new=AsyncMock(return_value="AQID")),
            patch.object(http_server_host_mod, "get_mythic_file_name", new=AsyncMock(return_value="local.bin")),
        ):
            resp_host = asyncio.run(_make_cmd(http_server_host_mod.HttpServerHostCommand).create_go_tasking(host_td))
        assert resp_host.Success is True
        assert resp_host.CommandName == "http-server"
        assert resp_host.DisplayParams == "host local.bin at /payload.bin"
        assert json.loads(str(host_td.args)) == {
            "action": "host",
            "fileName": "payload.bin",
            "fileContents": "AQID",
        }

        list_td = _make_task_data(http_server_list_mod.HttpServerListArguments, "")
        resp_list = asyncio.run(_make_cmd(http_server_list_mod.HttpServerListCommand).create_go_tasking(list_td))
        assert resp_list.CommandName == "http-server"
        assert json.loads(str(list_td.args)) == {"action": "list"}

        stop_td = _make_task_data(http_server_stop_mod.HttpServerStopArguments, "")
        resp_stop = asyncio.run(_make_cmd(http_server_stop_mod.HttpServerStopCommand).create_go_tasking(stop_td))
        assert resp_stop.CommandName == "http-server"
        assert json.loads(str(stop_td.args)) == {"action": "stop"}

    def test_http_server_parent_uses_stop_not_remove(self):
        action_param = next(a for a in http_server_mod.HttpServerArguments("").args if a.name == "action")
        assert "stop" in action_param.choices
        assert "remove" not in action_param.choices


class TestRportfwdAndKeyloggerSplitCommands:
    def test_rportfwd_start_and_stop(self):
        start_td = _make_task_data(
            rportfwd_start_mod.RPortFwdStartArguments,
            json.dumps({"lport": 8080, "rhost": "127.0.0.1", "rport": 8443}),
        )
        with patch.object(
            rportfwd_start_mod,
            "SendMythicRPCProxyStartCommand",
            new=AsyncMock(return_value=SimpleNamespace(Success=True, Error="")),
        ) as mock_start:
            resp_start = asyncio.run(_make_cmd(rportfwd_start_mod.RPortFwdStartCommand).create_go_tasking(start_td))

        assert resp_start.Success is True
        assert resp_start.CommandName == "rportfwd"
        mock_start.assert_awaited_once()
        # rhost/rport must be stripped before sending to the agent
        assert json.loads(str(start_td.args)) == {"action": "start", "lport": 8080}

        stop_td = _make_task_data(rportfwd_stop_mod.RPortFwdStopArguments, json.dumps({"lport": 8080}))
        with patch.object(
            rportfwd_stop_mod,
            "SendMythicRPCProxyStopCommand",
            new=AsyncMock(return_value=SimpleNamespace(Success=True, Error="")),
        ) as mock_stop:
            resp_stop = asyncio.run(_make_cmd(rportfwd_stop_mod.RPortFwdStopCommand).create_go_tasking(stop_td))

        assert resp_stop.Success is True
        assert resp_stop.CommandName == "rportfwd"
        mock_stop.assert_awaited_once()
        assert json.loads(str(stop_td.args)) == {"action": "stop", "lport": 8080}

        list_td = _make_task_data(rportfwd_list_mod.RPortFwdListArguments, "")
        resp_list = asyncio.run(_make_cmd(rportfwd_list_mod.RPortFwdListCommand).create_go_tasking(list_td))
        assert resp_list.Success is True
        assert resp_list.CommandName == "rportfwd"
        assert json.loads(str(list_td.args)) == {"action": "list"}

    def test_rportfwd_parent_json_parses_and_uses_group_name(self):
        td = _make_task_data(rportfwd_mod.RPortFwdArguments, json.dumps({"action": "stop", "lport": 9000}))
        assert td.args.get_parameter_group_name() == "Default"
        with patch.object(
            rportfwd_mod,
            "SendMythicRPCProxyStopCommand",
            new=AsyncMock(return_value=SimpleNamespace(Success=True, Error="")),
        ):
            resp = asyncio.run(_make_cmd(rportfwd_mod.RPortFwdCommand).create_go_tasking(td))
        assert resp.Success is True

        list_td = _make_task_data(rportfwd_mod.RPortFwdArguments, json.dumps({"action": "list"}))
        with (
            patch.object(rportfwd_mod, "SendMythicRPCProxyStartCommand", new=AsyncMock()) as mock_start,
            patch.object(rportfwd_mod, "SendMythicRPCProxyStopCommand", new=AsyncMock()) as mock_stop,
        ):
            resp_list = asyncio.run(_make_cmd(rportfwd_mod.RPortFwdCommand).create_go_tasking(list_td))
        assert resp_list.Success is True
        assert json.loads(str(list_td.args)) == {"action": "list"}
        mock_start.assert_not_awaited()
        mock_stop.assert_not_awaited()

    def test_portfwd_start_stop_and_parent(self):
        start_td = _make_task_data(
            portfwd_start_mod.PortfwdStartArguments,
            json.dumps({"port": 8080, "destination": "10.0.0.1:80"}),
        )
        resp_start = asyncio.run(_make_cmd(portfwd_start_mod.PortfwdStartCommand).create_go_tasking(start_td))
        assert resp_start.Success is True
        assert resp_start.CommandName == "portfwd"
        assert json.loads(str(start_td.args)) == {"action": "start", "port": 8080, "destination": "10.0.0.1:80"}

        stop_td = _make_task_data(portfwd_stop_mod.PortfwdStopArguments, "")
        resp_stop = asyncio.run(_make_cmd(portfwd_stop_mod.PortfwdStopCommand).create_go_tasking(stop_td))
        assert resp_stop.Success is True
        assert resp_stop.CommandName == "portfwd"
        assert json.loads(str(stop_td.args)) == {"action": "stop"}

        parent_stop_td = _make_task_data(portfwd_mod.PortfwdArguments, json.dumps({"action": "stop"}))
        resp_parent_stop = asyncio.run(_make_cmd(portfwd_mod.PortfwdCommand).create_go_tasking(parent_stop_td))
        assert resp_parent_stop.Success is True
        assert json.loads(str(parent_stop_td.args)) == {"action": "stop"}

        parent_default_action_td = _make_task_data(
            portfwd_mod.PortfwdArguments,
            json.dumps({"port": 8080, "destination": "10.0.0.1:80"}),
        )
        resp_default = asyncio.run(_make_cmd(portfwd_mod.PortfwdCommand).create_go_tasking(parent_default_action_td))
        assert resp_default.Success is True
        assert json.loads(str(parent_default_action_td.args)) == {
            "action": "start",
            "port": 8080,
            "destination": "10.0.0.1:80",
        }

    def test_socks_start_stop_and_parent(self):
        start_td = _make_task_data(socks_start_mod.SocksStartArguments, json.dumps({"port": 7000}))
        with patch.object(
            socks_start_mod,
            "SendMythicRPCProxyStartCommand",
            new=AsyncMock(return_value=SimpleNamespace(Success=True, Error="")),
        ) as mock_start:
            resp_start = asyncio.run(_make_cmd(socks_start_mod.SocksStartCommand).create_go_tasking(start_td))
        assert resp_start.Success is True
        assert resp_start.Completed is True
        mock_start.assert_awaited_once()

        stop_td = _make_task_data(socks_stop_mod.SocksStopArguments, json.dumps({"port": 7000}))
        with patch.object(
            socks_stop_mod,
            "SendMythicRPCProxyStopCommand",
            new=AsyncMock(return_value=SimpleNamespace(Success=True, Error="")),
        ) as mock_stop:
            resp_stop = asyncio.run(_make_cmd(socks_stop_mod.SocksStopCommand).create_go_tasking(stop_td))
        assert resp_stop.Success is True
        assert resp_stop.Completed is True
        mock_stop.assert_awaited_once()

        parent_stop_td = _make_task_data(socks_mod.SocksArguments, json.dumps({"action": "stop", "port": 7000}))
        with patch.object(
            socks_mod,
            "SendMythicRPCProxyStopCommand",
            new=AsyncMock(return_value=SimpleNamespace(Success=True, Error="")),
        ) as mock_parent_stop:
            resp_parent_stop = asyncio.run(_make_cmd(socks_mod.SocksCommand).create_go_tasking(parent_stop_td))
        assert resp_parent_stop.Success is True
        assert resp_parent_stop.Completed is True
        assert "Stopped SOCKS5" in resp_parent_stop.DisplayParams
        mock_parent_stop.assert_awaited_once()

    def test_keylogger_start_stop_and_parent(self):
        start_td = _make_task_data(keylogger_start_mod.KeyloggerStartArguments, "")
        resp_start = asyncio.run(_make_cmd(keylogger_start_mod.KeyloggerStartCommand).create_go_tasking(start_td))
        assert resp_start.Success is True
        assert resp_start.CommandName == "keylogger"
        assert json.loads(str(start_td.args)) == {"action": "start"}

        stop_td = _make_task_data(keylogger_stop_mod.KeyloggerStopArguments, "")
        resp_stop = asyncio.run(_make_cmd(keylogger_stop_mod.KeyloggerStopCommand).create_go_tasking(stop_td))
        assert resp_stop.Success is True
        assert resp_stop.CommandName == "keylogger"
        assert json.loads(str(stop_td.args)) == {"action": "stop"}

        parent_td = _make_task_data(keylogger_mod.KeyloggerArguments, "")
        resp_parent = asyncio.run(_make_cmd(keylogger_mod.KeyloggerCommand).create_go_tasking(parent_td))
        assert resp_parent.Success is True
        assert resp_parent.DisplayParams == "start"


class TestSshAndSftpInteractiveUx:
    def test_ssh_credential_store_sets_interactive_manual_args_and_redacts_display(self):
        td = _make_task_data(
            ssh_mod.SshArguments,
            {
                "hostname": "10.0.0.10:2222",
                "credential": {"account": "root", "credential": "TopSecret", "realm": ""},
            },
            group_name="Credential Store",
            location="modal",
        )
        resp = asyncio.run(_make_cmd(ssh_mod.SshCommand).create_go_tasking(td))
        assert resp.Success is True
        assert "TopSecret" not in resp.DisplayParams
        assert json.loads(td.args.get_interactive_task_final_args()) == {
            "hostname": "10.0.0.10:2222",
            "username": "root",
            "password": "TopSecret",
            "keypath": "",
        }

    def test_sftp_json_with_keypath_sets_interactive_manual_args(self):
        td = _make_task_data(
            sftp_mod.SftpArguments,
            json.dumps(
                {
                    "hostname": "10.0.0.11",
                    "username": "deploy",
                    "keypath": "/home/deploy/.ssh/id_ed25519",
                }
            ),
        )
        resp = asyncio.run(_make_cmd(sftp_mod.SftpCommand).create_go_tasking(td))
        assert resp.Success is True
        assert "key /home/deploy/.ssh/id_ed25519" in resp.DisplayParams
        assert json.loads(td.args.get_interactive_task_final_args()) == {
            "hostname": "10.0.0.11",
            "username": "deploy",
            "password": "",
            "keypath": "/home/deploy/.ssh/id_ed25519",
        }
