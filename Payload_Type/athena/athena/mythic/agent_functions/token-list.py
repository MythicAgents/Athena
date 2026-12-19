from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *

from .athena_utils.plugin_utilities import DirectSubcommandBase


class TokenListArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = []

    async def parse_arguments(self):
        pass

    async def parse_dictionary(self, dictionary_arguments):
        pass


class TokenListCommand(DirectSubcommandBase):
    cmd = "token-list"
    parent_command = "token"
    needs_admin = False
    script_only = False
    help_cmd = "token-list"
    description = "List tokens currently tracked by the agent"
    version = 1
    author = "@checkymander"
    argument_class = TokenListArguments
    browser_script = BrowserScript(script_name="token", author="@checkymander")
    attackmapping = ["T1134"]
    attributes = CommandAttributes(
        load_only=True,
        builtin=False,
        supported_os=[SupportedOS.Windows],
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        return self.dispatch_to_parent(
            taskData,
            "list",
            display_params="list tracked tokens",
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass
