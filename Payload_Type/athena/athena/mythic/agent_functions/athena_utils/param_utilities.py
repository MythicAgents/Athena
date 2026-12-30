import base64
import binascii
import json
from typing import Any

from mythic_container.MythicCommandBase import TaskArguments


def load_json_arguments(
    task_args: TaskArguments,
    *,
    require_args: bool = False,
    usage: str = "",
) -> bool:
    """Parse a JSON object from ``task_args.command_line`` into ``task_args``.

    Raises ``ValueError`` on missing required arguments, non-JSON input,
    malformed JSON, or non-object JSON instead of silently swallowing errors.
    Returns ``True`` when JSON was loaded, ``False`` when input was empty and optional.
    """
    raw = (task_args.command_line or "").strip()
    if not raw:
        if require_args:
            hint = f"\nUsage: {usage}" if usage else ""
            raise ValueError(f"Missing required arguments.{hint}")
        return False

    if not raw.startswith("{"):
        hint = f"\nUsage: {usage}" if usage else ""
        raise ValueError(f"Expected JSON object arguments.{hint}")

    try:
        parsed = json.loads(raw)
    except json.JSONDecodeError as exc:
        raise ValueError(f"Invalid JSON arguments: {exc.msg}") from exc

    if not isinstance(parsed, dict):
        raise ValueError("JSON arguments must be a JSON object.")

    task_args.load_args_from_dictionary(parsed)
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


def extract_tcp_connection_info(info: dict[str, Any] | None) -> tuple[str, int]:
    """Return ``(hostname, port)`` from a Mythic ``ConnectionInfo`` dict for TCP P2P."""
    if not isinstance(info, dict):
        raise ValueError("Invalid ConnectionInfo payload.")
    hostname = str(info.get("host") or "").strip()
    c2_profile = info.get("c2_profile") or {}
    c2_params = c2_profile.get("parameters") if isinstance(c2_profile, dict) else {}
    raw_port = c2_params.get("port") if isinstance(c2_params, dict) else None
    if raw_port is None or isinstance(raw_port, bool):
        raise ValueError("ConnectionInfo is missing TCP 'port' parameter.")
    try:
        port = int(str(raw_port).strip())
    except (TypeError, ValueError) as exc:
        raise ValueError(f"Invalid TCP port in ConnectionInfo: {raw_port!r}") from exc
    return hostname, validate_port(port, "port")


def extract_tcp_link_info(info: dict[str, Any] | None) -> tuple[str, str, int]:
    """Return ``(link_id, hostname, port)`` from a Mythic ``LinkInfo`` dict for TCP P2P."""
    if not isinstance(info, dict):
        raise ValueError("Invalid LinkInfo payload.")
    link_id = str(info.get("callback_uuid") or info.get("agent_uuid") or "").strip()
    hostname = str(info.get("host") or "").strip()
    c2_profile = info.get("c2_profile") or {}
    c2_params = c2_profile.get("parameters") if isinstance(c2_profile, dict) else {}
    raw_port = c2_params.get("port") if isinstance(c2_params, dict) else None
    if raw_port is None or str(raw_port).strip() == "":
        return link_id, hostname, 0
    if isinstance(raw_port, bool):
        raise ValueError("Invalid TCP port in LinkInfo.")
    try:
        port = int(str(raw_port).strip())
    except (TypeError, ValueError) as exc:
        raise ValueError(f"Invalid TCP port in LinkInfo: {raw_port!r}") from exc
    return link_id, hostname, validate_port(port, "port")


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
