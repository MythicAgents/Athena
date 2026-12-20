from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *
from .athena_utils.cli_parser import parse_cli_arguments
from .athena_utils.mythicrpc_utilities import *

# create a class that extends TaskArguments class that will supply all the arguments needed for this command
class Shellcoderguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        # this is the part where you'd add in your additional tasking parameters
        self.args = [
            CommandParameter(
                name="file",
                type=ParameterType.File,
                description="",
            ),
        ]

    # you must implement this function so that you can parse out user typed input into your paramters or load your parameters based on some JSON input
    async def parse_arguments(self):
        parse_cli_arguments(
            self,
            ("file",),
            require_args=True,
            usage=ShellcodeCommand.help_cmd,
        )

    async def parse_dictionary(self, dictionary_arguments):
        self.load_args_from_dictionary(dictionary_arguments)


# this is information about the command itself
class ShellcodeCommand(CommandBase):
    cmd = "shellcode"
    needs_admin = False
    help_cmd = "shellcode"
    description = "Load a buffer into the process and execute it"
    version = 1
    author = "@checkymander"
    argument_class = Shellcoderguments
    attackmapping = ["T1620"]
    browser_script = BrowserScript(script_name="shellcode", author="@checkymander")
    attributes = CommandAttributes(
        supported_os=[SupportedOS.Windows],
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        response = PTTaskCreateTaskingMessageResponse(
            TaskID=taskData.Task.ID,
            Success=True,
        )

        encoded_file_contents = await get_mythic_file(taskData.args.get_arg("file"))
        original_file_name = await get_mythic_file_name(taskData.args.get_arg("file"))
        taskData.args.add_arg("asm", encoded_file_contents) 
        response.DisplayParams = original_file_name
        return response

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass
