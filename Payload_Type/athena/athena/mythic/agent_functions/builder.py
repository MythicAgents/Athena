import asyncio
from collections.abc import Callable
from dataclasses import dataclass, replace
import json
import os
import pathlib
import re
import secrets
import shlex
import shutil
import string
import subprocess
import sys
import tempfile
import tomllib
import traceback
import xml.etree.ElementTree as ET
import zipfile

import pefile
from mythic_container.MythicRPC import (
    MythicRPCFileGetContentMessage,
    MythicRPCPayloadUpdateBuildStepMessage,
    SendMythicRPCFileGetContent,
    SendMythicRPCPayloadUpdatebuildStep,
)
from mythic_container.PayloadBuilder import (
    BuildParameter,
    BuildParameterType,
    BuildResponse,
    BuildStatus,
    BuildStep,
    PayloadType,
    SupportedOS,
)
try:
    from mythic_container.PayloadBuilder import (
        PayloadBuildMetadata,
        PayloadBuildMetadataArchitecture,
    )
except ImportError:
    class PayloadBuildMetadataArchitecture:
        X86 = "x86"
        X64 = "x64"
        Arm = "arm"
        Arm64 = "arm64"

    class PayloadBuildMetadata:
        def __init__(self, architecture: str, format: str):
            self.architecture = architecture
            self.format = format

        def to_json(self) -> dict[str, str]:
            return {"architecture": self.architecture, "format": self.format}
from mythic_container.logging import logger

from .athena_utils import mac_bundler, plugin_utilities

ASSEMBLY_NAME_PATTERN = re.compile(r"^[A-Za-z0-9_.-]+$")
RANDOM_ASSEMBLY_NAME_LENGTH = 8
RANDOM_ASSEMBLY_ALPHABET = string.ascii_uppercase + string.digits
IMAGE_SUBSYSTEM_WINDOWS_GUI = 2
DOTNET_TIMEOUT_SECONDS = 600
STEP_ERROR_SNIPPET_LINES = 25

COPY_IGNORE_PATTERNS = ("bin", "obj", "Tests", "Tools", "__pycache__", ".vs", ".git")

# Assemblies always compiled into the payload. Everything here is obfuscated; references between them only
# resolve when all of them are renamed together.
OBFUSCATED_CORE_ASSEMBLIES = (
    "Agent.Models",
    "Agent.Managers.Reflection",
)
PYTHON_MANAGER_ASSEMBLY = "Agent.Managers.Python"
PYTHON_COMMANDS = frozenset({"python-exec", "python-load"})
OS_MANAGER_ASSEMBLIES = {"windows": "Agent.Managers.Windows"}
DEFAULT_OS_MANAGER_ASSEMBLY = "Agent.Managers.Linux"
BUILD_INFO_FILE = os.path.join("Agent.Models", "AgentBuildInfo.cs")
BAKED_MODULES_FILE = os.path.join("AthenaCore", "Config", "BakedModules.cs")

SUPPORTED_RIDS: dict[str, dict[str, str]] = {
    "windows": {
        "x64": "win-x64",
        "x86": "win-x86",
        "arm64": "win-arm64",
    },
    "linux": {
        "x64": "linux-x64",
        "arm": "linux-arm",
        "arm64": "linux-arm64",
        "musl-x64": "linux-musl-x64",
    },
    "macos": {
        "x64": "osx-x64",
        "arm64": "osx-arm64",
    },
}

BUILD_METADATA_ARCH: dict[str, str] = {
    "x86": PayloadBuildMetadataArchitecture.X86,
    "x64": PayloadBuildMetadataArchitecture.X64,
    "musl-x64": PayloadBuildMetadataArchitecture.X64,
    "arm": PayloadBuildMetadataArchitecture.Arm,
    "arm64": PayloadBuildMetadataArchitecture.Arm64,
}
BUILD_METADATA_FORMAT = "zip"

COMMAND_EXPANSIONS: dict[str, Callable[[], list[str]]] = {
    "ds": plugin_utilities.get_ds_commands,
    "smb": plugin_utilities.get_smb_commands,
    "tcp": plugin_utilities.get_tcp_commands,
    "reg": plugin_utilities.get_reg_commands,
    "token": plugin_utilities.get_token_commands,
    "http-server": plugin_utilities.get_http_server_commands,
    "rportfwd": plugin_utilities.get_rportfwd_commands,
    "portfwd": plugin_utilities.get_portfwd_commands,
    "socks": plugin_utilities.get_socks_commands,
    "keylogger": plugin_utilities.get_keylogger_commands,
    "coff": plugin_utilities.get_coff_commands,
    "inject-shellcode": plugin_utilities.get_inject_shellcode_commands,
}


def _escape_csharp_string(value: str) -> str:
    return (
        value.replace("\\", "\\\\")
        .replace('"', '\\"')
        .replace("\r", "\\r")
        .replace("\n", "\\n")
        .replace("\0", "\\0")
    )


def _csharp_str(value: str) -> str:
    return f'"{_escape_csharp_string(value)}"'


def _str_param(params: dict, key: str, default: str = "") -> str:
    val = params.get(key)
    if val is None:
        return default
    text = str(val)
    return text if text != "" else default


def _parse_int_param(
    params: dict,
    key: str,
    default: int,
    *,
    min_value: int | None = None,
    max_value: int | None = None,
) -> int:
    raw = params.get(key)
    if raw is None or (isinstance(raw, str) and not raw.strip()):
        return default
    try:
        value = int(str(raw).strip())
    except (TypeError, ValueError) as exc:
        raise ValueError(f"Invalid integer value for C2 parameter '{key}': {raw!r}") from exc
    if min_value is not None and value < min_value:
        raise ValueError(f"C2 parameter '{key}' must be >= {min_value}, got {value}.")
    if max_value is not None and value > max_value:
        raise ValueError(f"C2 parameter '{key}' must be <= {max_value}, got {value}.")
    return value


def _render_csharp_config(
    namespace: str,
    class_name: str,
    fields: list[tuple[str, str, str, str]],
) -> str:
    """Render an internal sealed C# profile config class.

    Each field is (csharp_type, property_name, prop_default_expr, value_expr).
    """
    prop_lines = [
        f"        public {csharp_type} {prop_name} {{ get; init; }} = {prop_default};"
        for csharp_type, prop_name, prop_default, _ in fields
    ]
    value_lines = [
        f"            {prop_name} = {value_expr},"
        for _, prop_name, _, value_expr in fields
    ]
    return "\n".join(
        [
            f"namespace {namespace}",
            "{",
            f"    internal sealed class {class_name}",
            "    {",
            *prop_lines,
            "",
            f"        public static {class_name} Default {{ get; }} = new()",
            "        {",
            *value_lines,
            "        };",
            "    }",
            "}",
            "",
        ]
    )


def _split_http_headers(headers: object) -> tuple[str, str, list[tuple[str, str]]]:
    host_header = ""
    user_agent = ""
    custom_headers: list[tuple[str, str]] = []
    if not isinstance(headers, dict):
        return host_header, user_agent, custom_headers

    for header_name, header_val in headers.items():
        val_str = "" if header_val is None else str(header_val)
        header_lower = str(header_name).lower()
        if header_lower == "host":
            host_header = val_str
        elif header_lower == "user-agent":
            user_agent = val_str
        else:
            custom_headers.append((str(header_name), val_str))
    return host_header, user_agent, custom_headers


def _format_kvp_array(entries: list[tuple[str, str]]) -> str:
    if not entries:
        return "[]"
    items = ", ".join(
        f"new KeyValuePair<string, string>({_csharp_str(k)}, {_csharp_str(v)})"
        for k, v in entries
    )
    return f"[{items}]"


def _render_http_profile_config(params: dict) -> str:
    host_header, user_agent, custom_headers = _split_http_headers(params.get("headers"))
    port = _parse_int_param(params, "callback_port", 80, min_value=1, max_value=65535)
    return _render_csharp_config(
        "Agent.Profiles",
        "HttpProfileConfig",
        [
            ("string", "CallbackHost", "string.Empty", _csharp_str(_str_param(params, "callback_host"))),
            ("int", "CallbackPort", "80", str(port)),
            ("string", "GetUri", "string.Empty", _csharp_str(_str_param(params, "get_uri"))),
            ("string", "QueryPath", "string.Empty", _csharp_str(_str_param(params, "query_path_name"))),
            ("string", "PostUri", "string.Empty", _csharp_str(_str_param(params, "post_uri"))),
            ("string", "UserAgent", "string.Empty", _csharp_str(user_agent)),
            ("string", "HostHeader", "string.Empty", _csharp_str(host_header)),
            ("string", "ProxyHost", "string.Empty", _csharp_str(_str_param(params, "proxy_host"))),
            ("string", "ProxyPort", "string.Empty", _csharp_str(_str_param(params, "proxy_port"))),
            ("string", "ProxyUser", "string.Empty", _csharp_str(_str_param(params, "proxy_user"))),
            ("string", "ProxyPass", "string.Empty", _csharp_str(_str_param(params, "proxy_pass"))),
            ("KeyValuePair<string, string>[]", "CustomHeaders", "[]", _format_kvp_array(custom_headers)),
        ],
    )


def _render_websocket_profile_config(params: dict) -> str:
    port = _parse_int_param(params, "callback_port", 8081, min_value=1, max_value=65535)
    return _render_csharp_config(
        "Agent.Profiles.Websocket",
        "WebsocketProfileConfig",
        [
            ("string", "CallbackHost", "string.Empty", _csharp_str(_str_param(params, "callback_host"))),
            ("int", "CallbackPort", "8081", str(port)),
            ("string", "Endpoint", "string.Empty", _csharp_str(_str_param(params, "ENDPOINT_REPLACE"))),
            ("string", "UserAgent", "string.Empty", _csharp_str(_str_param(params, "USER_AGENT"))),
            ("string", "HostHeader", "string.Empty", _csharp_str(_str_param(params, "domain_front"))),
        ],
    )


def _render_smb_profile_config(params: dict) -> str:
    return _render_csharp_config(
        "Agent.Profiles",
        "SmbProfileConfig",
        [
            ("string", "PipeName", "string.Empty", _csharp_str(_str_param(params, "pipename"))),
        ],
    )


def _render_discord_profile_config(params: dict) -> str:
    channel_id = _parse_int_param(params, "bot_channel", 0, min_value=0, max_value=(1 << 64) - 1)
    return _render_csharp_config(
        "Agent.Profiles",
        "DiscordProfileConfig",
        [
            ("string", "Token", "string.Empty", _csharp_str(_str_param(params, "discord_token"))),
            ("ulong", "ChannelId", "0UL", f"{channel_id}UL"),
        ],
    )


def _render_github_profile_config(params: dict) -> str:
    server_issue = _parse_int_param(params, "server_issue_number", 1, min_value=0, max_value=(1 << 31) - 1)
    client_issue = _parse_int_param(params, "client_issue_number", 2, min_value=0, max_value=(1 << 31) - 1)
    return _render_csharp_config(
        "Agent.Profiles",
        "GitHubProfileConfig",
        [
            ("string", "Token", "string.Empty", _csharp_str(_str_param(params, "personal_access_token"))),
            ("string", "Owner", "string.Empty", _csharp_str(_str_param(params, "github_username"))),
            ("string", "Repo", "string.Empty", _csharp_str(_str_param(params, "github_repo"))),
            ("int", "ServerIssue", "1", str(server_issue)),
            ("int", "ClientIssue", "2", str(client_issue)),
        ],
    )


def _render_zoom_profile_config(params: dict) -> str:
    user_id = _str_param(params, "user_id").strip()
    if not user_id or user_id.lower() == "me":
        raise ValueError(
            "Zoom C2 profile requires an explicit 'user_id' (Zoom user ID or email address); "
            "'me' is not supported with Server-to-Server OAuth."
        )

    account_id = _str_param(params, "zoom_account_id") or _str_param(params, "account_id")
    return _render_csharp_config(
        "Agent.Profiles",
        "ZoomProfileConfig",
        [
            ("string", "AccountId", "string.Empty", _csharp_str(account_id)),
            ("string", "ClientId", "string.Empty", _csharp_str(_str_param(params, "client_id"))),
            ("string", "ClientSecret", "string.Empty", _csharp_str(_str_param(params, "client_secret"))),
            ("string", "UserId", "string.Empty", _csharp_str(user_id)),
            ("string", "ChannelId", "string.Empty", _csharp_str(_str_param(params, "channel_id"))),
            ("string", "ApiBase", "string.Empty", _csharp_str(_str_param(params, "api_base", "https://api.zoom.us/v2"))),
            ("string", "OAuthBase", "string.Empty", _csharp_str(_str_param(params, "oauth_base", "https://zoom.us/oauth"))),
        ],
    )


def _parse_bool_param(params: dict, key: str, default: bool = False) -> bool:
    raw = params.get(key)
    if raw is None:
        return default
    if isinstance(raw, bool):
        return raw
    text = str(raw).strip().lower()
    if text in {"true", "t", "1", "yes"}:
        return True
    if text in {"false", "f", "0", "no", ""}:
        return False
    raise ValueError(f"Invalid boolean value for C2 parameter '{key}': {raw!r}")


def _parse_str_list_param(params: dict, key: str) -> list[str]:
    raw = params.get(key)
    if raw is None:
        return []
    if isinstance(raw, (list, tuple)):
        return [str(item).strip() for item in raw if str(item).strip()]
    text = str(raw).strip()
    if not text:
        return []
    if text.startswith("["):
        parsed = json.loads(text)
        if not isinstance(parsed, list):
            raise ValueError(f"C2 parameter '{key}' must be a JSON array.")
        return [str(item).strip() for item in parsed if str(item).strip()]
    return [part.strip() for part in text.split(",") if part.strip()]


def _format_str_array(entries: list[str]) -> str:
    if not entries:
        return "[]"
    return "[" + ", ".join(_csharp_str(item) for item in entries) + "]"


def _dict_to_kvp_pairs(mapping: object) -> list[tuple[str, str]]:
    if not isinstance(mapping, dict):
        return []
    return [(str(k), "" if v is None else str(v)) for k, v in mapping.items()]


_HTTPX_VALID_LOCATIONS = frozenset({"cookie", "query", "header", "body", ""})
_HTTPX_VALID_ACTIONS = frozenset({"base64", "base64url", "netbios", "netbiosu", "xor", "prepend", "append"})
_VALID_DOMAIN_ROTATIONS = frozenset({"fail-over", "round-robin", "random"})
_DNS_VALID_RECORD_TYPES = frozenset({"A", "AAAA", "TXT"})


def _parse_raw_config_text(raw_text: str) -> dict:
    try:
        parsed = json.loads(raw_text)
    except json.JSONDecodeError as json_err:
        try:
            parsed = tomllib.loads(raw_text)
        except Exception as toml_err:
            raise ValueError(
                f"Failed to parse httpx raw_c2_config as JSON or TOML: {json_err}; {toml_err}"
            ) from toml_err
    if not isinstance(parsed, dict):
        raise ValueError("httpx raw_c2_config must decode to an object/table.")
    return parsed


async def _resolve_httpx_raw_config(params: dict) -> dict:
    raw = params.get("raw_c2_config")
    if isinstance(raw, dict):
        return raw
    if raw is None or not str(raw).strip():
        raise ValueError("httpx C2 profile requires 'raw_c2_config'.")
    text = str(raw).strip()
    if text.startswith(("{", "[")) or "\n" in text or "=" in text:
        return _parse_raw_config_text(text)

    file_resp = await SendMythicRPCFileGetContent(MythicRPCFileGetContentMessage(text))
    if not file_resp.Success:
        raise ValueError(f"Failed to fetch httpx raw_c2_config file '{text}': {file_resp.Error}")
    if not file_resp.Content:
        raise ValueError(f"httpx raw_c2_config file '{text}' is empty.")
    return _parse_raw_config_text(file_resp.Content.decode("utf-8-sig"))


def _validate_httpx_transforms(label: str, transforms: object) -> list[tuple[str, str]]:
    if transforms is None:
        return []
    if not isinstance(transforms, list):
        raise ValueError(f"httpx {label} transforms must be an array.")
    validated: list[tuple[str, str]] = []
    for entry in transforms:
        if not isinstance(entry, dict):
            raise ValueError(f"httpx {label} transform entry must be an object.")
        action = str(entry.get("action") or "").strip().lower()
        value = "" if entry.get("value") is None else str(entry.get("value"))
        if action not in _HTTPX_VALID_ACTIONS:
            raise ValueError(f"Invalid httpx {label} transform action: {action!r}")
        if action == "xor" and not value:
            raise ValueError(f"httpx {label} xor transform requires a non-empty 'value'.")
        validated.append((action, value))
    return validated


def _is_httpx_variation_configured(variation: dict) -> bool:
    if not variation:
        return False
    client = variation.get("client") if isinstance(variation.get("client"), dict) else {}
    server = variation.get("server") if isinstance(variation.get("server"), dict) else {}
    message = client.get("message") if isinstance(client.get("message"), dict) else {}
    return bool(
        variation.get("verb")
        or variation.get("uris")
        or client.get("headers")
        or client.get("parameters")
        or client.get("transforms")
        or message.get("location")
        or server.get("headers")
        or server.get("transforms")
    )


def _validate_httpx_variation(method: str, variation: object) -> dict | None:
    if variation is None:
        return None
    if not isinstance(variation, dict):
        raise ValueError(f"httpx {method} variation must be an object.")
    if not _is_httpx_variation_configured(variation):
        return None

    raw_uris = variation.get("uris")
    if not isinstance(raw_uris, list) or not all(isinstance(u, str) for u in raw_uris):
        raise ValueError(f"httpx {method} variation requires 'uris' to be a list of strings.")

    uris = [u.strip() for u in raw_uris if u.strip()]
    if not uris:
        raise ValueError(f"httpx {method} variation requires non-empty 'uris'.")

    client = variation.get("client") if isinstance(variation.get("client"), dict) else {}
    server = variation.get("server") if isinstance(variation.get("server"), dict) else {}
    message = client.get("message") if isinstance(client.get("message"), dict) else {}
    location = str(message.get("location") or "").strip().lower()
    message_name = str(message.get("name") or "").strip()

    if location not in _HTTPX_VALID_LOCATIONS:
        raise ValueError(f"Invalid httpx {method} message location: {location!r}")
    if location in {"cookie", "query", "header"} and not message_name:
        raise ValueError(f"httpx {method} message name is required for location '{location}'.")

    domain_headers: list[tuple[str, list[tuple[str, str]]]] = []
    raw_domain_headers = client.get("domain_specific_headers")
    if isinstance(raw_domain_headers, dict):
        for domain, hdrs in raw_domain_headers.items():
            domain_headers.append((str(domain), _dict_to_kvp_pairs(hdrs)))

    verb = str(variation.get("verb") or method).strip().upper()
    return {
        "verb": verb,
        "uris": uris,
        "client_headers": _dict_to_kvp_pairs(client.get("headers")),
        "client_parameters": _dict_to_kvp_pairs(client.get("parameters")),
        "domain_headers": domain_headers,
        "message_location": location,
        "message_name": message_name,
        "client_transforms": _validate_httpx_transforms(f"{method} client", client.get("transforms")),
        "server_headers": _dict_to_kvp_pairs(server.get("headers")),
        "server_transforms": _validate_httpx_transforms(f"{method} server", server.get("transforms")),
    }


def _format_transform_array(steps: list[tuple[str, str]]) -> str:
    if not steps:
        return "[]"
    items = ", ".join(
        f"new HttpxTransformStep({_csharp_str(action)}, {_csharp_str(value)})"
        for action, value in steps
    )
    return f"[{items}]"


def _format_domain_headers_array(entries: list[tuple[str, list[tuple[str, str]]]]) -> str:
    if not entries:
        return "[]"
    items = ", ".join(
        f"new HttpxDomainHeaders {{ Domain = {_csharp_str(domain)}, Headers = {_format_kvp_array(hdrs)} }}"
        for domain, hdrs in entries
    )
    return f"[{items}]"


def _render_httpx_variation_expr(variation: dict | None, default_verb: str) -> str:
    if variation is None:
        return f"new HttpxVariationConfig {{ Verb = {_csharp_str(default_verb)} }}"
    return (
        "new HttpxVariationConfig { "
        f"Verb = {_csharp_str(variation['verb'])}, "
        f"Uris = {_format_str_array(variation['uris'])}, "
        f"ClientHeaders = {_format_kvp_array(variation['client_headers'])}, "
        f"ClientParameters = {_format_kvp_array(variation['client_parameters'])}, "
        f"DomainSpecificHeaders = {_format_domain_headers_array(variation['domain_headers'])}, "
        f"MessageLocation = {_csharp_str(variation['message_location'])}, "
        f"MessageName = {_csharp_str(variation['message_name'])}, "
        f"ClientTransforms = {_format_transform_array(variation['client_transforms'])}, "
        f"ServerHeaders = {_format_kvp_array(variation['server_headers'])}, "
        f"ServerTransforms = {_format_transform_array(variation['server_transforms'])} }}"
    )


def _render_httpx_profile_config(params: dict) -> str:
    domains = _parse_str_list_param(params, "callback_domains")
    if not domains:
        raise ValueError("httpx C2 profile requires at least one entry in 'callback_domains'.")

    rotation = _str_param(params, "domain_rotation", "fail-over").strip().lower()
    if rotation not in _VALID_DOMAIN_ROTATIONS:
        raise ValueError(f"Invalid httpx domain_rotation: {rotation!r}")

    failover_threshold = _parse_int_param(params, "failover_threshold", 5, min_value=1)
    raw_config = params.get("raw_c2_config")
    if isinstance(raw_config, str) and raw_config.strip():
        raw_config = _parse_raw_config_text(raw_config.strip())
    if not isinstance(raw_config, dict):
        raise ValueError("httpx C2 profile requires a parsed 'raw_c2_config' dictionary.")
    if not str(raw_config.get("name") or "").strip():
        raise ValueError("httpx raw_c2_config requires a non-empty 'name'.")

    get_var = _validate_httpx_variation("GET", raw_config.get("get"))
    post_var = _validate_httpx_variation("POST", raw_config.get("post"))
    if get_var is None and post_var is None:
        raise ValueError("httpx raw_c2_config must configure at least GET or POST.")

    return _render_csharp_config(
        "Agent.Profiles",
        "HttpxProfileConfig",
        [
            ("string[]", "CallbackDomains", "[]", _format_str_array(domains)),
            ("string", "DomainRotation", '"fail-over"', _csharp_str(rotation)),
            ("int", "FailoverThreshold", "5", str(failover_threshold)),
            ("string", "ProxyHost", "string.Empty", _csharp_str(_str_param(params, "proxy_host"))),
            ("string", "ProxyPort", "string.Empty", _csharp_str(_str_param(params, "proxy_port"))),
            ("string", "ProxyUser", "string.Empty", _csharp_str(_str_param(params, "proxy_user"))),
            ("string", "ProxyPass", "string.Empty", _csharp_str(_str_param(params, "proxy_pass"))),
            ("HttpxVariationConfig", "GetVariation", "new()", _render_httpx_variation_expr(get_var, "GET")),
            ("HttpxVariationConfig", "PostVariation", "new()", _render_httpx_variation_expr(post_var, "POST")),
        ],
    )


def _varint_size(value: int) -> int:
    size = 1
    while value >= 0x80:
        size += 1
        value >>= 7
    return size


def _dns_domain_fits_one_byte(domain: str, max_query_length: int, max_subdomain_length: int) -> bool:
    # Worst-case DnsPacket header: field1(2) + 4x uint32 max(4*6=24) = 26 bytes, plus tag(1) + len(1) + data(1) = 29 bytes.
    proto_len = 26 + 1 + _varint_size(1) + 1
    b32_len = ((proto_len * 8) + 4) // 5
    label_dots = (b32_len - 1) // max_subdomain_length
    fqdn_len = b32_len + label_dots + 1 + len(domain) + 1
    return fqdn_len <= max_query_length


def _render_dns_profile_config(params: dict) -> str:
    raw_domains = _parse_str_list_param(params, "domains")
    domains = [d.strip(".") for d in raw_domains if d.strip(".")]
    if not domains:
        raise ValueError("dns C2 profile requires at least one entry in 'domains'.")

    record_type = _str_param(params, "record_type", "A").strip().upper()
    if record_type not in _DNS_VALID_RECORD_TYPES:
        raise ValueError(f"Invalid dns record_type: {record_type!r}. Expected A, AAAA, or TXT.")

    rotation = _str_param(params, "domain_rotation", "fail-over").strip().lower()
    if rotation not in _VALID_DOMAIN_ROTATIONS:
        raise ValueError(f"Invalid dns domain_rotation: {rotation!r}")

    # Preserve an explicit empty dns_server ("") so the agent discovers the system
    # resolver; only an omitted value falls back to the hardcoded default.
    raw_dns_server = params.get("dns_server")
    dns_server = "8.8.8.8:53" if raw_dns_server is None else str(raw_dns_server)

    failover_threshold = _parse_int_param(params, "failover_threshold", 5, min_value=1)
    max_query_raw = _parse_int_param(params, "max_query_length", 254, min_value=64)
    max_query_length = 254 if max_query_raw >= 255 else max_query_raw
    max_subdomain_raw = _parse_int_param(params, "max_subdomain_length", 63, min_value=1)
    max_subdomain_length = min(max_subdomain_raw, 63)

    for domain in domains:
        if not _dns_domain_fits_one_byte(domain, max_query_length, max_subdomain_length):
            raise ValueError(
                f"DNS domain '{domain}' is too long for max_query_length={max_query_length}."
            )

    return _render_csharp_config(
        "Agent.Profiles",
        "DnsProfileConfig",
        [
            ("string[]", "Domains", "[]", _format_str_array(domains)),
            ("string", "DnsServer", '"8.8.8.8:53"', _csharp_str(dns_server)),
            ("string", "RecordType", '"A"', _csharp_str(record_type)),
            ("string", "DomainRotation", '"fail-over"', _csharp_str(rotation)),
            ("int", "FailoverThreshold", "5", str(failover_threshold)),
            ("int", "MaxQueryLength", "254", str(max_query_length)),
            ("int", "MaxSubdomainLength", "63", str(max_subdomain_length)),
        ],
    )


def _render_tcp_profile_config(params: dict) -> str:
    port = _parse_int_param(params, "port", 40000, min_value=1, max_value=65535)
    localhost_only = _parse_bool_param(params, "localhost_only", False)
    return _render_csharp_config(
        "Agent.Profiles",
        "TcpProfileConfig",
        [
            ("int", "Port", "40000", str(port)),
            ("bool", "LocalhostOnly", "false", "true" if localhost_only else "false"),
        ],
    )


@dataclass(frozen=True)
class ProfileSpec:
    project_suffix: str
    config_filename: str
    type_name: str
    render_config: Callable[[dict], str]

    @property
    def assembly_name(self) -> str:
        return f"Agent.Profiles.{self.project_suffix}"


PROFILE_SPECS: dict[str, ProfileSpec] = {
    "http": ProfileSpec("Http", "HttpProfileConfig.cs", "Agent.Profiles.HttpProfile", _render_http_profile_config),
    "httpx": ProfileSpec("Httpx", "HttpxProfileConfig.cs", "Agent.Profiles.HttpxProfile", _render_httpx_profile_config),
    "dns": ProfileSpec("Dns", "DnsProfileConfig.cs", "Agent.Profiles.DnsProfile", _render_dns_profile_config),
    "websocket": ProfileSpec("Websocket", "WebsocketProfileConfig.cs", "Agent.Profiles.Websocket.Websocket", _render_websocket_profile_config),
    "smb": ProfileSpec("Smb", "SmbProfileConfig.cs", "Agent.Profiles.SmbProfile", _render_smb_profile_config),
    "tcp": ProfileSpec("Tcp", "TcpProfileConfig.cs", "Agent.Profiles.TcpProfile", _render_tcp_profile_config),
    "discord": ProfileSpec("Discord", "DiscordProfileConfig.cs", "Agent.Profiles.DiscordProfile", _render_discord_profile_config),
    "github": ProfileSpec("GitHub", "GitHubProfileConfig.cs", "Agent.Profiles.GitHub", _render_github_profile_config),
    "zoom": ProfileSpec("Zoom", "ZoomProfileConfig.cs", "Agent.Profiles.ZoomProfile", _render_zoom_profile_config),
}


@dataclass(frozen=True)
class BuildContext:
    assembly_name: str
    rid: str
    configuration: str
    output_type: str
    obfuscate: bool
    single_file: bool
    compressed: bool
    trimmed: bool


def _write_text(file_path: str, content: str) -> None:
    os.makedirs(os.path.dirname(file_path), exist_ok=True)
    with open(file_path, "w", encoding="utf-8") as f:
        f.write(content)


def _read_bytes(file_path: str) -> bytes:
    with open(file_path, "rb") as f:
        return f.read()


def _command_alias(assembly_name: str) -> str:
    sanitized = re.sub(r"[^A-Za-z0-9_]", "_", assembly_name)
    return f"cmd_{sanitized}"


def _add_project_references(
    csproj_path: str,
    project_rel_paths: list[str],
    aliases: dict[str, str] | None = None,
) -> None:
    """Append deduplicated ProjectReference elements to an SDK-style .csproj file."""
    if not project_rel_paths:
        return

    parser = ET.XMLParser(target=ET.TreeBuilder(insert_comments=True))
    tree = ET.parse(csproj_path, parser=parser)
    root = tree.getroot()
    csproj_dir = os.path.dirname(os.path.abspath(csproj_path))
    solution_dir = os.path.dirname(csproj_dir)

    # References inside conditional ItemGroups (local test configurations) do not count as present.
    existing = {
        elem.get("Include", "").replace("/", "\\").lower()
        for group in root.iter("ItemGroup")
        if not group.get("Condition")
        for elem in group.iter("ProjectReference")
    }

    item_group = ET.Element("ItemGroup")
    added = 0
    for rel_path in project_rel_paths:
        target_abs = os.path.abspath(os.path.join(solution_dir, rel_path))
        include_path = os.path.relpath(target_abs, csproj_dir).replace("/", "\\")
        if include_path.lower() in existing:
            continue
        existing.add(include_path.lower())
        attrs = {"Include": include_path}
        if aliases and rel_path in aliases:
            attrs["Aliases"] = aliases[rel_path]
        ET.SubElement(item_group, "ProjectReference", attrs)
        added += 1

    if added == 0:
        return

    root.append(item_group)
    ET.indent(tree, space="\t")
    tree.write(csproj_path, encoding="utf-8", xml_declaration=False)


