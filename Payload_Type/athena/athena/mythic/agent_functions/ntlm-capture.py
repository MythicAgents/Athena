from mythic_container.MythicRPC import *
from mythic_container.MythicCommandBase import *

class NtlmCaptureArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="port",
                type=ParameterType.Number,
                description="The port to run on",
                default_value = 7777,
            )
        ]

    async def parse_arguments(self):
        if len(self.command_line) > 0:
            if self.command_line[0] == "{":
                self.load_args_from_json_string(self.command_line)
            else:
                self.add_arg("port", self.command_line.split()[0])
        else:
            raise ValueError("Missing arguments")


class NtlmCaptureCommand(CommandBase):
    cmd = "ntlm-capture"
    needs_admin = False
    description = "Start a WebDAV listener for collecting NetNTLM authentication hashes in a Windows domain."
    help_cmd = """ntlm-capture (based on Farmer: https://github.com/mdsecactivebreach/Farmer by @domchell)

Acts as a WebDAV server in order to catch NetNTLMv2 authentication hashes from Windows clients.

The server listens on the specified port and responds to WebDAV requests with a 401 Unauthorized NTLM challenge.
Usage: ntlm-capture [port]"""
    version = 1
    author = "@domchell, @checkymander"
    argument_class = NtlmCaptureArguments
    browser_script = BrowserScript(script_name="ntlm-capture", author="@checkymander")
    attackmapping = ["T1187"]
    attributes = CommandAttributes(
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        response = PTTaskCreateTaskingMessageResponse(
            TaskID=taskData.Task.ID,
            Success=True,
        )
        response.DisplayParams = "-port {}".format(
            taskData.args.get_arg("port"))
        return response

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass