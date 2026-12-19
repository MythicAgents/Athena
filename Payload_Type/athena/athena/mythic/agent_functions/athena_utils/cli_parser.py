import base64
import binascii
import shlex
from typing import Any

from mythic_container.MythicCommandBase import ParameterType, TaskArguments

_TRUE_VALUES = frozenset({"true", "1", "yes", "y", "on"})
_FALSE_VALUES = frozenset({"false", "0", "no", "n", "off"})


def _strip_matching_quotes(token: str) -> str:
    if len(token) >= 2 and token[0] == token[-1] and token[0] in ("'", '"'):
        return token[1:-1]
    return token


def _tokenize_cli(command_line: str) -> list[str]:
    # Use posix=False so Windows paths (e.g. HKLM\Software\...) keep backslashes intact.
    raw_tokens = shlex.split(command_line, posix=False)
    return [_strip_matching_quotes(token) for token in raw_tokens]


def _coerce_value(raw: str, param_type: ParameterType) -> Any:
    if param_type == ParameterType.Boolean:
        lowered = raw.strip().lower()
        if lowered in _TRUE_VALUES:
            return True
        if lowered in _FALSE_VALUES:
            return False
        raise ValueError(f"Invalid boolean value: '{raw}'")
    if param_type == ParameterType.Number:
        try:
            return int(raw.strip())
        except ValueError as exc:
            raise ValueError(f"Invalid integer value: '{raw}'") from exc
    return raw


def _build_param_lookup(task_args: TaskArguments) -> dict[str, tuple[str, ParameterType]]:
    lookup: dict[str, tuple[str, ParameterType]] = {}
    for arg in task_args.args:
        lookup[arg.name.lower()] = (arg.name, arg.type)
        if arg.cli_name:
            lookup[arg.cli_name.lower()] = (arg.name, arg.type)
    return lookup


def _extract_flag(token: str, lookup: dict[str, tuple[str, ParameterType]]) -> tuple[str, ParameterType, str | None] | None:
    if not token.startswith("-") or token in ("-", "--"):
        return None
    stripped = token.lstrip("-")
    if "=" in stripped:
        flag_name, inline_value = stripped.split("=", 1)
        inline_value = _strip_matching_quotes(inline_value)
    else:
        flag_name, inline_value = stripped, None
    match = lookup.get(flag_name.lower())
    if match is None:
        return None
    return match[0], match[1], inline_value


def parse_cli_arguments(
    task_args: TaskArguments,
    positional_names: tuple[str, ...] = (),
    *,
    require_args: bool = False,
    usage: str = "",
) -> bool:
    """Parse JSON or CLI flag/positional arguments into ``task_args``.

    Returns True if any input was parsed, False if ``command_line`` was empty.
    """
    raw = (task_args.command_line or "").strip()
    if not raw:
        if require_args:
            hint = f"\nUsage: {usage}" if usage else ""
            raise ValueError(f"Missing required arguments.{hint}")
        return False

    if raw.startswith("{"):
        task_args.load_args_from_json_string(raw)
        return True

    tokens = _tokenize_cli(raw)
    lookup = _build_param_lookup(task_args)
    positional_values: list[str] = []
    idx = 0

    while idx < len(tokens):
        token = tokens[idx]
        flag = _extract_flag(token, lookup)
        if flag is None:
            positional_values.append(token)
            idx += 1
            continue

        param_name, param_type, inline_value = flag
        if inline_value is not None:
            task_args.add_arg(param_name, _coerce_value(inline_value, param_type))
            idx += 1
            continue

        if param_type == ParameterType.Boolean:
            next_is_bool = (
                idx + 1 < len(tokens)
                and tokens[idx + 1].strip().lower() in (_TRUE_VALUES | _FALSE_VALUES)
            )
            if next_is_bool:
                task_args.add_arg(param_name, _coerce_value(tokens[idx + 1], param_type))
                idx += 2
            else:
                task_args.add_arg(param_name, True)
                idx += 1
            continue

        if idx + 1 >= len(tokens):
            raise ValueError(f"Missing value for flag '-{param_name}'.")
        task_args.add_arg(param_name, _coerce_value(tokens[idx + 1], param_type))
        idx += 2

    for pos_idx, value in enumerate(positional_values):
        if pos_idx >= len(positional_names):
            break
        target_name = positional_names[pos_idx]
        match = lookup.get(target_name.lower())
        if match is None:
            task_args.add_arg(target_name, value)
        else:
            task_args.add_arg(match[0], _coerce_value(value, match[1]))

    return True


def extract_credential_fields(cred: dict[str, Any] | None) -> tuple[str, str, str]:
    """Return ``(username, password, domain)`` from a Mythic ``Credential_JSON`` dict."""
    if not isinstance(cred, dict):
        raise ValueError("Invalid credential payload from Mythic credential store.")
    username = str(cred.get("account") or "").strip()
    password = str(cred.get("credential") or "")
    domain = str(cred.get("realm") or "").strip()
    return username, password, domain


def extract_connection_info(info: dict[str, Any] | None) -> tuple[str, str]:
    """Return ``(hostname, pipename)`` from a Mythic ``ConnectionInfo`` dict."""
    if not isinstance(info, dict):
        raise ValueError("Invalid ConnectionInfo payload.")
    hostname = str(info.get("host") or "").strip()
    c2_profile = info.get("c2_profile") or {}
    c2_params = c2_profile.get("parameters") if isinstance(c2_profile, dict) else {}
    pipename = ""
    if isinstance(c2_params, dict):
        pipename = str(c2_params.get("pipename") or c2_params.get("pipe_name") or "").strip()
    return hostname, pipename


def extract_link_info(info: dict[str, Any] | None) -> tuple[str, str, str]:
    """Return ``(link_id, hostname, pipename)`` from a Mythic ``LinkInfo`` dict."""
    if not isinstance(info, dict):
        raise ValueError("Invalid LinkInfo payload.")
    link_id = str(info.get("callback_uuid") or info.get("agent_uuid") or "").strip()
    hostname, pipename = extract_connection_info(info)
    return link_id, hostname, pipename


def validate_port(port: int | None, field_name: str = "port") -> int:
    if port is None or not isinstance(port, int) or port < 1 or port > 65535:
        raise ValueError(f"Invalid {field_name}: expected an integer between 1 and 65535.")
    return port


def validate_base64(value: str, field_name: str = "value") -> str:
    try:
        base64.b64decode(value, validate=True)
    except (binascii.Error, ValueError, TypeError) as exc:
        raise ValueError(f"Invalid base64 data for {field_name}.") from exc
    return value
