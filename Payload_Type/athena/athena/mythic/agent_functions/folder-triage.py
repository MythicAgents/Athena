import json
import pathlib

from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *

from .athena_utils.param_utilities import load_json_arguments
from .athena_utils.mythicrpc_utilities import create_mythic_file, get_mythic_file_name, process_artifact_response

DEFAULT_MAX_GREP_SIZE = 1_000_000
DEFAULT_CONTEXT_BYTES = 200
MAX_CONTEXT_BYTES = 65_536
DEFAULT_THREADS = 8
MIN_THREADS = 1
MAX_THREADS = 64
DEFAULT_RULES_PATH = pathlib.Path(__file__).resolve().parents[2] / "agent_code" / "folder-triage" / "folder_triage_rules.json"
DEFAULT_RULES_FILENAME = "folder_triage_rules.json"
DEFAULT_RULES_FILE_ARG = "default_rules_file"
_COMPLETED_SUCCESS_STATUSES = frozenset({"", "completed", "success"})


def _load_default_rules_bytes(rules_path: pathlib.Path = DEFAULT_RULES_PATH) -> bytes:
    data = json.loads(rules_path.read_text(encoding="utf-8"))
    return json.dumps(data, separators=(",", ":")).encode("utf-8")


def _task_delivered_default_rules(task: object, current_task_id: int) -> bool:
    if getattr(task, "TaskID", None) == current_task_id or not getattr(task, "Completed", False):
        return False
    status = (getattr(task, "Status", None) or "").strip().lower()
    if status not in _COMPLETED_SUCCESS_STATUSES:
        return False
    raw_params = getattr(task, "Params", None)
    if not isinstance(raw_params, str) or not raw_params.strip():
        return False
    try:
        parsed = json.loads(raw_params)
    except (TypeError, ValueError):
        return False
    val = parsed.get(DEFAULT_RULES_FILE_ARG) if isinstance(parsed, dict) else None
    return isinstance(val, str) and bool(val.strip())


async def _callback_has_default_rules(taskData: PTTaskMessageAllData) -> bool:
    callback_id = getattr(getattr(taskData, "Callback", None), "ID", None)
    if not callback_id:
        return False
    resp = await SendMythicRPCTaskSearch(
        MythicRPCTaskSearchMessage(
            TaskID=taskData.Task.ID,
            SearchCallbackID=callback_id,
            SearchCommandNames=[FolderTriageCommand.cmd],
            SearchCompleted=True,
        )
    )
    if not resp or not resp.Success:
        return False
    return any(_task_delivered_default_rules(t, taskData.Task.ID) for t in (resp.Tasks or []))


def _validate_targets(value: object) -> None:
    if not isinstance(value, list) or any(not isinstance(item, str) for item in value):
        raise ValueError("Targets must be an array of folder or share paths.")
    if not any(item.strip() for item in value):
        raise ValueError("At least one folder or share target is required.")


def _int_range(min_value: int, max_value: int | None = None):
    def _validate(value: object) -> None:
        if isinstance(value, bool) or not isinstance(value, int):
            raise ValueError("Expected an integer.")
        if value < min_value or (max_value is not None and value > max_value):
            bound = f"{min_value}..{max_value}" if max_value is not None else f">= {min_value}"
            raise ValueError(f"Expected {bound}.")

    return _validate


def _shared_optional_params() -> list[CommandParameter]:
    groups = [
        ParameterGroupInfo(required=False, group_name="Default"),
        ParameterGroupInfo(required=False, group_name="TargetList"),
    ]
    return [
        CommandParameter(
            name="roots_only",
            cli_name="roots-only",
            display_name="Roots Only",
            type=ParameterType.Boolean,
            default_value=False,
            description="Report target folder/share reachability and R/W/M permissions without walking files",
            parameter_group_info=[
                ParameterGroupInfo(required=False, group_name="Default", ui_position=1),
                ParameterGroupInfo(required=False, group_name="TargetList", ui_position=1),
            ],
        ),
        CommandParameter(
            name="denied",
            cli_name="denied",
            display_name="Log Denied Targets",
            type=ParameterType.Boolean,
            default_value=False,
            description="Also emit unreachable or denied target entries",
            parameter_group_info=[
                ParameterGroupInfo(required=False, group_name="Default", ui_position=2),
                ParameterGroupInfo(required=False, group_name="TargetList", ui_position=2),
            ],
        ),
        CommandParameter(
            name="interest",
            cli_name="interest",
            display_name="Minimum Interest Level",
            type=ParameterType.Number,
            default_value=0,
            validation_func=_int_range(0, 3),
            description="Minimum triage severity: 0=Green+, 1=Yellow+, 2=Red+, 3=Black",
            parameter_group_info=[
                ParameterGroupInfo(required=False, group_name="Default", ui_position=3),
                ParameterGroupInfo(required=False, group_name="TargetList", ui_position=3),
            ],
        ),
        CommandParameter(
            name="max_grep_size",
            cli_name="max-grep-size",
            display_name="Max Grep Size (bytes)",
            type=ParameterType.Number,
            default_value=DEFAULT_MAX_GREP_SIZE,
            validation_func=_int_range(0),
            description="Maximum file size in bytes to read for content rules",
            parameter_group_info=groups,
        ),
        CommandParameter(
            name="context",
            cli_name="context",
            display_name="Context Bytes",
            type=ParameterType.Number,
            default_value=DEFAULT_CONTEXT_BYTES,
            validation_func=_int_range(0, MAX_CONTEXT_BYTES),
            description="Context characters captured around content matches",
            parameter_group_info=groups,
        ),
        CommandParameter(
            name="threads",
            cli_name="threads",
            display_name="Worker Threads",
            type=ParameterType.Number,
            default_value=DEFAULT_THREADS,
            validation_func=_int_range(MIN_THREADS, MAX_THREADS),
            description="Concurrent directory worker count (1..64)",
            parameter_group_info=groups,
        ),
        CommandParameter(
            name="timeout",
            cli_name="timeout",
            display_name="Timeout (seconds)",
            type=ParameterType.Number,
            default_value=0,
            validation_func=_int_range(0),
            description="Optional timeout in seconds (0 = no timeout)",
            parameter_group_info=groups,
        ),
        CommandParameter(
            name="rules_file",
            display_name="Custom Rules JSON File",
            type=ParameterType.File,
            description="Optional JSON rule array or catalog file overriding the host default rules for this task",
            parameter_group_info=groups,
        ),
    ]


class FolderTriageArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="targets",
                cli_name="targets",
                display_name="Targets (Folders / Shares)",
                type=ParameterType.Array,
                validation_func=_validate_targets,
                description="Local folders, drive roots, or UNC share paths to scan",
                parameter_group_info=[
                    ParameterGroupInfo(required=True, group_name="Default", ui_position=0),
                ],
            ),
            CommandParameter(
                name="inputlist",
                display_name="Target List File",
                type=ParameterType.File,
                description="Newline-separated list of folder or share paths (# comments allowed)",
                parameter_group_info=[
                    ParameterGroupInfo(required=True, group_name="TargetList", ui_position=0),
                ],
            ),
            *_shared_optional_params(),
        ]

    async def parse_arguments(self):
        load_json_arguments(self, require_args=True, usage=FolderTriageCommand.help_cmd)

    async def parse_dictionary(self, dictionary_arguments):
        self.load_args_from_dictionary(dictionary_arguments)


class FolderTriageCommand(CommandBase):
    cmd = "folder-triage"
    needs_admin = False
    help_cmd = r'folder-triage "C:\Program Files" C:\Users \\dc01\SYSVOL [-roots-only] [-denied] [-interest 0-3] [-max-grep-size bytes] [-context bytes] [-threads 1-64] [-timeout seconds]'
    description = "Local folder and SMB share file/effective-permission auditor (no LDAP / no NetShareEnum, Windows only)"
    version = 1
    author = "@checkymander"
    argument_class = FolderTriageArguments
    browser_script = BrowserScript(script_name="folder-triage", author="@checkymander")
    attackmapping = ["T1083", "T1135", "T1552.001"]
    attributes = CommandAttributes(
        supported_os=[SupportedOS.Windows],
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        interest = int(taskData.args.get_arg("interest"))
        max_grep_size = int(taskData.args.get_arg("max_grep_size"))
        context = int(taskData.args.get_arg("context"))
        threads = int(taskData.args.get_arg("threads"))
        timeout = int(taskData.args.get_arg("timeout"))

        group_name = taskData.args.get_parameter_group_name()
        group_info = [ParameterGroupInfo(required=False, group_name=group_name)]
        display_parts: list[str] = []

        if group_name == "TargetList":
            file_id = taskData.args.get_arg("inputlist")
            target_filename = await get_mythic_file_name(file_id)
            display_parts.append(target_filename)
        else:
            raw_targets = taskData.args.get_arg("targets") or []
            cleaned_targets = [str(item).strip() for item in raw_targets if str(item).strip()]
            if not cleaned_targets:
                raise ValueError("At least one folder or share target is required.")
            taskData.args.set_arg("targets", cleaned_targets)
            display_parts.append(", ".join(cleaned_targets))

        rules_file_id = taskData.args.get_arg("rules_file")
        if rules_file_id:
            rules_filename = await get_mythic_file_name(rules_file_id)
            display_parts.append(f"rules={rules_filename}")
        elif not await _callback_has_default_rules(taskData):
            file_resp = await create_mythic_file(
                taskData.Task.ID,
                _load_default_rules_bytes(),
                DEFAULT_RULES_FILENAME,
                delete_after_fetch=True,
            )
            taskData.args.add_arg(
                DEFAULT_RULES_FILE_ARG,
                file_resp.AgentFileId,
                parameter_group_info=group_info,
            )

        if bool(taskData.args.get_arg("roots_only")):
            display_parts.append("roots_only")
        if bool(taskData.args.get_arg("denied")):
            display_parts.append("denied")
        if interest > 0:
            display_parts.append(f"interest>={interest}")
        if max_grep_size != DEFAULT_MAX_GREP_SIZE:
            display_parts.append(f"max_grep={max_grep_size}")
        if context != DEFAULT_CONTEXT_BYTES:
            display_parts.append(f"context={context}")
        if threads != DEFAULT_THREADS:
            display_parts.append(f"threads={threads}")
        if timeout > 0:
            display_parts.append(f"timeout={timeout}s")

        return PTTaskCreateTaskingMessageResponse(
            TaskID=taskData.Task.ID,
            Success=True,
            DisplayParams=", ".join(display_parts),
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        return await process_artifact_response(task, response)
