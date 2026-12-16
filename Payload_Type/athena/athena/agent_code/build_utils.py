import os
from pathlib import Path
import platform
import shutil
import subprocess
import sys
import time
import xml.etree.ElementTree as ET

TARGET_FRAMEWORK = "net10.0"
DOTNET_CHANNEL_PREFIX = "10.0."

OBFUSCAR_VARS = (
    ("KeepPublicApi", "true"),
    ("HidePrivateApi", "true"),
    ("RenameProperties", "true"),
    ("RenameEvents", "true"),
    ("RenameFields", "true"),
    ("UseUnicodeNames", "true"),
    ("HideStrings", "true"),
    ("OptimizeMethods", "true"),
    ("SuppressIldasm", "true"),
)


def _run_command(command: list[str], step_label: str) -> None:
    try:
        result = subprocess.run(command, capture_output=True, text=True)
    except OSError as exc:
        print(f"Error during {step_label}: {exc}", file=sys.stderr)
        sys.exit(1)

    if result.returncode != 0:
        print(
            f"{step_label} failed with exit code {result.returncode}: {' '.join(command)}",
            file=sys.stderr,
        )
        if result.stdout:
            print(result.stdout, file=sys.stderr)
        if result.stderr:
            print(result.stderr, file=sys.stderr)
        sys.exit(1)


def _solution_root(project_dir: str) -> Path:
    return Path(project_dir).resolve().parent


def _build_obfuscar_tree(
    in_path: str,
    out_path: str,
    plugin_path: str,
    assembly_search_path: str,
    dotnet_directory: str,
) -> ET.ElementTree:
    root = ET.Element("Obfuscator")
    ET.SubElement(root, "Var", name="InPath", value=in_path)
    ET.SubElement(root, "Var", name="OutPath", value=out_path)
    for var_name, var_value in OBFUSCAR_VARS:
        ET.SubElement(root, "Var", name=var_name, value=var_value)
    ET.SubElement(root, "Module", file=plugin_path)
    ET.SubElement(root, "AssemblySearchPath", path=assembly_search_path)
    ET.SubElement(root, "AssemblySearchPath", path=dotnet_directory)
    tree = ET.ElementTree(root)
    ET.indent(tree, space="\t")
    return tree


def create_obfuscar_xml(plugin_name: str, config: str, project_dir: str, rid: str | None) -> None:
    assembly_search_path = str(
        _solution_root(project_dir) / "Agent.Models" / "bin" / config / TARGET_FRAMEWORK
    )
    models_assembly_path = os.path.join(assembly_search_path, "Agent.Models.dll")
    if not os.path.exists(models_assembly_path):
        print("Building Agent.Models.dll...")
        build_model_dll(plugin_name, project_dir, config)
        if not wait_for_file(models_assembly_path):
            sys.exit(1)

    in_path = get_interim_build_path(plugin_name, config, project_dir, rid)
    out_path = get_obfuscated_build_path(plugin_name, config, project_dir, rid)
    plugin_path = os.path.join(in_path, f"{plugin_name}.dll")
    dotnet_directory = get_dotnet_directory()

    tree = _build_obfuscar_tree(
        in_path=in_path,
        out_path=out_path,
        plugin_path=plugin_path,
        assembly_search_path=assembly_search_path,
        dotnet_directory=dotnet_directory,
    )
    obfuscar_path = get_obfuscar_xml_path(plugin_name, project_dir)
    with open(obfuscar_path, "wb") as xml_file:
        tree.write(xml_file, encoding="utf-8", xml_declaration=True)
    print(f"Default obfuscar.xml created at {obfuscar_path}")

    if not wait_for_file(plugin_path):
        sys.exit(1)


def run_obfuscator(obfuscar_exe_path: str, obfuscar_config_path: str) -> None:
    command = [obfuscar_exe_path, os.path.join(obfuscar_config_path, "obfuscar.xml")]
    _run_command(command, "obfuscation")


def get_obfuscar_xml_path(plugin_name: str, project_dir: str) -> str:
    return os.path.join(project_dir, "obfuscar.xml")


def get_interim_build_path(plugin_name: str, config: str, project_dir: str, rid: str | None) -> str:
    if rid:
        return os.path.join(project_dir, "obj", config, TARGET_FRAMEWORK, rid)
    return os.path.join(project_dir, "obj", config, TARGET_FRAMEWORK)


def get_obfuscated_build_path(plugin_name: str, config: str, project_dir: str, rid: str | None) -> str:
    return os.path.join(get_interim_build_path(plugin_name, config, project_dir, rid), "Obfuscated")


def get_plugin_dir(plugin_name: str, solution_dir: str) -> str:
    return os.path.join(solution_dir, plugin_name)


def get_obfuscar_exe_path() -> str:
    exe_name = "obfuscar.console.exe" if platform.system().lower() == "windows" else "obfuscar.console"
    return os.path.join(os.path.expanduser("~"), ".dotnet", "tools", exe_name)


def _parse_version_tuple(version_str: str) -> tuple[int, ...]:
    parts = version_str.split("-")[0].split(".")
    try:
        return tuple(int(part) for part in parts)
    except ValueError:
        return ()


def get_dotnet_directory() -> str:
    candidate_roots = []
    env_root = os.environ.get("DOTNET_ROOT")
    if env_root:
        candidate_roots.append(env_root)
    candidate_roots.append(os.path.join(os.path.expanduser("~"), ".dotnet"))
    if platform.system().lower() == "windows":
        candidate_roots.append(os.path.join(os.environ.get("ProgramFiles", r"C:\Program Files"), "dotnet"))
    else:
        candidate_roots.append("/usr/share/dotnet")

    for root in candidate_roots:
        shared_dir = os.path.join(root, "shared", "Microsoft.NETCore.App")
        if not os.path.isdir(shared_dir):
            continue
        versions = [
            entry
            for entry in os.listdir(shared_dir)
            if entry.startswith(DOTNET_CHANNEL_PREFIX)
            and os.path.isdir(os.path.join(shared_dir, entry))
        ]
        if versions:
            latest = max(versions, key=_parse_version_tuple)
            return os.path.join(shared_dir, latest)

    searched = ", ".join(candidate_roots)
    raise FileNotFoundError(
        f"Could not locate a .NET {DOTNET_CHANNEL_PREFIX}* runtime directory under: {searched}"
    )


def build_model_dll(plugin_name: str, project_dir: str, configuration: str) -> None:
    models_proj_path = str(_solution_root(project_dir) / "Agent.Models" / "Agent.Models.csproj")
    command = ["dotnet", "build", models_proj_path, "-c", configuration]
    _run_command(command, "Agent.Models build")


def wait_for_file(file_path: str, timeout_seconds: int = 60) -> bool:
    start_time = time.time()

    while not os.path.exists(file_path):
        if time.time() - start_time > timeout_seconds:
            print(f"Timeout waiting for {file_path} to exist.", file=sys.stderr)
            return False
        time.sleep(1)

    print(f"{file_path} found.")
    return True


def skip_plugin(plugin_name: str, config: str, project_dir: str, rid: str | None) -> None:
    out_path = get_obfuscated_build_path(plugin_name, config, project_dir, rid)
    plugin_path = os.path.join(
        get_interim_build_path(plugin_name, config, project_dir, rid),
        f"{plugin_name}.dll",
    )
    os.makedirs(out_path, exist_ok=True)
    shutil.copy(plugin_path, out_path)


def main() -> None:
    if len(sys.argv) < 3:
        print("Usage: python build_utils.py <pluginName> <configuration> [rid]", file=sys.stderr)
        sys.exit(1)

    plugin_name = sys.argv[1].replace("'", "")
    project_dir = os.getcwd()
    configuration = sys.argv[2]
    rid = sys.argv[3] if len(sys.argv) >= 4 and sys.argv[3] else None

    if plugin_name == "Agent.Managers.Python":
        skip_plugin(plugin_name, configuration, project_dir, rid)
        return

    try:
        create_obfuscar_xml(plugin_name, configuration, project_dir, rid)
    except FileNotFoundError as exc:
        print(f"Error: {exc}", file=sys.stderr)
        sys.exit(1)

    run_obfuscator(get_obfuscar_exe_path(), project_dir)


if __name__ == "__main__":
    main()
