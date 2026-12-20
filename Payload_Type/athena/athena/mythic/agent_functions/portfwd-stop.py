from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *

from .athena_utils.plugin_utilities import DirectSubcommandBase


class PortfwdStopArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = []

    async def parse_arguments(self):
        pass

    async def parse_dictionary(self, dictionary_arguments):
        pass


class PortfwdStopCommand(DirectSubcommandBase):
    cmd = "portfwd-stop"
    parent_command = "portfwd"
    needs_admin = False
    script_only = False
    help_cmd = "portfwd-stop"
    description = "Stop the active local TCP port forward listener on the agent"
    version = 1
    author = "@checkymander"
    argument_class = PortfwdStopArguments
    browser_script = BrowserScript(script_name="portfwd", author="@checkymander")
    attackmapping = ["T1090"]
    attributes = CommandAttributes(
        load_only=True,
        builtin=False,
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        return self.dispatch_to_parent(
            taskData,
            "stop",
            display_params="stop port forwarding",
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass
