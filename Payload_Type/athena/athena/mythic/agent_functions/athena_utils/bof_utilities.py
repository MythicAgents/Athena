from abc import ABC, abstractmethod
import asyncio
import base64
import binascii
import json
import os
import struct
from pathlib import Path

from mythic_container.MythicCommandBase import (
    BrowserScript,
    CommandBase,
    PTTaskCompletionFunctionMessage,
    PTTaskCompletionFunctionMessageResponse,
    PTTaskCreateTaskingMessageResponse,
    PTTaskMessageAllData,
)
from mythic_container.MythicRPC import (
    MythicRPCTaskCreateSubtaskMessage,
    SendMythicRPCTaskCreateSubtask,
)

from .mythicrpc_utilities import create_mythic_file
from .plugin_utilities import default_completion_callback

AGENT_FUNCTIONS_ROOT = Path(__file__).resolve().parent.parent
PRECOMPILED_BOF_ROOT = Path(os.environ.get("ATHENA_PRECOMPILED_BOF_DIR", "/opt/bofs"))
_SUPPORTED_BOF_ARCHS = frozenset({"x64", "x86"})
_bof_build_locks: dict[Path, asyncio.Lock] = {}


class OfArg:
    def __init__(self, arg_data: bytes, arg_type: int):
        self.arg_data = arg_data
        self.arg_type = arg_type


def generateWString(arg: str | None) -> OfArg:
    text = "" if arg is None else str(arg)
    return OfArg(text.encode("utf-16le") + b"\x00\x00", 0)


def generateString(arg: str | None) -> OfArg:
    text = "" if arg is None else str(arg)
    return OfArg(text.encode("utf-8") + b"\x00", 0)


def _parse_unsigned_int(arg: int | str, max_value: int, bit_width: int) -> int:
    if arg is None or isinstance(arg, bool):
        raise ValueError(f"Expected a {bit_width}-bit unsigned integer, got {arg!r}.")
    if isinstance(arg, float):
        raise ValueError(f"Expected a {bit_width}-bit unsigned integer, got float {arg!r}.")
    try:
        value = int(arg.strip()) if isinstance(arg, str) else int(arg)
    except (ValueError, TypeError) as exc:
        raise ValueError(f"Invalid {bit_width}-bit unsigned integer: {arg!r}.") from exc
    if value < 0 or value > max_value:
        raise ValueError(
            f"{bit_width}-bit unsigned integer out of range (0..{max_value}): {value}."
        )
    return value


def generate32bitInt(arg: int | str) -> OfArg:
    return OfArg(struct.pack("<I", _parse_unsigned_int(arg, 0xFFFFFFFF, 32)), 1)


def generate16bitInt(arg: int | str) -> OfArg:
    return OfArg(struct.pack("<H", _parse_unsigned_int(arg, 0xFFFF, 16)), 2)


def generateBinary(arg: bytes | bytearray) -> OfArg:
    if not isinstance(arg, (bytes, bytearray)):
        raise TypeError(
            f"generateBinary expects bytes or bytearray, got {type(arg).__name__}. "
            "Use generateBinaryFromBase64 for base64-encoded strings."
        )
    return OfArg(bytes(arg), 0)


def generateBinaryFromBase64(value: str | None) -> OfArg:
    if value is None:
        return OfArg(b"", 0)
    try:
        decoded = base64.b64decode(value.strip(), validate=True)
    except (binascii.Error, ValueError, TypeError) as exc:
        raise ValueError(f"Invalid base64 binary argument: {exc}") from exc
    return OfArg(decoded, 0)


def SerializeArgs(OfArgs: list[OfArg]) -> bytes:
    return b"".join(
        struct.pack("<II", of_arg.arg_type, len(of_arg.arg_data)) + of_arg.arg_data
        for of_arg in OfArgs
    )


def _get_bof_build_lock(bof_path: Path) -> asyncio.Lock:
    resolved = bof_path.resolve()
    lock = _bof_build_locks.get(resolved)
    if lock is None:
        lock = asyncio.Lock()
        _bof_build_locks[resolved] = lock
    return lock


async def _run_make(target_dir: Path) -> None:
    try:
        proc = await asyncio.create_subprocess_exec(
            "make",
            stdout=asyncio.subprocess.PIPE,
            stderr=asyncio.subprocess.PIPE,
            cwd=str(target_dir),
        )
    except FileNotFoundError as exc:
        raise RuntimeError(
            f"Cannot compile BOF in {target_dir}: 'make' is not installed in this container "
            f"and no precompiled BOF was found under {target_dir} or {PRECOMPILED_BOF_ROOT}. "
            "Rebuild the Athena container image or precompile the BOF .o files."
        ) from exc
    stdout, stderr = await proc.communicate()
    if proc.returncode != 0:
        err_output = stderr.decode("utf-8", errors="replace").strip()
        if not err_output:
            err_output = stdout.decode("utf-8", errors="replace").strip()
        raise RuntimeError(
            f"Error compiling BOF in {target_dir} (exit code {proc.returncode}): {err_output}"
        )


async def compile_bof(bof_path: str | Path) -> None:
    target_dir = Path(bof_path).resolve()
    if not target_dir.is_dir():
        raise FileNotFoundError(f"BOF directory not found: {target_dir}")

    async with _get_bof_build_lock(target_dir):
        await _run_make(target_dir)


def _resolve_precompiled_bof(bof_folder: str, bof_name: str) -> Path | None:
    precompiled_root = Path(os.environ.get("ATHENA_PRECOMPILED_BOF_DIR", str(PRECOMPILED_BOF_ROOT)))
    candidate = (precompiled_root / bof_folder / bof_name).resolve()
    try:
        candidate.relative_to(precompiled_root.resolve())
    except ValueError:
        return None
    return candidate if candidate.is_file() else None


async def compile_and_upload_bof_to_mythic(
    task_id: int,
    bof_folder: str,
    bof_name: str,
) -> str:
    folder_path = (AGENT_FUNCTIONS_ROOT / bof_folder).resolve()
    full_path = folder_path / bof_name

    if not folder_path.is_dir():
        raise FileNotFoundError(f"Folder not found: {folder_path}")

    resolved_bof = full_path if full_path.is_file() else _resolve_precompiled_bof(bof_folder, bof_name)
    if resolved_bof is None:
        async with _get_bof_build_lock(folder_path):
            resolved_bof = full_path if full_path.is_file() else _resolve_precompiled_bof(bof_folder, bof_name)
            if resolved_bof is None:
                await _run_make(folder_path)
                if full_path.is_file():
                    resolved_bof = full_path
            if resolved_bof is None:
                raise FileNotFoundError(
                    f"Failed to compile BOF; expected output at {full_path}"
                )

    coff_file = await asyncio.to_thread(resolved_bof.read_bytes)
    file_resp = await create_mythic_file(task_id, coff_file, bof_name, delete_after_fetch=True)
    return file_resp.AgentFileId


async def default_coff_completion_callback(
    completionMsg: PTTaskCompletionFunctionMessage,
) -> PTTaskCompletionFunctionMessageResponse:
    return await default_completion_callback(completionMsg)


class CoffCommandBase(CommandBase, ABC):
    browser_script = BrowserScript(script_name="coff", author="@checkymander")
    completion_functions = {"coff_completion_callback": default_coff_completion_callback}

    @abstractmethod
    async def create_go_tasking(
        self, taskData: PTTaskMessageAllData
    ) -> PTTaskCreateTaskingMessageResponse:
        raise NotImplementedError

    async def dispatch_bof(
        self,
        taskData: PTTaskMessageAllData,
        bof_folder: str,
        bof_name: str,
        encoded_args: list[OfArg] | None = None,
        function_name: str = "go",
        timeout: int = 60,
        display_params: str = "",
        supported_archs: tuple[str, ...] | frozenset[str] = _SUPPORTED_BOF_ARCHS,
        is_async: bool = False,
    ) -> PTTaskCreateTaskingMessageResponse:
        arch = (taskData.Callback.Architecture or "").lower()
        allowed = {a.lower() for a in supported_archs}
        if arch not in allowed:
            allowed_str = ", ".join(sorted(allowed))
            raise ValueError(
                f"BOF is only supported on {allowed_str} architectures, "
                f"got '{taskData.Callback.Architecture}'."
            )

        resolved_name = bof_name.format(arch=arch) if "{arch}" in bof_name else bof_name
        file_id = await compile_and_upload_bof_to_mythic(
            taskData.Task.ID,
            bof_folder,
            resolved_name,
        )
        serialized_args = (
            base64.b64encode(SerializeArgs(encoded_args)).decode("utf-8")
            if encoded_args
            else ""
        )

        params_dict = {
            "coffFile": file_id,
            "functionName": function_name,
            "arguments": serialized_args,
            "timeout": timeout,
        }
        if is_async:
            params_dict["async"] = True

        subtask = await SendMythicRPCTaskCreateSubtask(
            MythicRPCTaskCreateSubtaskMessage(
                taskData.Task.ID,
                CommandName="coff",
                SubtaskCallbackFunction="coff_completion_callback",
                Params=json.dumps(params_dict),
                Token=taskData.Task.TokenID,
            )
        )
        if not subtask.Success:
            raise RuntimeError(f"Failed to create coff subtask: {subtask.Error}")

        return PTTaskCreateTaskingMessageResponse(
            TaskID=taskData.Task.ID,
            Success=True,
            DisplayParams=display_params,
        )
