from mythic_container.MythicRPC import *
from mythic_container.MythicCommandBase import *

from .athena_utils.cli_parser import parse_cli_arguments, validate_port

class FarmerArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="port",
                type=ParameterType.Number,
                description="The port to run on",
                default_value = 7777,
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                        group_name="Default",
                        ui_position=0,
                    )
                ],
            )
        ]

    async def parse_arguments(self):
        parse_cli_arguments(self, ("port",), require_args=False)

    async def parse_dictionary(self, dictionary_arguments):
        self.load_args_from_dictionary(dictionary_arguments)


class FarmerCommand(CommandBase):
    cmd = "farmer"
    needs_admin = False
    help_cmd = "farmer"
    description = "Farmer is a project for collecting NetNTLM hashes in a Windows domain."
    help_cmd = """
Farmer https://github.com/mdsecactivebreach/Farmer
    created by @domchell

Farmer is acts as a WebDAV server in order to catch NetNTLMv2 Authentication hashes from Windows clients.

The server will listen on the specified port and will respond to any WebDAV request with a 401 Unauthorized response. The server will then wait for the client to send the NTLMv2 authentication hash.
Usage: farmer [port]
     
    """
    version = 1
    author = "@domchell, @checkymander"
    argument_class = FarmerArguments
    browser_script = BrowserScript(script_name="farmer", author="@checkymander")
    attackmapping = ["T1187"]
    attributes = CommandAttributes(
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        port = taskData.args.get_arg("port")
        if port is not None:
            validate_port(port)
        response = PTTaskCreateTaskingMessageResponse(
            TaskID=taskData.Task.ID,
            Success=True,
        )
        response.DisplayParams = "-port {}".format(port)
        return response

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass