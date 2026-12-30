import asyncio
import importlib.util
import pathlib
import sys
import types
from unittest.mock import AsyncMock, patch

import pytest

_PKG_NAME = "_athena_agent_functions"
_AGENT_FUNCTIONS_DIR = pathlib.Path(__file__).resolve().parents[1]


def _load_bof_utilities():
    if _PKG_NAME not in sys.modules:
        pkg = types.ModuleType(_PKG_NAME)
        pkg.__path__ = [str(_AGENT_FUNCTIONS_DIR)]
        pkg.__package__ = _PKG_NAME
        sys.modules[_PKG_NAME] = pkg
    utils_pkg_name = f"{_PKG_NAME}.athena_utils"
    if utils_pkg_name not in sys.modules:
        utils_pkg = types.ModuleType(utils_pkg_name)
        utils_pkg.__path__ = [str(_AGENT_FUNCTIONS_DIR / "athena_utils")]
        utils_pkg.__package__ = utils_pkg_name
        sys.modules[utils_pkg_name] = utils_pkg
    mod_name = f"{utils_pkg_name}.bof_utilities"
    if mod_name in sys.modules:
        return sys.modules[mod_name]
    spec = importlib.util.spec_from_file_location(
        mod_name, _AGENT_FUNCTIONS_DIR / "athena_utils" / "bof_utilities.py"
    )
    assert spec is not None and spec.loader is not None
    module = importlib.util.module_from_spec(spec)
    sys.modules[mod_name] = module
    spec.loader.exec_module(module)
    return module


bof_utils = _load_bof_utilities()


def test_compile_and_upload_uses_precompiled_fallback_without_running_make(tmp_path, monkeypatch):
    # Arrange
    src_root = tmp_path / "src_agent_functions"
    bof_src = src_root / "trusted_sec_bofs" / "windowlist"
    bof_src.mkdir(parents=True)
    (bof_src / "Makefile").write_text("all:\n", encoding="utf-8")

    precompiled_root = tmp_path / "opt_bofs"
    precompiled_file = precompiled_root / "trusted_sec_bofs" / "windowlist" / "windowlist.x64.o"
    precompiled_file.parent.mkdir(parents=True)
    precompiled_bytes = b"\x64\x86\x01\x00COFF_DATA"
    precompiled_file.write_bytes(precompiled_bytes)

    monkeypatch.setattr(bof_utils, "AGENT_FUNCTIONS_ROOT", src_root)
    monkeypatch.setenv("ATHENA_PRECOMPILED_BOF_DIR", str(precompiled_root))

    fake_resp = types.SimpleNamespace(AgentFileId="file-uuid-123")
    mock_create = AsyncMock(return_value=fake_resp)
    mock_make = AsyncMock()

    # Act
    with (
        patch.object(bof_utils, "create_mythic_file", mock_create),
        patch.object(bof_utils, "_run_make", mock_make),
    ):
        file_id = asyncio.run(
            bof_utils.compile_and_upload_bof_to_mythic(
                7, "trusted_sec_bofs/windowlist", "windowlist.x64.o"
            )
        )

    # Assert
    assert file_id == "file-uuid-123"
    mock_make.assert_not_awaited()
    mock_create.assert_awaited_once_with(
        7, precompiled_bytes, "windowlist.x64.o", delete_after_fetch=True
    )


def test_resolve_precompiled_bof_rejects_path_traversal(tmp_path, monkeypatch):
    # Arrange
    precompiled_root = tmp_path / "opt_bofs"
    precompiled_root.mkdir()
    outside = tmp_path / "secret.o"
    outside.write_bytes(b"secret")
    monkeypatch.setenv("ATHENA_PRECOMPILED_BOF_DIR", str(precompiled_root))

    # Act & Assert
    assert bof_utils._resolve_precompiled_bof("..", "secret.o") is None


def test_run_make_missing_binary_raises_clear_runtime_error(tmp_path):
    # Arrange
    with patch.object(
        bof_utils.asyncio,
        "create_subprocess_exec",
        side_effect=FileNotFoundError(2, "No such file or directory", "make"),
    ):
        # Act & Assert
        with pytest.raises(RuntimeError, match="'make' is not installed"):
            asyncio.run(bof_utils._run_make(tmp_path))


def test_dispatch_bof_includes_async_only_when_requested():
    import json

    class _DummyBofCommand(bof_utils.CoffCommandBase):
        cmd = "dummy-bof"

        async def create_go_tasking(self, taskData):
            raise NotImplementedError

    cmd = _DummyBofCommand(
        agent_path=pathlib.Path("."),
        agent_code_path=pathlib.Path("."),
        agent_browserscript_path=pathlib.Path("."),
    )
    task_data = types.SimpleNamespace(
        Callback=types.SimpleNamespace(Architecture="x64"),
        Task=types.SimpleNamespace(ID=42, TokenID=None),
    )
    mock_subtask = AsyncMock(return_value=types.SimpleNamespace(Success=True, Error=""))

    with (
        patch.object(bof_utils, "compile_and_upload_bof_to_mythic", AsyncMock(return_value="file-1")),
        patch.object(bof_utils, "SendMythicRPCTaskCreateSubtask", mock_subtask),
    ):
        asyncio.run(cmd.dispatch_bof(task_data, "folder", "mod.{arch}.o"))
        sync_params = json.loads(mock_subtask.call_args_list[-1].args[0].Params)

        asyncio.run(cmd.dispatch_bof(task_data, "folder", "mod.{arch}.o", is_async=True))
        async_params = json.loads(mock_subtask.call_args_list[-1].args[0].Params)

    assert "async" not in sync_params
    assert async_params["async"] is True
