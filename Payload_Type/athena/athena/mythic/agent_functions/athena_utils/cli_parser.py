import base64
import binascii
import json
from typing import Any

from mythic_container.MythicCommandBase import CommandParameter, ParameterType, TaskArguments

_TRUE_VALUES = frozenset({"true", "1", "yes", "y", "on"})
_FALSE_VALUES = frozenset({"false", "0", "no", "n", "off"})


def _strip_matching_quotes(token: str) -> str:
    if len(token) >= 2 and token[0] == token[-1] and token[0] in ("'", '"'):
        return token[1:-1]
    return token


def _tokenize_cli(command_line: str) -> list[tuple[str, bool]]:
    """Split CLI text into ``(token, was_quoted)`` tuples.

    Preserves Windows backslashes verbatim and supports quoted segments
    anywhere in a token (including inline ``-flag="value with spaces"``).
    """
    tokens: list[tuple[str, bool]] = []
    buf: list[str] = []
    in_token = False
    was_quoted = False
    quote_char: str | None = None

    for ch in command_line:
        if quote_char is not None:
            if ch == quote_char:
                quote_char = None
            else:
                buf.append(ch)
            continue

        if ch in ("'", '"'):
            if not in_token:
                in_token = True
                was_quoted = True
            quote_char = ch
            continue

        if ch.isspace():
            if in_token:
                tokens.append(("".join(buf), was_quoted))
                buf.clear()
                in_token = False
                was_quoted = False
            continue

        in_token = True
        buf.append(ch)

    if quote_char is not None:
        raise ValueError("Unclosed quote in command line.")

    if in_token:
        tokens.append(("".join(buf), was_quoted))

    return tokens


def _coerce_value(raw: str, param: CommandParameter) -> Any:
    param_type = param.type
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
    if param_type in (ParameterType.Array, ParameterType.ChooseMultiple):
        items = [part.strip() for part in raw.split(",") if part.strip()]
        return items if items else ([raw] if raw else [])
    if param_type == ParameterType.ChooseOne and param.choices:
        for choice in param.choices:
            if raw == choice:
                return choice
        lowered = raw.lower()
        for choice in param.choices:
            if isinstance(choice, str) and lowered == choice.lower():
                return choice
        allowed = ", ".join(str(c) for c in param.choices)
        raise ValueError(f"Invalid value '{raw}' for '{param.name}'. Allowed choices: {allowed}.")
    return raw


def _build_param_lookup(task_args: TaskArguments) -> dict[str, CommandParameter]:
    lookup: dict[str, CommandParameter] = {}
    for arg in task_args.args:
        lookup[arg.name.lower()] = arg
        if arg.cli_name:
            lookup[arg.cli_name.lower()] = arg
    return lookup


def _looks_like_unknown_flag(token: str) -> bool:
    if not token.startswith("-") or token in ("-", "--"):
        return False
    stripped = token.lstrip("-")
    if not stripped:
        return False
    # Negative numbers (e.g. -1, -5, -.5) are positional values, not flags.
    return stripped[0].isalpha()


def _extract_flag(token: str, lookup: dict[str, CommandParameter]) -> tuple[CommandParameter, str | None] | None:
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
    return match, inline_value


def _set_arg_value(task_args: TaskArguments, param: CommandParameter, raw_value: str) -> None:
    coerced = _coerce_value(raw_value, param)
    if param.type in (ParameterType.Array, ParameterType.ChooseMultiple):
        existing = task_args.get_arg(param.name)
        if isinstance(existing, list) and param.user_supplied:
            coerced = [*existing, *coerced]
    task_args.add_arg(param.name, coerced)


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
        try:
            parsed = json.loads(raw)
        except json.JSONDecodeError as exc:
            raise ValueError(f"Invalid JSON arguments: {exc.msg}") from exc
        if not isinstance(parsed, dict):
            raise ValueError("JSON arguments must be a JSON object.")
        task_args.load_args_from_dictionary(parsed)
        return True

    tokens = _tokenize_cli(raw)
    lookup = _build_param_lookup(task_args)
    positional_values: list[str] = []
    assigned_by_flag: set[str] = set()
    after_double_dash = False
    idx = 0

    while idx < len(tokens):
        token, was_quoted = tokens[idx]
        if not after_double_dash and not was_quoted and token == "--":
            after_double_dash = True
            idx += 1
            continue

        flag = None if (after_double_dash or was_quoted) else _extract_flag(token, lookup)
        if flag is None:
            if not after_double_dash and not was_quoted and _looks_like_unknown_flag(token):
                raise ValueError(f"Unknown flag: '{token}'.")
            positional_values.append(token)
            idx += 1
            continue

        param, inline_value = flag
        assigned_by_flag.add(param.name.lower())
        if inline_value is not None:
            _set_arg_value(task_args, param, inline_value)
            idx += 1
            continue

        if param.type == ParameterType.Boolean:
            next_is_bool = (
                idx + 1 < len(tokens)
                and not tokens[idx + 1][1]
                and tokens[idx + 1][0].strip().lower() in (_TRUE_VALUES | _FALSE_VALUES)
            )
            if next_is_bool:
                _set_arg_value(task_args, param, tokens[idx + 1][0])
                idx += 2
            else:
                task_args.add_arg(param.name, True)
                idx += 1
            continue

        if idx + 1 >= len(tokens):
            raise ValueError(f"Missing value for flag '-{param.name}'.")
        _set_arg_value(task_args, param, tokens[idx + 1][0])
        idx += 2

    remaining_slots = [name for name in positional_names if name.lower() not in assigned_by_flag]
    if len(positional_values) > len(remaining_slots):
        extra = " ".join(positional_values[len(remaining_slots):])
        raise ValueError(f"Unexpected positional argument(s): '{extra}'.")

    for target_name, value in zip(remaining_slots, positional_values):
        match = lookup.get(target_name.lower())
        if match is None:
            task_args.add_arg(target_name, value)
        else:
            _set_arg_value(task_args, match, value)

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
    if port is None or isinstance(port, bool) or not isinstance(port, int) or port < 1 or port > 65535:
        raise ValueError(f"Invalid {field_name}: expected an integer between 1 and 65535.")
    return port


def validate_base64(value: str, field_name: str = "value") -> str:
    try:
        base64.b64decode(value, validate=True)
    except (binascii.Error, ValueError, TypeError) as exc:
        raise ValueError(f"Invalid base64 data for {field_name}.") from exc
    return value
