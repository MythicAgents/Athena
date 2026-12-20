from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *

from .athena_utils.plugin_utilities import DirectSubcommandBase


class RPortFwdListArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = []

    async def parse_arguments(self):
        pass

    async def parse_dictionary(self, dictionary_arguments):
        pass


class RPortFwdListCommand(DirectSubcommandBase):
    cmd = "rportfwd-list"
    parent_command = "rportfwd"
    needs_admin = False
    script_only = False
    help_cmd = "rportfwd-list"
    description = "List active reverse port forward listeners on the agent"
    version = 1
    author = "@checkymander"
    argument_class = RPortFwdListArguments
    browser_script = BrowserScript(script_name="rportfwd", author="@checkymander")
    attackmapping = ["T1090"]
    attributes = CommandAttributes(
        load_only=True,
        builtin=False,
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        return self.dispatch_to_parent(
            taskData,
            "list",
            display_params="list active reverse port forwards",
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass
