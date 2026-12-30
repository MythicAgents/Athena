import asyncio
import importlib.util
import json
import pathlib
import struct
import sys
import types
from types import SimpleNamespace
from unittest.mock import AsyncMock, patch

import pytest
from mythic_container.MythicCommandBase import (
    PTRPCDynamicQueryFunctionMessage,
    PTRPCTypedArrayParseFunctionMessage,
    PTTaskMessageAllData,
    ParameterType,
    SupportedOS,
)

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
    arch: str = "x64",
    verify: bool = True,
) -> PTTaskMessageAllData:
    raw = json.dumps(params) if isinstance(params, dict) else params
    task_data = PTTaskMessageAllData(
        task={
            "id": 202,
            "params": raw,
            "original_params": raw,
            "tasking_location": location,
            "parameter_group_name": group_name,
        },
        callback={"architecture": arch},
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
    if verify:
        asyncio.run(task_data.args.verify_required_args_have_values())
    return task_data


def _make_cmd(cmd_cls):
    return cmd_cls(
        agent_path=pathlib.Path("."),
        agent_code_path=".",
        agent_browserscript_path=pathlib.Path("."),
    )


param_utilities = _load_mod("athena_utils/param_utilities.py", "athena_utils.param_utilities")
path_utilities = _load_mod("athena_utils/path_utilities.py", "athena_utils.path_utilities")
bof_utilities = _load_mod("athena_utils/bof_utilities.py", "athena_utils.bof_utilities")

cat_mod = _load_mod("cat.py", "cat")
cd_mod = _load_mod("cd.py", "cd")
coff_mod = _load_mod("coff.py", "coff")
config_mod = _load_mod("config.py", "config")
cp_mod = _load_mod("cp.py", "cp")
crop_mod = _load_mod("crop.py", "crop")
download_mod = _load_mod("download.py", "download")
ds_query_mod = _load_mod("ds-query.py", "ds_query")
exec_mod = _load_mod("exec.py", "exec")
execute_module_mod = _load_mod("execute-module.py", "execute_module")
farmer_mod = _load_mod("farmer.py", "farmer")

get_localgroup_mod = _load_mod("get-localgroup.py", "get_localgroup")
http_request_mod = _load_mod("http-request.py", "http_request")
http_server_mod = _load_mod("http-server.py", "http_server")
list_profiles_mod = _load_mod("list-profiles.py", "list_profiles")
switch_profile_mod = _load_mod("switch-profile.py", "switch_profile")
inject_shellcode_mod = _load_mod("inject-shellcode.py", "inject_shellcode")
job_kill_mod = _load_mod("job-kill.py", "job_kill")
kill_mod = _load_mod("kill.py", "kill")
load_mod = _load_mod("load.py", "load")
load_assembly_mod = _load_mod("load-assembly.py", "load_assembly")
netstat_mod = _load_mod("netstat.py", "netstat")
portfwd_mod = _load_mod("portfwd.py", "portfwd")
python_exec_mod = _load_mod("python-exec.py", "python_exec")

reg_mod = _load_mod("reg.py", "reg")
reg_add_mod = _load_mod("reg-add.py", "reg_add")
rm_mod = _load_mod("rm.py", "rm")
rportfwd_mod = _load_mod("rportfwd.py", "rportfwd")
screenshot_mod = _load_mod("screenshot.py", "screenshot")
shell_mod = _load_mod("shell.py", "shell")
smb_mod = _load_mod("smb.py", "smb")
socks_mod = _load_mod("socks.py", "socks")
tail_mod = _load_mod("tail.py", "tail")
test_port_mod = _load_mod("test-port.py", "test_port")
token_mod = _load_mod("token.py", "token")
token_make_mod = _load_mod("token-make.py", "token_make")
token_steal_mod = _load_mod("token-steal.py", "token_steal")
zip_mod = _load_mod("zip.py", "zip")
zip_inspect_mod = _load_mod("zip-inspect.py", "zip_inspect")

nanorubeus_mod = _load_mod("misc_bofs/nanorubeus.py", "misc_bofs.nanorubeus")
patchit_mod = _load_mod("misc_bofs/patchit.py", "misc_bofs.patchit")
add_machine_mod = _load_mod("outflank_bofs/add-machine-account.py", "outflank_bofs.add_machine_account")
ask_creds_mod = _load_mod("outflank_bofs/ask-creds.py", "outflank_bofs.ask_creds")
kerberoast_mod = _load_mod("outflank_bofs/kerberoast.py", "outflank_bofs.kerberoast")
klist_mod = _load_mod("outflank_bofs/klist.py", "outflank_bofs.klist")
sc_enum_mod = _load_mod("trusted_sec_bofs/sc-enum.py", "trusted_sec_bofs.sc_enum")
windowlist_mod = _load_mod("trusted_sec_bofs/windowlist.py", "trusted_sec_bofs.windowlist")
enable_user_mod = _load_mod("trusted_sec_remote_bofs/enable-user.py", "trusted_sec_remote_bofs.enable_user")
office_tokens_mod = _load_mod("trusted_sec_remote_bofs/office-tokens.py", "trusted_sec_remote_bofs.office_tokens")
sc_config_mod = _load_mod("trusted_sec_remote_bofs/sc-config.py", "trusted_sec_remote_bofs.sc_config")
schtasks_create_mod = _load_mod("trusted_sec_remote_bofs/schtasks-create.py", "trusted_sec_remote_bofs.schtasks_create")
schtasks_delete_mod = _load_mod("trusted_sec_remote_bofs/schtasks-delete.py", "trusted_sec_remote_bofs.schtasks_delete")
schtasks_run_mod = _load_mod("trusted_sec_remote_bofs/schtasks-run.py", "trusted_sec_remote_bofs.schtasks_run")


class TestSharedUtilities:
    def test_validate_port_rejects_booleans_and_out_of_range(self):
        assert param_utilities.validate_port(443) == 443
        for bad in (None, True, False, 0, -1, 65536, "80"):
            with pytest.raises(ValueError):
                param_utilities.validate_port(bad)  # type: ignore[arg-type]

    def test_load_json_arguments_strict_checks(self):
        # Valid JSON object populates arguments
        reg_td = _make_task_data(
            reg_add_mod.RegAddArguments,
            json.dumps(
                {
                    "keypath": r"HKCU\Software\Test",
                    "keyname": "App",
                    "keyvalue": "hello world",
                    "keytype": "string",
                }
            ),
        )
        assert reg_td.args.get_arg("keyPath") == r"HKCU\Software\Test"
        assert reg_td.args.get_arg("keyValue") == "hello world"

        # Empty optional returns False; empty required raises ValueError
        optional_args = config_mod.ConfigArguments("")
        assert param_utilities.load_json_arguments(optional_args) is False
        with pytest.raises(ValueError, match="Missing required arguments"):
            _make_task_data(zip_mod.ZipArguments, "")

        # Non-JSON raw text, malformed JSON, and non-object JSON raise ValueError
        with pytest.raises(ValueError, match="Expected JSON object"):
            _make_task_data(zip_mod.ZipArguments, r"C:\a C:\b")
        with pytest.raises(ValueError, match="Invalid JSON"):
            _make_task_data(zip_mod.ZipArguments, '{"source": ')
        with pytest.raises(ValueError, match="Invalid JSON|JSON object"):
            _make_task_data(zip_mod.ZipArguments, '["not", "an", "object"]')

        # Required args still enforced via Mythic verify_required_args_have_values
        with pytest.raises(ValueError, match="Required arg"):
            _make_task_data(zip_mod.ZipArguments, json.dumps({"source": r"C:\a"}))

    def test_unc_path_trailing_slash_and_dotdot(self):
        assert path_utilities.parse_file_path(r"\\server\share\dir/") == ("server", r"share\dir", None)
        assert path_utilities.parse_file_path(r"\\server\share\dir\..") == ("server", r"share\dir\..", None)

    def test_bof_int_packers_validate_type_and_range(self):
        assert bof_utilities.generate32bitInt(42).arg_data == struct.pack("<I", 42)
        assert bof_utilities.generate16bitInt("12").arg_data == struct.pack("<H", 12)
        for bad in (None, True, 1.5, -1, 0x1_0000_0000, "abc"):
            with pytest.raises(ValueError):
                bof_utilities.generate32bitInt(bad)  # type: ignore[arg-type]
        for bad in (None, False, -1, 65536, "xyz"):
            with pytest.raises(ValueError):
                bof_utilities.generate16bitInt(bad)  # type: ignore[arg-type]


class TestCoreCommandParsingFixes:
    def test_cat_and_cd_reject_empty_quotes_and_allow_brace_filenames(self):
        for args_cls in (cat_mod.CatArguments, cd_mod.CdArguments):
            with pytest.raises(ValueError):
                _make_task_data(args_cls, '""')
            td = _make_task_data(args_cls, "{12345}.txt")
            assert td.args.get_arg("path") == "{12345}.txt"

    def test_coff_typed_array_and_unknown_type_guard(self):
        args = coff_mod.CoffArguments("")
        ok_resp = asyncio.run(
            args.get_arguments(
                PTRPCTypedArrayParseFunctionMessage(
                    command="coff",
                    parameter_name="arguments",
                    input_array=['-z:"hello world"  -i:42 -s:7'],
                    payload_type="athena",
                    command_payload_type="athena",
                    callback={},
                )
            )
        )
        assert ok_resp.Success is True
        assert ok_resp.TypedArray == [["string", "hello world"], ["int32", "42"], ["int16", "7"]]

        bad_resp = asyncio.run(
            args.get_arguments(
                PTRPCTypedArrayParseFunctionMessage(
                    command="coff",
                    parameter_name="arguments",
                    input_array=["-i:notanint"],
                    payload_type="athena",
                    command_payload_type="athena",
                    callback={},
                )
            )
        )
        assert bad_resp.Success is False

    def test_config_crop_exec_execute_module_and_farmer(self):
        cfg_td = _make_task_data(config_mod.ConfigArguments, json.dumps({"sleep": 10, "jitter": 20}))
        assert cfg_td.args.get_arg("sleep") == 10
        assert cfg_td.args.get_arg("jitter") == 20

        crop_td = _make_task_data(
            crop_mod.CropArguments,
            json.dumps(
                {
                    "targetLocation": r"\\srv\share",
                    "targetFilename": "a.lnk",
                    "targetPath": r"\\host\share",
                }
            ),
        )
        assert crop_td.args.get_parameter_group_name() == "Create"
        assert crop_td.args.get_arg("targetLocation") == r"\\srv\share"
        assert crop_td.args.get_arg("targetFilename") == "a.lnk"

        crop_clean_td = _make_task_data(
            crop_mod.CropArguments,
            json.dumps(
                {
                    "targetLocation": r"\\srv\share",
                    "targetFilename": "a.lnk",
                    "clean": True,
                }
            ),
        )
        assert crop_clean_td.args.get_parameter_group_name() == "Clean"
        crop_clean_resp = asyncio.run(_make_cmd(crop_mod.CropCommand).create_go_tasking(crop_clean_td))
        assert crop_clean_resp.Success is True
        assert json.loads(str(crop_clean_td.args)) == {
            "targetLocation": r"\\srv\share",
            "targetFilename": "a.lnk",
            "clean": True,
        }

        exec_bare = _make_task_data(exec_mod.ExecArguments, json.dumps({"commandline": "cmd.exe /c whoami"}))
        assert exec_bare.args.get_arg("commandline") == "cmd.exe /c whoami"
        assert exec_bare.args.get_arg("output") is True
        exec_flags = _make_task_data(
            exec_mod.ExecArguments,
            json.dumps({"commandline": "whoami /all", "parent": 1234, "output": False}),
        )
        assert exec_flags.args.get_arg("commandline") == "whoami /all"
        assert exec_flags.args.get_arg("parent") == 1234
        assert exec_flags.args.get_arg("output") is False

        # execute-module Existing Module group resolves cleanly when defaults are omitted
        mod_td = _make_task_data(execute_module_mod.ExecuteModuleArguments, '{"name": "mymod"}')
        assert mod_td.args.get_parameter_group_name() == "Existing Module"

        # farmer allows bare invocation (default 7777) and rejects out-of-range ports
        farmer_td = _make_task_data(farmer_mod.FarmerArguments, "")
        assert farmer_td.args.get_arg("port") == 7777
        farmer_bad = _make_task_data(farmer_mod.FarmerArguments, json.dumps({"port": 70000}))
        with pytest.raises(ValueError):
            asyncio.run(_make_cmd(farmer_mod.FarmerCommand).create_go_tasking(farmer_bad))

    def test_farmer_flags_and_validation(self):
        farmer_td = _make_task_data(
            farmer_mod.FarmerArguments,
            json.dumps({"port": 8443, "ssl": True, "auth": "basic"}),
        )
        assert farmer_td.args.get_arg("port") == 8443
        assert farmer_td.args.get_arg("ssl") is True
        assert farmer_td.args.get_arg("auth") == "basic"
        farmer_resp = asyncio.run(_make_cmd(farmer_mod.FarmerCommand).create_go_tasking(farmer_td))
        assert farmer_resp.Success is True
        with pytest.raises(ValueError):
            asyncio.run(
                _make_cmd(farmer_mod.FarmerCommand).create_go_tasking(
                    _make_task_data(farmer_mod.FarmerArguments, json.dumps({"auth": "kerberos"}))
                )
            )
        with pytest.raises(ValueError):
            asyncio.run(
                _make_cmd(farmer_mod.FarmerCommand).create_go_tasking(
                    _make_task_data(
                        farmer_mod.FarmerArguments,
                        json.dumps({"ssl": True, "thumbprint": "nothex"}),
                    )
                )
            )

    def test_download_json_and_unc_dict_normalization(self):
        td = _make_task_data(
            download_mod.DownloadArguments,
            json.dumps({"path": "/etc/passwd", "chunk_size": 65536}),
        )
        assert td.args.get_arg("path") == "/etc/passwd"
        assert td.args.get_arg("chunk_size") == 65536

        unc_dict = _make_task_data(download_mod.DownloadArguments, {"path": r"\\fileserver\share\report.docx", "chunk_size": ""})
        assert unc_dict.args.get_arg("host") == "fileserver"
        assert unc_dict.args.get_arg("path") == r"share\report.docx"
        assert unc_dict.args.get_arg("chunk_size") == 0

        with pytest.raises(ValueError):
            _make_task_data(download_mod.DownloadArguments, json.dumps({"path": '""'}))
        with pytest.raises(ValueError):
            _make_task_data(download_mod.DownloadArguments, "/etc/passwd")

    def test_kill_inject_shellcode_get_localgroup_load_portfwd_and_load_assembly(self):
        kill_pid = _make_task_data(kill_mod.KillArguments, json.dumps({"id": 1234, "tree": True}))
        assert kill_pid.args.get_arg("id") == 1234
        assert kill_pid.args.get_arg("tree") is True

        kill_name = _make_task_data(kill_mod.KillArguments, json.dumps({"name": "notepad.exe"}))
        assert kill_name.args.get_arg("name") == "notepad.exe"

        lg_one = _make_task_data(get_localgroup_mod.GetLocalGroupArguments, json.dumps({"hostname": "DC01"}))
        assert lg_one.args.get_arg("hostname") == "DC01"
        lg_two = _make_task_data(
            get_localgroup_mod.GetLocalGroupArguments,
            json.dumps({"hostname": "DC01", "group": "Remote Desktop Users"}),
        )
        assert lg_two.args.get_arg("group") == "Remote Desktop Users"

        load_cli = _make_task_data(load_mod.LoadArguments, json.dumps({"command": "whoami"}))
        assert load_cli.args.get_arg("command") == "whoami"
        with pytest.raises(ValueError):
            _make_task_data(load_mod.LoadArguments, "")

        pf_td = _make_task_data(
            portfwd_mod.PortfwdArguments,
            json.dumps({"port": 8080, "destination": "10.0.0.1:80"}),
        )
        assert pf_td.args.get_arg("port") == 8080
        assert pf_td.args.get_arg("destination") == "10.0.0.1:80"

        jk_td = _make_task_data(job_kill_mod.JobKillArguments, json.dumps({"id": "  task-123  "}))
        assert jk_td.args.get_arg("id") == "task-123"

        # load-assembly rejects path traversal and does not expose unused target parameter
        la_param_names = {a.name for a in load_assembly_mod.LoadAssemblyArguments("").args}
        assert "target" not in la_param_names
        la_bad = _make_task_data(
            load_assembly_mod.LoadAssemblyArguments,
            {"libraryname": "../../etc/passwd"},
            group_name="InternalLib",
        )
        with pytest.raises(Exception, match="Invalid library name"):
            asyncio.run(_make_cmd(load_assembly_mod.LoadAssemblyCommand).create_go_tasking(la_bad))

        # netstat is scoped to Windows
        assert netstat_mod.NetstatCommand.attributes.supported_os == [SupportedOS.Windows]

        # coff timeout parameter is numeric with int default 30, and async is boolean default False
        coff_args = coff_mod.CoffArguments("").args
        coff_timeout = next(a for a in coff_args if a.name == "timeout")
        assert coff_timeout.type == ParameterType.Number
        assert coff_timeout.default_value == 30
        coff_async = next(a for a in coff_args if a.name == "async")
        assert coff_async.type == ParameterType.Boolean
        assert coff_async.default_value is False

        coff_async_td = _make_task_data(
            coff_mod.CoffArguments,
            {
                "coffFile": "11111111-2222-4333-8444-555555555555",
                "functionName": "go",
                "timeout": 0,
                "async": True,
            },
        )
        with (
            patch.object(coff_mod, "get_mythic_file", new=AsyncMock(return_value="AQID")),
            patch.object(coff_mod, "get_mythic_file_name", new=AsyncMock(return_value="watch.o")),
        ):
            coff_async_resp = asyncio.run(_make_cmd(coff_mod.CoffCommand).create_go_tasking(coff_async_td))
        assert coff_async_resp.Success is True
        assert coff_async_resp.DisplayParams.endswith("-async true")

        coff_sync_zero_td = _make_task_data(
            coff_mod.CoffArguments,
            {
                "coffFile": "11111111-2222-4333-8444-555555555555",
                "functionName": "go",
                "timeout": 0,
                "async": False,
            },
        )
        coff_sync_zero_resp = asyncio.run(_make_cmd(coff_mod.CoffCommand).create_go_tasking(coff_sync_zero_td))
        assert coff_sync_zero_resp.Success is False

        # inject-shellcode Existing Process requires file & pid and renders DisplayParams properly
        with pytest.raises(ValueError):
            _make_task_data(inject_shellcode_mod.InjectShellcodeArguments, "{}")
        inj_td = _make_task_data(
            inject_shellcode_mod.InjectShellcodeArguments,
            {"file": "11111111-2222-4333-8444-555555555555", "pid": 4321},
            group_name="Existing Process",
        )
        with (
            patch.object(inject_shellcode_mod, "get_mythic_file", new=AsyncMock(return_value="AQID")),
            patch.object(inject_shellcode_mod, "get_mythic_file_name", new=AsyncMock(return_value="sc.bin")),
        ):
            inj_resp = asyncio.run(_make_cmd(inject_shellcode_mod.InjectShellcodeCommand).create_go_tasking(inj_td))
        assert inj_resp.DisplayParams == "sc.bin into process ID: 4321"

        # python-exec allows omitting args
        py_td = _make_task_data(
            python_exec_mod.PyExecArguments,
            {"pyfile": "11111111-2222-4333-8444-555555555555"},
        )
        assert py_td.args.get_arg("pyfile") == "11111111-2222-4333-8444-555555555555"

        # http-server rejects empty CLI
        with pytest.raises(ValueError):
            _make_task_data(http_server_mod.HttpServerArguments, "")

    def test_socks_screenshot_shell_test_port_smb_token_rportfwd_reg_rm_tail_zip_inspect(self):
        socks_td = _make_task_data(socks_mod.SocksArguments, json.dumps({"port": 7000}))
        assert socks_td.args.get_arg("port") == 7000
        with patch.object(
            socks_mod,
            "SendMythicRPCProxyStartCommand",
            new=AsyncMock(return_value=SimpleNamespace(Success=False, Error=None)),
        ), patch.object(socks_mod, "SendMythicRPCResponseCreate", new=AsyncMock()):
            socks_fail = asyncio.run(_make_cmd(socks_mod.SocksCommand).create_go_tasking(socks_td))
        assert socks_fail.Success is False
        assert socks_fail.Completed is True

        # screenshot bare works; float rejected
        ss_bare = _make_task_data(screenshot_mod.ScreenshotArguments, "")
        assert ss_bare.args.get_arg("interval") is None
        ss_float = _make_task_data(screenshot_mod.ScreenshotArguments, '{"interval": "5.5"}')
        ss_resp = asyncio.run(_make_cmd(screenshot_mod.ScreenshotCommand).create_go_tasking(ss_float))
        assert ss_resp.Success is False

        sh_td = _make_task_data(
            shell_mod.ShellArguments,
            json.dumps({"shell": r"C:\Windows\System32\cmd.exe", "cols": 100, "rows": 40}),
        )
        assert sh_td.args.get_arg("shell") == r"C:\Windows\System32\cmd.exe"
        assert sh_td.args.get_arg("cols") == 100
        assert sh_td.args.get_arg("rows") == 40
        sh_resp = asyncio.run(_make_cmd(shell_mod.ShellCommand).create_go_tasking(sh_td))
        assert sh_resp.Success is True
        sh_bare = _make_task_data(shell_mod.ShellArguments, "")
        assert sh_bare.args.get_arg("shell") == ""
        for bad_dims in (
            {"cols": 0},
            {"cols": -5},
            {"rows": 2000},
            {"cols": True},
            {"rows": False},
        ):
            with pytest.raises(ValueError, match="Invalid"):
                bad_sh = _make_task_data(shell_mod.ShellArguments, bad_dims)
                asyncio.run(_make_cmd(shell_mod.ShellCommand).create_go_tasking(bad_sh))

        tp_td = _make_task_data(
            test_port_mod.TestportArguments,
            json.dumps({"hosts": "10.0.0.1, 10.0.0.2", "ports": "80, 443"}),
        )
        assert tp_td.args.get_arg("hosts") == "10.0.0.1, 10.0.0.2"
        assert tp_td.args.get_arg("ports") == "80, 443"

        smb_flags = _make_task_data(
            smb_mod.SmbArguments,
            json.dumps({"action": "link", "hostname": "DC01", "pipename": "mypipe"}),
        )
        assert smb_flags.args.get_arg("action") == "link"
        assert smb_flags.args.get_arg("pipename") == "mypipe"

        # token steal pid works; missing pid fails validation
        tok_pos = _make_task_data(token_mod.TokenArguments, json.dumps({"action": "steal", "pid": 1234}))
        assert tok_pos.args.get_arg("pid") == 1234
        with pytest.raises(ValueError):
            _make_task_data(token_mod.TokenArguments, json.dumps({"action": "steal"}))

        # token-steal rejects float PID
        ts_float = _make_task_data(token_steal_mod.TokenStealArguments, '{"pid": "1234.5"}')
        assert asyncio.run(_make_cmd(token_steal_mod.TokenStealCommand).create_go_tasking(ts_float)).Success is False

        # token-make preserves explicit empty domain in DisplayParams
        tm_empty = _make_task_data(
            token_make_mod.TokenMakeArguments,
            json.dumps({"username": "u@corp.local", "password": "pw", "domain": ""}),
        )
        tm_resp = asyncio.run(_make_cmd(token_make_mod.TokenMakeCommand).create_go_tasking(tm_empty))
        assert tm_resp.DisplayParams is not None and ".\\u@corp.local" not in tm_resp.DisplayParams

        # rportfwd rejects invalid action before RPC
        rpf_bad = _make_task_data(
            rportfwd_mod.RPortFwdArguments,
            {"action": "bogus", "lport": 8080},
        )
        with patch.object(rportfwd_mod, "SendMythicRPCProxyStartCommand", new=AsyncMock()) as mock_proxy:
            rpf_resp = asyncio.run(_make_cmd(rportfwd_mod.RPortFwdCommand).create_go_tasking(rpf_bad))
        assert rpf_resp.Success is False
        mock_proxy.assert_not_awaited()

        # reg-add normalizes hex dword to decimal string for C# Convert.ToInt32
        ra_hex = _make_task_data(
            reg_add_mod.RegAddArguments,
            json.dumps(
                {
                    "keyPath": r"HKCU\Software\Test",
                    "keyName": "MyVal",
                    "keyValue": "0x10",
                    "keyType": "dword",
                }
            ),
        )
        ra_resp = asyncio.run(_make_cmd(reg_add_mod.RegAddCommand).create_go_tasking(ra_hex))
        assert ra_resp.Success is True
        assert ra_hex.args.get_arg("keyValue") == "16"

        # reg parent rejects missing keyPath
        with pytest.raises(ValueError):
            _make_task_data(reg_mod.RegArguments, json.dumps({"action": "query"}))

        # rm / tail / zip-inspect edge cases
        with pytest.raises(ValueError):
            _make_task_data(rm_mod.RmArguments, json.dumps({"path": '""'}))
        rm_flag = _make_task_data(
            rm_mod.RmArguments,
            json.dumps({"Path": r"C$\Temp\foo.txt", "Host": "DC01"}),
        )
        assert rm_flag.args.get_arg("path") == r"C$\Temp\foo.txt"
        assert rm_flag.args.get_arg("host") == "DC01"

        with pytest.raises(ValueError):
            _make_task_data(tail_mod.TailArguments, json.dumps({"path": '""'}))
        tail_json = _make_task_data(tail_mod.TailArguments, '{"path": "\\"/etc/hosts\\""}')
        assert tail_json.args.get_arg("path") == "/etc/hosts"

        with pytest.raises(ValueError):
            _make_task_data(zip_inspect_mod.ZipInspectArguments, json.dumps({"path": '""'}))
        zi_flag = _make_task_data(zip_inspect_mod.ZipInspectArguments, json.dumps({"path": "/tmp/a.zip"}))
        assert zi_flag.args.get_arg("path") == "/tmp/a.zip"


class TestBofFixes:
    def _capture_dispatch(self, cmd_cls, task_data):
        cmd = _make_cmd(cmd_cls)
        captured = {}

        async def _fake_dispatch(self_obj, td, bof_folder, bof_name, encoded_args=None, **kwargs):
            captured["encoded_args"] = encoded_args
            return SimpleNamespace(Success=True)

        with patch.object(cmd_cls, "dispatch_bof", new=_fake_dispatch):
            asyncio.run(cmd.create_go_tasking(task_data))
        return captured["encoded_args"]

    def test_bof_packing_fixes(self):
        # windowlist packs 32-bit int (0 or 1)
        wl_args = self._capture_dispatch(windowlist_mod.WindowlistCommand, _make_task_data(windowlist_mod.WindowlistArguments, ""))
        assert len(wl_args) == 1 and wl_args[0].arg_type == 1 and wl_args[0].arg_data == struct.pack("<I", 0)
        wl_all = self._capture_dispatch(
            windowlist_mod.WindowlistCommand,
            _make_task_data(windowlist_mod.WindowlistArguments, json.dumps({"all": True})),
        )
        assert wl_all[0].arg_data == struct.pack("<I", 1)

        # sc-enum packs ANSI string
        sc_args = self._capture_dispatch(
            sc_enum_mod.ScEnumCommand,
            _make_task_data(sc_enum_mod.ScEnumArguments, json.dumps({"hostname": "DC01"})),
        )
        assert sc_args[0].arg_data == b"DC01\x00"

        # klist always packs a WString even when purge=False
        kl_args = self._capture_dispatch(klist_mod.KListCommand, _make_task_data(klist_mod.KListArguments, ""))
        assert len(kl_args) == 1 and kl_args[0].arg_data == b"\x00\x00"

        # add-machine-account omits 2nd arg when password omitted
        ama_args = self._capture_dispatch(
            add_machine_mod.AddMachineAccountCommand,
            _make_task_data(add_machine_mod.AddMachineAccountArguments, json.dumps({"computername": "TESTPC"})),
        )
        assert len(ama_args) == 1

        # enable-user allows omitting domain and packs empty string "" (not "\\")
        eu_args = self._capture_dispatch(
            enable_user_mod.EnableUserCommand,
            _make_task_data(enable_user_mod.EnableUserArguments, json.dumps({"username": "jdoe"})),
        )
        assert eu_args[0].arg_data == b"\x00\x00"

        # nanorubeus klist without all/luid does NOT force /all
        nr_args = self._capture_dispatch(
            nanorubeus_mod.NanoRubeusCommand,
            _make_task_data(nanorubeus_mod.NanoRubeusArguments, json.dumps({"action": "klist"})),
        )
        assert [a.arg_data for a in nr_args] == [b"klist\x00"]

        # patchit action works ("all" -> 32-bit int 2, not default "check")
        pi_args = self._capture_dispatch(
            patchit_mod.PatchItCommand,
            _make_task_data(patchit_mod.PatchItArguments, json.dumps({"action": "all"})),
        )
        assert pi_args[0].arg_data == struct.pack("<I", 2)

        # schtasks-delete parses JSON and validates tasktype
        sd_args = self._capture_dispatch(
            schtasks_delete_mod.SchTasksDeleteCommand,
            _make_task_data(
                schtasks_delete_mod.SchTasksDeleteArguments,
                json.dumps({"taskname": r"\MyFolder", "tasktype": "folder", "hostname": "DC01"}),
            ),
        )
        assert sd_args[2].arg_data == struct.pack("<I", 1)

        # schtasks-create decodes XML bytes instead of sending base64 text
        sc_create_td = _make_task_data(
            schtasks_create_mod.SchTasksCreateArguments,
            {
                "taskfile": "11111111-2222-4333-8444-555555555555",
                "taskpath": r"\MyTask",
                "usermode": "user",
                "forcemode": "create",
            },
        )
        with patch.object(schtasks_create_mod, "get_mythic_file_bytes", new=AsyncMock(return_value=b"<Task/>")):
            sc_create_args = self._capture_dispatch(schtasks_create_mod.SchTasksCreateCommand, sc_create_td)
        assert sc_create_args[2].arg_data == "<Task/>".encode("utf-16le") + b"\x00\x00"

        # ask-creds allows empty & preserves multi-word prompt
        assert _make_task_data(ask_creds_mod.AskCredsArguments, "").args.get_arg("reason") in ("", None)
        ac_td = _make_task_data(
            ask_creds_mod.AskCredsArguments,
            json.dumps({"reason": "Please enter your password"}),
        )
        assert ac_td.args.get_arg("reason") == "Please enter your password"

        # sc-config rejects invalid errormode
        bad_sc = _make_task_data(
            sc_config_mod.ScConfigCommand.argument_class,
            {"servicename": "svc", "binpath": "C:\\a.exe", "errormode": 9, "startmode": 2},
        )
        with pytest.raises(ValueError):
            self._capture_dispatch(sc_config_mod.ScConfigCommand, bad_sc)

        # schtasks-run process_response accepts Mythic v3 (task, response) signature
        asyncio.run(_make_cmd(schtasks_run_mod.SchTasksRunCommand).process_response(None, None))

        # Enum-like BOF parameters use ChooseOne and office-tokens pid uses Number
        krb_action = next(a for a in kerberoast_mod.KerberoastArguments("").args if a.name == "action")
        assert krb_action.type == ParameterType.ChooseOne
        assert krb_action.choices == ["list", "list-no-aes", "roast", "roast-no-aes"]
        with pytest.raises(ValueError, match="Invalid action"):
            asyncio.run(
                _make_cmd(kerberoast_mod.KerberoastCommand).create_go_tasking(
                    _make_task_data(kerberoast_mod.KerberoastArguments, json.dumps({"action": "bogus"}))
                )
            )

        sc_params = {a.name: a for a in schtasks_create_mod.SchTasksCreateArguments("").args}
        assert sc_params["usermode"].type == ParameterType.ChooseOne
        assert sc_params["usermode"].choices == ["user", "system", "xml"]
        assert sc_params["forcemode"].type == ParameterType.ChooseOne
        assert sc_params["forcemode"].choices == ["create", "update"]

        sd_tasktype = next(a for a in schtasks_delete_mod.SchTasksDeleteArguments("").args if a.name == "tasktype")
        assert sd_tasktype.type == ParameterType.ChooseOne
        assert sd_tasktype.choices == ["task", "folder"]
        assert sd_tasktype.default_value == "task"

        ot_pid = next(a for a in office_tokens_mod.OfficeTokensArguments("").args if a.name == "pid")
        assert ot_pid.type == ParameterType.Number
        ot_td = _make_task_data(office_tokens_mod.OfficeTokensArguments, json.dumps({"pid": 4321}))
        assert ot_td.args.get_arg("pid") == 4321
        ot_args = self._capture_dispatch(office_tokens_mod.OfficeTokensCommand, ot_td)
        assert ot_args[0].arg_data == struct.pack("<I", 4321)

    def test_load_assembly_get_libraries_resolves_relative_bin_dir(self, tmp_path, monkeypatch):
        (tmp_path / "windows").mkdir()
        (tmp_path / "common").mkdir()
        (tmp_path / "windows" / "WinOnly.dll").write_bytes(b"dll")
        (tmp_path / "common" / "Common.dll").write_bytes(b"dll")
        (tmp_path / "common" / "readme.txt").write_text("ignore", encoding="utf-8")

        monkeypatch.setattr(load_assembly_mod, "_AGENT_CODE_BIN_PATH", tmp_path)
        fake_cb = SimpleNamespace(Success=True, Error="", Results=[SimpleNamespace(Os="Windows 11")])
        args = load_assembly_mod.LoadAssemblyArguments("")
        msg = PTRPCDynamicQueryFunctionMessage(
            command="load-assembly",
            parameter_name="libraryname",
            payload_type="athena",
            command_payload_type="athena",
            callback=1,
        )
        with patch.object(load_assembly_mod, "SendMythicRPCCallbackSearch", new=AsyncMock(return_value=fake_cb)):
            resp = asyncio.run(args.get_libraries(msg))
        assert resp.Success is True
        assert resp.Choices == ["Common.dll", "WinOnly.dll"]

    def test_http_request_parsing_normalization_and_validation(self):
        get_td = _make_task_data(
            http_request_mod.HttpRequestArguments,
            json.dumps({"url": "https://example.com/status"}),
        )
        get_resp = asyncio.run(_make_cmd(http_request_mod.HttpRequestCommand).create_go_tasking(get_td))
        assert get_resp.Success is True
        assert get_resp.DisplayParams == "GET https://example.com/status"
        assert get_td.args.get_arg("method") == "GET"

        post_td = _make_task_data(
            http_request_mod.HttpRequestArguments,
            json.dumps(
                {
                    "url": "https://example.com/api",
                    "method": "post",
                    "headers": {"X-Test": "1", "Host": "override.invalid"},
                    "cookies": {"session": "abc"},
                    "body": "payload=1",
                }
            ),
        )
        post_resp = asyncio.run(_make_cmd(http_request_mod.HttpRequestCommand).create_go_tasking(post_td))
        assert post_resp.Success is True
        assert post_resp.DisplayParams == "POST https://example.com/api"
        assert post_td.args.get_arg("method") == "POST"
        assert json.loads(post_td.args.get_arg("headers")) == {"X-Test": "1", "Host": "override.invalid"}
        assert json.loads(post_td.args.get_arg("cookies")) == {"session": "abc"}

        put_td = _make_task_data(
            http_request_mod.HttpRequestArguments,
            json.dumps(
                {
                    "url": "http://127.0.0.1:8080/item",
                    "method": "PUT",
                    "headers": json.dumps({"Content-Type": "application/json"}),
                    "cookies": json.dumps({"sid": "xyz"}),
                    "body": '{"k":"v"}',
                }
            ),
        )
        put_resp = asyncio.run(_make_cmd(http_request_mod.HttpRequestCommand).create_go_tasking(put_td))
        assert put_resp.Success is True
        assert put_resp.DisplayParams == "PUT http://127.0.0.1:8080/item"

        for bad_params in (
            {"url": "ftp://example.com/file"},
            {"url": "https:///nohost"},
            {"url": "https://example.com", "method": "TRACE"},
            {"url": "https://example.com", "headers": "[\"not-an-object\"]"},
            {"url": "https://example.com", "cookies": "{bad-json"},
        ):
            bad_td = _make_task_data(http_request_mod.HttpRequestArguments, json.dumps(bad_params))
            with pytest.raises(ValueError):
                asyncio.run(_make_cmd(http_request_mod.HttpRequestCommand).create_go_tasking(bad_td))

    def test_switch_and_list_profiles_parsing_and_validation(self):
        lp_cmd = _make_cmd(list_profiles_mod.ListProfilesCommand)
        assert lp_cmd.attributes.builtin is True
        lp_td = _make_task_data(list_profiles_mod.ListProfilesArguments, "")
        assert asyncio.run(lp_cmd.create_go_tasking(lp_td)).Success is True

        sp_cmd = _make_cmd(switch_profile_mod.SwitchProfileCommand)
        assert sp_cmd.attributes.builtin is True
        for raw, expected in (
            ("websocket", "websocket"),
            ("1", "1"),
            (json.dumps({"profile": "github"}), "github"),
            (json.dumps({"profile": 0}), "0"),
            (json.dumps({"index": 2}), "2"),
        ):
            td = _make_task_data(switch_profile_mod.SwitchProfileArguments, raw)
            resp = asyncio.run(sp_cmd.create_go_tasking(td))
            assert resp.Success is True
            assert resp.DisplayParams == f"-> {expected}"
            assert td.args.get_arg("profile") == expected

        for bad_raw in ("", "   ", "-1", json.dumps({"profile": True}), json.dumps({"index": False})):
            with pytest.raises(ValueError):
                _make_task_data(switch_profile_mod.SwitchProfileArguments, bad_raw)
