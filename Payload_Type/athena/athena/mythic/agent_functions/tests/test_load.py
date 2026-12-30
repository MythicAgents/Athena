import asyncio
import base64
import importlib.util
import json
import pathlib
import sys
import types
from unittest.mock import AsyncMock, patch

from mythic_container.MythicCommandBase import PTTaskMessageAllData

_PKG_NAME = "_athena_agent_functions"
_AGENT_FUNCTIONS_DIR = pathlib.Path(__file__).resolve().parents[1]


def _load_module():
    if _PKG_NAME not in sys.modules:
        pkg = types.ModuleType(_PKG_NAME)
        pkg.__path__ = [str(_AGENT_FUNCTIONS_DIR)]
        pkg.__package__ = _PKG_NAME
        sys.modules[_PKG_NAME] = pkg
    mod_name = f"{_PKG_NAME}.load"
    if mod_name in sys.modules:
        return sys.modules[mod_name]
    spec = importlib.util.spec_from_file_location(mod_name, _AGENT_FUNCTIONS_DIR / "load.py")
    assert spec is not None and spec.loader is not None
    module = importlib.util.module_from_spec(spec)
    sys.modules[mod_name] = module
    spec.loader.exec_module(module)
    return module


load_mod = _load_module()


def _make_task_data(command: str, build_parameters: list[dict], payload_os: str = "Windows") -> PTTaskMessageAllData:
    params_json = json.dumps({"command": command})
    task_data = PTTaskMessageAllData(
        task={
            "id": 42,
            "params": params_json,
            "original_params": params_json,
            "tasking_location": "command_line",
            "parameter_group_name": "Default",
        },
        payload={
            "os": payload_os,
            "uuid": "11111111-2222-3333-4444-555555555555",
            "payload_type": "athena",
        },
        build_parameters=build_parameters,
        args=load_mod.LoadArguments,
    )
    asyncio.run(task_data.args.parse_arguments())
    return task_data


def test_load_obfuscated_payload_reads_build_parameters_from_task_data(tmp_path):
    (tmp_path / "config").mkdir()
    cmd = load_mod.LoadCommand(agent_path=tmp_path, agent_code_path=str(tmp_path), agent_browserscript_path=tmp_path)
    task_data = _make_task_data("config", [{"name": "obfuscate", "value": True}])

    with patch.object(load_mod.plugin_build, "build_plugin", return_value=(b"obf-dll", "SEEDED.dll")) as mock_build:
        asyncio.run(cmd.create_go_tasking(task_data))

    mock_build.assert_called_once_with(str(tmp_path), "config", "11111111-2222-3333-4444-555555555555")
    assert base64.b64decode(task_data.args.get_arg("asm")) == b"obf-dll"


def test_load_unobfuscated_payload_compiles_without_plugin_build(tmp_path):
    dll_dir = tmp_path / "config" / "bin" / "Release" / "net10.0"
    dll_dir.mkdir(parents=True)
    (dll_dir / "config.dll").write_bytes(b"plain-dll")

    cmd = load_mod.LoadCommand(agent_path=tmp_path, agent_code_path=str(tmp_path), agent_browserscript_path=tmp_path)
    task_data = _make_task_data("config", [{"name": "obfuscate", "value": False}])

    with (
        patch.object(load_mod.plugin_build, "build_plugin") as mock_build,
        patch.object(cmd, "compile_command", new=AsyncMock()) as mock_compile,
    ):
        asyncio.run(cmd.create_go_tasking(task_data))

    mock_build.assert_not_called()
    mock_compile.assert_awaited_once_with(str(tmp_path / "config"), "11111111-2222-3333-4444-555555555555")
    assert base64.b64decode(task_data.args.get_arg("asm")) == b"plain-dll"


def test_sync_platform_dlls_copies_dependency_dlls_back_to_agent_code_bin(tmp_path):
    stage = tmp_path / "stage"
    agent_code = tmp_path / "agent_code"
    (stage / "bin" / "common").mkdir(parents=True)
    (stage / "bin" / "windows").mkdir(parents=True)
    (stage / "bin" / "common" / "System.Drawing.Common.dll").write_bytes(b"drawing-dll")
    (stage / "bin" / "windows" / "System.DirectoryServices.Protocols.dll").write_bytes(b"ds-dll")
    (stage / "bin" / "common" / "ignore.txt").write_text("not a dll", encoding="utf-8")

    load_mod.plugin_build._sync_platform_dlls(str(stage), str(agent_code))

    assert (agent_code / "bin" / "common" / "System.Drawing.Common.dll").read_bytes() == b"drawing-dll"
    assert (agent_code / "bin" / "windows" / "System.DirectoryServices.Protocols.dll").read_bytes() == b"ds-dll"
    assert not (agent_code / "bin" / "common" / "ignore.txt").exists()


def test_load_smb_and_screenshot_dispatch_all_required_library_subtasks(tmp_path):
    for command_name, expected_libs in (
        (
            "smb",
            [
                "H.Formatters.dll",
                "H.Formatters.System.Text.Json.dll",
                "NamedPipeServerStream.NetFrameworkVersion.dll",
                "H.Pipes.dll",
                "H.Pipes.AccessControl.dll",
            ],
        ),
        (
            "screenshot",
            [
                "Microsoft.Win32.SystemEvents.dll",
                "System.Private.Windows.Core.dll",
                "System.Private.Windows.GdiPlus.dll",
                "System.Drawing.Common.dll",
            ],
        ),
    ):
        (tmp_path / command_name).mkdir()
        cmd = load_mod.LoadCommand(agent_path=tmp_path, agent_code_path=str(tmp_path), agent_browserscript_path=tmp_path)
        task_data = _make_task_data(command_name, [{"name": "obfuscate", "value": True}])

        with (
            patch.object(load_mod.plugin_build, "build_plugin", return_value=(b"obf-dll", "SEEDED.dll")),
            patch.object(load_mod, "SendMythicRPCTaskCreateSubtask", new=AsyncMock()) as mock_subtask,
            patch.object(
                load_mod,
                "SendMythicRPCCallbackAddCommand",
                new=AsyncMock(return_value=types.SimpleNamespace(Success=True, Error="")),
            ) as mock_add_cmd,
        ):
            asyncio.run(cmd.create_go_tasking(task_data))

        dispatched = [json.loads(call.args[0].Params)["libraryname"] for call in mock_subtask.await_args_list]
        assert dispatched == expected_libs
        if command_name == "smb":
            mock_add_cmd.assert_awaited_once()
            assert mock_add_cmd.await_args.args[0].Commands == ["smb-link", "smb-unlink", "smb-list"]
        else:
            mock_add_cmd.assert_not_awaited()


def test_load_ds_dispatches_dependency_subtask_and_adds_ds_commands(tmp_path):
    (tmp_path / "ds").mkdir()
    cmd = load_mod.LoadCommand(agent_path=tmp_path, agent_code_path=str(tmp_path), agent_browserscript_path=tmp_path)
    task_data = _make_task_data("ds", [{"name": "obfuscate", "value": True}])

    with (
        patch.object(load_mod.plugin_build, "build_plugin", return_value=(b"obf-ds-dll", "SEEDED.dll")),
        patch.object(load_mod, "SendMythicRPCTaskCreateSubtask", new=AsyncMock()) as mock_subtask,
        patch.object(
            load_mod,
            "SendMythicRPCCallbackAddCommand",
            new=AsyncMock(return_value=types.SimpleNamespace(Success=True, Error="")),
        ) as mock_add_cmd,
    ):
        asyncio.run(cmd.create_go_tasking(task_data))

    dispatched = [json.loads(call.args[0].Params) for call in mock_subtask.await_args_list]
    assert dispatched == [{"libraryname": "System.DirectoryServices.Protocols.dll"}]
    mock_add_cmd.assert_awaited_once()
    assert mock_add_cmd.await_args.args[0].Commands == ["ds-connect", "ds-query", "ds-disconnect"]
    assert base64.b64decode(task_data.args.get_arg("asm")) == b"obf-ds-dll"


def test_load_rejects_ds_subcommands_directly(tmp_path):
    cmd = load_mod.LoadCommand(agent_path=tmp_path, agent_code_path=str(tmp_path), agent_browserscript_path=tmp_path)

    for subcommand in ("ds-query", "ds-connect", "ds-disconnect"):
        task_data = _make_task_data(subcommand, [{"name": "obfuscate", "value": False}])
        with patch.object(load_mod.message_utilities, "send_agent_message", new=AsyncMock()) as mock_msg:
            try:
                asyncio.run(cmd.create_go_tasking(task_data))
                raised = False
            except Exception as exc:
                raised = "Please load ds to enable this command" in str(exc)

        assert raised, f"Expected load {subcommand} to fail instructing user to load ds"
        mock_msg.assert_awaited_once()


def test_load_rejects_builtin_profile_commands(tmp_path):
    cmd = load_mod.LoadCommand(agent_path=tmp_path, agent_code_path=str(tmp_path), agent_browserscript_path=tmp_path)

    for builtin_cmd in ("switch-profile", "list-profiles"):
        task_data = _make_task_data(builtin_cmd, [{"name": "obfuscate", "value": False}])
        with patch.object(load_mod.message_utilities, "send_agent_message", new=AsyncMock()) as mock_msg:
            try:
                asyncio.run(cmd.create_go_tasking(task_data))
                raised = False
            except Exception as exc:
                raised = "is a built-in command and does not need to be loaded" in str(exc)

        assert raised, f"Expected load {builtin_cmd} to fail because it is built-in"
        mock_msg.assert_awaited_once()


def test_ds_csproj_copy_platform_dlls_uses_item_metadata_condition():
    ds_csproj = pathlib.Path(__file__).resolve().parents[3] / "agent_code" / "ds" / "ds.csproj"
    text = ds_csproj.read_text(encoding="utf-8")
    assert "$(WinDlls)" not in text
    assert "$(LinuxDlls)" not in text
    assert "$(OsxDlls)" not in text
    assert "Exists('%(WinDlls.Identity)')" in text
    assert "Exists('%(LinuxDlls.Identity)')" in text
    assert "Exists('%(OsxDlls.Identity)')" in text


def test_load_ssh_and_sftp_dispatch_required_library_subtasks(tmp_path):
    expected_libs = ["Renci.SshNet.dll", "BouncyCastle.Cryptography.dll"]
    for command_name in ("ssh", "sftp"):
        (tmp_path / command_name).mkdir()
        cmd = load_mod.LoadCommand(agent_path=tmp_path, agent_code_path=str(tmp_path), agent_browserscript_path=tmp_path)
        task_data = _make_task_data(command_name, [{"name": "obfuscate", "value": True}])

        with (
            patch.object(load_mod.plugin_build, "build_plugin", return_value=(b"obf-dll", "SEEDED.dll")),
            patch.object(load_mod, "SendMythicRPCTaskCreateSubtask", new=AsyncMock()) as mock_subtask,
            patch.object(
                load_mod,
                "SendMythicRPCCallbackAddCommand",
                new=AsyncMock(return_value=types.SimpleNamespace(Success=True, Error="")),
            ) as mock_add_cmd,
        ):
            asyncio.run(cmd.create_go_tasking(task_data))

        dispatched = [json.loads(call.args[0].Params)["libraryname"] for call in mock_subtask.await_args_list]
        assert dispatched == expected_libs
        if command_name == "smb":
            mock_add_cmd.assert_awaited_once()
            assert mock_add_cmd.await_args.args[0].Commands == ["smb-link", "smb-unlink", "smb-list"]
        else:
            mock_add_cmd.assert_not_awaited()


