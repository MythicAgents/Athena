from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *

from .athena_utils.mythicrpc_utilities import process_artifact_response
from .athena_utils.path_utilities import strip_matching_quotes


class MkdirArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="path",
                cli_name="path",
                display_name="Path",
                type=ParameterType.String,
                description="Path to folder to create (no quotes required)",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=True,
                        ui_position=0,
                        group_name="Default",
                    )
                ],
            ),
        ]

    async def parse_arguments(self):
        raw = (self.command_line or "").strip()
        if not raw:
            raise ValueError(f"No path given.\n\tUsage: {MkdirCommand.help_cmd}")
        if raw.startswith("{"):
            self.load_args_from_json_string(raw)
            if self.get_arg("path") is not None:
                self.add_arg("path", strip_matching_quotes(str(self.get_arg("path"))))
            return

        cleaned = strip_matching_quotes(raw)
        if not cleaned:
            raise ValueError(f"No path given.\n\tUsage: {MkdirCommand.help_cmd}")
        self.add_arg("path", cleaned)

    async def parse_dictionary(self, dictionary_arguments):
        self.load_args_from_dictionary(dictionary_arguments)
        if self.get_arg("path") is not None:
            self.add_arg("path", strip_matching_quotes(str(self.get_arg("path"))))


class MkdirCommand(CommandBase):
    cmd = "mkdir"
    needs_admin = False
    help_cmd = "mkdir /path/to/folder"
    description = "Creates a folder in the specified path."
    version = 1
    author = "@checkymander"
    argument_class = MkdirArguments
    attackmapping = []
    browser_script = BrowserScript(script_name="mkdir", author="@checkymander")
    attributes = CommandAttributes()

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        path = taskData.args.get_arg("path")
        return PTTaskCreateTaskingMessageResponse(
            TaskID=taskData.Task.ID,
            Success=True,
            DisplayParams=f"-Path {path}",
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        return await process_artifact_response(task, response)
