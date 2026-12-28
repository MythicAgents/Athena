from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *

from .athena_utils.mythicrpc_utilities import process_artifact_response
from .athena_utils.param_utilities import load_json_arguments


class TimestompArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="source",
                cli_name="source",
                display_name="Source",
                type=ParameterType.String,
                description="Source file to copy timestamp information from",
                parameter_group_info=[ParameterGroupInfo(required=True, ui_position=0, group_name="Default")],
            ),
            CommandParameter(
                name="destination",
                cli_name="destination",
                display_name="Destination",
                type=ParameterType.String,
                description="Destination file to apply timestamps to",
                parameter_group_info=[ParameterGroupInfo(required=True, ui_position=1, group_name="Default")],
            ),
        ]

    async def parse_arguments(self):
        load_json_arguments(self, require_args=True, usage=TimestompCommand.help_cmd)

    async def parse_dictionary(self, dictionary_arguments):
        self.load_args_from_dictionary(dictionary_arguments)


class TimestompCommand(CommandBase):
    cmd = "timestomp"
    needs_admin = False
    help_cmd = "timestomp <source> <destination>"
    description = "Match the timestamp of a source file to the timestamp of a destination file"
    version = 1
    author = "@checkymander"
    argument_class = TimestompArguments
    browser_script = BrowserScript(script_name="timestomp", author="@checkymander")
    attackmapping = ["T1070.006"]
    attributes = CommandAttributes()

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        source = taskData.args.get_arg("source")
        destination = taskData.args.get_arg("destination")
        return PTTaskCreateTaskingMessageResponse(
            TaskID=taskData.Task.ID,
            Success=True,
            DisplayParams=f"{source} -> {destination}",
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        return await process_artifact_response(task, response)
