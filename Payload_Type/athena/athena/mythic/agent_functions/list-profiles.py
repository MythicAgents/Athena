from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *

from .athena_utils.mythicrpc_utilities import process_artifact_response


class ListProfilesArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = []

    async def parse_arguments(self):
        pass

    async def parse_dictionary(self, dictionary_arguments):
        pass


class ListProfilesCommand(CommandBase):
    cmd = "list-profiles"
    needs_admin = False
    help_cmd = "list-profiles"
    description = "List C2 profiles compiled into the agent and indicate which profile is active."
    version = 1
    author = "@checkymander"
    argument_class = ListProfilesArguments
    browser_script = BrowserScript(script_name="list-profiles", author="@checkymander")
    attackmapping = ["T1071"]
    attributes = CommandAttributes(
        load_only=False,
        builtin=True,
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        return PTTaskCreateTaskingMessageResponse(
            TaskID=taskData.Task.ID,
            Success=True,
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        return await process_artifact_response(task, response)
