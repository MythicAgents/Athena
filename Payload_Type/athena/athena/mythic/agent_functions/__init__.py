from importlib import import_module, invalidate_caches
from pathlib import Path

SUBPACKAGES = (
    "athena_utils",
    "misc_bofs",
    "outflank_bofs",
    "trusted_sec_bofs",
    "trusted_sec_remote_bofs",
    "nidhogg_commands",
)


def _load_subpackages() -> None:
    current_dir = Path(__file__).resolve().parent
    invalidate_caches()

    for subpackage in SUBPACKAGES:
        subpackage_dir = current_dir / subpackage
        if not subpackage_dir.is_dir():
            continue
        for module_path in sorted(subpackage_dir.glob("*.py")):
            if module_path.name == "__init__.py":
                continue
            module = import_module(f"{__name__}.{subpackage}.{module_path.stem}")
            for attr in dir(module):
                if "__" not in attr:
                    globals()[attr] = getattr(module, attr)


_load_subpackages()
