from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *
from .athena_utils.param_utilities import load_json_arguments
from .athena_utils.mythicrpc_utilities import *

class PyLoadArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="file",
                type=ParameterType.File,
                description="Zip file containing the libraries to import",
                parameter_group_info=[ParameterGroupInfo(ui_position=0)],
            ),
        ]

    async def parse_arguments(self):
        load_json_arguments(self)

    async def parse_dictionary(self, dictionary_arguments):
        self.load_args_from_dictionary(dictionary_arguments)


class PyLoadCommand(CommandBase):
    cmd = "python-load"
    needs_admin = False
    help_cmd = "python-load"
    description = "Load required libraries into python interpreter"
    version = 1
    author = "@checkymander"
    argument_class = PyLoadArguments
    #attackmapping = ["T1005", "T1552.001"]
    attackmapping = []
    browser_script = BrowserScript(script_name="python-load", author="@checkymander")
    attributes = CommandAttributes(
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        response = PTTaskCreateTaskingMessageResponse(
            TaskID=taskData.Task.ID,
            Success=True,
        )
        
        original_file_name = await get_mythic_file_name(taskData.args.get_arg("file"))
        response.DisplayParams = "{}".format(original_file_name)
        return response

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass
