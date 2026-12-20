from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *

from .athena_utils.cli_parser import parse_cli_arguments
from .athena_utils.path_utilities import strip_matching_quotes

_ZIP_INSPECT_FLAGS = ("-path", "--path")


class ZipInspectArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="path",
                cli_name="path",
                display_name="Archive Path",
                type=ParameterType.String,
                description="Path to the zip archive to inspect",
                parameter_group_info=[ParameterGroupInfo(required=True, ui_position=0, group_name="Default")],
            )
        ]

    def _set_clean_path(self, raw_path: str) -> None:
        cleaned = strip_matching_quotes(raw_path)
        if not cleaned:
            raise ValueError(f"Missing zip path.\nUsage: {ZipInspectCommand.help_cmd}")
        self.add_arg("path", cleaned)

    async def parse_arguments(self):
        raw = (self.command_line or "").strip()
        if not raw:
            raise ValueError(f"Missing zip path.\nUsage: {ZipInspectCommand.help_cmd}")
        if raw.startswith("{"):
            self.load_args_from_json_string(raw)
            if self.get_arg("path") is not None:
                self._set_clean_path(str(self.get_arg("path")))
            return

        first_token = raw.split(None, 1)[0].lower()
        if first_token.split("=", 1)[0] in _ZIP_INSPECT_FLAGS:
            parse_cli_arguments(self, ("path",), require_args=True, usage=ZipInspectCommand.help_cmd)
            if self.get_arg("path") is not None:
                self._set_clean_path(str(self.get_arg("path")))
            return

        self._set_clean_path(raw)

    async def parse_dictionary(self, dictionary_arguments):
        self.load_args_from_dictionary(dictionary_arguments)
        if self.get_arg("path") is not None:
            self._set_clean_path(str(self.get_arg("path")))


class ZipInspectCommand(CommandBase):
    cmd = "zip-inspect"
    needs_admin = False
    help_cmd = "zip-inspect <path/to/archive.zip>"
    description = "List the entries and sizes inside a zip archive."
    version = 1
    author = "@checkymander"
    argument_class = ZipInspectArguments
    attackmapping = ["T1083"]
    browser_script = BrowserScript(script_name="zip-inspect", author="@checkymander")
    attributes = CommandAttributes()

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        return PTTaskCreateTaskingMessageResponse(
            TaskID=taskData.Task.ID,
            Success=True,
            DisplayParams=taskData.args.get_arg("path") or "",
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass
