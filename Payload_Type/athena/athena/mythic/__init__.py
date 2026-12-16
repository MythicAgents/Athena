from importlib import import_module, invalidate_caches
from pathlib import Path
import sys


def _load_agent_functions() -> None:
    current_dir = Path(__file__).resolve().parent
    if str(current_dir) not in sys.path:
        sys.path.append(str(current_dir))

    agent_functions_dir = current_dir / "agent_functions"
    if not agent_functions_dir.is_dir():
        return

    invalidate_caches()
    for module_path in sorted(agent_functions_dir.glob("*.py")):
        if module_path.name == "__init__.py":
            continue
        module = import_module(f"{__name__}.agent_functions.{module_path.stem}")
        for attr in dir(module):
            if "__" not in attr:
                globals()[attr] = getattr(module, attr)


_load_agent_functions()
