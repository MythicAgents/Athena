from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *

from .athena_utils.plugin_utilities import DirectSubcommandBase


class DsDisconnectArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = []

    async def parse_arguments(self):
        pass

    async def parse_dictionary(self, dictionary_arguments):
        pass


class DsDisconnectCommand(DirectSubcommandBase):
    cmd = "ds-disconnect"
    parent_command = "ds"
    needs_admin = False
    script_only = False
    help_cmd = "ds-disconnect"
    description = "Close the active LDAP connection"
    version = 1
    author = "@checkymander"
    argument_class = DsDisconnectArguments
    browser_script = BrowserScript(script_name="ds", author="@checkymander")
    attackmapping = []
    attributes = CommandAttributes(
        load_only=True,
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        return self.dispatch_to_parent(
            taskData,
            "disconnect",
            display_params="disconnect active LDAP session",
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass
