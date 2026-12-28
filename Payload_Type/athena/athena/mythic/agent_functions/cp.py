from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *

from .athena_utils.mythicrpc_utilities import process_artifact_response
from .athena_utils.param_utilities import load_json_arguments


class CpArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="source",
                cli_name="source",
                display_name="Source",
                type=ParameterType.String,
                description="Source file or directory to copy",
                parameter_group_info=[ParameterGroupInfo(required=True, ui_position=0, group_name="Default")],
            ),
            CommandParameter(
                name="destination",
                cli_name="destination",
                display_name="Destination",
                type=ParameterType.String,
                description="Destination path to copy to",
                parameter_group_info=[ParameterGroupInfo(required=True, ui_position=1, group_name="Default")],
            ),
        ]

    async def parse_arguments(self):
        load_json_arguments(self, require_args=True, usage=CpCommand.help_cmd)

    async def parse_dictionary(self, dictionary_arguments):
        self.load_args_from_dictionary(dictionary_arguments)


class CpCommand(CommandBase):
    cmd = "cp"
    needs_admin = False
    help_cmd = "cp <source> <destination>"
    description = "Copy a file or directory from one location to another."
    version = 1
    author = "@checkymander"
    argument_class = CpArguments
    attackmapping = ["T1570"]
    browser_script = BrowserScript(script_name="cp", author="@checkymander")
    attributes = CommandAttributes()

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        source = taskData.args.get_arg("source")
        destination = taskData.args.get_arg("destination")
        return PTTaskCreateTaskingMessageResponse(
            TaskID=taskData.Task.ID,
            Success=True,
            DisplayParams=f"-Source {source} -Destination {destination}",
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        return await process_artifact_response(task, response)
