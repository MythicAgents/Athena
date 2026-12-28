from mythic_container.MythicRPC import *
from mythic_container.MythicCommandBase import *
from .athena_utils.mythicrpc_utilities import process_artifact_response
from .athena_utils.param_utilities import load_json_arguments

class GetLocalGroupArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="hostname",
                type=ParameterType.String,
                default_value="",
                description="Server to scan",
                parameter_group_info=[ParameterGroupInfo(
                    required=False,
                    group_name="Default",
                    ui_position = 0,
                )]
            ),
            CommandParameter(
                name="group",
                type=ParameterType.String,
                default_value="",
                description="Group to enumerate",
                parameter_group_info=[ParameterGroupInfo(
                    required=False,
                    group_name="Default",
                    ui_position = 1,
                )]
            )
        ]

    async def parse_arguments(self):
        load_json_arguments(self, require_args=False)

    async def parse_dictionary(self, dictionary_arguments):
        self.load_args_from_dictionary(dictionary_arguments)


class GetLocalGroupCommand(CommandBase):
    cmd = "get-localgroup"
    needs_admin = False
    help_cmd = "get-localgroup [-hostname <hostname>] [-group <groupname>]"
    description = "Get localgroups on a host, or members of a group if a group is specified."
    version = 1
    author = "@checkymander"
    argument_class = GetLocalGroupArguments
    browser_script = BrowserScript(script_name="get-localgroup", author="@checkymander")
    attackmapping = ["T1069", "T1069.001"]
    attributes = CommandAttributes(
        supported_os=[SupportedOS.Windows],
    )
    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        response = PTTaskCreateTaskingMessageResponse(
            TaskID=taskData.Task.ID,
            Success=True,
        )
        return response

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        return await process_artifact_response(task, response)
