import json

from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *

from .athena_utils.mythicrpc_utilities import process_artifact_response
from .athena_utils.path_utilities import strip_matching_quotes


class CatArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="path",
                cli_name="path",
                display_name="Path",
                type=ParameterType.String,
                description="Path to file (no quotes required)",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=True,
                        ui_position=0,
                        group_name="Default",
                    )
                ],
            ),
        ]

    def _set_validated_path(self, raw_path: str) -> None:
        cleaned = strip_matching_quotes(raw_path)
        if not cleaned:
            raise ValueError(f"Require file path to retrieve contents for.\n\tUsage: {CatCommand.help_cmd}")
        self.add_arg("path", cleaned)

    async def parse_arguments(self):
        raw = (self.command_line or "").strip()
        if not raw:
            raise ValueError(f"Require file path to retrieve contents for.\n\tUsage: {CatCommand.help_cmd}")
        if raw.startswith("{"):
            try:
                parsed = json.loads(raw)
            except json.JSONDecodeError:
                parsed = None
            if isinstance(parsed, dict):
                self.load_args_from_dictionary(parsed)
                if self.get_arg("path") is not None:
                    self._set_validated_path(str(self.get_arg("path")))
                return
        self._set_validated_path(raw)

    async def parse_dictionary(self, dictionary_arguments):
        self.load_args_from_dictionary(dictionary_arguments)
        if self.get_arg("path") is not None:
            self._set_validated_path(str(self.get_arg("path")))


class CatCommand(CommandBase):
    cmd = "cat"
    needs_admin = False
    help_cmd = "cat /path/to/file"
    description = "Read the contents of a file and display it to the user."
    version = 1
    supported_ui_features = ["cat"]
    author = "@checkymander"
    argument_class = CatArguments
    attackmapping = ["T1005", "T1039", "T1025"]
    browser_script = BrowserScript(script_name="cat", author="@checkymander")
    attributes = CommandAttributes()

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        return PTTaskCreateTaskingMessageResponse(
            TaskID=taskData.Task.ID,
            Success=True,
            DisplayParams=taskData.args.get_arg("path") or "",
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        return await process_artifact_response(task, response)