def _create_zip_archive(source_dir: str, archive_path: str, compress: bool) -> None:
    """Zip source_dir to archive_path using ZIP_DEFLATED or ZIP_STORED."""
    compression = zipfile.ZIP_DEFLATED if compress else zipfile.ZIP_STORED
    with zipfile.ZipFile(archive_path, "w", compression=compression) as zf:
        for root, dirs, files in os.walk(source_dir):
            dirs.sort()
            if not dirs and not files and root != source_dir:
                arcdir = f"{os.path.relpath(root, source_dir).replace(os.sep, '/')}/"
                zf.writestr(arcdir, "")
            for filename in sorted(files):
                full_path = os.path.join(root, filename)
                arcname = os.path.relpath(full_path, source_dir)
                zf.write(full_path, arcname)


def _patch_win_exe_subsystem(exe_path: str) -> None:
    temp_path = f"{exe_path}.headless.tmp"
    pe = pefile.PE(exe_path)
    try:
        pe.OPTIONAL_HEADER.Subsystem = IMAGE_SUBSYSTEM_WINDOWS_GUI
        pe.write(temp_path)
    except Exception:
        if os.path.exists(temp_path):
            os.remove(temp_path)
        raise
    finally:
        pe.close()
    os.replace(temp_path, exe_path)


def _format_step_error(stdout: str, stderr: str) -> str:
    combined = "\n".join(part.strip() for part in (stderr, stdout) if part and part.strip())
    if not combined:
        return "Build command failed with no output."
    lines = combined.splitlines()
    error_lines = [line for line in lines if "error " in line.lower() or "error:" in line.lower()]
    snippet = (
        error_lines[:STEP_ERROR_SNIPPET_LINES]
        if error_lines
        else lines[-STEP_ERROR_SNIPPET_LINES:]
    )
    return "\n".join(snippet)


def _add_trimmer_root_assemblies(csproj_path: str, assemblies: list[str]) -> None:
    """Append deduplicated TrimmerRootAssembly elements to an SDK-style .csproj file."""
    if not assemblies:
        return

    parser = ET.XMLParser(target=ET.TreeBuilder(insert_comments=True))
    tree = ET.parse(csproj_path, parser=parser)
    root = tree.getroot()

    existing = {
        elem.get("Include", "").lower()
        for elem in root.iter("TrimmerRootAssembly")
    }

    item_group = ET.Element("ItemGroup")
    added = 0
    for assembly in assemblies:
        if not assembly or assembly.lower() in existing:
            continue
        existing.add(assembly.lower())
        ET.SubElement(item_group, "TrimmerRootAssembly", Include=assembly)
        added += 1

    if added == 0:
        return

    root.append(item_group)
    ET.indent(tree, space="\t")
    tree.write(csproj_path, encoding="utf-8", xml_declaration=False)


def _render_agent_config(agent_uuid: str, params: dict) -> tuple[str, bool]:
    aes_param = params.get("AESPSK")
    enc_key = aes_param.get("enc_key") if isinstance(aes_param, dict) else None
    has_aes = bool(enc_key)
    psk = str(enc_key) if enc_key else ""
    sleep = _parse_int_param(params, "callback_interval", 60, min_value=0)
    jitter = _parse_int_param(params, "callback_jitter", 10, min_value=0, max_value=100)
    killdate = _str_param(params, "killdate")

    content = _render_csharp_config(
        "Agent.Config",
        "AgentBuildConfig",
        [
            ("string", "Uuid", "string.Empty", _csharp_str(agent_uuid)),
            ("string", "Psk", "string.Empty", _csharp_str(psk)),
            ("int", "Sleep", "60", str(sleep)),
            ("int", "Jitter", "10", str(jitter)),
            ("string", "KillDate", "string.Empty", _csharp_str(killdate)),
        ],
    )
    return content, has_aes


def _resolve_command_project(agent_build_path: str, cmd: str, selected_os: str) -> tuple[str, str]:
    """Resolve a command's relative .csproj path and assembly name, preferring OS-specific folders."""
    os_specific = f"{cmd.lower()}-{selected_os.lower()}"
    for candidate in (os_specific, cmd):
        rel_csproj = os.path.join(candidate, f"{candidate}.csproj")
        if os.path.isfile(os.path.join(agent_build_path, rel_csproj)):
            return rel_csproj, candidate
    raise FileNotFoundError(
        f"Command project for '{cmd}' not found (checked '{os_specific}' and '{cmd}')."
    )


_MODULE_PATH = pathlib.Path(__file__).resolve()


