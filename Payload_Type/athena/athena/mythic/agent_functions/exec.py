from mythic_container.MythicRPC import *
from mythic_container.MythicCommandBase import *

from .athena_utils.mythicrpc_utilities import process_artifact_response
from .athena_utils.param_utilities import load_json_arguments

class ExecArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="commandline",
                type=ParameterType.String,
                description="The commandline to run",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=True,
                        group_name="Default",
                        ui_position=0
                    )],
            ),
            CommandParameter(
                name="spoofedcommandline",
                type=ParameterType.String,
                default_value = "",
                description="Spoofed command line arguments to display for the spawned process.",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                        group_name="Default",
                        ui_position=1
                    )],
            ),
            CommandParameter(
                name="parent",
                type=ParameterType.Number,
                default_value = 0,
                description="If set, will spoof the parent process ID",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                        group_name="Default",
                        ui_position=2
                    )],
            ),
            CommandParameter(
                name="output",
                type=ParameterType.Boolean,
                default_value = True,
                description="Capture and display process output. Default: True",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                        group_name="Default",
                        ui_position=3
                    )],
            ),
            CommandParameter(
                name="suspended",
                type=ParameterType.Boolean,
                default_value = False,
                description="Start process suspended to perform additional actions before execution. Default: False",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                        group_name="Default",
                        ui_position=4
                    )],
            )
        ]

    async def parse_arguments(self):
        load_json_arguments(self, require_args=True, usage=ExecCommand.help_cmd)

    async def parse_dictionary(self, dictionary_arguments):
        self.load_args_from_dictionary(dictionary_arguments)


class ExecCommand(CommandBase):
    cmd = "exec"
    needs_admin = False
    help_cmd = 'exec -parent=1234 -commandline="net user checkymander" -spoofedcommandline="net user notcheckymander" -output=true -suspended=false'
    description = "Executes a command on the target machine"
    version = 1
    author = "@checkymander"
    argument_class = ExecArguments
    attackmapping = ["T1059", "T1059.004", "T1059.003", "T1564.010", "T1134.004"]
    browser_script = BrowserScript(script_name="exec", author="@checkymander")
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
        return await process_artifact_response(task, response)