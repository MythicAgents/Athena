"""Builds a command plugin for an obfuscated payload.

An obfuscated payload renames its contract types, so a plugin compiled the usual way cannot load into it.
The plugin is instead built with the payload's seeded assembly name and obfuscated with the payload UUID,
against unobfuscated dependencies, which gives it the same contract names as the payload.
"""
import json
import os
import shutil
import subprocess
import sys
import tempfile
import threading

TARGET_FRAMEWORK = "net10.0"
COPY_IGNORE_PATTERNS = ("bin", "obj", "Tests", "Tools", "__pycache__", ".vs", ".git")


def _run(command: list[str], cwd: str) -> str:
    result = subprocess.run(command, cwd=cwd, capture_output=True, text=True)
    if result.returncode != 0:
        raise RuntimeError(
            f"{' '.join(command)} failed with exit code {result.returncode}\n{result.stdout}\n{result.stderr}"
        )
    return result.stdout


def _sync_platform_dlls(stage_dir: str, agent_code_path: str) -> None:
    """Atomically copy dependency DLLs emitted by CopyPlatformDlls back to agent_code/bin."""
    stage_bin = os.path.join(stage_dir, "bin")
    if not os.path.isdir(stage_bin):
        return
    dest_bin = os.path.join(agent_code_path, "bin")
    for root, _, files in os.walk(stage_bin):
        rel_dir = os.path.relpath(root, stage_bin)
        target_dir = os.path.join(dest_bin, rel_dir)
        os.makedirs(target_dir, exist_ok=True)
        for filename in files:
            if not filename.lower().endswith(".dll"):
                continue
            src = os.path.join(root, filename)
            dst = os.path.join(target_dir, filename)
            tmp_dst = os.path.join(target_dir, f".{filename}.{os.getpid()}.{threading.get_ident()}.tmp")
            shutil.copy2(src, tmp_dst)
            os.replace(tmp_dst, dst)


def build_plugin(agent_code_path: str, project_name: str, uuid: str) -> tuple[bytes, str]:
    """Returns the obfuscated plugin's bytes and its file name."""
    with tempfile.TemporaryDirectory() as tmp:
        stage = os.path.join(tmp, "agent_code")
        shutil.copytree(agent_code_path, stage, ignore=shutil.ignore_patterns(*COPY_IGNORE_PATTERNS))
        names = json.loads(
            _run([sys.executable, "build_utils.py", "names", stage, uuid], stage).strip().splitlines()[-1]
        )
        assembly = names[project_name]

        project_dir = os.path.join(stage, project_name)
        _run(
            [
                "dotnet",
                "build",
                f"{project_name}.csproj",
                "-c",
                "Release",
                "/p:Obfuscate=True",
                f"/p:PayloadUUID={uuid}",
                "/p:CopyLocalLockFileAssemblies=true",
            ],
            project_dir,
        )
        _sync_platform_dlls(stage, agent_code_path)
        bin_dir = os.path.join(project_dir, "bin", "Release", TARGET_FRAMEWORK)
        out_dir = os.path.join(tmp, "obfuscated")
        _run([sys.executable, "build_utils.py", "plugin", stage, bin_dir, out_dir, uuid, assembly], stage)

        with open(os.path.join(out_dir, f"{assembly}.dll"), "rb") as f:
            return f.read(), f"{assembly}.dll"
