import json

from mythic_container.MythicRPC import *
from mythic_container.MythicCommandBase import *

from .athena_utils.cli_parser import parse_cli_arguments
from .athena_utils.path_utilities import strip_matching_quotes

_SHELL_FLAGS = ("-shell", "--shell")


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
        ]

    async def parse_arguments(self):
        raw = (self.command_line or "").strip()
        if not raw:
            self.add_arg("shell", "")
            return
        if raw.startswith("{"):
            try:
                parsed = json.loads(raw)
            except json.JSONDecodeError as exc:
                raise ValueError(f"Invalid JSON arguments: {exc.msg}") from exc
            if not isinstance(parsed, dict):
                raise ValueError("JSON arguments must be a JSON object.")
            self.load_args_from_dictionary(parsed)
            return

        first_token = raw.split(None, 1)[0].lower()
        if first_token.split("=", 1)[0] in _SHELL_FLAGS:
            parse_cli_arguments(self, ("shell",), require_args=False, usage=ShellCommand.help_cmd)
            return

        shell_path = strip_matching_quotes(raw)
        self.add_arg("shell", shell_path)

    async def parse_dictionary(self, dictionary_arguments):
        self.load_args_from_dictionary(dictionary_arguments)


class ShellCommand(CommandBase):
    cmd = "shell"
    needs_admin = False
    help_cmd = "shell [command]"
    description = "Spawn an interactive session with an executable"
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
        response = PTTaskCreateTaskingMessageResponse(
            TaskID=taskData.Task.ID,
            Success=True,
        )
        return response

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass