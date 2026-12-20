from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *

from .athena_utils.cli_parser import parse_cli_arguments
from .athena_utils.path_utilities import strip_matching_quotes

_TAIL_FLAGS = ("-lines", "--lines", "-watch", "--watch", "-path", "--path")


class TailArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="path",
                cli_name="path",
                display_name="Path",
                type=ParameterType.String,
                description="Path to file (quote if combining spaces with -lines/-watch flags)",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=True,
                        group_name="Default",
                        ui_position=0,
                    )
                ],
            ),
            CommandParameter(
                name="lines",
                cli_name="lines",
                display_name="Lines",
                type=ParameterType.Number,
                description="Number of lines to tail",
                default_value=5,
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                        group_name="Default",
                        ui_position=1,
                    )
                ],
            ),
            CommandParameter(
                name="watch",
                cli_name="watch",
                display_name="Watch",
                type=ParameterType.Boolean,
                description="Whether to watch the file for changes",
                default_value=False,
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                        group_name="Default",
                        ui_position=2,
                    )
                ],
            ),
        ]

    def _set_clean_path(self, raw_path: str) -> None:
        cleaned = strip_matching_quotes(raw_path)
        if not cleaned:
            raise ValueError(f"Require file path to retrieve contents for.\n\tUsage: {TailCommand.help_cmd}")
        self.add_arg("path", cleaned)

    async def parse_arguments(self):
        raw = (self.command_line or "").strip()
        if not raw:
            raise ValueError(f"Require file path to retrieve contents for.\n\tUsage: {TailCommand.help_cmd}")
        if raw.startswith("{"):
            self.load_args_from_json_string(raw)
            if self.get_arg("path") is not None:
                self._set_clean_path(str(self.get_arg("path")))
            return

        lowered = raw.lower()
        has_flag = any(
            flag in lowered.split() or f"{flag}=" in lowered
            for flag in _TAIL_FLAGS
        )
        if has_flag:
            parse_cli_arguments(self, ("path",), require_args=True, usage=TailCommand.help_cmd)
            if self.get_arg("path") is not None:
                self._set_clean_path(str(self.get_arg("path")))
        else:
            self._set_clean_path(raw)

    async def parse_dictionary(self, dictionary_arguments):
        self.load_args_from_dictionary(dictionary_arguments)
        if self.get_arg("path") is not None:
            self._set_clean_path(str(self.get_arg("path")))


class TailCommand(CommandBase):
    cmd = "tail"
    needs_admin = False
    help_cmd = "tail /path/to/file [-lines 10] [-watch true]"
    description = "Read the end n lines of a file and display to the user."
    version = 1
    author = "@checkymander"
    argument_class = TailArguments
    attackmapping = ["T1005", "T1039", "T1025"]
    browser_script = BrowserScript(script_name="tail", author="@checkymander")
    attributes = CommandAttributes()

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        if taskData.args.get_arg("watch"):
            display = f"to watch {taskData.args.get_arg('path')}"
        else:
            display = f"{taskData.args.get_arg('lines')} lines of {taskData.args.get_arg('path')}"
        return PTTaskCreateTaskingMessageResponse(
            TaskID=taskData.Task.ID,
            Success=True,
            DisplayParams=display,
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass
