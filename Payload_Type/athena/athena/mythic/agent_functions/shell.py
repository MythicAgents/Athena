import json

from mythic_container.MythicRPC import *
from mythic_container.MythicCommandBase import *

from .athena_utils.mythicrpc_utilities import process_artifact_response
from .athena_utils.param_utilities import load_json_arguments


_DEFAULT_COLS = 120
_DEFAULT_ROWS = 30
_MIN_DIMENSION = 1
_MAX_DIMENSION = 1000


def _validate_dimension(value, name: str) -> None:
    if value is None:
        return
    if isinstance(value, bool) or not isinstance(value, int) or value < _MIN_DIMENSION or value > _MAX_DIMENSION:
        raise ValueError(
            f"Invalid {name}: expected an integer between {_MIN_DIMENSION} and {_MAX_DIMENSION}."
        )


class ShellArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="shell",
                cli_name="shell",
                display_name="Shell",
                type=ParameterType.String,
                default_value="",
                description="Path to an executable to run (defaults to OS shell when omitted).",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=0,
                        required=False,
                        group_name="Default",
                    )
                ],
            ),
            CommandParameter(
                name="cols",
                cli_name="cols",
                display_name="Columns",
                type=ParameterType.Number,
                default_value=_DEFAULT_COLS,
                description="Initial terminal width in columns (1-1000).",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=1,
                        required=False,
                        group_name="Default",
                    )
                ],
            ),
            CommandParameter(
                name="rows",
                cli_name="rows",
                display_name="Rows",
                type=ParameterType.Number,
                default_value=_DEFAULT_ROWS,
                description="Initial terminal height in rows (1-1000).",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=2,
                        required=False,
                        group_name="Default",
                    )
                ],
            ),
        ]

    async def parse_arguments(self):
        raw = (self.command_line or "").strip()
        if raw.startswith("{"):
            try:
                parsed = json.loads(raw)
            except json.JSONDecodeError:
                parsed = None
            if isinstance(parsed, dict):
                _validate_dimension(parsed.get("cols"), "cols")
                _validate_dimension(parsed.get("rows"), "rows")
        if not load_json_arguments(self):
            self.add_arg("shell", "")

    async def parse_dictionary(self, dictionary_arguments):
        if isinstance(dictionary_arguments, dict):
            _validate_dimension(dictionary_arguments.get("cols"), "cols")
            _validate_dimension(dictionary_arguments.get("rows"), "rows")
        self.load_args_from_dictionary(dictionary_arguments)


class ShellCommand(CommandBase):
    cmd = "shell"
    needs_admin = False
    help_cmd = "shell [{\"shell\": \"cmd.exe\", \"cols\": 120, \"rows\": 30}]"
    description = "Spawn an interactive PTY/ConPTY session with an executable"
    version = 1
    supported_ui_features = ["task_response:interactive"]
    is_exit = False
    is_file_browse = False
    is_process_list = False
    is_download_file = False
    is_upload_file = False
    is_remove_file = False
    author = "@checkymander"
    argument_class = ShellArguments
    attackmapping = ["T1059", "T1059.004"]
    attributes = CommandAttributes(
        builtin=False
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        _validate_dimension(taskData.args.get_arg("cols"), "cols")
        _validate_dimension(taskData.args.get_arg("rows"), "rows")
        response = PTTaskCreateTaskingMessageResponse(
            TaskID=taskData.Task.ID,
            Success=True,
        )
        return response

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        return await process_artifact_response(task, response)