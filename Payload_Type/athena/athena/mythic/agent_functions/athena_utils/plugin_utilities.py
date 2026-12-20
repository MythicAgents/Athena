from abc import ABC, abstractmethod
import base64
import binascii
import json
import uuid
from datetime import datetime, timedelta

from mythic_container.MythicCommandBase import (
    BrowserScript,
    CommandBase,
    PTTaskCompletionFunctionMessage,
    PTTaskCompletionFunctionMessageResponse,
    PTTaskCreateTaskingMessageResponse,
    PTTaskMessageAllData,
    ParameterGroupInfo,
    ParameterType,
)
from mythic_container.MythicRPC import (
    MythicRPCResponseCreateMessage,
    MythicRPCResponseSearchMessage,
    MythicRPCTaskCreateSubtaskMessage,
    SendMythicRPCResponseCreate,
    SendMythicRPCResponseSearch,
    SendMythicRPCTaskCreateSubtask,
)

_FILETIME_EPOCH = datetime(1601, 1, 1)
_FILETIME_MAX = 0x7FFFFFFFFFFFFFFF
_TICKS_PER_MICROSECOND = 10
_GUID_BYTE_LENGTH = 16
_SID_HEADER_LENGTH = 8
_SID_SUBAUTH_LENGTH = 4

_FILETIME_KEYS = frozenset({
    "pwdlastset",
    "lastlogontimestamp",
    "lastlogon",
    "badpasswordtime",
    "accountexpires",
    "lockouttime",
})
_GENERALIZED_TIME_KEYS = frozenset({
    "whencreated",
    "whenchanged",
    "dscorepropagationdata",
})
_MULTILINE_KEYS = frozenset({"memberof", "member"})


def get_coff_commands() -> list[str]:
    return [
        "adcs-enum",
        "add-machine-account",
        "add-user-to-group",
        "ask-creds",
        "delete-machine-account",
        "driver-sigs",
        "enable-user",
        "get-machine-account-quota",
        "get-password-policy",
        "kerberoast",
        "klist",
        "nanorubeus",
        "net-view",
        "office-tokens",
        "patchit",
        "schtasks-create",
        "schtasks-delete",
        "schtasks-enum",
        "schtasks-query",
        "schtasks-run",
        "schtasks-stop",
        "set-user-pass",
        "sc-config",
        "sc-create",
        "sc-delete",
        "sc-enum",
        "sc-start",
        "sc-stop",
        "vss-enum",
        "windowlist",
        "wmi-query",
    ]


def get_inject_shellcode_commands() -> list[str]:
    return ["inject-assembly"]


def get_ldap_commands() -> list[str]:
    return ["ldap-connect", "ldap-query", "ldap-disconnect"]


def get_smb_commands() -> list[str]:
    return ["smb-link", "smb-unlink", "smb-list"]


def get_reg_commands() -> list[str]:
    return ["reg-query", "reg-add", "reg-delete"]


def get_token_commands() -> list[str]:
    return ["token-make", "token-steal", "token-list"]


def get_http_server_commands() -> list[str]:
    return [
        "http-server-start",
        "http-server-host",
        "http-server-list",
        "http-server-stop",
    ]


def get_rportfwd_commands() -> list[str]:
    return ["rportfwd-start", "rportfwd-stop"]


def get_keylogger_commands() -> list[str]:
    return ["keylogger-start", "keylogger-stop"]


def get_builtin_commands() -> list[str]:
    return ["load", "load-assembly"]


def get_nidhogg_commands() -> list[str]:
    return [
        "nidhogg-disableetwti",
        "nidhogg-dumpcreds",
        "nidhogg-elevateprocess",
        "nidhogg-enableetwti",
        "nidhogg-hidedriver",
        "nidhogg-hideport",
        "nidhogg-hideprocess",
        "nidhogg-hideregistrykey",
        "nidhogg-hideregistryvalue",
        "nidhogg-hidethread",
        "nidhogg-injectdll",
        "nidhogg-protectfile",
        "nidhogg-protectprocess",
        "nidhogg-protectregistrykey",
        "nidhogg-protectregistryvalue",
        "nidhogg-protectthread",
        "nidhogg-unhidedriver",
        "nidhogg-unhideport",
        "nidhogg-unhideprocess",
        "nidhogg-unhideregistrykey",
        "nidhogg-unhideregistryvalue",
        "nidhogg-unhidethread",
        "nidhogg-unprotectfile",
        "nidhogg-unprotectprocess",
        "nidhogg-unprotectregistrykey",
        "nidhogg-unprotectregistryvalue",
        "nidhogg-unprotectthread",
    ]


def get_plugin_subcommands() -> dict[str, list[str]]:
    return {
        "coff": get_coff_commands(),
        "inject-shellcode": get_inject_shellcode_commands(),
        "ldap": get_ldap_commands(),
        "p2p-smb": get_smb_commands(),
        "reg": get_reg_commands(),
        "token": get_token_commands(),
        "http-server": get_http_server_commands(),
        "rportfwd": get_rportfwd_commands(),
        "keylogger": get_keylogger_commands(),
        "nidhogg": get_nidhogg_commands(),
    }


def get_unloadable_commands() -> list[str]:
    unloadable: list[str] = []
    for subcommands in get_plugin_subcommands().values():
        unloadable.extend(subcommands)
    unloadable.extend(get_builtin_commands())
    return unloadable


def _decode_response_chunk(raw: bytes | str | None) -> str:
    if raw is None:
        return ""
    if isinstance(raw, bytes):
        return raw.decode("utf-8", errors="replace")
    return str(raw)


def _decode_b64_bytes(value: str) -> bytes | None:
    try:
        return base64.b64decode(value)
    except (binascii.Error, ValueError, TypeError):
        return None


def _decode_guid(raw_b64: str) -> str:
    raw = _decode_b64_bytes(raw_b64)
    if raw is None or len(raw) < _GUID_BYTE_LENGTH:
        return "(invalid guid)"
    return str(uuid.UUID(bytes_le=raw[:_GUID_BYTE_LENGTH]))


def _decode_sid(raw_b64: str) -> str:
    raw = _decode_b64_bytes(raw_b64)
    if raw is None or len(raw) < _SID_HEADER_LENGTH:
        return "(invalid sid)"

    version = raw[0]
    sub_authority_count = raw[1]
    expected_len = _SID_HEADER_LENGTH + sub_authority_count * _SID_SUBAUTH_LENGTH
    if len(raw) < expected_len:
        return "(invalid sid)"

    identifier_authority = int.from_bytes(raw[2:8], "big")
    parts = [f"S-{version}-{identifier_authority}"]
    for idx in range(sub_authority_count):
        offset = _SID_HEADER_LENGTH + idx * _SID_SUBAUTH_LENGTH
        sub_auth = int.from_bytes(raw[offset : offset + _SID_SUBAUTH_LENGTH], "little")
        parts.append(str(sub_auth))
    return "-".join(parts)


def _decode_filetime(raw_b64: str) -> str:
    raw = _decode_b64_bytes(raw_b64)
    if raw is None:
        return "(invalid filetime)"

    try:
        ticks = int(raw.decode("ascii").strip())
    except (UnicodeDecodeError, ValueError):
        if len(raw) != 8:
            return "(invalid filetime)"
        ticks = int.from_bytes(raw, "little", signed=False)

    if ticks <= 0 or ticks >= _FILETIME_MAX:
        return "Never"

    try:
        return (_FILETIME_EPOCH + timedelta(microseconds=ticks // _TICKS_PER_MICROSECOND)).isoformat()
    except OverflowError:
        return "Never"


def _decode_generalized_times(attr_values: list) -> str:
    formatted = []
    for attr in attr_values:
        raw = _decode_b64_bytes(attr)
        if raw is None:
            formatted.append("\n\t\t(binary timestamp data) ")
            continue
        try:
            stamp = raw.decode("utf-8").split(".", 1)[0].rstrip("Zz")
            parsed = datetime.strptime(stamp[:14], "%Y%m%d%H%M%S")
            formatted.append(f"\n\t\t{parsed.isoformat()} ")
        except (UnicodeDecodeError, ValueError):
            formatted.append("\n\t\t(binary timestamp data) ")
    return "".join(formatted)


def _decode_text_values(attr_values: list, multiline: bool = False) -> str:
    parts = ["\n"] if multiline else []
    for attr in attr_values:
        raw = _decode_b64_bytes(attr)
        if raw is None:
            text = "(binary data)"
        else:
            try:
                text = raw.decode("utf-8")
            except UnicodeDecodeError:
                text = "(binary data)"
        parts.append(f"\n\t\t{text} " if multiline else f"{text} ")
    return "".join(parts)


def _format_ldap_attribute(key: str, attribute: list) -> str:
    if not isinstance(attribute, list) or not attribute:
        return ""

    key_lower = key.lower()
    if key_lower == "objectguid":
        return _decode_guid(attribute[0])
    if key_lower == "objectsid":
        return _decode_sid(attribute[0])
    if key_lower in _FILETIME_KEYS:
        return _decode_filetime(attribute[0])
    if key_lower in _MULTILINE_KEYS:
        return _decode_text_values(attribute, multiline=True)
    if key_lower in _GENERALIZED_TIME_KEYS:
        return _decode_generalized_times(attribute)
    return _decode_text_values(attribute, multiline=False)


def decode_ldap(json_string: str) -> str:
    if not json_string or not json_string.strip():
        return json_string

    try:
        data = json.loads(json_string)
    except json.JSONDecodeError:
        return json_string

    if not isinstance(data, list):
        return json_string

    lines = []
    for item in data:
        if not isinstance(item, dict):
            continue
        dn = item.get("distinguished_name")
        if dn is None:
            dn = item.get("DistinguishedName", "(unknown)")
        lines.append(f"{dn}\n")
        attribs = item.get("attributes")
        if attribs is None:
            attribs = item.get("Attributes")
        if isinstance(attribs, dict):
            for key, attribute in attribs.items():
                value = _format_ldap_attribute(key, attribute)
                lines.append(f"    {key}: {value}\n")
        lines.append("\n")

    return "".join(lines)


def _join_response_chunks(chunks: list[str], *, insert_newlines: bool) -> str:
    if not insert_newlines:
        return "".join(chunks)

    parts: list[str] = []
    for chunk in chunks:
        if not chunk:
            continue
        if parts and not parts[-1].endswith("\n"):
            parts.append("\n")
        parts.append(chunk)
    return "".join(parts)


async def _forward_subtask_output(
    completionMsg: PTTaskCompletionFunctionMessage,
    transform=None,
) -> PTTaskCompletionFunctionMessageResponse:
    if completionMsg.SubtaskData is None:
        return PTTaskCompletionFunctionMessageResponse(
            Success=False,
            TaskStatus="error",
            Completed=True,
            Stderr="Subtask completion callback invoked without SubtaskData.",
        )

    responses = await SendMythicRPCResponseSearch(
        MythicRPCResponseSearchMessage(TaskID=completionMsg.SubtaskData.Task.ID)
    )
    if not responses.Success:
        return PTTaskCompletionFunctionMessageResponse(
            Success=False,
            TaskStatus="error",
            Completed=True,
            Stderr=f"Failed to retrieve subtask responses: {responses.Error}",
        )

    chunks = [_decode_response_chunk(output.Response) for output in (responses.Responses or [])]
    out = _join_response_chunks(chunks, insert_newlines=(transform is None))
    if transform is not None:
        out = transform(out)

    create_resp = await SendMythicRPCResponseCreate(
        MythicRPCResponseCreateMessage(
            TaskID=completionMsg.TaskData.Task.ID,
            Response=out.encode("utf-8"),
        )
    )
    if not create_resp.Success:
        return PTTaskCompletionFunctionMessageResponse(
            Success=False,
            TaskStatus="error",
            Completed=True,
            Stderr=f"Failed to write parent task response: {create_resp.Error}",
        )

    return PTTaskCompletionFunctionMessageResponse(
        Success=True,
        TaskStatus="success",
        Completed=True,
    )


async def default_ldap_completion_callback(
    completionMsg: PTTaskCompletionFunctionMessage,
) -> PTTaskCompletionFunctionMessageResponse:
    return await _forward_subtask_output(completionMsg, transform=decode_ldap)


async def default_completion_callback(
    completionMsg: PTTaskCompletionFunctionMessage,
) -> PTTaskCompletionFunctionMessageResponse:
    return await _forward_subtask_output(completionMsg)


class SubtaskCommandBase(CommandBase, ABC):
    completion_functions = {"subtask_completion_callback": default_completion_callback}

    @abstractmethod
    async def create_go_tasking(
        self, taskData: PTTaskMessageAllData
    ) -> PTTaskCreateTaskingMessageResponse:
        raise NotImplementedError

    async def create_subtask(
        self,
        taskData: PTTaskMessageAllData,
        command_name: str,
        params: str | dict,
        callback_name: str = "subtask_completion_callback",
        display_params: str = "",
    ) -> PTTaskCreateTaskingMessageResponse:
        serialized_params = json.dumps(params) if isinstance(params, dict) else params
        subtask = await SendMythicRPCTaskCreateSubtask(
            MythicRPCTaskCreateSubtaskMessage(
                taskData.Task.ID,
                CommandName=command_name,
                SubtaskCallbackFunction=callback_name,
                Params=serialized_params,
                Token=taskData.Task.TokenID,
            )
        )
        if not subtask.Success:
            raise Exception(f"Failed to create subtask '{command_name}': {subtask.Error}")

        return PTTaskCreateTaskingMessageResponse(
            TaskID=taskData.Task.ID,
            Success=True,
            DisplayParams=display_params,
        )


def _infer_parameter_type(value: object) -> ParameterType:
    if isinstance(value, bool):
        return ParameterType.Boolean
    if isinstance(value, int):
        return ParameterType.Number
    if isinstance(value, list):
        return ParameterType.Array
    return ParameterType.String


class DirectSubcommandBase(CommandBase, ABC):
    """Base class for split subcommands that dispatch directly to a parent plugin.

    Rewrites ``CommandName`` to ``parent_command`` and injects ``action`` into the
    active parameter group so Mythic sends a single task directly to the agent
    without creating a parent/child subtask pair.
    """

    parent_command: str = ""

    @abstractmethod
    async def create_go_tasking(
        self, taskData: PTTaskMessageAllData
    ) -> PTTaskCreateTaskingMessageResponse:
        raise NotImplementedError

    def dispatch_to_parent(
        self,
        taskData: PTTaskMessageAllData,
        action: str,
        *,
        params: dict[str, object] | None = None,
        remove_args: tuple[str, ...] = (),
        display_params: str = "",
        command_name: str | None = None,
    ) -> PTTaskCreateTaskingMessageResponse:
        target_command = command_name or self.parent_command
        if not target_command:
            raise ValueError(f"{type(self).__name__} must define 'parent_command'.")

        group_name = taskData.args.get_parameter_group_name()
        taskData.args.parameter_group_name = group_name
        group_info = [ParameterGroupInfo(group_name=group_name)]

        for arg_name in remove_args:
            if taskData.args.has_arg(arg_name):
                taskData.args.remove_arg(arg_name)

        taskData.args.add_arg(
            "action",
            action,
            type=ParameterType.String,
            parameter_group_info=group_info,
        )
        for key, value in (params or {}).items():
            taskData.args.add_arg(
                key,
                value,
                type=_infer_parameter_type(value),
                parameter_group_info=group_info,
            )

        return PTTaskCreateTaskingMessageResponse(
            TaskID=taskData.Task.ID,
            Success=True,
            CommandName=target_command,
            DisplayParams=display_params,
        )


class NidhoggCommandBase(SubtaskCommandBase):
    browser_script = BrowserScript(script_name="nidhogg", author="@checkymander")

    async def dispatch_nidhogg(
        self,
        taskData: PTTaskMessageAllData,
        command: str,
        extra_params: dict | None = None,
        display_params: str = "",
    ) -> PTTaskCreateTaskingMessageResponse:
        payload = {"command": command, **(extra_params or {})}
        return await self.create_subtask(
            taskData,
            command_name="nidhogg",
            params=payload,
            display_params=display_params,
        )
