import argparse
import importlib.util
import sys
from pathlib import Path


def _load_create_app_bundle():
    try:
        from athena.mythic.agent_functions.athena_utils.mac_bundler import create_app_bundle
        return create_app_bundle
    except ImportError:
        pass

    package_root = Path(__file__).resolve().parents[2]
    if str(package_root) not in sys.path:
        sys.path.insert(0, str(package_root))

    try:
        from athena.mythic.agent_functions.athena_utils.mac_bundler import create_app_bundle
        return create_app_bundle
    except ImportError:
        # Standalone CLI fallback when mythic_container is not installed.
        bundler_path = (
            Path(__file__).resolve().parents[1]
            / "mythic"
            / "agent_functions"
            / "athena_utils"
            / "mac_bundler.py"
        )
        spec = importlib.util.spec_from_file_location("mac_bundler", bundler_path)
        if spec is None or spec.loader is None:
            raise ImportError(f"Could not load mac_bundler from {bundler_path}")
        module = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(module)
        return module.create_app_bundle


create_app_bundle = _load_create_app_bundle()


def main() -> None:
    parser = argparse.ArgumentParser(
        description="Create a macOS application bundle for a .NET Core executable."
    )
    parser.add_argument("app_name", help="Name of the application")
    parser.add_argument("executable_path", help="Path to the .NET Core executable")
    parser.add_argument(
        "--output_dir",
        help="Output directory for the application bundle",
        default=".",
    )

    args = parser.parse_args()
    app_bundle_path = create_app_bundle(args.app_name, args.executable_path, args.output_dir)
    print(f"Application bundle created at: {app_bundle_path}")


if __name__ == "__main__":
    main()