class athena(PayloadType):
    name = "athena"
    file_extension = "zip"
    author = "@checkymander"
    supported_os = [
        SupportedOS.Windows,
        SupportedOS.Linux,
        SupportedOS.MacOS,
    ]
    wrapper = False
    description = "A cross platform .NET compatible agent."
    supports_dynamic_loading = True
    agent_path = _MODULE_PATH.parents[1]
    agent_code_path = _MODULE_PATH.parents[2] / "agent_code"
    agent_icon_path = agent_path / "agent_functions" / "athena.svg"
    c2_profiles = list(PROFILE_SPECS.keys())
    build_steps = [
        BuildStep(step_name="Gather Files", step_description="Copying files to temp location"),
        BuildStep(step_name="Configure C2 Profiles", step_description="Configuring C2 Profiles"),
        BuildStep(step_name="Configure Agent", step_description="Updating the Agent Configuration"),
        BuildStep(step_name="Add Tasks", step_description="Adding built-in commands to the agent"),
        BuildStep(step_name="Obfuscate", step_description="Generating seeded assembly names"),
        BuildStep(step_name="Compile", step_description="Compiling final executable"),
        BuildStep(step_name="Zip", step_description="Zipping final payload"),
    ]
    build_parameters = [
        BuildParameter(
            name="self-contained",
            parameter_type=BuildParameterType.Boolean,
            description="Indicate whether the payload will include the full .NET framework",
            default_value=True,
        ),
        BuildParameter(
            name="trimmed",
            parameter_type=BuildParameterType.Boolean,
            description="Trim unnecessary assemblies. Note: Requires self-contained and may affect reflection",
            default_value=False,
        ),
        BuildParameter(
            name="compressed",
            parameter_type=BuildParameterType.Boolean,
            default_value=True,
            description="If a single-file binary, compress the final binary",
        ),
        BuildParameter(
            name="single-file",
            parameter_type=BuildParameterType.Boolean,
            description="Publish as a single-file executable",
            default_value=True,
        ),
        BuildParameter(
            name="arch",
            parameter_type=BuildParameterType.ChooseOne,
            choices=["x64", "x86", "arm", "arm64", "musl-x64"],
            default_value="x64",
            description="Target architecture (Windows: x64/x86/arm64, Linux: x64/arm/arm64/musl-x64, macOS: x64/arm64)",
        ),
        BuildParameter(
            name="configuration",
            parameter_type=BuildParameterType.ChooseOne,
            choices=["Release", "Debug"],
            default_value="Release",
            description="Select compiler configuration release/debug",
        ),
        BuildParameter(
            name="obfuscate",
            parameter_type=BuildParameterType.Boolean,
            default_value=False,
            description="Obfuscate the payload with the seeded Obfuscar fork: every symbol and assembly is renamed from the payload UUID (Release configuration only)",
        ),
        BuildParameter(
            name="invariantglobalization",
            parameter_type=BuildParameterType.Boolean,
            default_value=False,
            description="Use Invariant Globalization (May cause issues with non-english systems)",
        ),
        BuildParameter(
            name="usesystemresourcekeys",
            parameter_type=BuildParameterType.Boolean,
            default_value=False,
            description="Strip Exception Messages",
        ),
        BuildParameter(
            name="stacktracesupport",
            parameter_type=BuildParameterType.Boolean,
            default_value=True,
            description="Enable Stack Trace message",
        ),
        BuildParameter(
            name="assemblyname",
            parameter_type=BuildParameterType.String,
            default_value="",
            required=False,
            description="Name of the output assembly (leave blank for a name derived from the payload UUID when obfuscating, otherwise a random 8-character name)",
        ),
        BuildParameter(
            name="output-type",
            parameter_type=BuildParameterType.ChooseOne,
            choices=["binary", "windows service", "source", "app bundle"],
            default_value="binary",
            description="Compile the payload or provide the raw source code",
        ),
    ]

    def _resolve_assembly_name(self) -> str:
        raw_name = self.get_parameter("assemblyname")
        assembly_name = str(raw_name).strip() if raw_name is not None else ""
        if not assembly_name:
            assembly_name = "".join(
                secrets.choice(RANDOM_ASSEMBLY_ALPHABET)
                for _ in range(RANDOM_ASSEMBLY_NAME_LENGTH)
            )
        if not ASSEMBLY_NAME_PATTERN.fullmatch(assembly_name) or assembly_name in {".", ".."}:
            raise ValueError(
                f"Invalid assemblyname '{assembly_name}': "
                "must match ^[A-Za-z0-9_.-]+$ and cannot be '.' or '..'."
            )
        return assembly_name

    def _resolve_rid(self) -> str:
        os_key = self.selected_os.lower()
        arch = str(self.get_parameter("arch"))
        arch_map = SUPPORTED_RIDS.get(os_key)
        if arch_map is None:
            raise ValueError(f"Unsupported OS for Athena: {self.selected_os}")
        rid = arch_map.get(arch)
        if rid is None:
            valid = ", ".join(arch_map.keys())
            raise ValueError(
                f"Architecture '{arch}' is not supported on {self.selected_os}. "
                f"Supported architectures: {valid}."
            )
        return rid

    def _validate_build_options(self) -> BuildContext:
        os_key = self.selected_os.lower()
        output_type = str(self.get_parameter("output-type"))
        configuration = str(self.get_parameter("configuration"))
        obfuscate = bool(self.get_parameter("obfuscate"))
        self_contained = bool(self.get_parameter("self-contained"))
        trimmed = bool(self.get_parameter("trimmed"))

        if output_type == "app bundle" and os_key != "macos":
            raise ValueError("App Bundles are only supported on macOS.")
        if output_type == "windows service" and os_key != "windows":
            raise ValueError("Windows Service output is only supported on Windows.")
        if output_type == "windows service" and obfuscate:
            raise ValueError("Windows service obfuscation is not supported yet.")
        if obfuscate and configuration != "Release":
            raise ValueError("Obfuscation is only supported with the 'Release' configuration.")
        if trimmed and not self_contained:
            raise ValueError("Trimming requires 'self-contained' to be enabled.")
        if not self.c2info:
            raise ValueError("At least one C2 profile must be configured.")

        return BuildContext(
            assembly_name=self._resolve_assembly_name(),
            rid=self._resolve_rid(),
            configuration=configuration,
            output_type=output_type,
            obfuscate=obfuscate,
            single_file=bool(self.get_parameter("single-file")),
            compressed=bool(self.get_parameter("compressed")),
            trimmed=trimmed,
        )

    async def _run_dotnet(
        self,
        args: list[str],
        cwd: str,
        timeout: float = DOTNET_TIMEOUT_SECONDS,
    ) -> tuple[int, str, str]:
        return await self._run_process(["dotnet", *args], cwd, timeout)

    async def _run_process(
        self,
        cmd: list[str],
        cwd: str,
        timeout: float = DOTNET_TIMEOUT_SECONDS,
    ) -> tuple[int, str, str]:
        logger.info("Executing command: %s", shlex.join(cmd))
        proc = await asyncio.create_subprocess_exec(
            *cmd,
            stdout=asyncio.subprocess.PIPE,
            stderr=asyncio.subprocess.PIPE,
            cwd=cwd,
        )
        try:
            stdout_bytes, stderr_bytes = await asyncio.wait_for(
                proc.communicate(),
                timeout=timeout,
            )
        except TimeoutError:
            proc.kill()
            await proc.wait()
            raise TimeoutError(
                f"command timed out after {timeout}s: {shlex.join(cmd)}"
            ) from None
        stdout = stdout_bytes.decode("utf-8", errors="replace")
        stderr = stderr_bytes.decode("utf-8", errors="replace")
        return proc.returncode or 0, stdout, stderr

    async def _update_build_step(self, step_name: str, stdout: str, success: bool) -> None:
        await SendMythicRPCPayloadUpdatebuildStep(
            MythicRPCPayloadUpdateBuildStepMessage(
                PayloadUUID=self.uuid,
                StepName=step_name,
                StepStdout=stdout,
                StepSuccess=success,
            )
        )

    async def _stage_build_dir(self, agent_build_path: str) -> None:
        await asyncio.to_thread(
            shutil.copytree,
            self.agent_code_path,
            agent_build_path,
            dirs_exist_ok=True,
            ignore=shutil.ignore_patterns(*COPY_IGNORE_PATTERNS),
        )
        await self._update_build_step(
            "Gather Files",
            f"Staged source files in {agent_build_path}",
            True,
        )

    async def _configure_c2_profiles(
        self,
        agent_build_path: str,
    ) -> tuple[list[str], list[str], list[str]]:
        project_refs: list[str] = []
        assemblies: list[str] = []
        profile_types: list[str] = []

        for c2 in self.c2info:
            profile_name = c2.get_c2profile()["name"]
            spec = PROFILE_SPECS.get(profile_name)
            if spec is None:
                raise ValueError(f"Unsupported C2 profile type for Athena: {profile_name}")

            profile_dir = os.path.join(agent_build_path, spec.assembly_name)
            config_path = os.path.join(profile_dir, spec.config_filename)
            params = dict(c2.get_parameters_dict())
            if profile_name == "httpx":
                params["raw_c2_config"] = await _resolve_httpx_raw_config(params)
            content = spec.render_config(params)
            _write_text(config_path, content)

            project_refs.append(os.path.join(spec.assembly_name, f"{spec.assembly_name}.csproj"))
            assemblies.append(spec.assembly_name)
            profile_types.append(spec.type_name)

        await self._update_build_step(
            "Configure C2 Profiles",
            f"Configured C2 profiles: {', '.join(assemblies)}",
            True,
        )
        return project_refs, assemblies, profile_types

    async def _configure_agent(self, agent_build_path: str) -> str:
        config_path = os.path.join(agent_build_path, "AthenaCore", "Config", "AgentBuildConfig.cs")
        primary_params = self.c2info[0].get_parameters_dict()
        content, has_aes = _render_agent_config(self.uuid, primary_params)
        _write_text(config_path, content)

        crypto_project = "Agent.Crypto.Aes" if has_aes else "Agent.Crypto.None"
        await self._update_build_step(
            "Configure Agent",
            f"Updated agent configuration (crypto: {crypto_project})",
            True,
        )
        return os.path.join(crypto_project, f"{crypto_project}.csproj")

    def _collect_command_projects(
        self, agent_build_path: str
    ) -> tuple[list[str], dict[str, str], bool]:
        unloadable_commands = set(plugin_utilities.get_unloadable_commands())
        command_projects: list[str] = []
        command_assemblies: dict[str, str] = {}
        initial_commands = list(self.commands.get_commands())
        commands_changed = False

        for cmd in initial_commands:
            if cmd in unloadable_commands:
                continue

            expander = COMMAND_EXPANSIONS.get(cmd)
            if expander is not None:
                before_count = len(self.commands.get_commands())
                for subcmd in expander():
                    self.commands.add_command(subcmd)
                if len(self.commands.get_commands()) != before_count:
                    commands_changed = True

            rel_csproj, assembly_name = _resolve_command_project(
                agent_build_path,
                cmd,
                self.selected_os,
            )
            command_projects.append(rel_csproj)
            command_assemblies[cmd] = assembly_name

        return command_projects, command_assemblies, commands_changed

    def _get_models_build_args(self, ctx: BuildContext) -> list[str]:
        return [
            "build",
            "Agent.Models",
            "-c",
            ctx.configuration,
            "--nologo",
            f"/p:Obfuscate={ctx.obfuscate}",
            f"/p:PayloadUUID={self.uuid}",
        ]

    def _get_publish_args(
        self,
        ctx: BuildContext,
        output_path: str,
        obfuscated_assemblies: list[str],
        include_python: bool = False,
    ) -> list[str]:
        os_key = self.selected_os.lower()
        args = [
            "publish",
            "AthenaCore",
            "-r",
            ctx.rid,
            "-c",
            ctx.configuration,
            "-o",
            output_path,
            "--nologo",
            f"--self-contained={self.get_parameter('self-contained')}",
            f"/p:PublishSingleFile={ctx.single_file}",
            f"/p:EnableCompressionInSingleFile={ctx.compressed}",
            f"/p:PublishTrimmed={ctx.trimmed}",
            f"/p:Obfuscate={ctx.obfuscate}",
            f"/p:IncludePython={include_python}",
            "/p:DebugType=None",
            "/p:DebugSymbols=false",
            "/p:PluginsOnly=false",
            f"/p:HandlerOS={os_key}",
            f"/p:UseSystemResourceKeys={self.get_parameter('usesystemresourcekeys')}",
            f"/p:InvariantGlobalization={self.get_parameter('invariantglobalization')}",
            f"/p:StackTraceSupport={self.get_parameter('stacktracesupport')}",
            "/p:EventSourceSupport=false",
            "/p:MetricsSupport=false",
            "/p:MetadataUpdaterSupport=false",
            "/p:HttpActivityPropagationSupport=false",
            f"/p:PayloadUUID={self.uuid}",
            f"/p:WindowsService={ctx.output_type == 'windows service'}",
            f"/p:RandomName={ctx.assembly_name}",
        ]
        if ctx.configuration != "Debug":
            args.append("/p:DebuggerSupport=false")
        if os_key != "macos":
            args.append("/p:AutoreleasePoolSupport=false")
        if obfuscated_assemblies:
            args.append("/p:Python=" + sys.executable)
            # %3B keeps MSBuild from splitting the list into separate properties.
            args.append("/p:ObfuscateSeed=" + self.uuid)
            args.append("/p:ObfuscateAssemblies=" + "%3B".join(obfuscated_assemblies))
        return args

    async def _run_build_step(
        self,
        step_name: str,
        args: list[str],
        cwd: str,
        success_msg: str,
    ) -> tuple[bool, str, str]:
        rc, stdout, stderr = await self._run_dotnet(args, cwd)
        logger.info("%s stdout: %s", step_name, stdout)
        if stderr:
            logger.warning("%s stderr: %s", step_name, stderr)

        if rc != 0:
            snippet = _format_step_error(stdout, stderr)
            await self._update_build_step(step_name, snippet, False)
            err_detail = (
                f"{step_name} failed (exit {rc}):\n"
                f"{stdout}\n{stderr}\n"
                f"dotnet {shlex.join(args)}"
            )
            return False, stdout, err_detail

        await self._update_build_step(step_name, success_msg, True)
        return True, stdout, ""

    async def _generate_seed_names(self, ctx: BuildContext, agent_build_path: str) -> dict[str, str]:
        """For obfuscated builds, write SeedNames.props and return original project name -> seeded assembly name."""
        if not ctx.obfuscate:
            await self._update_build_step("Obfuscate", "Skipped (obfuscation disabled)", True)
            return {}

        cmd = [sys.executable, "build_utils.py", "names", agent_build_path, self.uuid]
        rc, stdout, stderr = await self._run_process(cmd, agent_build_path)
        if rc != 0:
            await self._update_build_step("Obfuscate", _format_step_error(stdout, stderr), False)
            raise RuntimeError(
                "Error occurred while generating seeded assembly names. Check stderr for more information."
            )

        seed_names = json.loads(stdout.strip().splitlines()[-1])
        await self._update_build_step(
            "Obfuscate",
            f"Derived assembly names from the payload UUID for {len(seed_names)} projects",
            True,
        )
        return seed_names

    def _obfuscated_assemblies(
        self,
        ctx: BuildContext,
        seed_names: dict[str, str],
        crypto_project: str,
        root_assemblies: list[str],
        include_python: bool = False,
    ) -> list[str]:
        """Seeded names of every Athena assembly to obfuscate."""
        if not ctx.obfuscate:
            return []
        originals = [
            *OBFUSCATED_CORE_ASSEMBLIES,
            *([PYTHON_MANAGER_ASSEMBLY] if include_python else []),
            OS_MANAGER_ASSEMBLIES.get(self.selected_os.lower(), DEFAULT_OS_MANAGER_ASSEMBLY),
            crypto_project,
            *root_assemblies,
        ]
        # AthenaCore uses ctx.assembly_name (either the seeded name or an explicit user assemblyname).
        return [ctx.assembly_name, *(seed_names[name] for name in originals)]

    @staticmethod
    def _render_baked_modules(
        profile_types: list[str],
        command_assemblies: dict[str, str],
    ) -> str:
        """Render AthenaCore/Config/BakedModules.cs with direct static factories for baked-in profiles/commands."""
        unique_aliases = sorted({_command_alias(asm) for asm in command_assemblies.values()})
        alias_lines = [f"extern alias {alias};" for alias in unique_aliases]
        profile_lines = [
            f"            new {type_name}(config, crypto, logger, messageManager),"
            for type_name in dict.fromkeys(profile_types)
        ]
        factory_lines = [
            f'            [{_csharp_str(cmd)}] = (mm, cfg, log, tok, spw, py) => new {_command_alias(asm)}::Agent.Plugin(mm, cfg, log, tok, spw, py),'
            for cmd, asm in sorted(command_assemblies.items())
        ]
        lines = [
            *alias_lines,
            *([""] if alias_lines else []),
            "using Agent.Interfaces;",
            "using Agent.Models;",
            "",
            "namespace Agent.Config",
            "{",
            "    internal static class BakedModules",
            "    {",
            "        internal static bool HasGeneratedRegistry => true;",
            "",
            "        internal static IReadOnlyList<IProfile> CreateProfiles(",
            "            IAgentConfig config,",
            "            ICryptoManager crypto,",
            "            ILogger logger,",
            "            IMessageManager messageManager) => new IProfile[]",
            "        {",
            *profile_lines,
            "        };",
            "",
            "        internal static IReadOnlyDictionary<string, PluginFactory>",
            "            CreatePluginFactories() => new Dictionary<string, PluginFactory>",
            "        {",
            *factory_lines,
            "        };",
            "    }",
            "}",
            "",
        ]
        return "\n".join(lines)

    def _render_agent_build_info(
        self,
        seed_names: dict[str, str],
        profile_assemblies: list[str],
        command_assemblies: dict[str, str],
    ) -> str:
        """Render Agent.Models/AgentBuildInfo.cs: Mythic profile/command name -> assembly simple name."""
        profiles = "\n".join(
            f'            ["{profile.removeprefix("Agent.Profiles.")}"] = "{seed_names.get(profile, profile)}",'
            for profile in profile_assemblies
        )
        commands = "\n".join(
            f'            ["{command}"] = "{seed_names.get(assembly, assembly)}",'
            for command, assembly in sorted(command_assemblies.items())
        )
        return "\n".join(
            [
                "namespace Agent.Models",
                "{",
                "    /// <summary>",
                "    /// Assembly simple names compiled into this payload, keyed by Mythic profile suffix and command name.",
                "    /// Generated by builder.py; names are derived from the payload UUID in obfuscated builds.",
                "    /// </summary>",
                "    public static class AgentBuildInfo",
                "    {",
                "        public static IReadOnlyDictionary<string, string> ProfileAssemblies { get; } ="
                " new Dictionary<string, string>",
                "        {",
                profiles,
                "        };",
                "",
                "        public static IReadOnlyDictionary<string, string> CommandAssemblies { get; } ="
                " new Dictionary<string, string>",
                "        {",
                commands,
                "        };",
                "    }",
                "}",
                "",
            ]
        )

    async def _postprocess_output(self, ctx: BuildContext, output_path: str) -> None:
        if self.selected_os.lower() == "windows" and ctx.configuration != "Debug":
            exe_path = os.path.join(output_path, f"{ctx.assembly_name}.exe")
            await asyncio.to_thread(_patch_win_exe_subsystem, exe_path)

        if ctx.output_type == "app bundle":
            binary_path = os.path.join(output_path, ctx.assembly_name)
            if not os.path.isfile(binary_path):
                raise FileNotFoundError(f"Expected macOS binary not found at {binary_path}")
            await asyncio.to_thread(
                mac_bundler.create_app_bundle,
                ctx.assembly_name,
                binary_path,
                output_path,
            )
            await asyncio.to_thread(os.remove, binary_path)

    @staticmethod
    def _build_success_message(ctx: BuildContext) -> str:
        flags = [ctx.rid, ctx.configuration, ctx.output_type]
        if ctx.output_type != "source":
            if ctx.single_file:
                flags.append("single-file")
            if ctx.trimmed:
                flags.append("trimmed")
            if ctx.obfuscate:
                flags.append("obfuscated")
        return f"Built '{ctx.assembly_name}' ({', '.join(flags)}) successfully!"

    def _resolve_build_metadata(self) -> PayloadBuildMetadata:
        arch = str(self.get_parameter("arch"))
        return PayloadBuildMetadata(
            architecture=BUILD_METADATA_ARCH.get(arch, arch),
            format=BUILD_METADATA_FORMAT,
        )

    @staticmethod
    async def _return_success(
        resp: BuildResponse,
        build_msg: str,
        archive_path: str,
        stdout: str,
        build_metadata: PayloadBuildMetadata | None = None,
    ) -> BuildResponse:
        resp.status = BuildStatus.Success
        resp.build_message = build_msg
        resp.payload = await asyncio.to_thread(_read_bytes, archive_path)
        resp.set_build_stdout(stdout)
        if build_metadata is not None:
            if hasattr(resp, "set_build_metadata"):
                resp.set_build_metadata(build_metadata)
            else:
                resp.build_metadata = build_metadata
        return resp

    @staticmethod
    def _return_failure(resp: BuildResponse, err_msg: str, build_msg: str) -> BuildResponse:
        resp.status = BuildStatus.Error
        resp.payload = b""
        resp.build_message = str(build_msg)
        resp.build_stderr = str(err_msg)
        return resp

    async def _export_source(
        self,
        resp: BuildResponse,
        ctx: BuildContext,
        agent_build_path: str,
        archive_path: str,
    ) -> BuildResponse:
        await self._update_build_step("Compile", "Skipped for source export", True)
        await asyncio.to_thread(_create_zip_archive, agent_build_path, archive_path, True)
        await self._update_build_step("Zip", "Successfully zipped source code", True)
        return await self._return_success(
            resp,
            self._build_success_message(ctx),
            archive_path,
            "Source Exported",
            self._resolve_build_metadata(),
        )

    async def build(self) -> BuildResponse:
        resp = BuildResponse(status=BuildStatus.Error)
        try:
            ctx = self._validate_build_options()

            with (
                tempfile.TemporaryDirectory(suffix=self.uuid) as agent_build_path,
                tempfile.TemporaryDirectory(suffix=f"{self.uuid}_out") as archive_dir,
            ):
                archive_path = os.path.join(archive_dir, "output.zip")

                await self._stage_build_dir(agent_build_path)
                profile_refs, root_assemblies, profile_types = await self._configure_c2_profiles(agent_build_path)
                crypto_ref = await self._configure_agent(agent_build_path)
                command_projects, command_assemblies, commands_changed = (
                    self._collect_command_projects(agent_build_path)
                )
                if commands_changed:
                    resp.updated_command_list = list(self.commands.get_commands())
                profile_assemblies = list(root_assemblies)
                root_assemblies.extend(command_assemblies.values())
                include_python = bool(PYTHON_COMMANDS.intersection(command_assemblies.keys()))

                command_aliases = {
                    rel_csproj: _command_alias(pathlib.Path(rel_csproj).stem)
                    for rel_csproj in command_projects
                }
                all_refs = [*profile_refs, crypto_ref, *command_projects]
                csproj_path = os.path.join(agent_build_path, "AthenaCore", "AthenaCore.csproj")
                await asyncio.to_thread(_add_project_references, csproj_path, all_refs, command_aliases)
                await self._update_build_step(
                    "Add Tasks",
                    f"Added {len(command_projects)} command(s) and updated project references",
                    True,
                )

                seed_names = await self._generate_seed_names(ctx, agent_build_path)
                _write_text(
                    os.path.join(agent_build_path, BUILD_INFO_FILE),
                    self._render_agent_build_info(seed_names, profile_assemblies, command_assemblies),
                )
                _write_text(
                    os.path.join(agent_build_path, BAKED_MODULES_FILE),
                    self._render_baked_modules(profile_types, command_assemblies),
                )
                crypto_project = pathlib.Path(crypto_ref).stem
                # Baked-in profiles, commands, crypto, and managers are statically wired via BakedModules,
                # so only Agent.Models needs rooting to preserve the full plugin contract for hot-loaded DLLs.
                trimmer_roots = [seed_names.get("Agent.Models", "Agent.Models")]
                await asyncio.to_thread(_add_trimmer_root_assemblies, csproj_path, trimmer_roots)
                raw_assembly_name = self.get_parameter("assemblyname")
                if seed_names and not (
                    str(raw_assembly_name).strip() if raw_assembly_name is not None else ""
                ):
                    ctx = replace(ctx, assembly_name=seed_names["AthenaCore"])

                if ctx.output_type == "source":
                    return await self._export_source(resp, ctx, agent_build_path, archive_path)

                obfuscated_assemblies = self._obfuscated_assemblies(
                    ctx, seed_names, crypto_project, root_assemblies, include_python=include_python
                )
                output_path = os.path.join(agent_build_path, "publish")
                publish_ok, build_stdout, publish_err = await self._run_build_step(
                    "Compile",
                    self._get_publish_args(
                        ctx, output_path, obfuscated_assemblies, include_python=include_python
                    ),
                    agent_build_path,
                    "Successfully compiled payload",
                )
                if not publish_ok:
                    return self._return_failure(
                        resp,
                        publish_err,
                        "Error occurred while building payload. Check stderr for more information.",
                    )

                await self._postprocess_output(ctx, output_path)

                already_compressed_single_file = (
                    ctx.single_file and ctx.compressed and ctx.output_type != "app bundle"
                )
                await asyncio.to_thread(
                    _create_zip_archive,
                    output_path,
                    archive_path,
                    not already_compressed_single_file,
                )
                await self._update_build_step("Zip", "Successfully zipped payload", True)

                return await self._return_success(
                    resp,
                    self._build_success_message(ctx),
                    archive_path,
                    build_stdout,
                    self._resolve_build_metadata(),
                )
        except ValueError as exc:
            logger.warning("Build validation failed: %s", exc)
            return self._return_failure(resp, f"Error building payload: {exc}", str(exc))
        except Exception as exc:
            logger.critical("Build failed with exception: %s", exc)
            return self._return_failure(
                resp,
                traceback.format_exc(),
                f"Exception in builder.py: {exc}",
            )
