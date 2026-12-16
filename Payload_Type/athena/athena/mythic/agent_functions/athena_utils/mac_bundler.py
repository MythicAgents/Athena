import os
import shutil
from plistlib import dump


def create_app_bundle(app_name: str, executable_path: str, output_dir: str = ".") -> str:
    """Package a macOS executable into a minimal .app bundle."""
    bundle_path = os.path.join(output_dir, f"{app_name}.app")
    contents_path = os.path.join(bundle_path, "Contents")
    macos_path = os.path.join(contents_path, "MacOS")

    os.makedirs(macos_path, exist_ok=True)
    shutil.copy(executable_path, os.path.join(macos_path, app_name))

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
