from mythic_container.MythicRPC import *
from mythic_container.MythicCommandBase import *
from .athena_utils.mythicrpc_utilities import process_artifact_response
from .athena_utils.param_utilities import load_json_arguments

class KillArguments(TaskArguments):

    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="id",
                cli_name="id",
                display_name="id",
                type=ParameterType.Number,
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=True,
                        group_name="ID",
                        ui_position=0,
                    ),
                ]
            ),
            CommandParameter(
                name="name",
                cli_name="name",
                display_name="name",
                type=ParameterType.String,
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=True,
                        group_name="Name",
                        ui_position=0,
                    ),
                ]
            ),
            CommandParameter(
                name="tree",
                cli_name="tree",
                display_name="Tree",
                type=ParameterType.Boolean,
                description="Include child processes in the kill",
                default_value=False,
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                        group_name="ID",
                        ui_position=1,
                    ),                    
                    ParameterGroupInfo(
                        required=False,
                        group_name="Name",
                        ui_position=1,
                    )
                ],
            ),
        ]

    async def parse_arguments(self):
        load_json_arguments(self, require_args=True, usage=killCommand.help_cmd)

    async def parse_dictionary(self, dictionary_arguments):
        self.load_args_from_dictionary(dictionary_arguments)
        

class killCommand(CommandBase):
    cmd = "kill"
    needs_admin = False
    help_cmd = "kill [id] [-tree True/False]"
    description = "Kill a process specified by an ID"
    version = 1
    author = "@checkymander"
    argument_class = KillArguments
    attackmapping = ["T1106"]
    supported_ui_features = ["kill"]
    browser_script = BrowserScript(script_name="kill", author="@checkymander")
    attributes = CommandAttributes(
    )


    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        response = PTTaskCreateTaskingMessageResponse(
            TaskID=taskData.Task.ID,
            Success=True,
        )
        return response

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        return await process_artifact_response(task, response)