from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *

from .athena_utils.plugin_utilities import DirectSubcommandBase


class LdapDisconnectArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = []

    async def parse_arguments(self):
        pass

    async def parse_dictionary(self, dictionary_arguments):
        pass


class LdapDisconnectCommand(DirectSubcommandBase):
    cmd = "ldap-disconnect"
    parent_command = "ldap"
    needs_admin = False
    script_only = False
    help_cmd = "ldap-disconnect"
    description = "Close the active LDAP connection"
    version = 1
    author = "@checkymander"
    argument_class = LdapDisconnectArguments
    browser_script = BrowserScript(script_name="ldap", author="@checkymander")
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
