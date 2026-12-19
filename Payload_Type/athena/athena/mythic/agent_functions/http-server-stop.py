from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *

from .athena_utils.plugin_utilities import DirectSubcommandBase


class HttpServerStopArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = []

    async def parse_arguments(self):
        pass

    async def parse_dictionary(self, dictionary_arguments):
        pass


class HttpServerStopCommand(DirectSubcommandBase):
    cmd = "http-server-stop"
    parent_command = "http-server"
    needs_admin = False
    script_only = False
    help_cmd = "http-server-stop"
    description = "Stop the running in-memory HTTP server"
    version = 1
    author = "@checkymander"
    argument_class = HttpServerStopArguments
    browser_script = BrowserScript(script_name="http-server", author="@checkymander")
    attackmapping = []
    attributes = CommandAttributes(
        load_only=True,
        builtin=False,
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        return self.dispatch_to_parent(
            taskData,
            "stop",
            display_params="stop HTTP server",
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass
