from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *

from .athena_utils.plugin_utilities import DirectSubcommandBase


class KeyloggerStopArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = []

    async def parse_arguments(self):
        pass

    async def parse_dictionary(self, dictionary_arguments):
        pass


class KeyloggerStopCommand(DirectSubcommandBase):
    cmd = "keylogger-stop"
    parent_command = "keylogger"
    needs_admin = False
    script_only = False
    help_cmd = "keylogger-stop"
    description = "Stop the keylogger plugin"
    version = 1
    author = "@checkymander"
    attackmapping = ["T1056.001"]
    argument_class = KeyloggerStopArguments
    browser_script = BrowserScript(script_name="keylogger", author="@checkymander")
    attributes = CommandAttributes(
        load_only=True,
        supported_os=[SupportedOS.Windows],
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        return self.dispatch_to_parent(
            taskData,
            "stop",
            display_params="stop",
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass
