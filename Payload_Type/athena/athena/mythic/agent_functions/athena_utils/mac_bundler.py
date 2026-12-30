import os
import re
import shutil
from pathlib import Path
from plistlib import dump

_APP_NAME_PATTERN = re.compile(r"^[A-Za-z0-9_.-]+$")


def create_app_bundle(app_name: str, executable_path: str, output_dir: str = ".") -> str:
    """Package a macOS executable into a minimal .app bundle."""
    if not isinstance(app_name, str) or app_name in {".", ".."} or not _APP_NAME_PATTERN.fullmatch(app_name):
        raise ValueError(f"Invalid app_name: {app_name!r}")

    base_dir = Path(output_dir).resolve()
    bundle_path = os.path.join(output_dir, f"{app_name}.app")
    if not Path(bundle_path).resolve().is_relative_to(base_dir):
        raise ValueError(f"Bundle path escapes output_dir: {app_name!r}")

    contents_path = os.path.join(bundle_path, "Contents")
    macos_path = os.path.join(contents_path, "MacOS")
    executable_dest = os.path.join(macos_path, app_name)
    if not Path(executable_dest).resolve().is_relative_to(Path(macos_path).resolve()):
        raise ValueError(f"Executable path escapes Contents/MacOS: {app_name!r}")

    os.makedirs(macos_path, exist_ok=True)
    shutil.copy(executable_path, executable_dest)

    info_plist_content = {
        "CFBundleExecutable": app_name,
        "CFBundleInfoDictionaryVersion": "6.0",
        "CFBundlePackageType": "APPL",
        "CFBundleSignature": "????",
        "CFBundleVersion": "1.0",
    }

    info_plist_path = os.path.join(contents_path, "Info.plist")
    with open(info_plist_path, "wb") as plist_file:
        dump(info_plist_content, plist_file)

    return bundle_path
