from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *

from .athena_utils.plugin_utilities import DirectSubcommandBase


class SmbListArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = []

    async def parse_arguments(self):
        pass

    async def parse_dictionary(self, dictionary_arguments):
        pass


class SmbListCommand(DirectSubcommandBase):
    cmd = "smb-list"
    parent_command = "p2p-smb"
    needs_admin = False
    script_only = False
    help_cmd = "smb-list"
    description = "List active SMB peer links on this agent"
    version = 1
    author = "@checkymander"
    argument_class = SmbListArguments
    browser_script = BrowserScript(script_name="p2p-smb", author="@checkymander")
    attackmapping = []
    attributes = CommandAttributes(
        load_only=True,
        builtin=False,
        supported_os=[SupportedOS.Windows],
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        return self.dispatch_to_parent(
            taskData,
            "list",
            display_params="list active SMB links",
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass
