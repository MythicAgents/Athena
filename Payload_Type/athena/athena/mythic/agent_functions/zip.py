from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *

from .athena_utils.cli_parser import parse_cli_arguments


class ZipArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="source",
                cli_name="source",
                display_name="Source",
                type=ParameterType.String,
                description="Source directory to compress into a zip archive",
                parameter_group_info=[ParameterGroupInfo(required=True, ui_position=0, group_name="Default")],
            ),
            CommandParameter(
                name="destination",
                cli_name="destination",
                display_name="Destination",
                type=ParameterType.String,
                description="Destination zip file path",
                parameter_group_info=[ParameterGroupInfo(required=True, ui_position=1, group_name="Default")],
            ),
        ]

    async def parse_arguments(self):
        parse_cli_arguments(
            self,
            ("source", "destination"),
            require_args=True,
            usage=ZipCommand.help_cmd,
        )

    async def parse_dictionary(self, dictionary_arguments):
        self.load_args_from_dictionary(dictionary_arguments)


class ZipCommand(CommandBase):
    cmd = "zip"
    needs_admin = False
    help_cmd = "zip <source_dir> <destination.zip>"
    description = "Compress a directory into a zip archive."
    version = 1
    author = "@checkymander"
    argument_class = ZipArguments
    attackmapping = ["T1560.001"]
    browser_script = BrowserScript(script_name="zip", author="@checkymander")
    attributes = CommandAttributes()

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        return PTTaskCreateTaskingMessageResponse(
            TaskID=taskData.Task.ID,
            Success=True,
            DisplayParams=f"-Source {taskData.args.get_arg('source')} -Destination {taskData.args.get_arg('destination')}",
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass
