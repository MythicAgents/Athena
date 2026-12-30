import asyncio
import base64
import gzip
import importlib.util
import json
import pathlib
import sys
import types
from types import SimpleNamespace
from unittest.mock import AsyncMock, patch

from mythic_container.MythicCommandBase import PTTaskMessageAllData

_PKG_NAME = "_athena_agent_functions"
_AGENT_FUNCTIONS_DIR = pathlib.Path(__file__).resolve().parents[1]


def _ensure_pkg() -> None:
    if _PKG_NAME not in sys.modules:
        pkg = types.ModuleType(_PKG_NAME)
        pkg.__path__ = [str(_AGENT_FUNCTIONS_DIR)]
        pkg.__package__ = _PKG_NAME
        sys.modules[_PKG_NAME] = pkg


def _ensure_subpkg(subdir: str) -> None:
    _ensure_pkg()
    subpkg_name = f"{_PKG_NAME}.{subdir}"
    if subpkg_name not in sys.modules:
        pkg = types.ModuleType(subpkg_name)
        pkg.__path__ = [str(_AGENT_FUNCTIONS_DIR / subdir)]
        pkg.__package__ = subpkg_name
        sys.modules[subpkg_name] = pkg


def _load_mod(rel_path: str, mod_suffix: str):
    _ensure_pkg()
    if "/" in rel_path:
        _ensure_subpkg(rel_path.split("/", 1)[0])
    mod_name = f"{_PKG_NAME}.{mod_suffix}"
    if mod_name in sys.modules:
        return sys.modules[mod_name]
    spec = importlib.util.spec_from_file_location(mod_name, _AGENT_FUNCTIONS_DIR / rel_path)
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
            "id": 303,
            "params": raw,
            "original_params": raw,
            "tasking_location": location,
            "parameter_group_name": group_name,
        },
        callback={"architecture": "x64", "host": "TESTHOST"},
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


def _artifact_calls(mock_artifact) -> list[tuple[str, str, str | None]]:
    return [
        (
            call.args[0].BaseArtifactType,
            call.args[0].ArtifactMessage,
            call.args[0].ArtifactHost,
        )
        for call in mock_artifact.await_args_list
    ]


mythicrpc_utilities = _load_mod("athena_utils/mythicrpc_utilities.py", "athena_utils.mythicrpc_utilities")
get_shares_mod = _load_mod("get-shares.py", "get_shares")
exec_mod = _load_mod("exec.py", "exec")
inject_shellcode_mod = _load_mod("inject-shellcode.py", "inject_shellcode")
shell_mod = _load_mod("shell.py", "shell")
upload_mod = _load_mod("upload.py", "upload")
download_mod = _load_mod("download.py", "download")
crop_mod = _load_mod("crop.py", "crop")
kill_mod = _load_mod("kill.py", "kill")
mkdir_mod = _load_mod("mkdir.py", "mkdir")
cp_mod = _load_mod("cp.py", "cp")
rm_mod = _load_mod("rm.py", "rm")
mv_mod = _load_mod("mv.py", "mv")
timestomp_mod = _load_mod("timestomp.py", "timestomp")
sftp_mod = _load_mod("sftp.py", "sftp")
ssh_mod = _load_mod("ssh.py", "ssh")
token_mod = _load_mod("token.py", "token")
token_make_mod = _load_mod("token-make.py", "token_make")
token_steal_mod = _load_mod("token-steal.py", "token_steal")
token_remove_mod = _load_mod("token-remove.py", "token_remove")
reg_mod = _load_mod("reg.py", "reg")
reg_add_mod = _load_mod("reg-add.py", "reg_add")
reg_delete_mod = _load_mod("reg-delete.py", "reg_delete")
zip_mod = _load_mod("zip.py", "zip")
coff_mod = _load_mod("coff.py", "coff")
execute_assembly_mod = _load_mod("execute-assembly.py", "execute_assembly")
execute_module_mod = _load_mod("execute-module.py", "execute_module")
shellcode_mod = _load_mod("shellcode.py", "shellcode")
python_exec_mod = _load_mod("python-exec.py", "python_exec")
http_server_mod = _load_mod("http-server.py", "http_server")
http_request_mod = _load_mod("http-request.py", "http_request")
list_profiles_mod = _load_mod("list-profiles.py", "list_profiles")
switch_profile_mod = _load_mod("switch-profile.py", "switch_profile")
http_server_start_mod = _load_mod("http-server-start.py", "http_server_start")
http_server_host_mod = _load_mod("http-server-host.py", "http_server_host")
socks_mod = _load_mod("socks.py", "socks")
socks_start_mod = _load_mod("socks-start.py", "socks_start")
portfwd_mod = _load_mod("portfwd.py", "portfwd")
portfwd_start_mod = _load_mod("portfwd-start.py", "portfwd_start")
rportfwd_mod = _load_mod("rportfwd.py", "rportfwd")
rportfwd_start_mod = _load_mod("rportfwd-start.py", "rportfwd_start")
farmer_mod = _load_mod("farmer.py", "farmer")
smb_mod = _load_mod("smb.py", "smb")
smb_link_mod = _load_mod("smb-link.py", "smb_link")
tcp_mod = _load_mod("tcp.py", "tcp")
tcp_link_mod = _load_mod("tcp-link.py", "tcp_link")
ds_mod = _load_mod("ds.py", "ds")
ds_connect_mod = _load_mod("ds-connect.py", "ds_connect")
keylogger_mod = _load_mod("keylogger.py", "keylogger")
keylogger_start_mod = _load_mod("keylogger-start.py", "keylogger_start")
screenshot_mod = _load_mod("screenshot.py", "screenshot")
get_clipboard_mod = _load_mod("get-clipboard.py", "get_clipboard")
cat_mod = _load_mod("cat.py", "cat")
tail_mod = _load_mod("tail.py", "tail")
zip_download_mod = _load_mod("zip-download.py", "zip_download")
zip_inspect_mod = _load_mod("zip-inspect.py", "zip_inspect")
folder_triage_mod = _load_mod("folder-triage.py", "folder_triage")
reg_query_mod = _load_mod("reg-query.py", "reg_query")
get_sessions_mod = _load_mod("get-sessions.py", "get_sessions")
get_localgroup_mod = _load_mod("get-localgroup.py", "get_localgroup")
ds_query_mod = _load_mod("ds-query.py", "ds_query")
arp_scan_mod = _load_mod("arp-scan.py", "arp_scan")
test_port_mod = _load_mod("test-port.py", "test_port")
nslookup_mod = _load_mod("nslookup.py", "nslookup")


class TestGetSharesFileBrowserPopulation:
    def test_single_host_and_coalesced_ndjson_filters_non_disk_and_errored_hosts(self):
        cmd = _make_cmd(get_shares_mod.GetSharesCommand)
        td = _make_task_data(get_shares_mod.GetSharesArguments, {"hosts": "dc01,fs01"})

        coalesced = "\n".join(
            [
                json.dumps(
                    {
                        "host": "dc01",
                        "shares": [
                            {"name": "SYSVOL", "type": 0, "remark": "Logon server share"},
                            {"name": "ADMIN$", "type": 0x80000000, "remark": "Remote Admin"},
                            {"name": "IPC$", "type": 0x80000003, "remark": "Remote IPC"},
                            {"name": "PRINTQ", "type": 1, "remark": "Printer"},
                        ],
                        "error": None,
                    }
                ),
                json.dumps({"host": "broken", "shares": [], "error": "Access denied"}),
                json.dumps(
                    {
                        "host": "fs01",
                        "shares": [{"name": "IPC$", "type": 0x80000003, "remark": "IPC"}],
                        "error": None,
                    }
                ),
                json.dumps(
                    {
                        "host": "fs02",
                        "shares": [{"name": "Data", "type": 0, "remark": "Shared files"}],
                        "error": None,
                    }
                ),
            ]
        )

        mock_fb = AsyncMock(return_value=SimpleNamespace(Success=True, Error=""))
        with patch.object(get_shares_mod, "SendMythicRPCFileBrowserCreate", new=mock_fb):
            resp = asyncio.run(cmd.process_response(td, {"host_shares": coalesced}))

        assert resp.Success is True
        assert mock_fb.await_count == 2

        dc01_fb = mock_fb.await_args_list[0].args[0].FileBrowser
        assert dc01_fb.Host == "dc01"
        assert dc01_fb.ParentPath == ""
        assert dc01_fb.Name == ""
        assert dc01_fb.IsFile is False
        assert [f.Name for f in dc01_fb.Files] == ["SYSVOL", "ADMIN$"]
        assert all(f.IsFile is False for f in dc01_fb.Files)
        assert dc01_fb.Files[0].Permissions["remark"] == "Logon server share"
        assert dc01_fb.Files[1].Permissions["type"] == str(0x80000000)

        fs02_fb = mock_fb.await_args_list[1].args[0].FileBrowser
        assert fs02_fb.Host == "fs02"
        assert [f.Name for f in fs02_fb.Files] == ["Data"]

    def test_get_shares_process_response_logs_artifacts_and_populates_file_browser(
        self, mock_send_mythic_artifact_create
    ):
        cmd = _make_cmd(get_shares_mod.GetSharesCommand)
        td = _make_task_data(get_shares_mod.GetSharesArguments, {"hosts": "dc01"})
        ev = json.dumps({"a": "ac", "m": "NetShareEnum dc01", "h": "dc01"})
        host_shares = json.dumps(
            {
                "host": "dc01",
                "shares": [{"name": "SYSVOL", "type": 0, "remark": "Logon"}],
                "error": None,
            }
        )

        mock_fb = AsyncMock(return_value=SimpleNamespace(Success=True, Error=""))
        with patch.object(get_shares_mod, "SendMythicRPCFileBrowserCreate", new=mock_fb):
            resp = asyncio.run(cmd.process_response(td, {"host_shares": host_shares, "ev": ev}))
            resp_ev_only = asyncio.run(cmd.process_response(td, {"ev": ev}))

        assert resp.Success is True
        assert resp_ev_only.Success is True
        assert mock_fb.await_count == 1
        assert _artifact_calls(mock_send_mythic_artifact_create) == [
            ("API Called", "NetShareEnum dc01", "dc01"),
            ("API Called", "NetShareEnum dc01", "dc01"),
        ]

    def test_empty_or_invalid_response_is_ignored(self):
        cmd = _make_cmd(get_shares_mod.GetSharesCommand)
        td = _make_task_data(get_shares_mod.GetSharesArguments, {"hosts": "dc01"})

        mock_fb = AsyncMock(return_value=SimpleNamespace(Success=True, Error=""))
        with patch.object(get_shares_mod, "SendMythicRPCFileBrowserCreate", new=mock_fb):
            assert asyncio.run(cmd.process_response(td, None)).Success is True
            assert asyncio.run(cmd.process_response(td, {})).Success is True
            assert asyncio.run(cmd.process_response(td, {"host_shares": "not-json\n[]"})).Success is True

        assert mock_fb.await_count == 0


class TestPostExecutionArtifactPipeline:
    def test_process_artifact_response_maps_all_action_codes_and_ignores_invalid(
        self, mock_send_mythic_artifact_create
    ):
        td = _make_task_data(exec_mod.ExecArguments, {"commandline": "whoami"})
        payload = "\n".join(
            [
                json.dumps({"a": "pc", "m": "cmd.exe (PID: 100)"}),
                json.dumps({"a": "pi", "m": "Injected into PID 200"}),
                json.dumps({"a": "fw", "m": r"C:\Temp\a.bin", "h": "fs01"}),
                json.dumps({"a": "fc", "m": r"C:\NewDir"}),
                json.dumps({"a": "fd", "m": r"C:\Old.txt", "h": "fs02"}),
                json.dumps({"a": "fo", "m": "/etc/hosts", "h": "srv01"}),
                json.dumps({"a": "fm", "m": "Timestomp b from a"}),
                json.dumps({"a": "rr", "m": r"HKLM\Software\Test", "h": "dc01"}),
                json.dumps({"a": "rw", "m": r"HKCU\Software\T\V (string) = 1", "h": "ws01"}),
                json.dumps({"a": "rd", "m": r"HKCU\Software\T\V"}),
                json.dumps({"a": "nc", "m": "SSH alice@10.0.0.5", "h": "10.0.0.5"}),
                json.dumps({"a": "nl", "m": "HTTP server listening on port 8080"}),
                json.dumps({"a": "ac", "m": "Read clipboard contents"}),
                json.dumps({"a": "unknown", "m": "ignored"}),
                json.dumps({"a": "pc", "m": ""}),
                "not-valid-json",
                "[]",
            ]
        )

        resp = asyncio.run(mythicrpc_utilities.process_artifact_response(td, {"ev": payload}))
        assert resp.Success is True
        assert _artifact_calls(mock_send_mythic_artifact_create) == [
            ("Process Create", "cmd.exe (PID: 100)", None),
            ("Process Inject", "Injected into PID 200", None),
            ("File Write", r"C:\Temp\a.bin", "fs01"),
            ("File Create", r"C:\NewDir", None),
            ("File Delete", r"C:\Old.txt", "fs02"),
            ("File Open", "/etc/hosts", "srv01"),
            ("File Modify", "Timestomp b from a", None),
            ("Registry Read", r"HKLM\Software\Test", "dc01"),
            ("Registry Write", r"HKCU\Software\T\V (string) = 1", "ws01"),
            ("Registry Delete", r"HKCU\Software\T\V", None),
            ("Network Connection", "SSH alice@10.0.0.5", "10.0.0.5"),
            ("Network Listen", "HTTP server listening on port 8080", None),
            ("API Called", "Read clipboard contents", None),
        ]

        mock_send_mythic_artifact_create.reset_mock()
        assert asyncio.run(mythicrpc_utilities.process_artifact_response(td, None)).Success is True
        assert asyncio.run(mythicrpc_utilities.process_artifact_response(td, {})).Success is True
        assert mock_send_mythic_artifact_create.await_count == 0

    def test_agent_commands_do_not_emit_artifacts_at_tasking_time(
        self, mock_send_mythic_artifact_create
    ):
        asyncio.run(
            _make_cmd(exec_mod.ExecCommand).create_go_tasking(
                _make_task_data(exec_mod.ExecArguments, {"commandline": "whoami"})
            )
        )
        asyncio.run(
            _make_cmd(shell_mod.ShellCommand).create_go_tasking(
                _make_task_data(shell_mod.ShellArguments, "")
            )
        )
        asyncio.run(
            _make_cmd(mkdir_mod.MkdirCommand).create_go_tasking(
                _make_task_data(mkdir_mod.MkdirArguments, r"C:\Temp\Dir")
            )
        )
        asyncio.run(
            _make_cmd(reg_add_mod.RegAddCommand).create_go_tasking(
                _make_task_data(
                    reg_add_mod.RegAddArguments,
                    {"keyPath": r"HKCU\Software\Test", "keyName": "V", "keyValue": "1"},
                )
            )
        )
        asyncio.run(
            _make_cmd(token_make_mod.TokenMakeCommand).create_go_tasking(
                _make_task_data(
                    token_make_mod.TokenMakeArguments,
                    {"username": "alice", "password": "secret", "domain": "CORP"},
                )
            )
        )
        asyncio.run(
            _make_cmd(ssh_mod.SshCommand).create_go_tasking(
                _make_task_data(ssh_mod.SshArguments, {"hostname": "10.0.0.5", "username": "bob", "password": "pw"})
            )
        )
        asyncio.run(
            _make_cmd(screenshot_mod.ScreenshotCommand).create_go_tasking(
                _make_task_data(screenshot_mod.ScreenshotArguments, "")
            )
        )
        assert mock_send_mythic_artifact_create.await_count == 0

    def test_server_side_socks_emits_artifact_only_on_proxy_start_success(
        self, mock_send_mythic_artifact_create
    ):
        ok_rpc = SimpleNamespace(Success=True, Error="")
        fail_rpc = SimpleNamespace(Success=False, Error="bind failed")

        socks_start_parent = _make_task_data(socks_mod.SocksArguments, {"action": "start", "port": 1080})
        socks_stop_parent = _make_task_data(socks_mod.SocksArguments, {"action": "stop", "port": 1080})
        socks_start_sub = _make_task_data(socks_start_mod.SocksStartArguments, {"port": 1081})
        socks_start_fail = _make_task_data(socks_start_mod.SocksStartArguments, {"port": 1082})

        with (
            patch.object(socks_mod, "SendMythicRPCProxyStartCommand", new=AsyncMock(return_value=ok_rpc)),
            patch.object(socks_mod, "SendMythicRPCProxyStopCommand", new=AsyncMock(return_value=ok_rpc)),
        ):
            asyncio.run(_make_cmd(socks_mod.SocksCommand).create_go_tasking(socks_start_parent))
            asyncio.run(_make_cmd(socks_mod.SocksCommand).create_go_tasking(socks_stop_parent))

        with patch.object(socks_start_mod, "SendMythicRPCProxyStartCommand", new=AsyncMock(return_value=ok_rpc)):
            asyncio.run(_make_cmd(socks_start_mod.SocksStartCommand).create_go_tasking(socks_start_sub))

        with (
            patch.object(socks_start_mod, "SendMythicRPCProxyStartCommand", new=AsyncMock(return_value=fail_rpc)),
            patch.object(socks_start_mod, "SendMythicRPCResponseCreate", new=AsyncMock(return_value=ok_rpc)),
        ):
            asyncio.run(_make_cmd(socks_start_mod.SocksStartCommand).create_go_tasking(socks_start_fail))

        assert _artifact_calls(mock_send_mythic_artifact_create) == [
            ("Network Listen", "SOCKS5 proxy on port 1080", None),
            ("Network Listen", "SOCKS5 proxy on port 1081", None),
        ]

    def test_screenshot_process_response_logs_artifact_on_capture(
        self, mock_send_mythic_artifact_create
    ):
        td = _make_task_data(screenshot_mod.ScreenshotArguments, "")
        cmd = _make_cmd(screenshot_mod.ScreenshotCommand)
        payload_b64 = base64.b64encode(gzip.compress(b"PNGDATA")).decode("ascii")

        with patch.object(
            screenshot_mod,
            "SendMythicRPCFileCreate",
            new=AsyncMock(return_value=SimpleNamespace(Success=True)),
        ) as mock_file_create:
            resp = asyncio.run(cmd.process_response(td, {"message": payload_b64}))
            assert resp.Success is True
            assert mock_file_create.await_count == 1

            resp_empty = asyncio.run(cmd.process_response(td, {}))
            assert resp_empty.Success is True

        calls = _artifact_calls(mock_send_mythic_artifact_create)
        assert len(calls) == 1
        assert calls[0][0] == "API Called"
        assert calls[0][1].startswith("Captured screenshot TESTHOST_")
        assert calls[0][1].endswith("_screenshot.png")

    def test_all_wired_commands_delegate_process_response(
        self, mock_send_mythic_artifact_create, monkeypatch
    ):
        fake_donut = types.SimpleNamespace(create=lambda **kwargs: b"\x90\x90")
        monkeypatch.setitem(sys.modules, "donut", fake_donut)
        inject_asm_mod = _load_mod("inject-assembly.py", "inject_assembly")

        command_classes = [
            exec_mod.ExecCommand,
            inject_shellcode_mod.InjectShellcodeCommand,
            shell_mod.ShellCommand,
            upload_mod.UploadCommand,
            download_mod.DownloadCommand,
            crop_mod.CropCommand,
            kill_mod.killCommand,
            mkdir_mod.MkdirCommand,
            cp_mod.CpCommand,
            rm_mod.RmCommand,
            mv_mod.MvCommand,
            timestomp_mod.TimestompCommand,
            sftp_mod.SftpCommand,
            ssh_mod.SshCommand,
            token_mod.TokenCommand,
            token_make_mod.TokenMakeCommand,
            token_steal_mod.TokenStealCommand,
            token_remove_mod.TokenRemoveCommand,
            reg_mod.RegCommand,
            reg_add_mod.RegAddCommand,
            reg_delete_mod.RegDeleteCommand,
            zip_mod.ZipCommand,
            coff_mod.CoffCommand,
            execute_assembly_mod.ExecuteAssemblyCommand,
            execute_module_mod.ExecuteModuleCommand,
            inject_asm_mod.InjectAssemblyCommand,
            shellcode_mod.ShellcodeCommand,
            python_exec_mod.PyExecCommand,
            http_request_mod.HttpRequestCommand,
            http_server_mod.HttpServerCommand,
            http_server_start_mod.HttpServerStartCommand,
            http_server_host_mod.HttpServerHostCommand,
            portfwd_mod.PortfwdCommand,
            portfwd_start_mod.PortfwdStartCommand,
            rportfwd_mod.RPortFwdCommand,
            rportfwd_start_mod.RPortFwdStartCommand,
            farmer_mod.FarmerCommand,
            smb_mod.SmbCommand,
            smb_link_mod.SmbLinkCommand,
            tcp_mod.TcpCommand,
            tcp_link_mod.TcpLinkCommand,
            ds_mod.DsCommand,
            ds_connect_mod.DsConnectCommand,
            keylogger_mod.KeyloggerCommand,
            keylogger_start_mod.KeyloggerStartCommand,
            get_clipboard_mod.GetClipboardCommand,
            cat_mod.CatCommand,
            tail_mod.TailCommand,
            zip_download_mod.ZipDlCommand,
            zip_inspect_mod.ZipInspectCommand,
            folder_triage_mod.FolderTriageCommand,
            reg_query_mod.RegQueryCommand,
            get_shares_mod.GetSharesCommand,
            get_sessions_mod.GetSessionsCommand,
            get_localgroup_mod.GetLocalGroupCommand,
            ds_query_mod.DsQueryCommand,
            arp_scan_mod.ArpScanCommand,
            test_port_mod.TestportCommand,
            nslookup_mod.NsLookupCommand,
            list_profiles_mod.ListProfilesCommand,
            switch_profile_mod.SwitchProfileCommand,
        ]

        td = _make_task_data(exec_mod.ExecArguments, {"commandline": "whoami"})
        for cmd_cls in command_classes:
            mock_send_mythic_artifact_create.reset_mock()
            cmd = _make_cmd(cmd_cls)
            ev = json.dumps({"a": "ac", "m": f"event from {cmd_cls.cmd}"})
            resp = asyncio.run(cmd.process_response(td, {"ev": ev}))
            assert resp.Success is True
            assert _artifact_calls(mock_send_mythic_artifact_create) == [
                ("API Called", f"event from {cmd_cls.cmd}", None)
            ]
